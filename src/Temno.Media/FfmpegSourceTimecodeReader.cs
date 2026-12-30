using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using Temno.Core.Export;

namespace Temno.Media;

/// <summary>
/// Reads embedded source timecode tags via ffprobe (format/stream tags.timecode).
/// Windows substitute for Mac AVAsset timecode tracks.
/// </summary>
public static class FfmpegSourceTimecodeReader
{
    public static async Task<SourceTimecode?> ReadAsync(
        string path, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrEmpty(path) || !File.Exists(path)) return null;

        var ffprobePath = FFmpegResolver.GetFFprobePath();
        using var process = new Process
        {
            StartInfo = new ProcessStartInfo(ffprobePath)
            {
                UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true,
                ArgumentList =
                {
                    "-v", "error", "-protocol_whitelist", "file", "-show_entries",
                    "stream=codec_type,avg_frame_rate,r_frame_rate:stream_tags=timecode:format_tags=timecode",
                    "-of", "json", "-i", path,
                },
            },
        };

        if (!process.Start()) return null;
        using var cancellationRegistration = ProcessCancellation.KillOnCancellation(process, cancellationToken);

        var stdoutTask = process.StandardOutput.ReadToEndAsync(cancellationToken);
        var stderrTask = process.StandardError.ReadToEndAsync(cancellationToken);
        await process.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
        var stdout = await stdoutTask.ConfigureAwait(false);
        _ = await stderrTask.ConfigureAwait(false);
        if (process.ExitCode != 0) return null;

        try
        {
            var output = JsonSerializer.Deserialize<ProbeDoc>(stdout, new JsonSerializerOptions
            {
                PropertyNameCaseInsensitive = true,
            });
            if (output is null) return null;

            var video = output.Streams?.FirstOrDefault(s => s.CodecType == "video");
            var fps = ParseFps(video?.AvgFrameRate) ?? ParseFps(video?.RFrameRate) ?? 30;

            // Prefer data/timecode stream tags, then video stream, then format.
            foreach (var stream in (output.Streams ?? []).OrderBy(s => s.CodecType switch
                     { "data" => 0, "video" => 1, _ => 2 }))
            {
                var rate = stream.CodecType == "data" ? ParseFps(stream.AvgFrameRate) ?? fps : fps;
                if (TryFromTags(stream.Tags, rate, out var tc)) return tc;
            }
            if (TryFromTags(output.Format?.Tags, fps, out var formatTc)) return formatTc;
            return null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static bool TryFromTags(Dictionary<string, string>? tags, double fps, out SourceTimecode tc)
    {
        tc = default;
        if (tags is null || !double.IsFinite(fps) || fps < 1 || fps > int.MaxValue) return false;
        var quanta = (int)Math.Round(fps);
        foreach (var (k, v) in tags)
        {
            if (k.Equals("timecode", StringComparison.OrdinalIgnoreCase)
                && SourceTimecode.TryParseSmpte(v, quanta, out var parsed))
            {
                tc = new SourceTimecode(parsed.Frame, quanta, parsed.DropFrame, parsed.FrameDuration ?? 1 / fps);
                return true;
            }
        }
        return false;
    }

    private static double? ParseFps(string? fpsStr)
    {
        if (string.IsNullOrEmpty(fpsStr)) return null;
        var parts = fpsStr.Split('/');
        if (parts.Length == 2
            && double.TryParse(parts[0], NumberStyles.Any, CultureInfo.InvariantCulture, out var num)
            && double.TryParse(parts[1], NumberStyles.Any, CultureInfo.InvariantCulture, out var den)
            && den > 0)
        {
            var res = num / den;
            return res > 0 ? res : null;
        }
        if (double.TryParse(fpsStr, NumberStyles.Any, CultureInfo.InvariantCulture, out var val) && val > 0)
            return val;
        return null;
    }

    private sealed class ProbeDoc
    {
        [JsonPropertyName("streams")]
        public List<ProbeStream>? Streams { get; set; }

        [JsonPropertyName("format")]
        public ProbeFormat? Format { get; set; }
    }

    private sealed class ProbeStream
    {
        [JsonPropertyName("codec_type")]
        public string? CodecType { get; set; }

        [JsonPropertyName("r_frame_rate")]
        public string? RFrameRate { get; set; }

        [JsonPropertyName("avg_frame_rate")]
        public string? AvgFrameRate { get; set; }

        [JsonPropertyName("tags")]
        public Dictionary<string, string>? Tags { get; set; }
    }

    private sealed class ProbeFormat
    {
        [JsonPropertyName("tags")]
        public Dictionary<string, string>? Tags { get; set; }
    }
}
