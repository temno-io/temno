using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Temno.Core.Models;

namespace Temno.Media.Audio;

public sealed record ExportAudioMeasurement(
    [property: JsonPropertyName("integratedLufs")] double? IntegratedLufs,
    [property: JsonPropertyName("truePeakDbtp")] double? TruePeakDbtp);

internal static class ExportAudioMaster
{
    internal const double Ceiling = -1;
    internal const string MixInput = "-f f32le -ar 48000 -ac 2 -i pipe:0";
    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

    private static string OutputFormat(ExportAudioSettings audio) =>
        $"aformat=sample_fmts=fltp:sample_rates={audio.SampleRate}:channel_layouts={(audio.Channels == 1 ? "mono" : "stereo")}";

    internal static string MasterFilter(ExportAudioSettings audio, double gainDb, bool limit, double trimDb)
    {
        var filters = new List<string> { OutputFormat(audio) };
        if (gainDb != 0) filters.Add($"volume={gainDb.ToString("R", Inv)}dB");
        if (limit)
        {
            // One continuous, linked look-ahead across every mix write. Disable automatic makeup
            // and compensate look-ahead delay so the first transient and the tail stay in sync.
            filters.Add($"aresample={4 * audio.SampleRate}");
            filters.Add("alimiter=limit=0.891250938:attack=5:release=50:level=false:latency=true");
            filters.Add($"aresample={audio.SampleRate}");
        }
        if (trimDb != 0) filters.Add($"volume={trimDb.ToString("R", Inv)}dB");
        filters.Add("asoftclip=type=hard");
        return string.Join(",", filters);
    }

    internal static async Task<ExportAudioMeasurement> MeasureAsync(string ffmpeg, ExportAudioSettings audio,
        string? file, Func<Stream, CancellationToken, Task>? writeMix, CancellationToken ct)
        => ReadMeasurement(await ScanAsync(ffmpeg, audio, file, writeMix, ct).ConfigureAwait(false));

    internal static async Task<string> ScanAsync(string ffmpeg, ExportAudioSettings audio,
        string? file, Func<Stream, CancellationToken, Task>? writeMix, CancellationToken ct,
        Func<string, bool>? consumeMeterLine = null)
    {
        var input = file is null ? MixInput : $"-i \"{file}\"";
        // Scan integrated loudness at the delivery rate. Measure the maximum across both channels
        // after 4x interpolation, including intersample overs. No frame-by-frame log is retained.
        var meter = consumeMeterLine == null ? "ebur128=framelog=verbose"
            : "ebur128=metadata=1:framelog=verbose,ametadata=print:key=lavfi.r128.M,ametadata=print:key=lavfi.r128.S";
        var filter = $"{OutputFormat(audio)},{meter},aresample={4 * audio.SampleRate}," +
                     "astats=measure_perchannel=none:measure_overall=Peak_level";
        var args = $"-hide_banner -nostats {input} -map 0:a:0 -af {filter} -c:a pcm_f32le -f null -";
        return await RunAsync(ffmpeg, args, writeMix, ct, consumeMeterLine).ConfigureAwait(false);
    }

    internal static ExportAudioMeasurement ReadMeasurement(string log)
    {
        var integrated = ReadDb(log, @"\bI:\s*([-\d.inf]+) LUFS");
        // The summary rounds to tenths. At the absolute gate a valid reading can also print
        // −70.0. Only an empty set of gated blocks has the accompanying 0 LUFS threshold.
        if (integrated == -70 && ReadDb(log, @"Integrated loudness:\s*I:[^\n]*\s+Threshold:\s*([-\d.inf]+) LUFS") == 0)
            integrated = null;
        return new(integrated, ReadDb(log, @"Peak level dB:\s*([-\d.inf]+)"));
    }

    private static double? ReadDb(string log, string pattern)
    {
        var match = Regex.Match(log, pattern, RegexOptions.CultureInvariant | RegexOptions.RightToLeft);
        if (!match.Success) throw new InvalidDataException("FFmpeg returned no audio measurement.");
        var value = match.Groups[1].Value;
        if (value == "-inf") return null;
        return double.Parse(value, Inv);
    }

    internal static async Task<string> RunAsync(string ffmpeg, string args,
        Func<Stream, CancellationToken, Task>? writeMix, CancellationToken ct,
        Func<string, bool>? consumeMeterLine = null)
    {
        ct.ThrowIfCancellationRequested();
        using var process = Process.Start(new ProcessStartInfo(ffmpeg, args)
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true, RedirectStandardError = true,
        }) ?? throw new InvalidOperationException("Could not start FFmpeg for export audio.");
        using var registration = ProcessCancellation.KillOnCancellation(process, ct);
        var stderr = consumeMeterLine == null ? process.StandardError.ReadToEndAsync()
            : ReadMeterLogAsync(process.StandardError, consumeMeterLine);
        IOException? pipeFailure = null;
        try
        {
            using var stdin = process.StandardInput;
            if (writeMix != null) await writeMix(stdin.BaseStream, ct).ConfigureAwait(false);
        }
        catch (IOException ex)
        {
            // The encoder may close its pipe on error or cancellation. Settle it before choosing
            // the cancellation, encoder diagnostic or original pipe failure to return to the job.
            pipeFailure = ex;
        }
        await process.WaitForExitAsync().ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        var log = await stderr.ConfigureAwait(false);
        if (process.ExitCode != 0) throw new InvalidOperationException($"FFmpeg export audio failed ({process.ExitCode}). {log.Trim()}");
        if (pipeFailure != null) throw new IOException("Could not write the export mix to FFmpeg.", pipeFailure);
        return log;
    }

    private static async Task<string> ReadMeterLogAsync(StreamReader reader, Func<string, bool> consumeMeterLine)
    {
        var summary = new StringBuilder();
        while (await reader.ReadLineAsync().ConfigureAwait(false) is { } line)
            if (!consumeMeterLine(line)) summary.AppendLine(line);
        return summary.ToString();
    }
}
