using Temno.Core.Transcription;
using Temno.Media.Audio;
using Whisper.net;

namespace Temno.Media.Transcription;

/// <summary>
/// On-device Whisper (whisper.cpp via Whisper.net). Mac analog: local SpeechAnalyzer.
/// </summary>
public sealed class WhisperNetTranscriptionProvider : ITranscriptionProvider
{
    public const int SampleRate = 16_000;
    public const double WindowSeconds = 8 * 60;
    public const double OverlapSeconds = 1.0;

    private static readonly SemaphoreSlim RunGate = new(1, 1);
    private static readonly object FactoryGate = new();
    private static WhisperFactory? _factory;
    private static string? _factoryPath;

    private readonly IAudioSource _audio;
    private readonly IMediaProbe _probe;
    private readonly Func<CancellationToken, Task<string>> _ensureModel;

    public WhisperNetTranscriptionProvider(
        IAudioSource? audio = null,
        IMediaProbe? probe = null,
        Func<CancellationToken, Task<string>>? ensureModel = null)
    {
        _audio = audio ?? new FfmpegAudioSource();
        _probe = probe ?? new FfmpegMediaProbe();
        _ensureModel = ensureModel ?? WhisperModelStore.EnsureDefaultAsync;
    }

    public TranscriptionProvider Provider => TranscriptionProvider.local;

    public async Task<TranscriptionResult> TranscribeAsync(
        string mediaPath,
        string? language = null,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(mediaPath))
            throw new ArgumentException("Path cannot be empty.", nameof(mediaPath));
        if (!File.Exists(mediaPath))
            throw new FileNotFoundException("Media file not found.", mediaPath);

        MediaProbeResult info;
        try
        {
            info = await _probe.ProbeAsync(mediaPath, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            throw new InvalidOperationException(
                "Whisper transcription needs the pinned ffprobe beside the app (or TEMNO_FFPROBE_PATH / TEMNO_FFMPEG_DIR). "
                + ex.Message,
                ex);
        }

        if (!info.HasAudio)
            throw new InvalidOperationException("The media file does not contain an audio stream.");

        var duration = Math.Max(0.01, info.DurationSeconds);
        var whisperLang = ResolveLanguage(language);

        string modelPath;
        try
        {
            modelPath = await _ensureModel(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            throw new InvalidOperationException(
                "Whisper English model is not available. " + ex.Message,
                ex);
        }

        await RunGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            WhisperFactory factory;
            try
            {
                factory = GetFactory(modelPath);
            }
            catch (Exception ex)
            {
                throw new InvalidOperationException(
                    "Could not load Whisper model at " + modelPath + ". " + ex.Message,
                    ex);
            }

            var result = new TranscriptionResult { Language = language ?? whisperLang };
            using var vad = SileroVoiceActivityDetector.Open();
            for (double start = 0; start < duration; start += WindowSeconds - OverlapSeconds)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var length = Math.Min(WindowSeconds, duration - start);
                if (length < 0.08)
                    break;

                AudioBuffer buffer;
                try
                {
                    buffer = await _audio
                        .ReadAudioAsync(mediaPath, SampleRate, 1, start, length, cancellationToken)
                        .ConfigureAwait(false);
                }
                catch (InvalidOperationException) when (start > 0)
                {
                    break;
                }
                catch (Exception ex) when (ex is not OperationCanceledException && start == 0)
                {
                    throw new InvalidOperationException(
                        "Whisper transcription needs the pinned ffmpeg beside the app (or TEMNO_FFMPEG_PATH). "
                        + ex.Message,
                        ex);
                }

                if (buffer.Samples.Length < SampleRate / 20)
                    continue;

                var last = duration - start <= WindowSeconds;
                var keepEnd = Math.Min((double)buffer.SampleFrameCount / buffer.SampleRate,
                    last ? length : length - OverlapSeconds / 2);
                var keepStart = start == 0 ? 0 : OverlapSeconds / 2;
                var samples = buffer.Samples;
                var speech = vad is null ? null : SileroVoiceActivityDetector.Islands(
                    vad.Probabilities(samples, cancellationToken), samples.Length);
                var pauses = speech is null
                    ? SilenceDetector.AnalyzeSamples(samples, SampleRate, new SilenceDetectionOptions { SpeechPaddingSeconds = 0 })
                    : SileroVoiceActivityDetector.Pauses(speech, samples.Length);
                IEnumerable<SileroVoiceActivityDetector.Chunk> chunks = speech is null
                    ? [new(0, samples.Length, 0, samples.Length)]
                    : SileroVoiceActivityDetector.Chunks(speech, samples.Length);
                foreach (var chunk in chunks)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var from = Math.Max(keepStart, (double)chunk.KeepFrom / SampleRate);
                    var to = Math.Min(keepEnd, (double)chunk.KeepTo / SampleRate);
                    if (to <= from) continue;
                    var audio = samples.AsMemory(chunk.From, chunk.To - chunk.From);
                    var mapped = await DecodeAsync(factory, whisperLang, audio, (double)chunk.From / SampleRate,
                        cancellationToken).ConfigureAwait(false);
                    WhisperTranscriptMapper.AppendWindow(result, mapped, pauses, start, from, to);
                }
                if (last) break;
            }

            result.Text = string.Join(" ", result.Words.Select(w => w.Text));
            return result;
        }
        finally
        {
            RunGate.Release();
        }
    }

    private static async Task<List<WhisperMappedSegment>> DecodeAsync(
        WhisperFactory factory, string language, ReadOnlyMemory<float> audio, double origin, CancellationToken ct)
    {
        // whisper.cpp can skip very short inputs. Zero padding supplies context, never extra source time.
        if (audio.Length < SampleRate)
        {
            var padded = new float[SampleRate];
            audio.CopyTo(padded);
            audio = padded;
        }
        using var processor = factory.CreateBuilder().WithLanguage(language).WithTokenTimestamps().Build();
        var mapped = new List<WhisperMappedSegment>();
        double Time(long tick) => origin + WhisperTranscriptMapper.CentisecondsToSeconds(tick);
        await foreach (var segment in processor.ProcessAsync(audio, ct).ConfigureAwait(false))
        {
            var tokens = new List<WhisperMappedToken>();
            foreach (var token in segment.Tokens)
            {
                tokens.Add(new WhisperMappedToken(token.Text ?? "", Time(token.Start), Time(token.End))
                {
                    DtwTime = token.DtwTimestamp >= 0 ? Time(token.DtwTimestamp) : null,
                });
            }
            mapped.Add(new WhisperMappedSegment
            {
                Text = segment.Text ?? "",
                Start = origin + segment.Start.TotalSeconds,
                End = origin + segment.End.TotalSeconds,
                Tokens = tokens,
            });
        }
        return mapped;
    }

    public static string ResolveLanguage(string? hint)
    {
        if (string.IsNullOrWhiteSpace(hint) ||
            hint.Equals("auto", StringComparison.OrdinalIgnoreCase))
            return "en";
        var t = hint.Trim();
        var dash = t.IndexOfAny(['-', '_']);
        if (dash > 0)
            t = t[..dash];
        return t.Length >= 2 ? t[..2].ToLowerInvariant() : "en";
    }

    private static WhisperFactory GetFactory(string modelPath)
    {
        lock (FactoryGate)
        {
            if (_factory is not null && string.Equals(_factoryPath, modelPath, StringComparison.OrdinalIgnoreCase))
                return _factory;
            _factory?.Dispose();
            _factory = null;
            _factoryPath = null;
            // The packaged model sits under WindowsApps, which the user cannot write; the user-data
            // fallback and TEMNO_WHISPER_MODEL are writable only by the user who launched Temno.
            WhisperModelStore.VerifyPinned(modelPath);
            _factory = WhisperFactory.FromPath(modelPath, new WhisperFactoryOptions
            {
                UseDtwTimeStamps = true,
                // VerifyPinned also applies to renamed files provided through TEMNO_WHISPER_MODEL.
                HeadsPreset = WhisperAlignmentHeadsPreset.BaseEn,
            });
            _factoryPath = modelPath;
            return _factory;
        }
    }
}
