using System.Diagnostics;
using System.Globalization;
using Temno.Core.Models;
using Temno.Media.Search;

namespace Temno.Media.Analysis;

/// <summary>Configuration for <see cref="ShotCutDetector"/>.</summary>
public sealed record ShotCutDetectionOptions
{
    /// <summary>Sensitivity in [0..1] (higher detects subtler cuts). Default 0.5.</summary>
    public double Sensitivity { get; init; } = 0.5;

    /// <summary>
    /// Optional explicit dissimilarity floor in [0.05..0.95]. When null, derived from <see cref="Sensitivity"/>.
    /// </summary>
    public double? Threshold { get; init; }

    /// <summary>When true, detects fade-in, fade-out, and cross-dissolve transitions in addition to hard cuts.</summary>
    public bool IncludeFades { get; init; } = true;

    /// <summary>Minimum normalized score [0..1] for returned moments. Default 0.0.</summary>
    public double MinScore { get; init; } = 0.0;

    /// <summary>Optional cap on returned moments (keeps highest-scoring, returned in chronological order).</summary>
    public int? MaxResults { get; init; }

    /// <summary>Target analysis frame rate in frames per second. Default 12.0.</summary>
    public double SampleFps { get; init; } = 12.0;

    /// <summary>Longest edge for downscaled analysis frames. Default 160.</summary>
    public int AnalysisMaxDimension { get; init; } = 160;

    /// <summary>Minimum separation between consecutive hard cuts in seconds. Default 0.35.</summary>
    public double MinShotDurationSeconds { get; init; } = 0.35;

    /// <summary>Optional analysis start offset in source seconds. Default 0.0.</summary>
    public double StartSeconds { get; init; } = 0.0;

    /// <summary>Optional analysis duration in source seconds (null = to end of stream).</summary>
    public double? DurationSeconds { get; init; }

    /// <summary>When true, bypasses disk cache lookup (still writes fresh result to cache).</summary>
    public bool ForceRecompute { get; init; }

    public void Validate()
    {
        if (!double.IsFinite(Sensitivity) || Sensitivity < 0.0 || Sensitivity > 1.0)
            throw new ArgumentOutOfRangeException(nameof(Sensitivity), "Sensitivity must be within [0, 1].");
        if (Threshold is { } threshold && (!double.IsFinite(threshold) || threshold < 0.05 || threshold > 0.95))
            throw new ArgumentOutOfRangeException(nameof(Threshold), "Threshold must be within [0.05, 0.95].");
        if (!double.IsFinite(MinScore) || MinScore < 0.0 || MinScore > 1.0)
            throw new ArgumentOutOfRangeException(nameof(MinScore), "MinScore must be within [0, 1].");
        if (MaxResults is <= 0)
            throw new ArgumentOutOfRangeException(nameof(MaxResults), "MaxResults must be positive when specified.");
        if (!double.IsFinite(SampleFps) || SampleFps < 1.0 || SampleFps > 120.0)
            throw new ArgumentOutOfRangeException(nameof(SampleFps), "SampleFps must be within [1, 120].");
        if (AnalysisMaxDimension < 16 || AnalysisMaxDimension > 1920)
            throw new ArgumentOutOfRangeException(nameof(AnalysisMaxDimension), "AnalysisMaxDimension must be within [16, 1920].");
        if (!double.IsFinite(MinShotDurationSeconds) || MinShotDurationSeconds < 0.0)
            throw new ArgumentOutOfRangeException(nameof(MinShotDurationSeconds), "MinShotDurationSeconds cannot be negative.");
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
            $"sens={Sensitivity:0.####}|thr={(Threshold.HasValue ? Threshold.Value.ToString("0.####", inv) : "auto")}" +
            $"|fades={(IncludeFades ? 1 : 0)}|minScore={MinScore:0.####}|maxRes={(MaxResults?.ToString(inv) ?? "all")}" +
            $"|fps={SampleFps:0.###}|dim={AnalysisMaxDimension}|minShot={MinShotDurationSeconds:0.###}" +
            $"|start={StartSeconds:0.####}|dur={(DurationSeconds.HasValue ? DurationSeconds.Value.ToString("0.####", inv) : "end")}");
    }
}

/// <summary>One decoded video frame paired with its presentation timestamp in seconds.</summary>
public readonly record struct TimestampedFrame(double TimestampSeconds, VideoFrame Frame);

/// <summary>
/// D-1 shot-boundary detector combining <see cref="VisualSignature"/> features, 64-bin RGB and
/// 16-bin luminance histograms, and directional Sobel edge-gradient maps under an adaptive
/// rolling median+MAD threshold. Detects hard cuts (with single-frame flash rejection) as well
/// as fade-ins, fade-outs, and cross-dissolves.
/// </summary>
public sealed class ShotCutDetector
{
    public const string DetectorVersion = "shot-cut-v1";

    private const int ColorBinsPerChannel = 4;
    private const int ColorHistogramLength = ColorBinsPerChannel * ColorBinsPerChannel * ColorBinsPerChannel; // 64
    private const int LumaHistogramLength = 16;
    private const int SpatialGridCols = 12;
    private const int SpatialGridRows = 8;
    private const int SpatialGridCells = SpatialGridCols * SpatialGridRows; // 96

    private const double RollingWindowHalfSeconds = 1.5;
    private const double MinFadeDurationSeconds = 0.18;
    private const double MaxFadeDurationSeconds = 4.0;
    private const double MinDissolveDurationSeconds = 0.20;
    private const double MaxDissolveDurationSeconds = 4.0;

    private readonly MomentAnalysisCache _cache;
    private readonly IMediaProbe _probe;

    public ShotCutDetector(MomentAnalysisCache? cache = null, IMediaProbe? probe = null)
    {
        _cache = cache ?? new MomentAnalysisCache();
        _probe = probe ?? new FfmpegMediaProbe();
    }

    public Task<MomentDetectionResult> DetectAsync(
        string mediaPath,
        string? mediaRef = null,
        ShotCutDetectionOptions? options = null,
        IProgress<double>? progress = null,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(mediaPath))
            throw new ArgumentException("Media path cannot be null or empty.", nameof(mediaPath));

        options ??= new ShotCutDetectionOptions();
        options.Validate();

        return Task.Run(
            () => DetectCoreAsync(mediaPath, mediaRef, options, progress, cancellationToken),
            cancellationToken);
    }

    /// <summary>
    /// Detects shot cuts across enabled video clips on a <see cref="Timeline"/>, mapping detected
    /// timestamps onto timeline seconds. Results are cached by a composite timeline fingerprint.
    /// </summary>
    public Task<MomentDetectionResult> DetectTimelineAsync(
        Timeline timeline,
        Func<string, string?> resolvePath,
        ShotCutDetectionOptions? options = null,
        IProgress<double>? progress = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(timeline);
        ArgumentNullException.ThrowIfNull(resolvePath);
        options ??= new ShotCutDetectionOptions();
        options.Validate();

        return Task.Run(
            () => DetectTimelineCoreAsync(timeline, resolvePath, options, progress, cancellationToken),
            cancellationToken);
    }

    /// <summary>
    /// Pure in-memory shot cut and fade analysis over ordered RGBA/BGRA frames.
    /// </summary>
    public static IReadOnlyList<DetectedMoment> AnalyzeFrames(
        IReadOnlyList<TimestampedFrame> frames,
        ShotCutDetectionOptions? options = null,
        IProgress<double>? progress = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(frames);
        options ??= new ShotCutDetectionOptions();
        options.Validate();

        if (frames.Count < 2)
        {
            progress?.Report(1.0);
            return [];
        }

        var features = new List<FrameFeature>(frames.Count);
        for (var i = 0; i < frames.Count; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            features.Add(ExtractFeature(frames[i].Frame, frames[i].TimestampSeconds));
            if ((i & 7) == 7 || i == frames.Count - 1)
                progress?.Report(0.65 * (i + 1) / frames.Count);
        }

        var moments = AnalyzeFeatures(features, options, cancellationToken);
        progress?.Report(1.0);
        return moments;
    }

    private async Task<MomentDetectionResult> DetectCoreAsync(
        string mediaPath,
        string? mediaRef,
        ShotCutDetectionOptions options,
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
            && _cache.TryLoad(fingerprint, MomentKind.ShotCut, DetectorVersion, optionsHash, out var cached)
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

        var info = await _probe.ProbeAsync(mediaPath, cancellationToken).ConfigureAwait(false);
        if (!info.HasVideo || info.Width is not int sw || info.Height is not int sh || sw <= 0 || sh <= 0)
            throw new InvalidOperationException("The media file does not contain a valid video stream.");

        var totalDuration = Math.Max(0.0, info.DurationSeconds);
        if (totalDuration <= 0.0 || options.StartSeconds >= totalDuration)
        {
            var emptyResult = new MomentDetectionResult(
                resolvedMediaRef,
                MomentKind.ShotCut,
                FromCache: false,
                Moments: [],
                DetectorVersion: DetectorVersion,
                ElapsedMs: stopwatch.ElapsedMilliseconds,
                Notes: "Media has no analyzable video duration in the requested window.");
            _cache.Save(fingerprint, MomentKind.ShotCut, DetectorVersion, optionsHash, emptyResult);
            progress?.Report(1.0);
            return emptyResult;
        }

        var windowDuration = options.DurationSeconds.HasValue
            ? Math.Min(options.DurationSeconds.Value, totalDuration - options.StartSeconds)
            : totalDuration - options.StartSeconds;
        var effectiveFps = info.Fps is > 0
            ? Math.Clamp(Math.Min(options.SampleFps, info.Fps.Value), 1.0, 120.0)
            : options.SampleFps;
        var (fpsNum, fpsDen) = ToRationalFps(effectiveFps);
        var actualFps = (double)fpsNum / fpsDen;
        var frameStepSeconds = 1.0 / actualFps;
        var maxFrames = Math.Max(2, (int)Math.Ceiling(windowDuration * actualFps) + 2);

        var (dw, dh) = info.DecodedSize ?? (sw, sh);
        var (targetWidth, targetHeight) = PreviewRaster.Fit(sw, sh, options.AnalysisMaxDimension);
        var framePool = new FrameBufferPool();

        var features = new List<FrameFeature>(Math.Min(maxFrames, 4096));
        using (var decoder = await FfmpegPlaybackDecoder.StartAsync(
            mediaPath,
            options.StartSeconds,
            fpsNum,
            targetWidth,
            targetHeight,
            dw,
            dh,
            cancellationToken,
            pixelFormat: "bgra",
            preferHardware: false,
            sizedTransport: false,
            framePool: framePool,
            outputFpsDenominator: fpsDen).ConfigureAwait(false))
        {
            var frameIndex = 0;
            while (frameIndex < maxFrames)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var timestamp = options.StartSeconds + frameIndex * frameStepSeconds;
                if (options.DurationSeconds.HasValue && timestamp > options.StartSeconds + windowDuration + frameStepSeconds * 0.5)
                    break;

                VideoFrame frame;
                try
                {
                    frame = await decoder.ReadFrameAsync(cancellationToken).ConfigureAwait(false);
                }
                catch (EndOfStreamException)
                {
                    break;
                }

                using (frame)
                {
                    features.Add(ExtractFeature(frame, timestamp));
                }

                frameIndex++;
                if (windowDuration > 0 && ((frameIndex & 3) == 0))
                {
                    var frac = Math.Clamp((timestamp - options.StartSeconds) / windowDuration, 0.0, 1.0);
                    progress?.Report(frac * 0.85);
                }
            }
        }

        progress?.Report(0.88);
        var moments = AnalyzeFeatures(features, options, cancellationToken);
        var result = new MomentDetectionResult(
            resolvedMediaRef,
            MomentKind.ShotCut,
            FromCache: false,
            Moments: moments,
            DetectorVersion: DetectorVersion,
            ElapsedMs: stopwatch.ElapsedMilliseconds,
            Notes: string.Create(
                CultureInfo.InvariantCulture,
                $"Analyzed {features.Count} frames at {actualFps:0.##} fps ({targetWidth}x{targetHeight})."));

        _cache.Save(fingerprint, MomentKind.ShotCut, DetectorVersion, optionsHash, result);
        progress?.Report(1.0);
        return result;
    }

    private async Task<MomentDetectionResult> DetectTimelineCoreAsync(
        Timeline timeline,
        Func<string, string?> resolvePath,
        ShotCutDetectionOptions options,
        IProgress<double>? progress,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var stopwatch = Stopwatch.StartNew();

        var clipsToAnalyze = new List<(int TrackIndex, Clip Clip, string Path, string FileFingerprint)>();
        var fingerprintParts = new List<string>
        {
            $"timeline:{timeline.Id}",
            $"rate:{timeline.Rate.Numerator}/{timeline.Rate.Denominator}",
        };
        var offlineCount = 0;

        for (var trackIndex = 0; trackIndex < timeline.Tracks.Count; trackIndex++)
        {
            var track = timeline.Tracks[trackIndex];
            if (track.Type != ClipType.video || track.Hidden)
                continue;

            foreach (var clip in track.Clips.OrderBy(c => c.StartFrame))
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!clip.Enabled || clip.DurationFrames <= 0 || string.IsNullOrWhiteSpace(clip.MediaRef))
                    continue;
                if (!double.IsFinite(clip.Speed) || clip.Speed <= 0)
                    continue;
                if (clip.MediaType is ClipType.sequence or ClipType.image or ClipType.text or ClipType.audio)
                    continue;

                var path = resolvePath(clip.MediaRef);
                if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
                {
                    offlineCount++;
                    continue;
                }

                var fp = MomentAnalysisCache.ComputeFileFingerprint(path);
                clipsToAnalyze.Add((trackIndex, clip, path, fp));
                fingerprintParts.Add(string.Create(
                    CultureInfo.InvariantCulture,
                    $"t{trackIndex}:{clip.Id}:{clip.StartFrame}:{clip.DurationFrames}:{clip.TrimStartFrame}:{clip.Speed:R}:{fp}"));
            }
        }

        var compositeFingerprint = MomentAnalysisCache.ComputeCompositeFingerprint(fingerprintParts);
        var optionsHash = MomentAnalysisCache.ComputeOptionsHash(options.ToCanonicalOptionsKey());

        if (!options.ForceRecompute
            && _cache.TryLoad(compositeFingerprint, MomentKind.ShotCut, DetectorVersion, optionsHash, out var cached)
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

        var timelineMoments = new List<DetectedMoment>();
        for (var i = 0; i < clipsToAnalyze.Count; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var (trackIndex, clip, path, _) = clipsToAnalyze[i];
            var trimStartSeconds = timeline.Rate.SecondsForFrames(Math.Max(0, clip.TrimStartFrame));
            var clipTimelineStart = timeline.Rate.SecondsForFrames(clip.StartFrame);
            var clipTimelineDuration = timeline.Rate.SecondsForFrames(clip.DurationFrames);
            var sourceDuration = clipTimelineDuration * clip.Speed;

            var clipOptions = options with
            {
                StartSeconds = trimStartSeconds,
                DurationSeconds = sourceDuration,
                MinScore = 0.0,
                MaxResults = null,
            };

            var clipIndex = i;
            var clipProgress = progress is null
                ? null
                : new Progress<double>(p => progress.Report((clipIndex + p) / Math.Max(1, clipsToAnalyze.Count)));

            var clipResult = await DetectCoreAsync(path, clip.MediaRef, clipOptions, clipProgress, cancellationToken)
                .ConfigureAwait(false);

            foreach (var moment in clipResult.Moments)
            {
                var start = clipTimelineStart + Math.Clamp((moment.StartSeconds - trimStartSeconds) / clip.Speed, 0.0, clipTimelineDuration);
                var end = clipTimelineStart + Math.Clamp((moment.EndSeconds - trimStartSeconds) / clip.Speed, 0.0, clipTimelineDuration);
                var peak = clipTimelineStart + Math.Clamp((moment.PeakSeconds - trimStartSeconds) / clip.Speed, 0.0, clipTimelineDuration);
                if (end < start) (start, end) = (end, start);
                peak = Math.Clamp(peak, start, end);

                timelineMoments.Add(moment with
                {
                    StartSeconds = start,
                    EndSeconds = end,
                    PeakSeconds = peak,
                    TrackIndex = trackIndex,
                });
            }
        }

        var filtered = FinalizeMoments(timelineMoments, options.MinScore, options.MaxResults);
        var notes = offlineCount > 0
            ? $"Analyzed {clipsToAnalyze.Count} timeline video clip(s); skipped {offlineCount} offline clip(s)."
            : $"Analyzed {clipsToAnalyze.Count} timeline video clip(s).";

        var result = new MomentDetectionResult(
            timeline.Id,
            MomentKind.ShotCut,
            FromCache: false,
            Moments: filtered,
            DetectorVersion: DetectorVersion,
            ElapsedMs: stopwatch.ElapsedMilliseconds,
            Notes: notes);

        _cache.Save(compositeFingerprint, MomentKind.ShotCut, DetectorVersion, optionsHash, result);
        progress?.Report(1.0);
        return result;
    }

    private static IReadOnlyList<DetectedMoment> AnalyzeFeatures(
        List<FrameFeature> features,
        ShotCutDetectionOptions options,
        CancellationToken cancellationToken)
    {
        var n = features.Count;
        if (n < 2)
            return [];

        // Step 1: Frame-to-frame dissimilarity curve D[i] = diff(i - 1, i).
        var diffs = new double[n];
        for (var i = 1; i < n; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            diffs[i] = ComputeFrameDiff(features[i - 1], features[i]);
        }

        var medianDt = EstimateMedianFrameStep(features);
        var windowHalfFrames = Math.Max(4, (int)Math.Round(RollingWindowHalfSeconds / Math.Max(medianDt, 1e-3)));

        var baseFloor = options.Threshold ?? (0.33 - 0.24 * options.Sensitivity);
        var kSigma = 4.2 - 2.4 * options.Sensitivity;

        // Step 2: Adaptive rolling median + MAD threshold per frame step.
        var localMedian = new double[n];
        var localSigma = new double[n];
        var thresholds = new double[n];
        var windowScratch = new List<double>(windowHalfFrames * 2 + 1);

        for (var i = 1; i < n; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            windowScratch.Clear();
            var lo = Math.Max(1, i - windowHalfFrames);
            var hi = Math.Min(n - 1, i + windowHalfFrames);
            for (var j = lo; j <= hi; j++)
            {
                if (Math.Abs(j - i) <= 1)
                    continue;
                windowScratch.Add(diffs[j]);
            }

            if (windowScratch.Count == 0)
            {
                localMedian[i] = 0.0;
                localSigma[i] = 0.0;
            }
            else
            {
                windowScratch.Sort();
                var med = MedianSorted(windowScratch);
                localMedian[i] = med;

                for (var k = 0; k < windowScratch.Count; k++)
                    windowScratch[k] = Math.Abs(windowScratch[k] - med);
                windowScratch.Sort();
                localSigma[i] = 1.4826 * MedianSorted(windowScratch);
            }

            thresholds[i] = Math.Max(baseFloor, localMedian[i] + kSigma * Math.Max(localSigma[i], 0.02));
        }

        var moments = new List<DetectedMoment>();
        var fadeCovered = new bool[n];

        // Step 3: Detect fade-outs and fade-ins before hard cuts so smooth ramps to/from
        // black/white/solid mattes aren't misclassified as single-frame cuts.
        if (options.IncludeFades)
        {
            DetectFadesToAndFromUniform(features, diffs, fadeCovered, moments, cancellationToken);
        }

        // Step 4: Detect hard cuts with local peak suppression and single-frame flash rejection.
        var hardCutIndices = new List<(int Index, double Score, double Diff)>();
        for (var i = 1; i < n; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (fadeCovered[i])
                continue;

            var d = diffs[i];
            var thr = thresholds[i];
            if (d < thr)
                continue;

            // Local maximum over immediate neighbors.
            if (i > 1 && diffs[i - 1] > d)
                continue;
            if (i + 1 < n && diffs[i + 1] >= d)
                continue;

            // Single-frame flash / hit-spark rejection (both entry and exit edges):
            // Entry at i: i-1 and i+1 are the same shot while i spikes relative to both.
            if (i >= 1 && i + 1 < n)
            {
                var persistEntry = ComputeFrameDiff(features[i - 1], features[i + 1]);
                if (persistEntry < d * 0.45 && diffs[i + 1] >= d * 0.55)
                    continue;
            }

            // Exit at i: i-2 and i are the same shot while i-1 was the 1-frame flash.
            if (i >= 2)
            {
                var persistExit = ComputeFrameDiff(features[i - 2], features[i]);
                if (persistExit < d * 0.45 && diffs[i - 1] >= d * 0.55)
                    continue;
            }

            // Two-frame flash rejection (entry and exit edges).
            if (i >= 1 && i + 2 < n && diffs[i + 1] < thr && diffs[i + 2] >= thr * 0.75)
            {
                var persistEntry2 = ComputeFrameDiff(features[i - 1], features[i + 2]);
                if (persistEntry2 < d * 0.40)
                    continue;
            }

            if (i >= 3 && diffs[i - 1] < thr && diffs[i - 2] >= thr * 0.75)
            {
                var persistExit2 = ComputeFrameDiff(features[i - 3], features[i]);
                if (persistExit2 < d * 0.40)
                    continue;
            }

            // Cross-dissolve impulse guard: a true hard cut accounts for most of the visual change
            // across a local +/-2 frame window, whereas a dissolve spreads change smoothly across neighbors.
            if (options.IncludeFades && i >= 2 && i + 2 < n)
            {
                var spanDiff = ComputeFrameDiff(features[i - 2], features[i + 2]);
                if (spanDiff > d * 1.45 && diffs[i - 1] >= 0.03 && diffs[i + 1] >= 0.03)
                {
                    var dA1 = ComputeFrameDiff(features[i - 2], features[i - 1]);
                    var dA2 = ComputeFrameDiff(features[i - 2], features[i]);
                    var dA3 = ComputeFrameDiff(features[i - 2], features[i + 1]);
                    if (dA1 < dA2 && dA2 < dA3 && dA3 < spanDiff)
                        continue;
                }
            }

            var excessRatio = (d - thr) / Math.Max(thr, 0.05);
            var rawStrength = Math.Clamp(d / 0.65, 0.0, 1.0);
            var marginScore = 1.0 - Math.Exp(-Math.Max(0.0, excessRatio) * 1.15);
            var score = Math.Clamp(0.35 + 0.65 * (0.50 * rawStrength + 0.50 * marginScore), 0.0, 1.0);
            hardCutIndices.Add((i, score, d));
        }

        // Non-maximum suppression across MinShotDurationSeconds (keep strongest peak).
        var acceptedHardCut = new bool[n];
        var keptHardCuts = new List<(int Index, double Score)>();
        foreach (var candidate in hardCutIndices.OrderByDescending(c => c.Score).ThenBy(c => c.Index))
        {
            var t = features[candidate.Index].TimestampSeconds;
            var conflicts = false;
            foreach (var existing in keptHardCuts)
            {
                if (Math.Abs(t - features[existing.Index].TimestampSeconds) < options.MinShotDurationSeconds)
                {
                    conflicts = true;
                    break;
                }
            }

            if (conflicts)
                continue;

            keptHardCuts.Add((candidate.Index, candidate.Score));
            acceptedHardCut[candidate.Index] = true;
        }

        foreach (var (idx, score) in keptHardCuts)
        {
            var t = features[idx].TimestampSeconds;
            moments.Add(new DetectedMoment(
                StartSeconds: t,
                EndSeconds: t,
                PeakSeconds: t,
                Score: score,
                Kind: MomentKind.ShotCut,
                SubKind: MomentSubKinds.HardCut,
                TrackIndex: null,
                Label: "Hard cut"));
        }

        // Step 5: Detect cross-dissolves in spans outside hard cuts and fades.
        if (options.IncludeFades)
        {
            DetectCrossDissolves(
                features,
                diffs,
                localMedian,
                localSigma,
                baseFloor,
                fadeCovered,
                acceptedHardCut,
                moments,
                cancellationToken);
        }

        return FinalizeMoments(moments, options.MinScore, options.MaxResults);
    }

    private static void DetectFadesToAndFromUniform(
        List<FrameFeature> features,
        double[] diffs,
        bool[] fadeCovered,
        List<DetectedMoment> moments,
        CancellationToken cancellationToken)
    {
        var n = features.Count;
        var isUniform = new bool[n];
        for (var i = 0; i < n; i++)
            isUniform[i] = IsNearUniform(features[i]);

        // Identify contiguous runs of near-uniform frames (black, white, or solid color matte).
        var iRun = 0;
        while (iRun < n)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!isUniform[iRun])
            {
                iRun++;
                continue;
            }

            var runStart = iRun;
            while (iRun < n && isUniform[iRun])
                iRun++;
            var runEnd = iRun - 1; // inclusive

            // Check fade-out leading INTO runStart.
            if (runStart >= 3)
            {
                TryDetectFadeOut(features, diffs, isUniform, runStart, fadeCovered, moments);
            }

            // Check fade-in emerging OUT OF runEnd.
            if (runEnd <= n - 4)
            {
                TryDetectFadeIn(features, diffs, isUniform, runEnd, fadeCovered, moments);
            }
        }
    }

    private static void TryDetectFadeOut(
        List<FrameFeature> features,
        double[] diffs,
        bool[] isUniform,
        int anchorIndex,
        bool[] fadeCovered,
        List<DetectedMoment> moments)
    {
        var anchor = features[anchorIndex];
        var anchorTime = anchor.TimestampSeconds;

        var start = anchorIndex;
        var bestEnergy = 0.0;
        var plateauSteps = 0;

        for (var k = anchorIndex - 1; k >= 0; k--)
        {
            if (anchorTime - features[k].TimestampSeconds > MaxFadeDurationSeconds)
                break;
            if (isUniform[k])
                break;

            var energy = VisualEnergyRelativeTo(features[k], anchor);
            if (energy > bestEnergy + 0.008)
            {
                bestEnergy = energy;
                start = k;
                plateauSteps = 0;
            }
            else if (energy >= bestEnergy - 0.015)
            {
                plateauSteps++;
                if (plateauSteps >= 2)
                    break;
            }
            else
            {
                break;
            }
        }

        var spanFrames = anchorIndex - start;
        var duration = anchorTime - features[start].TimestampSeconds;
        if (spanFrames < 3 || duration < MinFadeDurationSeconds || bestEnergy < 0.18)
            return;

        var startEnergy = VisualEnergyRelativeTo(features[start], anchor);
        if (startEnergy < 0.18)
            return;

        // Verify gradual ramp: no single frame step accounts for > 70% of the total drop,
        // and majority of steps decrease smoothly toward the uniform frame.
        var maxStepDrop = 0.0;
        var decreasingSteps = 0;
        var prevEnergy = startEnergy;
        for (var k = start + 1; k <= anchorIndex; k++)
        {
            var e = k == anchorIndex ? 0.0 : VisualEnergyRelativeTo(features[k], anchor);
            var drop = prevEnergy - e;
            if (drop >= -0.008)
                decreasingSteps++;
            if (drop > maxStepDrop)
                maxStepDrop = drop;
            prevEnergy = e;
        }

        var monotonicFraction = (double)decreasingSteps / spanFrames;
        if (maxStepDrop > startEnergy * 0.70 || monotonicFraction < 0.65)
            return;

        // Reject if a single massive cut happened inside the ramp.
        var maxInternalDiff = 0.0;
        for (var k = start + 1; k <= anchorIndex; k++)
        {
            if (diffs[k] > maxInternalDiff)
                maxInternalDiff = diffs[k];
        }
        var totalDiff = ComputeFrameDiff(features[start], anchor);
        if (totalDiff > 0.05 && maxInternalDiff > totalDiff * 0.75 && spanFrames <= 4)
            return;

        for (var k = start; k <= anchorIndex; k++)
            fadeCovered[k] = true;

        var amplitudeScore = Math.Clamp(startEnergy / 0.65, 0.0, 1.0);
        var score = Math.Clamp(0.45 + 0.55 * (0.60 * amplitudeScore + 0.40 * monotonicFraction), 0.0, 1.0);

        moments.Add(new DetectedMoment(
            StartSeconds: features[start].TimestampSeconds,
            EndSeconds: anchorTime,
            PeakSeconds: anchorTime,
            Score: score,
            Kind: MomentKind.ShotCut,
            SubKind: MomentSubKinds.FadeOut,
            TrackIndex: null,
            Label: "Fade out"));
    }

    private static void TryDetectFadeIn(
        List<FrameFeature> features,
        double[] diffs,
        bool[] isUniform,
        int anchorIndex,
        bool[] fadeCovered,
        List<DetectedMoment> moments)
    {
        var n = features.Count;
        var anchor = features[anchorIndex];
        var anchorTime = anchor.TimestampSeconds;

        var end = anchorIndex;
        var bestEnergy = 0.0;
        var plateauSteps = 0;

        for (var k = anchorIndex + 1; k < n; k++)
        {
            if (features[k].TimestampSeconds - anchorTime > MaxFadeDurationSeconds)
                break;
            if (isUniform[k])
                break;

            var energy = VisualEnergyRelativeTo(features[k], anchor);
            if (energy > bestEnergy + 0.008)
            {
                bestEnergy = energy;
                end = k;
                plateauSteps = 0;
            }
            else if (energy >= bestEnergy - 0.015)
            {
                plateauSteps++;
                if (plateauSteps >= 2)
                    break;
            }
            else
            {
                break;
            }
        }

        var spanFrames = end - anchorIndex;
        var duration = features[end].TimestampSeconds - anchorTime;
        if (spanFrames < 3 || duration < MinFadeDurationSeconds || bestEnergy < 0.18)
            return;

        var endEnergy = VisualEnergyRelativeTo(features[end], anchor);
        if (endEnergy < 0.18)
            return;

        var maxStepRise = 0.0;
        var increasingSteps = 0;
        var prevEnergy = 0.0;
        for (var k = anchorIndex + 1; k <= end; k++)
        {
            var e = VisualEnergyRelativeTo(features[k], anchor);
            var rise = e - prevEnergy;
            if (rise >= -0.008)
                increasingSteps++;
            if (rise > maxStepRise)
                maxStepRise = rise;
            prevEnergy = e;
        }

        var monotonicFraction = (double)increasingSteps / spanFrames;
        if (maxStepRise > endEnergy * 0.70 || monotonicFraction < 0.65)
            return;

        var maxInternalDiff = 0.0;
        for (var k = anchorIndex + 1; k <= end; k++)
        {
            if (diffs[k] > maxInternalDiff)
                maxInternalDiff = diffs[k];
        }
        var totalDiff = ComputeFrameDiff(anchor, features[end]);
        if (totalDiff > 0.05 && maxInternalDiff > totalDiff * 0.75 && spanFrames <= 4)
            return;

        for (var k = anchorIndex; k <= end; k++)
            fadeCovered[k] = true;

        var amplitudeScore = Math.Clamp(endEnergy / 0.65, 0.0, 1.0);
        var score = Math.Clamp(0.45 + 0.55 * (0.60 * amplitudeScore + 0.40 * monotonicFraction), 0.0, 1.0);

        moments.Add(new DetectedMoment(
            StartSeconds: anchorTime,
            EndSeconds: features[end].TimestampSeconds,
            PeakSeconds: anchorTime,
            Score: score,
            Kind: MomentKind.ShotCut,
            SubKind: MomentSubKinds.FadeIn,
            TrackIndex: null,
            Label: "Fade in"));
    }

    private static void DetectCrossDissolves(
        List<FrameFeature> features,
        double[] diffs,
        double[] localMedian,
        double[] localSigma,
        double baseFloor,
        bool[] fadeCovered,
        bool[] acceptedHardCut,
        List<DetectedMoment> moments,
        CancellationToken cancellationToken)
    {
        var n = features.Count;
        var active = new bool[n];
        for (var i = 1; i < n; i++)
        {
            if (fadeCovered[i] || acceptedHardCut[i])
                continue;
            var dissolveFloor = Math.Max(0.025, localMedian[i] + 0.6 * Math.Max(localSigma[i], 0.012));
            active[i] = diffs[i] >= dissolveFloor;
        }

        // Bridge isolated 1-frame dips inside a dissolve run.
        for (var i = 2; i < n - 1; i++)
        {
            if (!active[i] && !fadeCovered[i] && !acceptedHardCut[i] && active[i - 1] && active[i + 1])
                active[i] = true;
        }

        var endpointMin = Math.Max(0.26, baseFloor * 1.05);
        var cursor = 1;
        while (cursor < n)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!active[cursor])
            {
                cursor++;
                continue;
            }

            var runFirst = cursor;
            while (cursor < n && active[cursor])
                cursor++;
            var runLast = cursor - 1;

            var start = runFirst - 1; // frame just before the transition starts
            var end = runLast;
            var spanFrames = end - start;
            if (spanFrames < 3)
                continue;

            var duration = features[end].TimestampSeconds - features[start].TimestampSeconds;
            if (duration < MinDissolveDurationSeconds || duration > MaxDissolveDurationSeconds)
                continue;

            // A cross-dissolve connects two active scenes, not a uniform fade tail.
            if (IsNearUniform(features[start]) || IsNearUniform(features[end]))
                continue;

            var endpointDiff = ComputeFrameDiff(features[start], features[end]);
            if (endpointDiff < endpointMin)
                continue;

            var pathSum = 0.0;
            var maxStep = 0.0;
            var peakIndex = start + 1;
            for (var k = start + 1; k <= end; k++)
            {
                pathSum += diffs[k];
                if (diffs[k] > maxStep)
                {
                    maxStep = diffs[k];
                    peakIndex = k;
                }
            }

            // Must be distributed across frames (not a single hard cut) and follow a direct trajectory A -> B.
            if (maxStep > endpointDiff * 0.65 || pathSum > endpointDiff * 3.0)
                continue;

            // Check monotonic progression from shot A (start) to shot B (end).
            var monotonicSteps = 0;
            var prevProgress = 0.0;
            for (var k = start + 1; k <= end; k++)
            {
                var dA = ComputeFrameDiff(features[start], features[k]);
                var dB = ComputeFrameDiff(features[k], features[end]);
                var progress = (dA + dB) > 1e-6 ? dA / (dA + dB) : 0.5;
                if (progress >= prevProgress - 0.025)
                    monotonicSteps++;
                prevProgress = progress;
            }

            var monotonicFraction = (double)monotonicSteps / spanFrames;
            if (monotonicFraction < 0.70)
                continue;

            var strengthScore = Math.Clamp(endpointDiff / 0.70, 0.0, 1.0);
            var efficiency = Math.Clamp(endpointDiff / Math.Max(pathSum, 1e-6), 0.0, 1.0);
            var score = Math.Clamp(0.40 + 0.60 * (0.50 * strengthScore + 0.30 * monotonicFraction + 0.20 * efficiency), 0.0, 1.0);

            moments.Add(new DetectedMoment(
                StartSeconds: features[start].TimestampSeconds,
                EndSeconds: features[end].TimestampSeconds,
                PeakSeconds: features[peakIndex].TimestampSeconds,
                Score: score,
                Kind: MomentKind.ShotCut,
                SubKind: MomentSubKinds.Dissolve,
                TrackIndex: null,
                Label: "Dissolve"));
        }
    }

    private static bool IsNearUniform(FrameFeature feature)
        => feature.Signature.LuminanceContrast <= 0.035 && feature.EdgeDensity <= 0.03;

    private static double VisualEnergyRelativeTo(FrameFeature frame, FrameFeature anchor)
    {
        var structure = frame.Signature.LuminanceContrast + frame.EdgeDensity;
        var diff = ComputeFrameDiff(frame, anchor);
        return Math.Max(structure, diff);
    }

    private static FrameFeature ExtractFeature(VideoFrame frame, double timestampSeconds)
    {
        var signature = VisualSignature.FromFrame(frame);
        var width = frame.Width;
        var height = frame.Height;
        var pixelCount = checked(width * height);
        var data = frame.Data;
        var isRgba = string.Equals(frame.PixelFormat.Trim(), "rgba", StringComparison.OrdinalIgnoreCase);
        var redOffset = isRgba ? 0 : 2;
        var blueOffset = isRgba ? 2 : 0;

        var luma = new float[pixelCount];
        var colorHist = new float[ColorHistogramLength];
        var lumaHist = new float[LumaHistogramLength];
        var lumaGrid = new float[SpatialGridCells];
        var cellCounts = new int[SpatialGridCells];

        for (var y = 0; y < height; y++)
        {
            var gridRow = Math.Min(SpatialGridRows - 1, y * SpatialGridRows / height);
            var rowBase = y * width;
            for (var x = 0; x < width; x++)
            {
                var p = (rowBase + x) * 4;
                var r = data[p + redOffset];
                var g = data[p + 1];
                var b = data[p + blueOffset];

                var yNorm = (0.2126f * r + 0.7152f * g + 0.0722f * b) / 255.0f;
                luma[rowBase + x] = yNorm;

                var rPos = (r / 255.0f) * (ColorBinsPerChannel - 1);
                var gPos = (g / 255.0f) * (ColorBinsPerChannel - 1);
                var bPos = (b / 255.0f) * (ColorBinsPerChannel - 1);
                var r0 = Math.Min(ColorBinsPerChannel - 2, (int)rPos);
                var g0 = Math.Min(ColorBinsPerChannel - 2, (int)gPos);
                var b0 = Math.Min(ColorBinsPerChannel - 2, (int)bPos);
                var rf = rPos - r0;
                var gf = gPos - g0;
                var bf = bPos - b0;
                var r1w = rf;
                var r0w = 1.0f - rf;
                var g1w = gf;
                var g0w = 1.0f - gf;
                var b1w = bf;
                var b0w = 1.0f - bf;

                var idx00 = (r0 << 4) + (g0 << 2) + b0;
                colorHist[idx00] += r0w * g0w * b0w;
                colorHist[idx00 + 1] += r0w * g0w * b1w;
                colorHist[idx00 + 4] += r0w * g1w * b0w;
                colorHist[idx00 + 5] += r0w * g1w * b1w;
                colorHist[idx00 + 16] += r1w * g0w * b0w;
                colorHist[idx00 + 17] += r1w * g0w * b1w;
                colorHist[idx00 + 20] += r1w * g1w * b0w;
                colorHist[idx00 + 21] += r1w * g1w * b1w;

                var lPos = yNorm * (LumaHistogramLength - 1);
                var l0 = Math.Min(LumaHistogramLength - 2, (int)lPos);
                var lf = lPos - l0;
                lumaHist[l0] += 1.0f - lf;
                lumaHist[l0 + 1] += lf;

                var gridCol = Math.Min(SpatialGridCols - 1, x * SpatialGridCols / width);
                var cell = gridRow * SpatialGridCols + gridCol;
                lumaGrid[cell] += yNorm;
                cellCounts[cell]++;
            }
        }

        var invPixels = 1.0f / pixelCount;
        for (var i = 0; i < ColorHistogramLength; i++)
            colorHist[i] *= invPixels;
        for (var i = 0; i < LumaHistogramLength; i++)
            lumaHist[i] *= invPixels;
        for (var c = 0; c < SpatialGridCells; c++)
        {
            if (cellCounts[c] > 0)
                lumaGrid[c] /= cellCounts[c];
        }

        // Compute directional Sobel gradients (|Gx|, |Gy|) on interior pixels and pool into the spatial edge grid.
        var edgeGxGrid = new float[SpatialGridCells];
        var edgeGyGrid = new float[SpatialGridCells];
        var edgeCellCounts = new int[SpatialGridCells];
        var edgeSum = 0.0;
        var interiorPixels = 0;

        if (width >= 3 && height >= 3)
        {
            for (var y = 1; y < height - 1; y++)
            {
                var gridRow = Math.Min(SpatialGridRows - 1, y * SpatialGridRows / height);
                var prevRow = (y - 1) * width;
                var currRow = y * width;
                var nextRow = (y + 1) * width;
                for (var x = 1; x < width - 1; x++)
                {
                    var tl = luma[prevRow + x - 1];
                    var tc = luma[prevRow + x];
                    var tr = luma[prevRow + x + 1];
                    var ml = luma[currRow + x - 1];
                    var mr = luma[currRow + x + 1];
                    var bl = luma[nextRow + x - 1];
                    var bc = luma[nextRow + x];
                    var br = luma[nextRow + x + 1];

                    var gx = MathF.Abs((tr + 2.0f * mr + br) - (tl + 2.0f * ml + bl)) * 0.25f;
                    var gy = MathF.Abs((bl + 2.0f * bc + br) - (tl + 2.0f * tc + tr)) * 0.25f;
                    var mag = MathF.Min(1.0f, 0.5f * (gx + gy));

                    var gridCol = Math.Min(SpatialGridCols - 1, x * SpatialGridCols / width);
                    var cell = gridRow * SpatialGridCols + gridCol;
                    edgeGxGrid[cell] += MathF.Min(1.0f, gx);
                    edgeGyGrid[cell] += MathF.Min(1.0f, gy);
                    edgeCellCounts[cell]++;
                    edgeSum += mag;
                    interiorPixels++;
                }
            }

            for (var c = 0; c < SpatialGridCells; c++)
            {
                if (edgeCellCounts[c] > 0)
                {
                    edgeGxGrid[c] /= edgeCellCounts[c];
                    edgeGyGrid[c] /= edgeCellCounts[c];
                }
            }
        }

        var edgeDensity = interiorPixels > 0 ? edgeSum / interiorPixels : 0.0;
        return new FrameFeature(
            timestampSeconds,
            signature,
            colorHist,
            lumaHist,
            lumaGrid,
            edgeGxGrid,
            edgeGyGrid,
            edgeDensity);
    }

    private static double ComputeFrameDiff(FrameFeature a, FrameFeature b)
    {
        var sigDist = a.Signature.DistanceTo(b.Signature);
        var colorHistDist = L1Half(a.ColorHistogram, b.ColorHistogram);
        var lumaHistDist = L1Half(a.LumaHistogram, b.LumaHistogram);

        var edgeL1 = 0.0;
        var lumaGridL1 = 0.0;
        for (var i = 0; i < SpatialGridCells; i++)
        {
            edgeL1 += Math.Abs(a.EdgeGxGrid[i] - b.EdgeGxGrid[i])
                    + Math.Abs(a.EdgeGyGrid[i] - b.EdgeGyGrid[i]);
            lumaGridL1 += Math.Abs(a.LumaGrid[i] - b.LumaGrid[i]);
        }

        edgeL1 /= SpatialGridCells * 2.0;
        lumaGridL1 /= SpatialGridCells;

        var edgeScale = Math.Max(0.05, 0.5 * (a.EdgeDensity + b.EdgeDensity));
        var normalizedEdgeDiff = Math.Clamp(edgeL1 / (edgeScale * 1.4), 0.0, 1.0);
        var spatialLumaDiff = Math.Clamp(lumaGridL1 * 2.2, 0.0, 1.0);
        var edgeSpatialDist = Math.Max(
            0.65 * normalizedEdgeDiff + 0.35 * spatialLumaDiff,
            0.85 * normalizedEdgeDiff);

        return Math.Clamp(
            0.20 * sigDist
            + 0.35 * colorHistDist
            + 0.10 * lumaHistDist
            + 0.35 * edgeSpatialDist,
            0.0,
            1.0);
    }

    private static double L1Half(float[] left, float[] right)
    {
        var sum = 0.0;
        for (var i = 0; i < left.Length; i++)
            sum += Math.Abs(left[i] - right[i]);
        return Math.Clamp(sum * 0.5, 0.0, 1.0);
    }

    private static double EstimateMedianFrameStep(List<FrameFeature> features)
    {
        if (features.Count < 2)
            return 1.0 / 12.0;

        var steps = new double[features.Count - 1];
        for (var i = 0; i < steps.Length; i++)
            steps[i] = Math.Max(1e-4, features[i + 1].TimestampSeconds - features[i].TimestampSeconds);
        Array.Sort(steps);
        return steps[steps.Length / 2];
    }

    private static double MedianSorted(List<double> sorted)
    {
        var count = sorted.Count;
        if (count == 0) return 0.0;
        var mid = count / 2;
        return (count & 1) == 1
            ? sorted[mid]
            : 0.5 * (sorted[mid - 1] + sorted[mid]);
    }

    private static (int Numerator, int Denominator) ToRationalFps(double fps)
    {
        var rounded = Math.Round(fps);
        if (Math.Abs(fps - rounded) < 1e-3 && rounded >= 1)
            return ((int)rounded, 1);

        return (Math.Max(1, (int)Math.Round(fps * 1000.0)), 1000);
    }

    private static IReadOnlyList<DetectedMoment> FinalizeMoments(
        List<DetectedMoment> candidates,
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

    private sealed record FrameFeature(
        double TimestampSeconds,
        VisualSignature Signature,
        float[] ColorHistogram,
        float[] LumaHistogram,
        float[] LumaGrid,
        float[] EdgeGxGrid,
        float[] EdgeGyGrid,
        double EdgeDensity);
}
