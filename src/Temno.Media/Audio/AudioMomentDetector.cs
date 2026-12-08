using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using Temno.Core.Models;
using Temno.Media.Analysis;

namespace Temno.Media.Audio;

/// <summary>Configuration for <see cref="AudioMomentDetector"/>.</summary>
public sealed record AudioMomentDetectionOptions
{
    /// <summary>Rolling baseline window in seconds for computing local loudness baseline. Default 20.0.</summary>
    public double BaselineWindowSeconds { get; init; } = 20.0;

    /// <summary>Minimum loudness jump above rolling baseline (LU) to seed a candidate range. Default 2.5.</summary>
    public double MinJumpLu { get; init; } = 2.5;

    /// <summary>Minimum normalized score [0..1] for returned moments. Default 0.25.</summary>
    public double MinScore { get; init; } = 0.25;

    /// <summary>Minimum duration of an audio moment range in seconds. Default 0.4.</summary>
    public double MinDurationSeconds { get; init; } = 0.4;

    /// <summary>Maximum gap in seconds between adjacent jumps on the same track to merge. Default 1.0.</summary>
    public double MergeGapSeconds { get; init; } = 1.0;

    /// <summary>Absolute K-weighted loudness floor (LUFS) below which silence/hiss is ignored. Default -48.0.</summary>
    public double NoiseFloorLufs { get; init; } = -48.0;

    /// <summary>Optional cap on returned moments (keeps highest-scoring, returned in chronological order).</summary>
    public int? MaxResults { get; init; }

    /// <summary>When true (default), scores each audio track/stream independently; when false, mixes tracks first.</summary>
    public bool PerTrack { get; init; } = true;

    /// <summary>Optional specific track index (timeline track index or media audio stream index); null analyzes all.</summary>
    public int? TrackIndex { get; init; }

    /// <summary>Decode sample rate for file/timeline analysis. Default 48000 Hz (EBU R128 native rate).</summary>
    public int SampleRate { get; init; } = TimelineAudioDecoder.DefaultSampleRate;

    /// <summary>Optional start offset in seconds. Default 0.0.</summary>
    public double StartSeconds { get; init; } = 0.0;

    /// <summary>Optional analysis duration in seconds (null = to end).</summary>
    public double? DurationSeconds { get; init; }

    /// <summary>When true, bypasses disk cache lookup (still writes fresh result to cache).</summary>
    public bool ForceRecompute { get; init; }

    public void Validate()
    {
        if (!double.IsFinite(BaselineWindowSeconds) || BaselineWindowSeconds < 2.0 || BaselineWindowSeconds > 600.0)
            throw new ArgumentOutOfRangeException(nameof(BaselineWindowSeconds), "BaselineWindowSeconds must be within [2, 600].");
        if (!double.IsFinite(MinJumpLu) || MinJumpLu < 0.5 || MinJumpLu > 40.0)
            throw new ArgumentOutOfRangeException(nameof(MinJumpLu), "MinJumpLu must be within [0.5, 40].");
        if (!double.IsFinite(MinScore) || MinScore < 0.0 || MinScore > 1.0)
            throw new ArgumentOutOfRangeException(nameof(MinScore), "MinScore must be within [0, 1].");
        if (!double.IsFinite(MinDurationSeconds) || MinDurationSeconds < 0.1 || MinDurationSeconds > 120.0)
            throw new ArgumentOutOfRangeException(nameof(MinDurationSeconds), "MinDurationSeconds must be within [0.1, 120].");
        if (!double.IsFinite(MergeGapSeconds) || MergeGapSeconds < 0.0 || MergeGapSeconds > 60.0)
            throw new ArgumentOutOfRangeException(nameof(MergeGapSeconds), "MergeGapSeconds must be within [0, 60].");
        if (!double.IsFinite(NoiseFloorLufs) || NoiseFloorLufs < -70.0 || NoiseFloorLufs > -5.0)
            throw new ArgumentOutOfRangeException(nameof(NoiseFloorLufs), "NoiseFloorLufs must be within [-70, -5].");
        if (MaxResults is <= 0)
            throw new ArgumentOutOfRangeException(nameof(MaxResults), "MaxResults must be positive when specified.");
        if (TrackIndex is < 0)
            throw new ArgumentOutOfRangeException(nameof(TrackIndex), "TrackIndex cannot be negative.");
        if (SampleRate < 8000 || SampleRate > 192000)
            throw new ArgumentOutOfRangeException(nameof(SampleRate), "SampleRate must be within [8000, 192000].");
        if (!double.IsFinite(StartSeconds) || StartSeconds < 0.0)
            throw new ArgumentOutOfRangeException(nameof(StartSeconds), "StartSeconds cannot be negative.");
        if (DurationSeconds is { } duration && (!double.IsFinite(duration) || duration <= 0.0))
            throw new ArgumentOutOfRangeException(nameof(DurationSeconds), "DurationSeconds must be positive when specified.");
    }

    public string ToCanonicalOptionsKey()
    {
        var inv = CultureInfo.InvariantCulture;
        return string.Create(
            inv,
            $"win={BaselineWindowSeconds:0.###}|jump={MinJumpLu:0.###}|minScore={MinScore:0.####}" +
            $"|minDur={MinDurationSeconds:0.###}|merge={MergeGapSeconds:0.###}|floor={NoiseFloorLufs:0.##}" +
            $"|maxRes={(MaxResults?.ToString(inv) ?? "all")}|perTrack={(PerTrack ? 1 : 0)}" +
            $"|track={(TrackIndex?.ToString(inv) ?? "all")}|sr={SampleRate}" +
            $"|start={StartSeconds:0.####}|dur={(DurationSeconds.HasValue ? DurationSeconds.Value.ToString("0.####", inv) : "end")}");
    }
}

/// <summary>One isolated audio track/stream PCM buffer for per-track audio moment analysis.</summary>
public sealed record AudioTrackInput(
    int TrackIndex,
    float[] Samples,
    int SampleRate,
    int ChannelCount,
    string? Label = null);

/// <summary>
/// D-2 audio moment detector: computes EBU R128 K-weighted short-term (3.0 s) and momentary
/// (0.4 s) loudness per track, compares against a rolling active-audio baseline, uses K-weighted
/// energy-flux onset strength as a tiebreak, and emits continuously scored time ranges (0..1).
/// </summary>
public sealed class AudioMomentDetector
{
    public const string DetectorVersion = "audio-moment-v1";

    private const int AnalysisChannels = TimelineAudioDecoder.DefaultChannelCount;
    private const double ActiveGateLufs = -65.0;

    private readonly MomentAnalysisCache _cache;
    private readonly IAudioSource? _customAudioSource;
    private readonly IMediaProbe _probe;

    public AudioMomentDetector(
        MomentAnalysisCache? cache = null,
        IAudioSource? audioSource = null,
        IMediaProbe? probe = null)
    {
        _cache = cache ?? new MomentAnalysisCache();
        _customAudioSource = audioSource;
        _probe = probe ?? new FfmpegMediaProbe();
    }

    /// <summary>
    /// Detects audio moments in a media file. Multi-stream media files (such as OBS multi-track
    /// recordings) are decoded and scored independently per audio stream when
    /// <see cref="AudioMomentDetectionOptions.PerTrack"/> is true.
    /// </summary>
    public Task<MomentDetectionResult> DetectAsync(
        string mediaPath,
        string? mediaRef = null,
        AudioMomentDetectionOptions? options = null,
        IProgress<double>? progress = null,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(mediaPath))
            throw new ArgumentException("Media path cannot be null or empty.", nameof(mediaPath));

        options ??= new AudioMomentDetectionOptions();
        options.Validate();

        return Task.Run(
            () => DetectCoreAsync(mediaPath, mediaRef, options, progress, cancellationToken),
            cancellationToken);
    }

    /// <summary>
    /// Detects audio moments across a timeline's non-muted audio tracks, scoring each track
    /// independently with its timeline <see cref="DetectedMoment.TrackIndex"/> when
    /// <see cref="AudioMomentDetectionOptions.PerTrack"/> is true.
    /// </summary>
    public Task<MomentDetectionResult> DetectTimelineAsync(
        Timeline timeline,
        Func<string, string?> resolvePath,
        AudioMomentDetectionOptions? options = null,
        Func<string, Timeline?>? timelineLookup = null,
        IProgress<double>? progress = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(timeline);
        ArgumentNullException.ThrowIfNull(resolvePath);
        options ??= new AudioMomentDetectionOptions();
        options.Validate();

        return Task.Run(
            () => DetectTimelineCoreAsync(timeline, resolvePath, options, timelineLookup, progress, cancellationToken),
            cancellationToken);
    }

    /// <summary>Pure in-memory per-track audio moment analysis (deterministic, no FFmpeg).</summary>
    public static IReadOnlyList<DetectedMoment> AnalyzeTracks(
        IReadOnlyList<AudioTrackInput> tracks,
        AudioMomentDetectionOptions? options = null,
        IProgress<double>? progress = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(tracks);
        options ??= new AudioMomentDetectionOptions();
        options.Validate();

        if (tracks.Count == 0)
        {
            progress?.Report(1.0);
            return [];
        }

        var selectedTracks = options.TrackIndex is { } targetTrack
            ? tracks.Where(t => t.TrackIndex == targetTrack).ToList()
            : tracks.ToList();

        if (selectedTracks.Count == 0)
        {
            progress?.Report(1.0);
            return [];
        }

        if (!options.PerTrack && selectedTracks.Count > 1)
        {
            var mixed = MixTracksForCombinedAnalysis(selectedTracks);
            var combinedMoments = AnalyzeSingleTrackCore(
                mixed.Samples,
                mixed.SampleRate,
                mixed.ChannelCount,
                trackIndex: null,
                trackLabel: "Mix",
                options,
                timeOffsetSeconds: 0.0,
                cancellationToken);
            progress?.Report(1.0);
            return FinalizeMoments(combinedMoments, options.MinScore, options.MaxResults);
        }

        var allMoments = new List<DetectedMoment>();
        for (var i = 0; i < selectedTracks.Count; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var track = selectedTracks[i];
            var trackMoments = AnalyzeSingleTrackCore(
                track.Samples,
                track.SampleRate,
                track.ChannelCount,
                trackIndex: track.TrackIndex,
                trackLabel: track.Label,
                options,
                timeOffsetSeconds: 0.0,
                cancellationToken);
            allMoments.AddRange(trackMoments);
            progress?.Report((double)(i + 1) / selectedTracks.Count);
        }

        return FinalizeMoments(allMoments, options.MinScore, options.MaxResults);
    }

    /// <summary>Pure in-memory single-track audio moment analysis.</summary>
    public static IReadOnlyList<DetectedMoment> AnalyzeSamples(
        float[] interleavedSamples,
        int sampleRate,
        int channelCount,
        int trackIndex = 0,
        string? trackLabel = null,
        AudioMomentDetectionOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(interleavedSamples);
        options ??= new AudioMomentDetectionOptions();
        options.Validate();

        var moments = AnalyzeSingleTrackCore(
            interleavedSamples,
            sampleRate,
            channelCount,
            trackIndex: trackIndex,
            trackLabel: trackLabel,
            options,
            timeOffsetSeconds: 0.0,
            cancellationToken);
        return FinalizeMoments(moments, options.MinScore, options.MaxResults);
    }

    private async Task<MomentDetectionResult> DetectCoreAsync(
        string mediaPath,
        string? mediaRef,
        AudioMomentDetectionOptions options,
        IProgress<double>? progress,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!File.Exists(mediaPath))
            throw new FileNotFoundException("Media file not found.", mediaPath);

        var stopwatch = Stopwatch.StartNew();
        var resolvedMediaRef = string.IsNullOrWhiteSpace(mediaRef) ? mediaPath : mediaRef;
        var fingerprint = MomentAnalysisCache.ComputeFileFingerprint(mediaPath);
        var optionsHash = MomentAnalysisCache.ComputeOptionsHash(options.ToCanonicalOptionsKey());

        if (!options.ForceRecompute
            && _cache.TryLoad(fingerprint, MomentKind.AudioMoment, DetectorVersion, optionsHash, out var cached)
            && cached is not null)
        {
            progress?.Report(1.0);
            return cached with
            {
                MediaRef = resolvedMediaRef,
                FromCache = true,
                ElapsedMs = stopwatch.ElapsedMilliseconds,
            };
        }

        var tracks = new List<AudioTrackInput>();
        if (_customAudioSource is not null)
        {
            var streamIdx = options.TrackIndex ?? 0;
            var buffer = await _customAudioSource.ReadAudioAsync(
                mediaPath,
                options.SampleRate,
                AnalysisChannels,
                options.StartSeconds,
                options.DurationSeconds,
                cancellationToken).ConfigureAwait(false);
            if (buffer.SampleFrameCount > 0)
            {
                tracks.Add(new AudioTrackInput(streamIdx, buffer.Samples, buffer.SampleRate, buffer.ChannelCount, $"Track {streamIdx + 1}"));
            }
            progress?.Report(0.65);
        }
        else
        {
            var streams = await ProbeAudioStreamsAsync(mediaPath, cancellationToken).ConfigureAwait(false);
            if (streams.Count == 0)
            {
                var info = await _probe.ProbeAsync(mediaPath, cancellationToken).ConfigureAwait(false);
                if (!info.HasAudio)
                    throw new InvalidOperationException("The media file does not contain an audio stream.");
                streams = [new AudioStreamDescriptor(0, info.AudioStartSeconds, null)];
            }

            List<AudioStreamDescriptor> targetStreams;
            if (options.TrackIndex is { } requested)
            {
                if (requested < 0 || requested >= streams.Count)
                    throw new ArgumentOutOfRangeException(
                        nameof(options),
                        $"Audio stream index {requested} is out of range (file has {streams.Count} audio stream(s)).");
                targetStreams = [streams[requested]];
            }
            else
            {
                targetStreams = streams;
            }

            for (var i = 0; i < targetStreams.Count; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var stream = targetStreams[i];
                var buffer = await DecodeAudioStreamAsync(
                    mediaPath,
                    stream.AudioOrdinal,
                    stream.StartSeconds,
                    options.SampleRate,
                    AnalysisChannels,
                    options.StartSeconds,
                    options.DurationSeconds,
                    cancellationToken).ConfigureAwait(false);
                if (buffer.SampleFrameCount > 0)
                {
                    var label = string.IsNullOrWhiteSpace(stream.Title)
                        ? $"Track {stream.AudioOrdinal + 1}"
                        : stream.Title;
                    tracks.Add(new AudioTrackInput(stream.AudioOrdinal, buffer.Samples, buffer.SampleRate, buffer.ChannelCount, label));
                }

                progress?.Report(0.65 * (i + 1) / Math.Max(1, targetStreams.Count));
            }
        }

        IReadOnlyList<DetectedMoment> rawMoments;
        if (tracks.Count == 0)
        {
            rawMoments = [];
        }
        else if (!options.PerTrack && tracks.Count > 1)
        {
            var mixed = MixTracksForCombinedAnalysis(tracks);
            rawMoments = AnalyzeSingleTrackCore(
                mixed.Samples,
                mixed.SampleRate,
                mixed.ChannelCount,
                trackIndex: null,
                trackLabel: "Mix",
                options,
                timeOffsetSeconds: options.StartSeconds,
                cancellationToken);
        }
        else
        {
            var collected = new List<DetectedMoment>();
            for (var i = 0; i < tracks.Count; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var t = tracks[i];
                collected.AddRange(AnalyzeSingleTrackCore(
                    t.Samples,
                    t.SampleRate,
                    t.ChannelCount,
                    trackIndex: t.TrackIndex,
                    trackLabel: t.Label,
                    options,
                    timeOffsetSeconds: options.StartSeconds,
                    cancellationToken));
                progress?.Report(0.65 + 0.30 * (i + 1) / tracks.Count);
            }
            rawMoments = collected;
        }

        var finalized = FinalizeMoments(rawMoments, options.MinScore, options.MaxResults);
        var result = new MomentDetectionResult(
            resolvedMediaRef,
            MomentKind.AudioMoment,
            FromCache: false,
            Moments: finalized,
            DetectorVersion: DetectorVersion,
            ElapsedMs: stopwatch.ElapsedMilliseconds,
            Notes: string.Create(
                CultureInfo.InvariantCulture,
                $"Analyzed {tracks.Count} audio track(s) at {options.SampleRate} Hz (perTrack={options.PerTrack})."));

        _cache.Save(fingerprint, MomentKind.AudioMoment, DetectorVersion, optionsHash, result);
        progress?.Report(1.0);
        return result;
    }

    private async Task<MomentDetectionResult> DetectTimelineCoreAsync(
        Timeline timeline,
        Func<string, string?> resolvePath,
        AudioMomentDetectionOptions options,
        Func<string, Timeline?>? timelineLookup,
        IProgress<double>? progress,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var stopwatch = Stopwatch.StartNew();

        var audioTrackIndices = new List<int>();
        if (options.TrackIndex is { } requestedTrack)
        {
            if (requestedTrack < 0 || requestedTrack >= timeline.Tracks.Count || timeline.Tracks[requestedTrack].Type != ClipType.audio)
                throw new InvalidOperationException($"Track {requestedTrack} must be an audio track on the active timeline.");
            if (!timeline.Tracks[requestedTrack].Muted && !timeline.Tracks[requestedTrack].Hidden)
                audioTrackIndices.Add(requestedTrack);
        }
        else
        {
            for (var i = 0; i < timeline.Tracks.Count; i++)
            {
                var track = timeline.Tracks[i];
                if (track.Type == ClipType.audio && !track.Muted && !track.Hidden)
                    audioTrackIndices.Add(i);
            }
        }

        var totalFrames = timeline.TotalFrames;
        var rangeStartFrame = Math.Clamp((int)Math.Floor(timeline.Rate.FramesForSeconds(options.StartSeconds)), 0, Math.Max(0, totalFrames));
        var rangeEndFrame = options.DurationSeconds.HasValue
            ? Math.Clamp((int)Math.Ceiling(timeline.Rate.FramesForSeconds(options.StartSeconds + options.DurationSeconds.Value)), rangeStartFrame, totalFrames)
            : totalFrames;

        // Build deterministic composite fingerprint over timeline audio layout and resolved source files.
        var fingerprintParts = new List<string>
        {
            $"timeline:{timeline.Id}",
            $"rate:{timeline.Rate.Numerator}/{timeline.Rate.Denominator}",
            $"range:{rangeStartFrame}:{rangeEndFrame}",
        };

        var fileFingerprintCache = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var trackIndex in audioTrackIndices)
        {
            var track = timeline.Tracks[trackIndex];
            fingerprintParts.Add($"track:{trackIndex}:{track.Id}:{track.Muted}:{track.Hidden}");
            foreach (var clip in track.Clips.OrderBy(c => c.StartFrame))
            {
                if (!clip.Enabled || clip.DurationFrames <= 0)
                    continue;
                var mediaFp = "none";
                if (!string.IsNullOrWhiteSpace(clip.MediaRef))
                {
                    var path = resolvePath(clip.MediaRef);
                    if (!string.IsNullOrWhiteSpace(path) && File.Exists(path))
                    {
                        if (!fileFingerprintCache.TryGetValue(path, out mediaFp))
                        {
                            mediaFp = MomentAnalysisCache.ComputeFileFingerprint(path);
                            fileFingerprintCache[path] = mediaFp;
                        }
                    }
                    else
                    {
                        mediaFp = "offline";
                    }
                }

                var volTrackFp = clip.VolumeTrack is { IsActive: true } vt
                    ? string.Join(",", vt.Keyframes.Select(kf => string.Create(
                        CultureInfo.InvariantCulture,
                        $"{kf.Frame}@{kf.Value:R}:{(int)kf.InterpolationOut}")))
                    : "none";

                fingerprintParts.Add(string.Create(
                    CultureInfo.InvariantCulture,
                    $"c:{clip.Id}:{clip.StartFrame}:{clip.DurationFrames}:{clip.TrimStartFrame}:{clip.Speed:R}:{clip.Volume:R}:fi{clip.FadeInFrames}:{(int)clip.FadeInInterpolation}:fo{clip.FadeOutFrames}:{(int)clip.FadeOutInterpolation}:vk[{volTrackFp}]:{mediaFp}"));
            }
        }

        foreach (var transition in timeline.Transitions.OrderBy(t => t.Id, StringComparer.Ordinal))
        {
            fingerprintParts.Add(string.Create(
                CultureInfo.InvariantCulture,
                $"tr:{transition.Id}:{transition.ClipIdA}:{transition.ClipIdB}:{(int)transition.Type}:{transition.DurationFrames}"));
        }

        var compositeFingerprint = MomentAnalysisCache.ComputeCompositeFingerprint(fingerprintParts);
        var optionsHash = MomentAnalysisCache.ComputeOptionsHash(options.ToCanonicalOptionsKey());

        if (!options.ForceRecompute
            && _cache.TryLoad(compositeFingerprint, MomentKind.AudioMoment, DetectorVersion, optionsHash, out var cached)
            && cached is not null)
        {
            progress?.Report(1.0);
            return cached with
            {
                MediaRef = timeline.Id,
                FromCache = true,
                ElapsedMs = stopwatch.ElapsedMilliseconds,
            };
        }

        if (audioTrackIndices.Count == 0 || rangeEndFrame <= rangeStartFrame)
        {
            var empty = new MomentDetectionResult(
                timeline.Id,
                MomentKind.AudioMoment,
                FromCache: false,
                Moments: [],
                DetectorVersion: DetectorVersion,
                ElapsedMs: stopwatch.ElapsedMilliseconds,
                Notes: "No active audio tracks or non-empty range on timeline.");
            _cache.Save(compositeFingerprint, MomentKind.AudioMoment, DetectorVersion, optionsHash, empty);
            progress?.Report(1.0);
            return empty;
        }

        var decoder = new TimelineAudioDecoder(_customAudioSource ?? new FfmpegAudioSource(_probe));
        var selectedTrackClipIds = new Dictionary<int, HashSet<string>>();
        var allSelectedClipIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (var trackIndex in audioTrackIndices)
        {
            var ids = timeline.Tracks[trackIndex].Clips.Select(c => c.Id).ToHashSet(StringComparer.Ordinal);
            selectedTrackClipIds[trackIndex] = ids;
            allSelectedClipIds.UnionWith(ids);
        }

        var decoded = await decoder.DecodeAsync(
            timeline,
            resolvePath,
            sampleRate: options.SampleRate,
            channelCount: AnalysisChannels,
            cancellationToken: cancellationToken,
            timelineLookup: timelineLookup,
            rangeStartFrame: rangeStartFrame,
            rangeEndFrame: rangeEndFrame,
            includeClip: c => allSelectedClipIds.Contains(c.Id)).ConfigureAwait(false);

        progress?.Report(0.55);

        var frameCount = rangeEndFrame - rangeStartFrame;
        var timeOffset = timeline.Rate.SecondsForFrames(rangeStartFrame);
        var collected = new List<DetectedMoment>();

        if (!options.PerTrack && audioTrackIndices.Count > 1)
        {
            var mixed = AudioMixer.Mix(
                decoded.Segments,
                rangeStartFrame,
                frameCount,
                timeline.Rate,
                decoded.SampleRate,
                decoded.ChannelCount,
                clampOutput: false);
            collected.AddRange(AnalyzeSingleTrackCore(
                mixed,
                decoded.SampleRate,
                decoded.ChannelCount,
                trackIndex: null,
                trackLabel: "Timeline Mix",
                options,
                timeOffsetSeconds: timeOffset,
                cancellationToken));
        }
        else
        {
            for (var i = 0; i < audioTrackIndices.Count; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var trackIndex = audioTrackIndices[i];
                var clipIds = selectedTrackClipIds[trackIndex];
                var trackSegments = decoded.Segments.Where(s => clipIds.Contains(s.Clip.Id)).ToArray();
                if (trackSegments.Length == 0)
                    continue;

                var trackPcm = AudioMixer.Mix(
                    trackSegments,
                    rangeStartFrame,
                    frameCount,
                    timeline.Rate,
                    decoded.SampleRate,
                    decoded.ChannelCount,
                    clampOutput: false);

                var audioTrackOrdinal = i + 1;
                collected.AddRange(AnalyzeSingleTrackCore(
                    trackPcm,
                    decoded.SampleRate,
                    decoded.ChannelCount,
                    trackIndex: trackIndex,
                    trackLabel: $"Audio {audioTrackOrdinal}",
                    options,
                    timeOffsetSeconds: timeOffset,
                    cancellationToken));

                progress?.Report(0.55 + 0.40 * (i + 1) / audioTrackIndices.Count);
            }
        }

        var finalized = FinalizeMoments(collected, options.MinScore, options.MaxResults);
        var result = new MomentDetectionResult(
            timeline.Id,
            MomentKind.AudioMoment,
            FromCache: false,
            Moments: finalized,
            DetectorVersion: DetectorVersion,
            ElapsedMs: stopwatch.ElapsedMilliseconds,
            Notes: string.Create(
                CultureInfo.InvariantCulture,
                $"Analyzed {audioTrackIndices.Count} timeline audio track(s) (perTrack={options.PerTrack})."));

        _cache.Save(compositeFingerprint, MomentKind.AudioMoment, DetectorVersion, optionsHash, result);
        progress?.Report(1.0);
        return result;
    }

    private static List<DetectedMoment> AnalyzeSingleTrackCore(
        float[] interleavedSamples,
        int sampleRate,
        int channelCount,
        int? trackIndex,
        string? trackLabel,
        AudioMomentDetectionOptions options,
        double timeOffsetSeconds,
        CancellationToken cancellationToken)
    {
        if (interleavedSamples.Length == 0 || sampleRate <= 0 || channelCount <= 0)
            return [];

        var series = EbuR128LoudnessMeter.Measure(interleavedSamples, sampleRate, channelCount, cancellationToken);
        var n = series.CenteredShortTermLufs.Length;
        if (n < 2)
            return [];

        var hopSec = series.HopSeconds;
        var trackDurationSec = (double)(interleavedSamples.Length / channelCount) / sampleRate;
        var shortTerm = series.CenteredShortTermLufs;
        var momentary = series.CenteredMomentaryLufs;
        var onset = series.OnsetStrength;

        // Step 1: Rolling baseline (45th percentile) and robust spread (MAD) over BaselineWindowSeconds.
        var halfWinHops = Math.Max(10, (int)Math.Round(options.BaselineWindowSeconds * 0.5 / hopSec));
        var baseline = new double[n];
        var spread = new double[n];
        ComputeRollingBaseline(shortTerm, halfWinHops, options.NoiseFloorLufs, baseline, spread, cancellationToken);

        // Step 2: Normalize onset strength per track for tiebreak scoring.
        var onsetNorm = NormalizeOnsetStrength(onset, momentary, options.NoiseFloorLufs);

        // Step 3: Compute per-hop foreground loudness jump above rolling baseline.
        var jumpLu = new double[n];
        var momentaryJump = new double[n];
        for (var i = 0; i < n; i++)
        {
            if (Math.Max(shortTerm[i], momentary[i]) < options.NoiseFloorLufs)
                continue;

            var sJump = Math.Max(0.0, shortTerm[i] - baseline[i]);
            var mJump = Math.Max(0.0, momentary[i] - baseline[i]);
            momentaryJump[i] = mJump;
            jumpLu[i] = 0.60 * sJump + 0.40 * mJump;
        }

        // Step 4: Hysteresis candidate range extraction (seed at MinJumpLu, grow down to 45% floor).
        var seedLu = options.MinJumpLu;
        var growLu = Math.Max(1.0, options.MinJumpLu * 0.45);
        var rawRanges = new List<(int StartHop, int EndHop)>();

        var idx = 0;
        while (idx < n)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (jumpLu[idx] < growLu)
            {
                idx++;
                continue;
            }

            var rStart = idx;
            var seeded = false;
            while (idx < n && jumpLu[idx] >= growLu)
            {
                var z = jumpLu[idx] / Math.Max(spread[idx], 1.5);
                if (jumpLu[idx] >= seedLu && (z >= 1.05 || jumpLu[idx] >= seedLu * 1.35))
                    seeded = true;
                idx++;
            }

            var rEnd = idx; // exclusive
            if (seeded)
                rawRanges.Add((rStart, rEnd));
        }

        if (rawRanges.Count == 0)
            return [];

        // Step 5: Merge nearby ranges separated by <= MergeGapSeconds.
        var mergeGapHops = Math.Max(0, (int)Math.Round(options.MergeGapSeconds / hopSec));
        var merged = new List<(int StartHop, int EndHop)> { rawRanges[0] };
        for (var i = 1; i < rawRanges.Count; i++)
        {
            var prev = merged[^1];
            var curr = rawRanges[i];
            if (curr.StartHop - prev.EndHop <= mergeGapHops)
                merged[^1] = (prev.StartHop, Math.Max(prev.EndHop, curr.EndHop));
            else
                merged.Add(curr);
        }

        // Step 6: Score every range continuously in [0..1] with onset strength as tiebreak.
        var moments = new List<DetectedMoment>(merged.Count);
        foreach (var (startHop, endHop) in merged)
        {
            var startSec = startHop * hopSec;
            var endSec = Math.Min(trackDurationSec, endHop * hopSec);
            if (endSec - startSec < options.MinDurationSeconds - 1e-6)
                continue;

            var peakHop = startHop;
            var bestPeakMetric = double.NegativeInfinity;
            var maxJump = 0.0;
            var sumJump = 0.0;
            var maxZ = 0.0;
            var count = Math.Max(1, endHop - startHop);

            for (var k = startHop; k < endHop; k++)
            {
                var j = jumpLu[k];
                sumJump += j;
                if (j > maxJump) maxJump = j;
                var z = j / Math.Max(spread[k], 1.5);
                if (z > maxZ) maxZ = z;

                // Onset strength sharpens peak localization when loudness has a broad plateau.
                var peakMetric = 0.60 * j + 0.25 * momentaryJump[k] + 0.15 * (onsetNorm[k] * 10.0);
                if (peakMetric > bestPeakMetric)
                {
                    bestPeakMetric = peakMetric;
                    peakHop = k;
                }
            }

            var onsetStart = Math.Max(0, startHop - 1);
            var onsetEnd = Math.Min(n, endHop);
            var peakOnset = 0.0;
            for (var k = onsetStart; k < onsetEnd; k++)
            {
                if (onsetNorm[k] > peakOnset)
                    peakOnset = onsetNorm[k];
            }

            var meanJump = sumJump / count;
            var absJumpScore = 1.0 - Math.Exp(-Math.Max(0.0, maxJump - 0.5) / 5.5);
            var sustainedScore = 1.0 - Math.Exp(-Math.Max(0.0, meanJump) / 4.5);
            var zScoreTerm = 1.0 - Math.Exp(-Math.Max(0.0, maxZ) / 2.5);
            var loudnessScore = 0.45 * absJumpScore + 0.25 * sustainedScore + 0.30 * zScoreTerm;

            // 82% loudness jump prominence + 18% onset-strength tiebreak.
            var score = Math.Clamp(0.82 * loudnessScore + 0.18 * peakOnset, 0.0, 1.0);
            var peakSec = Math.Clamp((peakHop + 0.5) * hopSec, startSec, endSec);

            var labelPrefix = !string.IsNullOrWhiteSpace(trackLabel)
                ? trackLabel
                : trackIndex is { } ti ? $"Track {ti + 1}" : "Audio";
            var label = string.Create(CultureInfo.InvariantCulture, $"{labelPrefix} (+{maxJump:0.0} LU)");

            moments.Add(new DetectedMoment(
                StartSeconds: timeOffsetSeconds + startSec,
                EndSeconds: timeOffsetSeconds + endSec,
                PeakSeconds: timeOffsetSeconds + peakSec,
                Score: score,
                Kind: MomentKind.AudioMoment,
                SubKind: MomentSubKinds.LoudnessJump,
                TrackIndex: trackIndex,
                Label: label));
        }

        return moments;
    }

    private static void ComputeRollingBaseline(
        double[] shortTerm,
        int halfWinHops,
        double noiseFloorLufs,
        double[] baseline,
        double[] spread,
        CancellationToken cancellationToken)
    {
        var n = shortTerm.Length;
        // Sample every 5 hops (0.5 s) and linearly interpolate for fast O(N log W) performance on long VODs.
        const int stride = 5;
        var samplePositions = new List<int>((n / stride) + 2);
        for (var i = 0; i < n; i += stride)
            samplePositions.Add(i);
        if (samplePositions[^1] != n - 1)
            samplePositions.Add(n - 1);

        var sampledBase = new double[samplePositions.Count];
        var sampledSpread = new double[samplePositions.Count];
        var active = new List<double>(halfWinHops * 2 + 1);
        var allValues = new List<double>(halfWinHops * 2 + 1);
        var deviations = new List<double>(halfWinHops * 2 + 1);

        for (var sIdx = 0; sIdx < samplePositions.Count; sIdx++)
        {
            if ((sIdx & 31) == 0)
                cancellationToken.ThrowIfCancellationRequested();

            var center = samplePositions[sIdx];
            var lo = Math.Max(0, center - halfWinHops);
            var hi = Math.Min(n - 1, center + halfWinHops);
            var winLen = hi - lo + 1;

            active.Clear();
            allValues.Clear();
            for (var j = lo; j <= hi; j++)
            {
                var v = shortTerm[j];
                if (v > ActiveGateLufs)
                    active.Add(v);
                allValues.Add(Math.Max(v, noiseFloorLufs));
            }

            // Use active-only baseline on continuous beds so brief pauses don't drag the floor down;
            // on sparse/gated tracks (< 35% active), include silent hops clamped at NoiseFloorLufs
            // so isolated bursts over silence still stand out cleanly.
            var source = active.Count >= winLen * 0.35 ? active : allValues;
            source.Sort();
            var b = PercentileSorted(source, 0.45);
            sampledBase[sIdx] = b;

            deviations.Clear();
            for (var k = 0; k < source.Count; k++)
                deviations.Add(Math.Abs(source[k] - b));
            deviations.Sort();
            sampledSpread[sIdx] = Math.Max(1.5, 1.4826 * PercentileSorted(deviations, 0.50));
        }

        // Linear interpolation between sampled stride anchors.
        for (var sIdx = 0; sIdx < samplePositions.Count - 1; sIdx++)
        {
            var x0 = samplePositions[sIdx];
            var x1 = samplePositions[sIdx + 1];
            var b0 = sampledBase[sIdx];
            var b1 = sampledBase[sIdx + 1];
            var sp0 = sampledSpread[sIdx];
            var sp1 = sampledSpread[sIdx + 1];
            var span = Math.Max(1, x1 - x0);

            for (var x = x0; x <= x1; x++)
            {
                var t = (double)(x - x0) / span;
                baseline[x] = b0 + (b1 - b0) * t;
                spread[x] = sp0 + (sp1 - sp0) * t;
            }
        }

        if (samplePositions.Count == 1)
        {
            baseline[0] = sampledBase[0];
            spread[0] = sampledSpread[0];
        }
    }

    private static double[] NormalizeOnsetStrength(double[] onset, double[] momentary, double noiseFloorLufs)
    {
        var n = onset.Length;
        var result = new double[n];
        var active = new List<double>(n);
        for (var i = 0; i < n; i++)
        {
            if (momentary[i] >= noiseFloorLufs && onset[i] > 0.0)
                active.Add(onset[i]);
        }

        if (active.Count == 0)
            return result;

        active.Sort();
        var median = PercentileSorted(active, 0.50);
        var p90 = PercentileSorted(active, 0.90);
        var scale = Math.Max(p90 - median, Math.Max(median * 0.5, 0.15));

        for (var i = 0; i < n; i++)
        {
            if (momentary[i] < noiseFloorLufs)
                continue;
            var z = Math.Max(0.0, (onset[i] - median * 0.5) / scale);
            result[i] = Math.Clamp(1.0 - Math.Exp(-z * 0.85), 0.0, 1.0);
        }

        return result;
    }

    private static double PercentileSorted(List<double> sorted, double fraction)
    {
        if (sorted.Count == 0)
            return EbuR128LoudnessMeter.SilenceFloorLufs;
        if (sorted.Count == 1)
            return sorted[0];

        var pos = Math.Clamp(fraction, 0.0, 1.0) * (sorted.Count - 1);
        var lo = (int)Math.Floor(pos);
        var hi = Math.Min(sorted.Count - 1, lo + 1);
        var frac = pos - lo;
        return sorted[lo] + (sorted[hi] - sorted[lo]) * frac;
    }

    private static AudioTrackInput MixTracksForCombinedAnalysis(IReadOnlyList<AudioTrackInput> tracks)
    {
        var sampleRate = tracks[0].SampleRate;
        var channels = tracks[0].ChannelCount;
        var maxFrames = 0;
        foreach (var track in tracks)
        {
            if (track.SampleRate != sampleRate)
                throw new InvalidOperationException("Combined multi-track mixing requires matching sample rates.");
            maxFrames = Math.Max(maxFrames, track.Samples.Length / Math.Max(1, track.ChannelCount));
        }

        var mixed = new float[checked(maxFrames * channels)];
        var gain = 1.0f / Math.Max(1, tracks.Count);
        foreach (var track in tracks)
        {
            var srcFrames = track.Samples.Length / track.ChannelCount;
            for (var f = 0; f < srcFrames; f++)
            {
                for (var ch = 0; ch < channels; ch++)
                {
                    var srcCh = Math.Min(ch, track.ChannelCount - 1);
                    mixed[f * channels + ch] += track.Samples[f * track.ChannelCount + srcCh] * gain;
                }
            }
        }

        return new AudioTrackInput(0, mixed, sampleRate, channels, "Mix");
    }

    private static IReadOnlyList<DetectedMoment> FinalizeMoments(
        IReadOnlyList<DetectedMoment> candidates,
        double minScore,
        int? maxResults)
    {
        IEnumerable<DetectedMoment> query = candidates.Where(m => m.Score >= minScore);
        if (maxResults is { } limit)
        {
            query = query
                .OrderByDescending(m => m.Score)
                .ThenBy(m => m.StartSeconds)
                .Take(limit);
        }

        return query
            .OrderBy(m => m.StartSeconds)
            .ThenBy(m => m.TrackIndex ?? -1)
            .ThenByDescending(m => m.Score)
            .ToArray();
    }

    private static async Task<List<AudioStreamDescriptor>> ProbeAudioStreamsAsync(
        string mediaPath,
        CancellationToken cancellationToken)
    {
        var ffprobePath = FFmpegResolver.GetFFprobePath();
        var startInfo = new ProcessStartInfo(ffprobePath)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        var args = startInfo.ArgumentList;
        args.Add("-v");
        args.Add("error");
        args.Add("-select_streams");
        args.Add("a");
        args.Add("-show_entries");
        args.Add("format=start_time:stream=start_time:stream_tags=title,language");
        args.Add("-of");
        args.Add("json");
        args.Add(mediaPath);

        using var process = Process.Start(startInfo);
        if (process is null)
            return [];
        using var registration = ProcessCancellation.KillOnCancellation(process, cancellationToken);

        var stdoutTask = process.StandardOutput.ReadToEndAsync(cancellationToken);
        var stderrTask = process.StandardError.ReadToEndAsync(cancellationToken);
        await process.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
        var stdout = await stdoutTask.ConfigureAwait(false);
        _ = await stderrTask.ConfigureAwait(false);

        if (process.ExitCode != 0 || string.IsNullOrWhiteSpace(stdout))
            return [];

        try
        {
            var parsed = JsonSerializer.Deserialize<FfprobeAudioStreamsOutput>(stdout);
            if (parsed?.Streams is not { Count: > 0 })
                return [];

            var containerStart = ParseFiniteDouble(parsed.Format?.StartTime) ?? 0.0;
            var list = new List<AudioStreamDescriptor>(parsed.Streams.Count);
            for (var i = 0; i < parsed.Streams.Count; i++)
            {
                var stream = parsed.Streams[i];
                var streamStart = ParseFiniteDouble(stream.StartTime);
                string? title = null;
                if (stream.Tags is not null)
                {
                    if (stream.Tags.TryGetValue("title", out var t) && !string.IsNullOrWhiteSpace(t))
                        title = t.Trim();
                    else if (stream.Tags.TryGetValue("language", out var lang) && !string.IsNullOrWhiteSpace(lang))
                        title = $"Track {i + 1} ({lang.Trim()})";
                }

                list.Add(new AudioStreamDescriptor(
                    i,
                    streamStart.HasValue ? streamStart.Value - containerStart : null,
                    title));
            }

            return list;
        }
        catch (JsonException)
        {
            return [];
        }
    }

    private static async Task<AudioBuffer> DecodeAudioStreamAsync(
        string mediaPath,
        int audioStreamOrdinal,
        double? audioStartSeconds,
        int sampleRate,
        int channelCount,
        double startSeconds,
        double? durationSeconds,
        CancellationToken cancellationToken)
    {
        var plan = FfmpegAudioSource.PlanRead(audioStartSeconds, startSeconds, durationSeconds, sampleRate);
        float[] decoded;
        if (plan.DecodeSeconds is <= 0)
        {
            decoded = [];
        }
        else
        {
            var ffmpegPath = FFmpegResolver.GetFFmpegPath();
            var startInfo = new ProcessStartInfo(ffmpegPath)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            var args = startInfo.ArgumentList;
            args.Add("-nostdin");
            args.Add("-v");
            args.Add("error");
            if (plan.SeekSeconds > 0)
            {
                args.Add("-ss");
                args.Add(plan.SeekSeconds.ToString("0.000###", CultureInfo.InvariantCulture));
            }
            args.Add("-i");
            args.Add(mediaPath);
            if (plan.DecodeSeconds is double dur)
            {
                args.Add("-t");
                args.Add(dur.ToString("0.000###", CultureInfo.InvariantCulture));
            }
            args.Add("-map");
            args.Add(string.Create(CultureInfo.InvariantCulture, $"0:a:{audioStreamOrdinal}"));
            args.Add("-vn");
            args.Add("-f");
            args.Add("f32le");
            args.Add("-acodec");
            args.Add("pcm_f32le");
            args.Add("-ar");
            args.Add(sampleRate.ToString(CultureInfo.InvariantCulture));
            args.Add("-ac");
            args.Add(channelCount.ToString(CultureInfo.InvariantCulture));
            args.Add("-");

            using var process = Process.Start(startInfo)
                ?? throw new InvalidOperationException($"Could not start FFmpeg for audio stream {audioStreamOrdinal} decoding.");
            using var registration = ProcessCancellation.KillOnCancellation(process, cancellationToken);

            using var ms = new MemoryStream();
            var stdoutTask = process.StandardOutput.BaseStream.CopyToAsync(ms, cancellationToken);
            var stderrTask = process.StandardError.ReadToEndAsync(cancellationToken);

            await process.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
            await stdoutTask.ConfigureAwait(false);
            var stderr = await stderrTask.ConfigureAwait(false);

            if (process.ExitCode != 0)
                throw new InvalidOperationException($"ffmpeg exited with code {process.ExitCode} on audio stream 0:a:{audioStreamOrdinal}. Stderr: {stderr}");

            var data = ms.ToArray();
            var usableBytes = data.Length - data.Length % (sizeof(float) * channelCount);
            decoded = new float[usableBytes / sizeof(float)];
            Buffer.BlockCopy(data, 0, decoded, 0, usableBytes);
        }

        var decodedFrames = decoded.Length / channelCount;
        var wantedFrames = durationSeconds is { } duration
            ? (long)Math.Round(duration * sampleRate, MidpointRounding.AwayFromZero)
            : long.MaxValue;
        var leadFrames = checked((int)Math.Min(plan.LeadFrames, wantedFrames));
        var totalFrames = checked((int)Math.Min(leadFrames + (long)decodedFrames, wantedFrames));
        if (leadFrames == 0 && totalFrames == decodedFrames)
            return new AudioBuffer(decoded, sampleRate, channelCount);

        var samples = new float[checked(totalFrames * channelCount)];
        Array.Copy(decoded, 0, samples, leadFrames * channelCount, (totalFrames - leadFrames) * channelCount);
        return new AudioBuffer(samples, sampleRate, channelCount);
    }

    private static double? ParseFiniteDouble(string? text)
        => double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var value) && double.IsFinite(value)
            ? value
            : null;

    private readonly record struct AudioStreamDescriptor(int AudioOrdinal, double? StartSeconds, string? Title);

    private sealed class FfprobeAudioStreamsOutput
    {
        [JsonPropertyName("streams")]
        public List<FfprobeAudioStream>? Streams { get; set; }

        [JsonPropertyName("format")]
        public FfprobeFormatSection? Format { get; set; }
    }

    private sealed class FfprobeAudioStream
    {
        [JsonPropertyName("start_time")]
        public string? StartTime { get; set; }

        [JsonPropertyName("tags")]
        public Dictionary<string, string>? Tags { get; set; }
    }

    private sealed class FfprobeFormatSection
    {
        [JsonPropertyName("start_time")]
        public string? StartTime { get; set; }
    }
}
