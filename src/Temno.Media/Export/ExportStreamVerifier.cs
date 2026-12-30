using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Temno.Core.Export;
using Temno.Core.Models;

namespace Temno.Media.Export;

internal sealed record ExportVideoProof(
    string Codec, int Width, int Height, int Frames, string Rate, string TimeBase, long DurationTicks,
    string PixelFormat, string ColorPrimaries, string ColorTransfer, string ColorSpace, string ColorRange,
    string PacketSha256, string TimingSha256);

/// <summary>Demux only. A retry must preserve the complete ordered picture and its timestamps.</summary>
internal static class ExportStreamVerifier
{
    public static async Task<ExportVideoProof> VerifyAsync(
        string path, Timeline timeline, ExportPreset preset, ExportRange range,
        ExportAudioSettings? audio, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (!File.Exists(path)) throw new FileNotFoundException("Export file is missing.", path);
        var streams = new List<Dictionary<string, string>>();
        await ProbeAsync(path, "stream=index,codec_type,codec_name,width,height,avg_frame_rate,time_base,start_pts," +
            "duration_ts,pix_fmt,color_range,color_primaries,color_transfer,color_space,sample_rate,channels",
            row =>
            {
                Require(streams.Count < 2, "unexpected extra stream");
                streams.Add(new(row));
            }, ct).ConfigureAwait(false);
        Require(streams.Count == (audio is null ? 1 : 2) && streams[0]["codec_type"] == "video",
            "unexpected stream layout");
        var video = streams[0];
        var (width, height) = ExportOutputSize.Resolve(timeline, preset);
        var codec = preset.Codec switch
        {
            VideoCodec.H264 => "h264",
            VideoCodec.ProRes => "prores",
            _ => "hevc",
        };
        Require(video["codec_name"] == codec && Number(video, "width") == width && Number(video, "height") == height,
            "wrong picture codec or size");
        var hdr = preset.Codec == VideoCodec.HevcHdr;
        // An HD smart copy may lack BT.709 tags until the delivery mux restates them.
        string Color(string key, string expected)
        {
            var tag = video.GetValueOrDefault(key);
            if (!hdr && (height >= SmartRenderAnalyzer.HdHeightThreshold || key == "color_range")
                && tag is null or "unknown" or "unspecified") return expected;
            Require(tag == expected, "unexpected " + key);
            return expected;
        }
        var primaries = Color("color_primaries", hdr ? "bt2020" : "bt709");
        var transfer = Color("color_transfer", hdr ? "arib-std-b67" : "bt709");
        var space = Color("color_space", hdr ? "bt2020nc" : "bt709");
        var colorRange = Color("color_range", "tv");
        Require(!hdr || video["pix_fmt"] == "yuv420p10le", "expected 10-bit HDR");

        var seconds = timeline.Rate.SecondsForFrames(range.FrameCount);
        var custom = ExportFrameRate.ResolveOverride(preset.CustomFps, timeline.Rate.FramesPerSecond);
        var fps = custom.HasValue ? Ratio(ExportFrameRate.ToFfmpegExpression(custom.Value)) : timeline.Rate.FramesPerSecond;
        var frames = checked((int)Math.Floor(seconds * fps + 0.500000001));
        var tick = Ratio(video["time_base"]);
        var duration = Number(video, "duration_ts");
        Require(frames > 0 && Number(video, "start_pts") == 0
            && Math.Abs(duration * tick * fps - frames) <= 0.02
            && Math.Abs(duration * tick * Ratio(video["avg_frame_rate"]) - frames) <= 0.02,
            "wrong picture rate, duration or start time");

        long audioEnd = 0;
        if (audio is not null)
        {
            var a = streams[1];
            Require(a["codec_type"] == "audio" && a["codec_name"] == audio.Codec
                && Number(a, "channels") == audio.Channels && Number(a, "sample_rate") == audio.SampleRate
                && a["time_base"] == $"1/{audio.SampleRate}", "wrong audio format");
            audioEnd = Number(a, "duration_ts");
            Require(Number(a, "start_pts") == 0 && audioEnd > 0
                && Math.Abs(audioEnd - seconds * audio.SampleRate) <= (audio.Codec == "aac" ? 1024 : 3),
                "audio does not cover the selected range");
        }

        using var packets = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        using var timing = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var pending = new HashSet<int>();
        int count = 0, next = 0;
        long lastDts = long.MinValue;
        long? audioCursor = null;
        await ProbeAsync(path, "packet=stream_index,pts,dts,duration,flags,size,data_hash:packet_side_data=", row =>
        {
            var pts = Number(row, "pts");
            var length = Number(row, "duration");
            Require(Number(row, "size") > 0 && length > 0 && !row["flags"].Contains('C'), "damaged packet");
            if (row["stream_index"] != video["index"])
            {
                // The first AAC packet can precede zero by one priming block.
                Require(audio is not null && row["stream_index"] == streams[1]["index"]
                    && (audioCursor.HasValue ? pts == audioCursor : pts == 0 || (audio.Codec == "aac" && pts == -1024)),
                    "gap or overlap in audio");
                audioCursor = checked(pts + length);
                return;
            }

            var dts = Number(row, "dts");
            var position = pts * tick * fps;
            var slot = checked((int)Math.Round(position));
            Require(dts > lastDts && dts <= pts && !row["flags"].Contains('D')
                && (count > 0 || (slot == 0 && row["flags"].Contains('K'))), "invalid video decode order");
            // Keep only the B-picture reorder window, independent of the movie's length.
            Require(slot >= next && slot < frames && Math.Abs(position - slot) <= 0.02
                && pending.Add(slot) && pending.Count <= SmartRenderAnalyzer.MaxReorderFrames + 1,
                "duplicate, missing or mistimed video frame");
            while (pending.Remove(next)) next++;
            lastDts = dts;
            count++;
            var hash = row["data_hash"];
            Require(hash.Length == 71 && hash.StartsWith("SHA256:", StringComparison.Ordinal), "missing packet hash");
            packets.AppendData(Convert.FromHexString(hash.AsSpan(7)));
            timing.AppendData(Encoding.ASCII.GetBytes(FormattableString.Invariant($"{pts},{dts},{length}\n")));
        }, ct).ConfigureAwait(false);
        Require(count == frames && next == frames, $"expected {frames} picture frames, found {count}");
        if (audio is not null)
            Require(audioCursor is > 0 && audioCursor.Value >= audioEnd - 3 &&
                audioCursor.Value - audioEnd <= (audio.Codec == "aac" ? 1023 : 3),
                "incomplete audio packets");
        return new(codec, width, height, count, video["avg_frame_rate"], video["time_base"], duration,
            video["pix_fmt"], primaries, transfer, space, colorRange,
            Convert.ToHexString(packets.GetHashAndReset()), Convert.ToHexString(timing.GetHashAndReset()));
    }

    private static long Number(Dictionary<string, string> row, string key)
        => long.TryParse(row.GetValueOrDefault(key), NumberStyles.Integer, CultureInfo.InvariantCulture, out var n)
            ? n : throw new InvalidOperationException($"Export verification failed. Missing or invalid {key}.");

    private static double Ratio(string expression)
    {
        var parts = expression.Split('/');
        var n = double.Parse(parts[0], CultureInfo.InvariantCulture);
        return parts.Length == 1 ? n : n / double.Parse(parts[1], CultureInfo.InvariantCulture);
    }

    private static void Require(bool ok, string reason)
    {
        if (!ok) throw new InvalidOperationException($"Export verification failed. {char.ToUpperInvariant(reason[0])}{reason[1..]}.");
    }

    // A corrupt input can make ffprobe log an error for every packet and still exit successfully.
    private static async Task<bool> HasErrorsAsync(Stream stderr)
    {
        if (await stderr.ReadAsync(new byte[512]).ConfigureAwait(false) == 0) return false;
        await stderr.CopyToAsync(Stream.Null).ConfigureAwait(false);
        return true;
    }

    private static async Task ProbeAsync(string path, string entries, Action<Dictionary<string, string>> accept,
        CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var info = new ProcessStartInfo(FFmpegResolver.GetFFprobePath())
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true,
            ArgumentList = { "-v", "error", "-protocol_whitelist", "file", "-show_data_hash", "sha256",
                "-show_entries", entries, "-of", "default", Path.GetFullPath(path) },
        };
        using var process = Process.Start(info) ?? throw new InvalidOperationException("Could not verify the export.");
        using var cancel = ProcessCancellation.KillOnCancellation(process, ct);
        var errors = HasErrorsAsync(process.StandardError.BaseStream);
        try
        {
            var row = new Dictionary<string, string>();
            while (await process.StandardOutput.ReadLineAsync(ct).ConfigureAwait(false) is { } line)
            {
                if (line is "[STREAM]" or "[PACKET]") row.Clear();
                else if (line is "[/STREAM]" or "[/PACKET]") accept(row);
                else if (line.IndexOf('=') is var i && i > 0) row[line[..i]] = line[(i + 1)..];
            }
            await process.WaitForExitAsync(ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            Require(process.ExitCode == 0 && !await errors.ConfigureAwait(false), "unreadable encoded streams");
        }
        catch (Exception ex) when (ex is FormatException or KeyNotFoundException or OverflowException)
        {
            throw new InvalidOperationException("Export verification failed. Missing or invalid stream data.", ex);
        }
        finally
        {
            if (!process.HasExited)
            {
                try { process.Kill(entireProcessTree: true); }
                catch (InvalidOperationException) { }
                await process.WaitForExitAsync().ConfigureAwait(false);
            }
            await errors.ConfigureAwait(false);
        }
    }
}
