using System.Diagnostics;
using System.Globalization;
using Temno.Media.Audio;

namespace Temno.Media.Transcription;

/// <param name="StartSeconds">Source second (container clock) of the file's first sample.</param>
/// <param name="DurationSeconds">Seconds of audio written.</param>
public sealed record AudioSpan(double StartSeconds, double DurationSeconds);

/// <summary>
/// Writes one window of a source's first audio stream to a 16 kHz mono 16-bit WAV, so a windowed
/// transcription (inspect_media startSeconds/endSeconds or clipId) hears only that window instead of
/// the whole file. The window is planned exactly as <see cref="FfmpegAudioSource"/> reads it (WP-336):
/// the seek lands where the stream has audio, so a window that starts in a leading gap starts at the
/// stream's first sample, and <see cref="AudioSpan.StartSeconds"/> says where that is.
/// </summary>
public static class AudioSpanExtractor
{
    public const int SampleRate = 16_000;

    /// <returns>Where the written audio sits in the source, or null when the window holds no audio.</returns>
    public static async Task<AudioSpan?> ExtractWavAsync(
        string mediaPath,
        double startSeconds,
        double? durationSeconds,
        string outputPath,
        IMediaProbe? probe = null,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrEmpty(mediaPath)) throw new ArgumentException("Path is required.", nameof(mediaPath));
        if (string.IsNullOrEmpty(outputPath)) throw new ArgumentException("Output path is required.", nameof(outputPath));
        if (!File.Exists(mediaPath)) throw new FileNotFoundException("Media file not found.", mediaPath);
        if (startSeconds < 0 || !double.IsFinite(startSeconds))
            throw new ArgumentOutOfRangeException(nameof(startSeconds));
        if (durationSeconds is { } requested && (requested < 0 || !double.IsFinite(requested)))
            throw new ArgumentOutOfRangeException(nameof(durationSeconds));

        var info = await (probe ?? new FfmpegMediaProbe()).ProbeAsync(mediaPath, cancellationToken).ConfigureAwait(false);
        if (!info.HasAudio)
            throw new InvalidOperationException("The media file does not contain an audio stream.");

        var plan = FfmpegAudioSource.PlanRead(info.AudioStartSeconds, startSeconds, durationSeconds, SampleRate);
        if (plan.DecodeSeconds is <= 0) return null;
        var available = info.DurationSeconds > 0 ? info.DurationSeconds - plan.SeekSeconds : double.PositiveInfinity;
        if (available <= 0) return null;

        var psi = new ProcessStartInfo
        {
            FileName = FFmpegResolver.GetFFmpegPath(),
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        var args = psi.ArgumentList;
        foreach (var a in new[] { "-hide_banner", "-nostdin", "-nostats", "-loglevel", "error", "-y" })
            args.Add(a);
        if (plan.SeekSeconds > 0)
        {
            args.Add("-ss");
            args.Add(plan.SeekSeconds.ToString("0.000###", CultureInfo.InvariantCulture));
        }
        args.Add("-i");
        args.Add(mediaPath);
        if (plan.DecodeSeconds is { } decode)
        {
            args.Add("-t");
            args.Add(decode.ToString("0.000###", CultureInfo.InvariantCulture));
        }
        foreach (var a in new[]
                 {
                     "-map", "0:a:0", "-vn", "-sn", "-dn", "-map_metadata", "-1",
                     "-ac", "1", "-ar", SampleRate.ToString(CultureInfo.InvariantCulture),
                     "-c:a", "pcm_s16le", "-f", "wav", outputPath,
                 })
            args.Add(a);

        using var process = Process.Start(psi)
            ?? throw new InvalidOperationException("Failed to start FFmpeg for audio extraction.");
        using var registration = ProcessCancellation.KillOnCancellation(process, cancellationToken);
        var stdoutTask = process.StandardOutput.ReadToEndAsync(cancellationToken);
        var stderrTask = process.StandardError.ReadToEndAsync(cancellationToken);
        await process.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
        await stdoutTask.ConfigureAwait(false);
        var stderr = await stderrTask.ConfigureAwait(false);
        if (process.ExitCode != 0)
            throw new InvalidOperationException(
                $"FFmpeg audio extraction failed (exit {process.ExitCode}): {stderr.Trim()[..Math.Min(stderr.Trim().Length, 300)]}");

        var written = WavDataSeconds(outputPath);
        if (written is not > 0) return null;
        return new AudioSpan(plan.SeekSeconds, written.Value);
    }

    /// <summary>Seconds of 16 kHz mono 16-bit samples in a WAV's data chunk, or null when there is none.</summary>
    internal static double? WavDataSeconds(string wavPath)
    {
        if (!File.Exists(wavPath)) return null;
        using var stream = File.OpenRead(wavPath);
        using var reader = new BinaryReader(stream);
        if (stream.Length < 12) return null;
        reader.ReadBytes(12);
        while (stream.Position + 8 <= stream.Length)
        {
            var id = System.Text.Encoding.ASCII.GetString(reader.ReadBytes(4));
            var size = reader.ReadUInt32();
            if (id == "data")
            {
                var bytes = Math.Min(size, stream.Length - stream.Position);
                return bytes / (double)(SampleRate * sizeof(short));
            }
            stream.Position += size + (size & 1);
        }
        return null;
    }
}
