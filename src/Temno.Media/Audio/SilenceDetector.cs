namespace Temno.Media.Audio;

/// <summary>
/// Dead-air (silence) detector over decoded PCM. Mac equivalent:
/// Audio/Analysis/SpeechMaskStore.swift dead-air pass over 32 ms VoiceActivity cells.
/// Like the Mac, a cell is dead air only when the voice model hears no speech in it and its
/// peak sits well under the recording's own speech level. Without the voice model, or for a
/// caller that passes no speech cells, each cell is gated on its peak level alone.
/// </summary>
public sealed class SilenceDetector
{
    /// <summary>Analysis sample rate (same as Mac VoiceActivity).</summary>
    public const int SampleRate = 16_000;

    /// <summary>Analysis cell length. Mac: VoiceActivity.chunkDuration = 512 / 16000 = 32 ms.</summary>
    public const double CellDurationSeconds = 512.0 / 16_000.0;

    /// <summary>Level normalization floor. Mac: WaveformExtractor.noiseFloorDb.</summary>
    public const double NoiseFloorDb = -50.0;

    /// <summary>
    /// The quiet level used when the recording gives none: no speech was heard, or no speech
    /// cells were supplied. Mac: SpeechMaskStore.noSpeechFloor = 0.56 on the normalized
    /// quietness scale, i.e. 0.56 x -50 dB = -28 dB.
    /// </summary>
    public const double DefaultThresholdDb = -28.0;

    /// <summary>How far under its speech a recording's dead air sits. Mac: speechGap = 0.24 x 50 dB.</summary>
    public const double SpeechGapDb = 12.0;

    /// <summary>The loudest the derived quiet level may be. Mac: 0.44 on the quietness scale.</summary>
    public const double LoudestQuietFloorDb = -22.0;

    /// <summary>The quietest the derived quiet level may be. Mac: 0.8 on the quietness scale.</summary>
    public const double QuietestQuietFloorDb = -40.0;

    private const double TimeEpsilon = 1e-9;

    private readonly IAudioSource _audioSource;

    public SilenceDetector(IAudioSource? audioSource = null)
    {
        _audioSource = audioSource ?? new FfmpegAudioSource();
    }

    /// <summary>
    /// Decodes <paramref name="mediaPath"/> to mono 16 kHz PCM and returns the ordered
    /// silent ranges in SOURCE seconds.
    /// </summary>
    public async Task<IReadOnlyList<SilenceRange>> DetectAsync(
        string mediaPath,
        SilenceDetectionOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrEmpty(mediaPath))
        {
            throw new ArgumentException("Media path cannot be null or empty.", nameof(mediaPath));
        }

        if (!File.Exists(mediaPath))
        {
            throw new FileNotFoundException("Media file not found.", mediaPath);
        }

        options ??= new SilenceDetectionOptions();
        options.Validate();

        var buffer = await _audioSource.ReadAudioAsync(
            mediaPath,
            SampleRate,
            channelCount: 1,
            cancellationToken: cancellationToken).ConfigureAwait(false);

        if (buffer.SampleFrameCount == 0)
        {
            return [];
        }

        var speech = buffer.SampleRate == SampleRate
            ? SpeechCells(buffer.Samples, cancellationToken)
            : null;
        return AnalyzeSamples(buffer.Samples, buffer.SampleRate, options, speech);
    }

    /// <summary>
    /// One flag per 32 ms cell of mono 16 kHz PCM: true where the voice model hears speech.
    /// Null when the model is not beside the app, in which case detection gates on level alone.
    /// </summary>
    public static bool[]? SpeechCells(float[] samples, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(samples);
        using var vad = SileroVoiceActivityDetector.Open();
        if (vad is null)
            return null;

        const int cell = 512;
        var cells = new bool[(samples.Length + cell - 1) / cell];
        var islands = SileroVoiceActivityDetector.Islands(
            vad.Probabilities(samples, cancellationToken, ListeningGain(samples, cell)), samples.Length);
        foreach (var island in islands)
        {
            var from = Math.Max(0, island.Start / cell);
            var to = Math.Min(cells.Length, (island.End + cell - 1) / cell);
            for (var c = from; c < to; c++)
                cells[c] = true;
        }
        return cells;
    }

    /// <summary>
    /// The voice model misses words in a very quiet recording, so it listens to the samples raised
    /// until the loud cells (the 95th percentile of cell peaks) reach -12 dBFS. Never lowers, and
    /// never raises by more than 40 dB, so a file of digital silence stays silent.
    /// </summary>
    internal static float ListeningGain(ReadOnlySpan<float> samples, int cellSamples)
    {
        if (samples.Length == 0)
            return 1f;
        var peaks = new float[(samples.Length + cellSamples - 1) / cellSamples];
        for (var c = 0; c < peaks.Length; c++)
        {
            var peak = 0f;
            foreach (var sample in samples.Slice(c * cellSamples, Math.Min(cellSamples, samples.Length - c * cellSamples)))
                peak = Math.Max(peak, Math.Abs(sample));
            peaks[c] = peak;
        }
        Array.Sort(peaks);
        var loud = peaks[(int)((peaks.Length - 1) * 0.95)];
        const float target = 0.25f;
        return loud <= 0f ? 1f : Math.Clamp(target / loud, 1f, 100f);
    }

    /// <summary>
    /// The level under which a non-speech cell is dead air: 12 dB under the median peak of the
    /// recording's speech cells, kept between -40 and -22 dBFS, or -28 dBFS when no speech was
    /// heard. Mac: SpeechMaskStore.buildDeadAirMask quietFloor.
    /// </summary>
    public static double QuietFloorDb(IReadOnlyList<double> cellPeaksDb, IReadOnlyList<bool> speechCells)
    {
        ArgumentNullException.ThrowIfNull(cellPeaksDb);
        ArgumentNullException.ThrowIfNull(speechCells);
        var speechPeaks = new List<double>();
        for (var c = 0; c < cellPeaksDb.Count && c < speechCells.Count; c++)
        {
            if (speechCells[c])
                speechPeaks.Add(cellPeaksDb[c]);
        }
        if (speechPeaks.Count == 0)
            return DefaultThresholdDb;
        speechPeaks.Sort();
        // The Mac sorts quietness ascending and takes [count / 2]; in dB that is the same cell
        // counted from the loud end.
        var median = speechPeaks[speechPeaks.Count - 1 - speechPeaks.Count / 2];
        return Math.Clamp(median - SpeechGapDb, QuietestQuietFloorDb, LoudestQuietFloorDb);
    }

    /// <summary>
    /// Pure analysis path. Samples are mono float32 PCM. Mirrors SpeechMaskStore.buildDeadAirMask:
    /// bucket into ~32 ms cells, measure each cell's peak level, and flag maximal runs of quiet
    /// cells that stay at least <see cref="SilenceDetectionOptions.MinimumPauseSeconds"/> long
    /// before keeping <see cref="SilenceDetectionOptions.SpeechPaddingSeconds"/> next to the
    /// adjacent audio. With <paramref name="speechCells"/> (one flag per cell), a cell the voice
    /// model calls speech is never quiet, and an unset threshold comes from
    /// <see cref="QuietFloorDb"/>. Without them the threshold defaults to
    /// <see cref="DefaultThresholdDb"/> and level alone decides.
    /// </summary>
    public static IReadOnlyList<SilenceRange> AnalyzeSamples(
        float[] samples,
        int sampleRate = SampleRate,
        SilenceDetectionOptions? options = null,
        IReadOnlyList<bool>? speechCells = null)
    {
        ArgumentNullException.ThrowIfNull(samples);
        if (sampleRate <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(sampleRate), "Sample rate must be positive.");
        }

        options ??= new SilenceDetectionOptions();
        options.Validate();

        if (samples.Length == 0)
        {
            return [];
        }

        var cellSamples = Math.Max(1, (int)Math.Round(CellDurationSeconds * sampleRate));
        var cellCount = (samples.Length + cellSamples - 1) / cellSamples;
        var cellSeconds = (double)cellSamples / sampleRate;
        var duration = (double)samples.Length / sampleRate;

        if (speechCells is not null && speechCells.Count != cellCount)
        {
            throw new ArgumentException(
                $"Expected {cellCount} speech cells for {samples.Length} samples, got {speechCells.Count}.",
                nameof(speechCells));
        }

        var peaksDb = new double[cellCount];
        for (var c = 0; c < cellCount; c++)
        {
            var s0 = c * cellSamples;
            var s1 = Math.Min(samples.Length, s0 + cellSamples);
            var peak = 0f;
            for (var i = s0; i < s1; i++)
            {
                var a = Math.Abs(samples[i]);
                if (a > peak)
                {
                    peak = a;
                }
            }

            // Same normalization as Mac WaveformExtractor: dBFS clamped at the -50 dB floor.
            peaksDb[c] = peak > 0 ? Math.Max(NoiseFloorDb, 20.0 * Math.Log10(peak)) : NoiseFloorDb;
        }

        var thresholdDb = options.ThresholdDb
            ?? (speechCells is null ? DefaultThresholdDb : QuietFloorDb(peaksDb, speechCells));
        var quiet = new bool[cellCount];
        for (var c = 0; c < cellCount; c++)
            quiet[c] = peaksDb[c] <= thresholdDb && speechCells?[c] != true;

        var rawRanges = new List<SilenceRange>();
        var cell = 0;
        while (cell < cellCount)
        {
            if (!quiet[cell])
            {
                cell++;
                continue;
            }

            var runEnd = cell;
            while (runEnd < cellCount && quiet[runEnd])
            {
                runEnd++;
            }

            var start = cell * cellSeconds;
            var end = runEnd == cellCount ? duration : runEnd * cellSeconds;
            if (end > start)
                rawRanges.Add(new SilenceRange(start, end));

            cell = runEnd;
        }

        return ApplyTimingPolicy(rawRanges, duration, options);
    }

    /// <summary>
    /// Applies the UI timing policy to exact quiet spans. The minimum-pause floor is evaluated
    /// before padding, then padding shrinks only edges adjacent to non-silent media.
    /// </summary>
    public static IReadOnlyList<SilenceRange> ApplyTimingPolicy(
        IEnumerable<SilenceRange> rawRanges,
        double mediaDurationSeconds,
        SilenceDetectionOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(rawRanges);
        if (!double.IsFinite(mediaDurationSeconds) || mediaDurationSeconds < 0)
            throw new ArgumentOutOfRangeException(
                nameof(mediaDurationSeconds), "Media duration must be finite and non-negative.");

        options ??= new SilenceDetectionOptions();
        options.Validate();

        var ranges = new List<SilenceRange>();
        foreach (var raw in rawRanges.OrderBy(r => r.Start).ThenBy(r => r.End))
        {
            var rawStart = Math.Clamp(raw.Start, 0, mediaDurationSeconds);
            var rawEnd = Math.Clamp(raw.End, 0, mediaDurationSeconds);
            if (rawEnd <= rawStart
                || rawEnd - rawStart < options.MinimumPauseSeconds - TimeEpsilon)
                continue;

            // File edges stay unpadded: padding protects speech, and there is no speech outside
            // the media bounds.
            var start = rawStart > TimeEpsilon
                ? rawStart + options.SpeechPaddingSeconds
                : rawStart;
            var end = rawEnd < mediaDurationSeconds - TimeEpsilon
                ? rawEnd - options.SpeechPaddingSeconds
                : rawEnd;
            if (end > start)
                ranges.Add(new SilenceRange(start, end));
        }

        return ranges;
    }
}
