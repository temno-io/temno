using System;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace Temno.Media.Cache;

/// <summary>
/// Transcodes a source file to a scrub-friendly H.264 proxy via the external ffmpeg utility.
/// Fast-decode settings: veryfast preset, short GOP (-g 30) for snappy seeking, faststart moov.
/// </summary>
public sealed class ProxyTranscoder
{
    private static readonly TimeSpan ReapTimeout = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan StdioDrainTimeout = TimeSpan.FromSeconds(5);

    /// <summary>Pure, testable ffmpeg argument string for the proxy transcode.</summary>
    public static string BuildArguments(string sourcePath, string outputPath, int proxyHeight)
    {
        if (string.IsNullOrEmpty(sourcePath))
        {
            throw new ArgumentException("Path cannot be null or empty.", nameof(sourcePath));
        }

        if (string.IsNullOrEmpty(outputPath))
        {
            throw new ArgumentException("Output path cannot be null or empty.", nameof(outputPath));
        }

        if (proxyHeight <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(proxyHeight), "Proxy height must be positive.");
        }

        return $"-y -i \"{sourcePath}\" -vf scale=-2:{proxyHeight} -c:v libx264 -preset veryfast -crf 23 " +
               $"-g 30 -pix_fmt yuv420p -c:a aac -b:a 128k -movflags +faststart -f mp4 \"{outputPath}\"";
    }

    public async Task TranscodeAsync(
        string sourcePath,
        string outputPath,
        int proxyHeight,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (!File.Exists(sourcePath))
        {
            throw new FileNotFoundException("Media file not found.", sourcePath);
        }

        var ffmpegPath = FFmpegResolver.GetFFmpegPath();
        var arguments = BuildArguments(sourcePath, outputPath, proxyHeight);

        cancellationToken.ThrowIfCancellationRequested();

        using var process = new Process();
        process.StartInfo.FileName = ffmpegPath;
        process.StartInfo.Arguments = arguments;
        process.StartInfo.UseShellExecute = false;
        process.StartInfo.RedirectStandardOutput = true;
        process.StartInfo.RedirectStandardError = true;
        process.StartInfo.CreateNoWindow = true;

        if (!process.Start())
        {
            throw new InvalidOperationException($"Failed to start ffmpeg process: '{ffmpegPath}'");
        }

        CancellationTokenRegistration cancellationRegistration = default;
        StreamReader? stdoutReader = null;
        StreamReader? stderrReader = null;
        Task<string>? stdoutTask = null;
        Task<string>? stderrTask = null;
        var completedNormally = false;
        try
        {
            cancellationRegistration = ProcessCancellation.KillOnCancellation(process, cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();

            // Keep background proxy transcodes from starving interactive preview decode and playback.
            try { process.PriorityClass = ProcessPriorityClass.BelowNormal; }
            catch { /* process may have exited already or OS denied priority change */ }

            stdoutReader = process.StandardOutput;
            stderrReader = process.StandardError;
            stdoutTask = stdoutReader.ReadToEndAsync(CancellationToken.None);
            stderrTask = stderrReader.ReadToEndAsync(CancellationToken.None);

            await process.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
            await stdoutTask.WaitAsync(cancellationToken).ConfigureAwait(false);
            var stderr = await stderrTask.WaitAsync(cancellationToken).ConfigureAwait(false);

            cancellationToken.ThrowIfCancellationRequested();

            if (process.ExitCode != 0)
            {
                throw new InvalidOperationException($"ffmpeg exited with code {process.ExitCode}. Stderr: {stderr}");
            }

            completedNormally = true;
        }
        catch (Exception ex) when (ex is not OperationCanceledException && cancellationToken.IsCancellationRequested)
        {
            // Keep cancellation typed as cancellation even if the kill caused a non-zero exit
            // or broken pipe before WaitForExitAsync observed the token.
            cancellationToken.ThrowIfCancellationRequested();
            throw;
        }
        finally
        {
            try
            {
                // Wait for any in-flight cancellation callback before reaping and disposing readers/process.
                await cancellationRegistration.DisposeAsync().ConfigureAwait(false);
                if (!completedNormally)
                {
                    // Process.Dispose does not stop or reap a running child; ensure ffmpeg has exited
                    // and drain/observe stdio before closing reader handles and unwinding.
                    await ReapProcessAsync(process, stdoutTask, stderrTask).ConfigureAwait(false);
                }
            }
            finally
            {
                // Process.Dispose does not dispose redirected StreamReaders, which otherwise retain
                // parent-side pipe handles until GC finalization.
                DisposeReaderSafe(stdoutReader, stdoutTask);
                DisposeReaderSafe(stderrReader, stderrTask);
            }
        }
    }

    private static void DisposeReaderSafe(StreamReader? reader, Task? drainTask)
    {
        if (reader is null)
        {
            return;
        }

        if (drainTask is not null && !drainTask.IsCompletedSuccessfully)
        {
            ObserveFault(drainTask);
        }

        try
        {
            reader.Dispose();
        }
        catch (Exception)
        {
            // Teardown errors must not mask cancellation or the primary transcode exception.
        }
    }

    private static async Task ReapProcessAsync(
        Process process,
        Task<string>? stdoutTask,
        Task<string>? stderrTask)
    {
        try
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
            }
        }
        catch (Exception ex) when (ex is InvalidOperationException or NotSupportedException or Win32Exception)
        {
            // The process already exited or cannot be killed on this platform.
        }

        try
        {
            using var reapCts = new CancellationTokenSource(ReapTimeout);
            await process.WaitForExitAsync(reapCts.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is OperationCanceledException or InvalidOperationException or Win32Exception)
        {
            // Avoid hanging indefinitely or masking the caller's exception if reaping times out or fails.
        }

        Task? allDrains = (stdoutTask, stderrTask) switch
        {
            (not null, not null) => Task.WhenAll(stdoutTask, stderrTask),
            (not null, null) => stdoutTask,
            (null, not null) => stderrTask,
            _ => null,
        };
        if (allDrains is null)
        {
            return;
        }

        try
        {
            await allDrains.WaitAsync(StdioDrainTimeout, CancellationToken.None).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            ObserveFault(stdoutTask);
            ObserveFault(stderrTask);
            if (!ReferenceEquals(allDrains, stdoutTask) && !ReferenceEquals(allDrains, stderrTask))
            {
                ObserveFault(allDrains);
            }
        }
        catch (Exception)
        {
            // The primary transcode or cancellation outcome takes precedence over a broken stdio drain.
            ObserveFault(stdoutTask);
            ObserveFault(stderrTask);
        }
    }

    private static void ObserveFault(Task? task)
    {
        if (task is null)
        {
            return;
        }

        _ = task.ContinueWith(
            static t => _ = t.Exception,
            CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
    }
}
