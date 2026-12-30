using System.Diagnostics;
using Temno.Core.Lottie;
using Temno.Core.Models;
using Temno.Media.Lottie;
using Temno.Media.Playback;

namespace Temno.Media.Export;

/// <summary>Renders just the animation with straight alpha. The XML keeps placement and opacity.</summary>
internal static class InterchangeLottieBaker
{
    /// <summary>The companion starts at zero and includes the clip's trim, speed and final-frame hold.</summary>
    public static async Task<(int Width, int Height)> BakeAsync(
        string inputPath, string outputPath, Clip clip, Timeline timeline, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(clip.DurationFrames);
        var metadata = ThorVgLottieEngine.Shared.Inspect(inputPath);
        // A movie needs a fixed raster even when the clip grows over time.
        var box = clip.Transform.Clone();
        if (clip.ScaleTrack is { IsActive: true } scale)
        {
            box.Width = scale.Keyframes.Max(k => Math.Abs(k.Value.A));
            box.Height = scale.Keyframes.Max(k => Math.Abs(k.Value.B));
        }
        var size = LottieTiming.RenderSizeForPlacement(
            metadata.Width, metadata.Height, box, timeline.Width, timeline.Height);
        var staging = TimelineExporter.StagingPath(outputPath);
        try
        {
            await EncodeAsync(inputPath, staging, clip, timeline.Rate, size, cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            File.Move(staging, outputPath, overwrite: false);
            return size;
        }
        finally
        {
            TimelineExporter.DeleteIfExists(staging);
        }
    }

    private static async Task EncodeAsync(string path, string staging, Clip clip, FrameRate rate,
        (int Width, int Height) size, CancellationToken ct)
    {
        // PNG in MOV preserves ThorVG's RGBA bytes, including translucent edges and odd dimensions.
        var start = new ProcessStartInfo(FFmpegResolver.GetFFmpegPath())
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true, RedirectStandardError = true,
            ArgumentList =
            {
                "-v", "error", "-xerror", "-n", "-f", "rawvideo", "-pixel_format", "rgba",
                "-video_size", $"{size.Width}x{size.Height}", "-framerate", rate.Expression, "-i", "pipe:0",
                "-an", "-c:v", "png", "-pix_fmt", "rgba", "-threads", "2", "-compression_level", "3", "-f", "mov", staging,
            },
        };
        using var process = Process.Start(start) ?? throw new InvalidOperationException("Could not start FFmpeg for Lottie export.");
        using var cancel = ProcessCancellation.KillOnCancellation(process, ct);
        var errors = process.StandardError.ReadToEndAsync();
        IOException? pipeError = null;
        try
        {
            using var input = process.StandardInput;
            for (var i = 0; i < clip.DurationFrames; i++)
            {
                ct.ThrowIfCancellationRequested();
                var seconds = TimelineFrameResolver.SourceSecondsAt(clip, checked(clip.StartFrame + i), rate);
                using var frame = ThorVgLottieEngine.Shared.RenderFrame(path, seconds, size.Width, size.Height);
                await input.BaseStream.WriteAsync(frame.Data, ct).ConfigureAwait(false);
            }
        }
        catch (IOException error)
        {
            pipeError = error;
        }
        finally
        {
            // A cancellation can break the input pipe. Wait for FFmpeg to release the staging file.
            await process.WaitForExitAsync().ConfigureAwait(false);
        }
        var log = await errors.ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        if (process.ExitCode != 0)
            throw new InvalidOperationException($"FFmpeg Lottie export failed ({process.ExitCode}). {log.Trim()}", pipeError);
        if (pipeError is not null)
            throw new IOException("Could not write the Lottie animation to FFmpeg.", pipeError);
    }
}
