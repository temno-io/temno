using System.Diagnostics;
using System.Globalization;

namespace Temno.Media.Export;

/// <summary>
/// Writes one range of a video file to a new MP4, for sending a clip's trimmed range to a generation model
/// instead of the whole source. The cut is frame-accurate: ffmpeg seeks to the keyframe before the start and
/// decodes up to it, so the range is re-encoded (H.264 at a visually lossless quality, AAC when there is sound).
/// </summary>
public static class SourceRangeExporter
{
    /// <summary>Pure, testable ffmpeg argument string for the cut.</summary>
    public static string BuildArguments(string sourcePath, double startSeconds, double durationSeconds, string outputPath)
    {
        ArgumentException.ThrowIfNullOrEmpty(sourcePath);
        ArgumentException.ThrowIfNullOrEmpty(outputPath);
        if (!double.IsFinite(startSeconds) || startSeconds < 0)
            throw new ArgumentOutOfRangeException(nameof(startSeconds), "Start must be zero or later.");
        if (!double.IsFinite(durationSeconds) || durationSeconds <= 0)
            throw new ArgumentOutOfRangeException(nameof(durationSeconds), "Duration must be positive.");

        var start = startSeconds.ToString("0.######", CultureInfo.InvariantCulture);
        var duration = durationSeconds.ToString("0.######", CultureInfo.InvariantCulture);
        // -ss before -i with a transcode is an exact seek. One picture stream and, when present, one sound stream.
        return $"-y -nostdin -nostats -ss {start} -i \"{sourcePath}\" -t {duration} -map 0:v:0 -map 0:a:0? -sn -dn " +
               "-c:v libx264 -preset medium -crf 14 -pix_fmt yuv420p -c:a aac -b:a 256k " +
               $"-movflags +faststart -f mp4 \"{outputPath}\"";
    }

    public static async Task ExportAsync(
        string sourcePath,
        double startSeconds,
        double durationSeconds,
        string outputPath,
        CancellationToken cancellationToken = default)
    {
        if (!File.Exists(sourcePath))
            throw new FileNotFoundException("Media file not found.", sourcePath);

        var ffmpegPath = FFmpegResolver.GetFFmpegPath();
        using var process = new Process();
        process.StartInfo.FileName = ffmpegPath;
        process.StartInfo.Arguments = BuildArguments(sourcePath, startSeconds, durationSeconds, outputPath);
        process.StartInfo.UseShellExecute = false;
        process.StartInfo.RedirectStandardOutput = true;
        process.StartInfo.RedirectStandardError = true;
        process.StartInfo.CreateNoWindow = true;
        if (!process.Start())
            throw new InvalidOperationException($"Failed to start ffmpeg process: '{ffmpegPath}'");
        try { process.PriorityClass = ProcessPriorityClass.BelowNormal; }
        catch { /* the process may have exited already, or the OS refused the change */ }

        using var killOnCancel = ProcessCancellation.KillOnCancellation(process, cancellationToken);
        var stdout = process.StandardOutput.ReadToEndAsync(CancellationToken.None);
        var stderr = process.StandardError.ReadToEndAsync(CancellationToken.None);
        try
        {
            await process.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // The kill has been asked for; wait for the process to let go of the file before removing it.
            try { await process.WaitForExitAsync(CancellationToken.None).ConfigureAwait(false); } catch { }
            TryDelete(outputPath);
            throw;
        }
        await stdout.ConfigureAwait(false);
        var errors = await stderr.ConfigureAwait(false);
        if (process.ExitCode != 0)
        {
            TryDelete(outputPath);
            throw new InvalidOperationException(
                $"Could not cut the clip's range out of its source (ffmpeg exited with code {process.ExitCode}). {Tail(errors)}");
        }
    }

    private static string Tail(string text)
    {
        var trimmed = text.Trim();
        return trimmed.Length <= 400 ? trimmed : trimmed[^400..];
    }

    private static void TryDelete(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }
}
