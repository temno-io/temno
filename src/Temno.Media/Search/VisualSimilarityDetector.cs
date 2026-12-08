using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Temno.Core.Models;

namespace Temno.Media.Search;

/// <summary>Canonical wire names for visual-similarity detection backends.</summary>
public static class VisualSimilarityBackends
{
    public const string Siglip2 = "siglip2";
    public const string PerceptualHashFallback = "perceptual_hash_fallback";
}

/// <summary>
/// Query-by-example frame specification for <see cref="VisualSimilarityDetector"/>.
/// Supply exactly one of <see cref="Frame"/>, <see cref="ImagePath"/>, or (<see cref="MediaPath"/> + <see cref="TimeSeconds"/>).
/// </summary>
public sealed record VisualSimilarityExample
{
    public VideoFrame? Frame { get; init; }
    public string? ImagePath { get; init; }
    public string? MediaPath { get; init; }
    public double TimeSeconds { get; init; }

    public static VisualSimilarityExample FromFrame(VideoFrame frame)
    {
        ArgumentNullException.ThrowIfNull(frame);
        return new VisualSimilarityExample { Frame = frame };
    }

    public static VisualSimilarityExample FromImagePath(string imagePath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(imagePath);
        return new VisualSimilarityExample { ImagePath = imagePath };
    }

    public static VisualSimilarityExample FromMediaTimestamp(string mediaPath, double timeSeconds)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(mediaPath);
        return new VisualSimilarityExample { MediaPath = mediaPath, TimeSeconds = Math.Max(0.0, timeSeconds) };
    }
}

/// <summary>Tuning and caching options for query-by-example visual similarity detection.</summary>
public sealed record VisualSimilarityOptions
{
    public const double DefaultSiglipMinScore = 0.73;
    public const double DefaultFallbackMinScore = 0.76;
    public const double DefaultSampleFps = 2.0;
    public const double DefaultMergeGapSeconds = 1.5;

    /// <summary>
    /// Minimum normalized similarity score in [0..1]. When null, uses backend default
    /// (<see cref="DefaultSiglipMinScore"/> for SigLIP 2, <see cref="DefaultFallbackMinScore"/> for fallback).
    /// </summary>
    public double? MinScore { get; init; }

    /// <summary>Sampling rate in frames per second (clamped to 0.1..10.0; default 2.0).</summary>
    public double SampleFps { get; init; } = DefaultSampleFps;

    /// <summary>Optional cap on returned ranges (keeps highest-scoring ranges, then orders chronologically).</summary>
    public int? MaxResults { get; init; }

    /// <summary>Maximum time gap in seconds between matching samples merged into one contiguous range.</summary>
    public double MergeGapSeconds { get; init; } = DefaultMergeGapSeconds;

    /// <summary>Optional start offset in seconds within each target video.</summary>
    public double StartSeconds { get; init; } = 0.0;

    /// <summary>Optional window duration in seconds within each target video (null = full duration).</summary>
    public double? DurationSeconds { get; init; }

    /// <summary>
    /// Enables the perceptual-hash fast first pass to deduplicate static frames and shortlist
    /// candidates on long VODs before running SigLIP 2 inference.
    /// </summary>
    public bool UsePerceptualHashPrefilter { get; init; } = true;

    /// <summary>Bypasses cached hashes/embeddings and recomputes from source media.</summary>
    public bool ForceRecompute { get; init; }

    /// <summary>Cache scope namespace under <see cref="VisualSearchCache.RootDirectory"/>.</summary>
    public string CacheScope { get; init; } = "moments-visual-similarity";

    /// <summary>Optional explicit SigLIP 2 ONNX path override; null resolves via <see cref="SiglipModelStore"/>.</summary>
    public string? ModelPath { get; init; }
}

/// <summary>
/// A contiguous scored range of frames matching the example query.
/// Maps 1:1 to <c>Temno.Media.Analysis.DetectedMoment</c> (<c>Kind = VisualMatch</c>, <c>SubKind = "visual_match"</c>).
/// </summary>
public sealed record VisualSimilarityMatch(
    string MediaRef,
    double StartSeconds,
    double EndSeconds,
    double PeakSeconds,
    double Score,
    double PerceptualScore,
    double? EmbeddingScore = null,
    int SampleCount = 1,
    string? Label = null);

/// <summary>Result payload for a query-by-example visual similarity pass.</summary>
public sealed record VisualSimilarityResult(
    string Backend,
    string ModelId,
    string DetectorVersion,
    bool FromCache,
    IReadOnlyList<VisualSimilarityMatch> Matches,
    int SampledFrames,
    int PrefilteredCandidates,
    int EmbeddedFrames,
    long ElapsedMs,
    string? Notes = null);

/// <summary>
/// D-3 query-by-example visual match detector ("find frames like this"):
/// combines a fast 64-bit perceptual hash first pass (dHash + pHash + center-ROI dHash)
/// with the on-device SigLIP 2 ONNX image tower (with automatic fallback to perceptual hash +
/// <see cref="VisualSignature"/> when no ONNX model is installed). Caches per-media frame
/// hashes and embeddings by source file fingerprint so repeated runs return from cache.
/// </summary>
public sealed class VisualSimilarityDetector : IDisposable
{
    public const string DetectorVersion = "visual-similarity-v1";
    private const string FallbackModelId = "perceptual-hash-v1";
    private const int CacheVersion = 2;

    // Below this frame count (e.g. <= 2 minutes at 2 fps), SigLIP evaluates all non-duplicate
    // frames directly so nothing can be dropped by a coarse hash filter. Above it, perceptual
    // hashing shortlists the top candidates plus any high-hash matches and temporal neighbors.
    private const int FullEmbedFrameBudget = 240;
    private const double LongVodKeepFraction = 0.45;
    private const double HighPerceptualKeepFloor = 0.70;
    private const int NearDuplicateMaxHamming = 2;

    private static readonly JsonSerializerOptions CacheJsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = false,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    private readonly IFrameSource _frameSource;
    private readonly bool _useStreamingFfmpeg;
    private readonly VisualSearchCache _cache;
    private readonly IMediaProbe _probe;
    private readonly ISemanticVisualEmbedder? _injectedEmbedder;
    private readonly object _embedderLock = new();
    private OnnxSiglipEmbedder? _ownedEmbedder;
    private string? _ownedEmbedderPath;
    private bool _disposed;

    public VisualSimilarityDetector(
        IFrameSource? frameSource = null,
        VisualSearchCache? cache = null,
        ISemanticVisualEmbedder? embedder = null,
        IMediaProbe? probe = null)
    {
        _probe = probe ?? new FfmpegMediaProbe();
        _frameSource = frameSource ?? new FfmpegFrameSource(_probe);
        _useStreamingFfmpeg = frameSource is null or FfmpegFrameSource;
        _cache = cache ?? new VisualSearchCache();
        _injectedEmbedder = embedder;
    }

    public async Task<VisualSimilarityResult> FindSimilarFramesAsync(
        string mediaPath,
        VisualSimilarityExample example,
        string? mediaRef = null,
        VisualSimilarityOptions? options = null,
        IProgress<double>? progress = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(mediaPath);
        ArgumentNullException.ThrowIfNull(example);

        var assetRef = string.IsNullOrWhiteSpace(mediaRef) ? Path.GetFileName(mediaPath) : mediaRef;
        var clipType = IsStillImagePath(mediaPath) ? ClipType.image : ClipType.video;
        var duration = 0.0;
        if (clipType == ClipType.video && File.Exists(mediaPath))
        {
            try
            {
                var info = await _probe.ProbeAsync(mediaPath, cancellationToken).ConfigureAwait(false);
                duration = Math.Max(0.0, info.DurationSeconds);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // Non-video or test stub path; handled during sampling.
            }
        }

        var asset = new VisualSearchAsset(assetRef, Path.GetFileName(mediaPath), clipType, mediaPath, duration);
        return await FindSimilarFramesAsync([asset], example, options, progress, cancellationToken).ConfigureAwait(false);
    }

    public async Task<VisualSimilarityResult> FindSimilarFramesAsync(
        IReadOnlyList<VisualSearchAsset> assets,
        VisualSimilarityExample example,
        VisualSimilarityOptions? options = null,
        IProgress<double>? progress = null,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(assets);
        ArgumentNullException.ThrowIfNull(example);
        cancellationToken.ThrowIfCancellationRequested();

        var sw = Stopwatch.StartNew();
        var opts = options ?? new VisualSimilarityOptions();
        var sampleFps = Math.Clamp(opts.SampleFps > 0 ? opts.SampleFps : VisualSimilarityOptions.DefaultSampleFps, 0.1, 10.0);
        var mergeGap = Math.Max(0.0, opts.MergeGapSeconds);
        var embedder = ResolvePixelEmbedder(opts.ModelPath);
        var useSiglip = embedder is not null && embedder.Status == SemanticEmbedderStatus.Ready && embedder.EncodesPixels;
        var backend = useSiglip ? VisualSimilarityBackends.Siglip2 : VisualSimilarityBackends.PerceptualHashFallback;
        var modelId = useSiglip ? embedder!.ModelId : FallbackModelId;
        var minScore = Math.Clamp(
            opts.MinScore ?? (useSiglip ? VisualSimilarityOptions.DefaultSiglipMinScore : VisualSimilarityOptions.DefaultFallbackMinScore),
            0.0,
            1.0);

        var (exampleFrame, ownsExampleFrame) = await LoadExampleFrameAsync(example, cancellationToken).ConfigureAwait(false);
        try
        {
            var exampleFeatures = ExtractExampleFeatures(exampleFrame, useSiglip ? embedder : null);
            if (useSiglip && exampleFeatures.Embedding is null)
            {
                // Example frame could not produce an embedding; degrade honestly to perceptual fallback.
                useSiglip = false;
                backend = VisualSimilarityBackends.PerceptualHashFallback;
                modelId = FallbackModelId;
                minScore = Math.Clamp(opts.MinScore ?? VisualSimilarityOptions.DefaultFallbackMinScore, 0.0, 1.0);
            }

            var visualAssets = assets.Where(a => a.IsVisual && !string.IsNullOrWhiteSpace(a.SourcePath) && File.Exists(a.SourcePath)).ToList();
            if (visualAssets.Count == 0)
            {
                progress?.Report(1.0);
                sw.Stop();
                return new VisualSimilarityResult(
                    backend,
                    modelId,
                    DetectorVersion,
                    FromCache: false,
                    Matches: [],
                    SampledFrames: 0,
                    PrefilteredCandidates: 0,
                    EmbeddedFrames: 0,
                    ElapsedMs: sw.ElapsedMilliseconds,
                    Notes: "No readable local visual media was provided.");
            }

            var allMatches = new List<VisualSimilarityMatch>();
            var totalSampled = 0;
            var totalPrefiltered = 0;
            var totalEmbedded = 0;
            var allFromCache = true;
            var assetIndex = 0;

            foreach (var asset in visualAssets)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var baseProgress = (double)assetIndex / visualAssets.Count;
                var spanProgress = 1.0 / visualAssets.Count;
                IProgress<double>? subProgress = progress is null
                    ? null
                    : new Progress<double>(p => progress.Report(Math.Clamp(baseProgress + Math.Clamp(p, 0.0, 1.0) * spanProgress, 0.0, 1.0)));

                var assetResult = await AnalyzeAssetAsync(
                    asset,
                    exampleFeatures,
                    useSiglip ? embedder : null,
                    modelId,
                    sampleFps,
                    minScore,
                    mergeGap,
                    opts,
                    subProgress,
                    cancellationToken).ConfigureAwait(false);

                allMatches.AddRange(assetResult.Matches);
                totalSampled += assetResult.SampledFrames;
                totalPrefiltered += assetResult.PrefilteredCandidates;
                totalEmbedded += assetResult.EmbeddedFrames;
                allFromCache &= assetResult.FromCache;
                assetIndex++;
            }

            var finalized = FinalizeMatches(allMatches, opts.MaxResults);
            progress?.Report(1.0);
            sw.Stop();

            var notes = useSiglip
                ? $"Matched using SigLIP 2 ONNX ({modelId}) with perceptual-hash first pass."
                : "SigLIP 2 ONNX model not installed; matched using perceptual hash + VisualSignature fallback.";
            return new VisualSimilarityResult(
                backend,
                modelId,
                DetectorVersion,
                allFromCache,
                finalized,
                totalSampled,
                totalPrefiltered,
                totalEmbedded,
                sw.ElapsedMilliseconds,
                notes);
        }
        finally
        {
            if (ownsExampleFrame)
                exampleFrame.Dispose();
        }
    }

    /// <summary>
    /// Pure in-memory query-by-example evaluation over already-decoded timestamped frames
    /// (deterministic, zero disk I/O; ideal for unit tests and pre-decoded pipelines).
    /// </summary>
    public VisualSimilarityResult FindSimilarInFrames(
        string mediaRef,
        IReadOnlyList<(double TimestampSeconds, VideoFrame Frame)> frames,
        VideoFrame exampleFrame,
        VisualSimilarityOptions? options = null,
        IProgress<double>? progress = null,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(frames);
        ArgumentNullException.ThrowIfNull(exampleFrame);
        cancellationToken.ThrowIfCancellationRequested();

        var sw = Stopwatch.StartNew();
        var opts = options ?? new VisualSimilarityOptions();
        var sampleFps = Math.Clamp(opts.SampleFps > 0 ? opts.SampleFps : VisualSimilarityOptions.DefaultSampleFps, 0.1, 10.0);
        var mergeGap = Math.Max(0.0, opts.MergeGapSeconds);
        var embedder = ResolvePixelEmbedder(opts.ModelPath);
        var useSiglip = embedder is not null && embedder.Status == SemanticEmbedderStatus.Ready && embedder.EncodesPixels;
        var backend = useSiglip ? VisualSimilarityBackends.Siglip2 : VisualSimilarityBackends.PerceptualHashFallback;
        var modelId = useSiglip ? embedder!.ModelId : FallbackModelId;
        var minScore = Math.Clamp(
            opts.MinScore ?? (useSiglip ? VisualSimilarityOptions.DefaultSiglipMinScore : VisualSimilarityOptions.DefaultFallbackMinScore),
            0.0,
            1.0);

        var exampleFeatures = ExtractExampleFeatures(exampleFrame, useSiglip ? embedder : null);
        if (useSiglip && exampleFeatures.Embedding is null)
        {
            useSiglip = false;
            backend = VisualSimilarityBackends.PerceptualHashFallback;
            modelId = FallbackModelId;
            minScore = Math.Clamp(opts.MinScore ?? VisualSimilarityOptions.DefaultFallbackMinScore, 0.0, 1.0);
        }

        if (frames.Count == 0)
        {
            progress?.Report(1.0);
            sw.Stop();
            return new VisualSimilarityResult(backend, modelId, DetectorVersion, false, [], 0, 0, 0, sw.ElapsedMilliseconds);
        }

        // Pass 1: perceptual hash + VisualSignature for every frame.
        var entries = new List<WorkingFrame>(frames.Count);
        for (var i = 0; i < frames.Count; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var (ts, frame) = frames[i];
            var hash = PerceptualHash.Compute(frame);
            var sig = VisualSignature.FromFrame(frame);
            var pScore = PerceptualHash.CombinedSimilarity(hash, exampleFeatures.Hash);
            entries.Add(new WorkingFrame(ts, hash, sig, pScore, Embedding: null, SpatialGrid: null));
        }

        progress?.Report(0.35);

        // Pass 2: select candidates + run SigLIP 2 when available.
        var candidateIndices = SelectCandidates(entries, opts.UsePerceptualHashPrefilter, useSiglip);
        var embeddedCount = 0;

        if (useSiglip && candidateIndices.Count > 0)
        {
            var toEncodeIndices = new List<int>(candidateIndices.Count);
            var toEncodeFrames = new List<VideoFrame>(candidateIndices.Count);
            var dedupSource = new Dictionary<int, int>();

            int? lastEncodedIdx = null;
            foreach (var idx in candidateIndices)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (opts.UsePerceptualHashPrefilter
                    && lastEncodedIdx is int prev
                    && IsNearDuplicate(entries[prev].Hash, entries[idx].Hash))
                {
                    dedupSource[idx] = prev;
                    continue;
                }

                toEncodeIndices.Add(idx);
                toEncodeFrames.Add(frames[idx].Frame);
                lastEncodedIdx = idx;
            }

            var batchEmbeddings = EncodeFramesWithEmbedder(embedder!, toEncodeFrames, cancellationToken);
            for (var i = 0; i < toEncodeIndices.Count; i++)
            {
                var dense = batchEmbeddings[i];
                if (dense is not null)
                {
                    entries[toEncodeIndices[i]] = entries[toEncodeIndices[i]] with
                    {
                        Embedding = dense.GlobalEmbedding,
                        SpatialGrid = dense.Center6x6,
                    };
                    embeddedCount++;
                }
            }

            foreach (var (dupIdx, srcIdx) in dedupSource)
            {
                if (entries[srcIdx].Embedding is { } shared)
                {
                    entries[dupIdx] = entries[dupIdx] with
                    {
                        Embedding = shared,
                        SpatialGrid = entries[srcIdx].SpatialGrid,
                    };
                }
            }
        }

        progress?.Report(0.85);

        var matches = ScoreAndGroup(
            string.IsNullOrWhiteSpace(mediaRef) ? "media" : mediaRef,
            entries,
            exampleFeatures,
            useSiglip,
            minScore,
            mergeGap,
            1.0 / sampleFps);

        var finalized = FinalizeMatches(matches, opts.MaxResults);
        progress?.Report(1.0);
        sw.Stop();

        return new VisualSimilarityResult(
            backend,
            modelId,
            DetectorVersion,
            FromCache: false,
            finalized,
            SampledFrames: frames.Count,
            PrefilteredCandidates: candidateIndices.Count,
            EmbeddedFrames: embeddedCount,
            ElapsedMs: sw.ElapsedMilliseconds);
    }

    public void Dispose()
    {
        lock (_embedderLock)
        {
            if (_disposed) return;
            _disposed = true;
            _ownedEmbedder?.Dispose();
            _ownedEmbedder = null;
            _ownedEmbedderPath = null;
        }
    }

    private async Task<AssetAnalysisOutcome> AnalyzeAssetAsync(
        VisualSearchAsset asset,
        ExampleFeatures example,
        ISemanticVisualEmbedder? embedder,
        string modelId,
        double sampleFps,
        double minScore,
        double mergeGapSeconds,
        VisualSimilarityOptions opts,
        IProgress<double>? progress,
        CancellationToken cancellationToken)
    {
        var sourcePath = asset.SourcePath!;
        var fingerprint = VisualSourceFingerprint.FromFile(sourcePath);
        var durationSeconds = asset.DurationSeconds;
        if (asset.Type == ClipType.video && durationSeconds <= 0)
        {
            try
            {
                var probed = await _probe.ProbeAsync(sourcePath, cancellationToken).ConfigureAwait(false);
                durationSeconds = Math.Max(0.0, probed.DurationSeconds);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                durationSeconds = 0.0;
            }
        }

        var startSeconds = Math.Max(0.0, opts.StartSeconds);
        var windowDuration = opts.DurationSeconds is { } d && d > 0
            ? (durationSeconds > 0 ? Math.Min(d, Math.Max(0.0, durationSeconds - startSeconds)) : d)
            : (durationSeconds > 0 ? Math.Max(0.0, durationSeconds - startSeconds) : (double?)null);

        var cachePath = GetSimilarityCachePath(opts.CacheScope, modelId, fingerprint, sampleFps, startSeconds, windowDuration);
        var cached = !opts.ForceRecompute ? TryLoadAssetCache(cachePath, fingerprint, modelId, sampleFps, startSeconds, windowDuration) : null;
        var useSiglip = embedder is not null;

        List<CachedSimilarityFrame> cachedFrames;
        var decodedAnyFrame = false;
        var embeddedNow = 0;

        if (cached is not null && cached.Frames.Count > 0)
        {
            cachedFrames = cached.Frames;
            progress?.Report(0.40);
        }
        else
        {
            // Cold run: sample frames once, compute perceptual hashes + signatures, and optionally batch-encode.
            var sampled = await SampleFramesAsync(
                asset,
                sourcePath,
                durationSeconds,
                sampleFps,
                startSeconds,
                windowDuration,
                progress,
                cancellationToken).ConfigureAwait(false);
            decodedAnyFrame = true;

            cachedFrames = new List<CachedSimilarityFrame>(sampled.Count);
            try
            {
                // First compute perceptual hashes + signatures for every sampled frame.
                var working = new List<WorkingFrame>(sampled.Count);
                for (var i = 0; i < sampled.Count; i++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var (ts, frame) = sampled[i];
                    var hash = PerceptualHash.Compute(frame);
                    var sig = VisualSignature.FromFrame(frame);
                    var pScore = PerceptualHash.CombinedSimilarity(hash, example.Hash);
                    working.Add(new WorkingFrame(ts, hash, sig, pScore, null, null));
                }

                // Select candidates for SigLIP 2 encoding while frames are already in memory (no second decode!).
                var candidateSet = SelectCandidates(working, opts.UsePerceptualHashPrefilter, useSiglip);
                if (useSiglip && candidateSet.Count > 0)
                {
                    var toEncodeIndices = new List<int>(candidateSet.Count);
                    var toEncodeFrames = new List<VideoFrame>(candidateSet.Count);
                    var dedupSource = new Dictionary<int, int>();

                    int? lastEncodedIdx = null;
                    foreach (var idx in candidateSet)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        if (opts.UsePerceptualHashPrefilter
                            && lastEncodedIdx is int prev
                            && IsNearDuplicate(working[prev].Hash, working[idx].Hash))
                        {
                            dedupSource[idx] = prev;
                            continue;
                        }

                        toEncodeIndices.Add(idx);
                        toEncodeFrames.Add(sampled[idx].Frame);
                        lastEncodedIdx = idx;
                    }

                    var batchEmbeddings = EncodeFramesWithEmbedder(embedder!, toEncodeFrames, cancellationToken);
                    for (var i = 0; i < toEncodeIndices.Count; i++)
                    {
                        if (batchEmbeddings[i] is { } dense)
                        {
                            working[toEncodeIndices[i]] = working[toEncodeIndices[i]] with
                            {
                                Embedding = dense.GlobalEmbedding,
                                SpatialGrid = dense.Center6x6,
                            };
                            embeddedNow++;
                        }
                    }

                    foreach (var (dupIdx, srcIdx) in dedupSource)
                    {
                        if (working[srcIdx].Embedding is { } shared)
                        {
                            working[dupIdx] = working[dupIdx] with
                            {
                                Embedding = shared,
                                SpatialGrid = working[srcIdx].SpatialGrid,
                            };
                        }
                    }
                }

                for (var i = 0; i < working.Count; i++)
                {
                    var item = working[i];
                    cachedFrames.Add(new CachedSimilarityFrame
                    {
                        TimestampSeconds = item.TimestampSeconds,
                        DHash = item.Hash.DHash,
                        PHash = item.Hash.PHash,
                        CenterDHash = item.Hash.CenterDHash,
                        Signature = item.Signature,
                        EmbeddingBase64 = EncodeFloatArrayBase64(item.Embedding),
                        SpatialGridBase64 = EncodeSpatialGridBase64(item.SpatialGrid),
                    });
                }
            }
            finally
            {
                foreach (var (_, frame) in sampled)
                    frame.Dispose();
            }

            TrySaveAssetCache(cachePath, new SimilarityAssetCacheEntry
            {
                Version = CacheVersion,
                ModelId = modelId,
                Fingerprint = fingerprint,
                SampleFps = sampleFps,
                StartSeconds = startSeconds,
                DurationSeconds = windowDuration,
                Frames = cachedFrames,
            });
            progress?.Report(0.85);
        }

        // Convert cached entries into WorkingFrame list and check if any shortlisted candidate lacks a cached embedding
        // (e.g. a second query with a different example frame on a long VOD where only subset A was previously embedded).
        var entries = new List<WorkingFrame>(cachedFrames.Count);
        for (var i = 0; i < cachedFrames.Count; i++)
        {
            var cf = cachedFrames[i];
            var hash = new PerceptualFrameHash(cf.DHash, cf.PHash, cf.CenterDHash);
            var sig = cf.Signature ?? new VisualSignature();
            var pScore = PerceptualHash.CombinedSimilarity(hash, example.Hash);
            var emb = useSiglip ? DecodeFloatArrayBase64(cf.EmbeddingBase64) : null;
            var grid = useSiglip ? DecodeSpatialGridBase64(cf.SpatialGridBase64) : null;
            entries.Add(new WorkingFrame(cf.TimestampSeconds, hash, sig, pScore, emb, grid));
        }

        var candidates = SelectCandidates(entries, opts.UsePerceptualHashPrefilter, useSiglip);
        var cacheUpdated = false;
        var wantsDense = example.SpatialGrid is not null;

        if (useSiglip && !decodedAnyFrame && candidates.Count > 0)
        {
            var missingIndices = new List<int>();
            var dedupFromCachedOrBatch = new Dictionary<int, int>();
            int? lastRepresentative = null;

            foreach (var idx in candidates)
            {
                var hasRequired = entries[idx].Embedding is not null
                    && (!wantsDense || entries[idx].SpatialGrid is not null);
                if (hasRequired)
                {
                    lastRepresentative = idx;
                    continue;
                }

                if (opts.UsePerceptualHashPrefilter
                    && lastRepresentative is int prev
                    && IsNearDuplicate(entries[prev].Hash, entries[idx].Hash))
                {
                    dedupFromCachedOrBatch[idx] = prev;
                    continue;
                }

                missingIndices.Add(idx);
                lastRepresentative = idx;
            }

            if (missingIndices.Count > 0)
            {
                var decodedMissing = new List<VideoFrame>(missingIndices.Count);
                try
                {
                    foreach (var idx in missingIndices)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        var frame = await _frameSource.GetFrameAsync(sourcePath, entries[idx].TimestampSeconds, cancellationToken)
                            .ConfigureAwait(false);
                        decodedMissing.Add(frame);
                    }

                    var newEmbeddings = EncodeFramesWithEmbedder(embedder!, decodedMissing, cancellationToken);
                    for (var i = 0; i < missingIndices.Count; i++)
                    {
                        var idx = missingIndices[i];
                        if (newEmbeddings[i] is { } dense)
                        {
                            entries[idx] = entries[idx] with
                            {
                                Embedding = dense.GlobalEmbedding,
                                SpatialGrid = dense.Center6x6,
                            };
                            cachedFrames[idx].EmbeddingBase64 = EncodeFloatArrayBase64(dense.GlobalEmbedding);
                            cachedFrames[idx].SpatialGridBase64 = EncodeSpatialGridBase64(dense.Center6x6);
                            embeddedNow++;
                            cacheUpdated = true;
                        }
                    }
                }
                finally
                {
                    foreach (var f in decodedMissing)
                        f.Dispose();
                }
            }

            foreach (var (dupIdx, srcIdx) in dedupFromCachedOrBatch)
            {
                if (entries[srcIdx].Embedding is { } shared)
                {
                    var sharedGrid = entries[srcIdx].SpatialGrid;
                    entries[dupIdx] = entries[dupIdx] with { Embedding = shared, SpatialGrid = sharedGrid };
                    if (cachedFrames[dupIdx].EmbeddingBase64 is null || (wantsDense && cachedFrames[dupIdx].SpatialGridBase64 is null))
                    {
                        cachedFrames[dupIdx].EmbeddingBase64 = EncodeFloatArrayBase64(shared);
                        cachedFrames[dupIdx].SpatialGridBase64 = EncodeSpatialGridBase64(sharedGrid);
                        cacheUpdated = true;
                    }
                }
            }

            if (cacheUpdated)
            {
                TrySaveAssetCache(cachePath, new SimilarityAssetCacheEntry
                {
                    Version = CacheVersion,
                    ModelId = modelId,
                    Fingerprint = fingerprint,
                    SampleFps = sampleFps,
                    StartSeconds = startSeconds,
                    DurationSeconds = windowDuration,
                    Frames = cachedFrames,
                });
            }
        }

        var fromCache = !decodedAnyFrame && embeddedNow == 0;
        var matches = ScoreAndGroup(
            asset.MediaRef,
            entries,
            example,
            useSiglip,
            minScore,
            mergeGapSeconds,
            1.0 / sampleFps);

        progress?.Report(1.0);
        return new AssetAnalysisOutcome(
            matches,
            fromCache,
            SampledFrames: entries.Count,
            PrefilteredCandidates: candidates.Count,
            EmbeddedFrames: embeddedNow);
    }

    private async Task<List<(double TimestampSeconds, VideoFrame Frame)>> SampleFramesAsync(
        VisualSearchAsset asset,
        string sourcePath,
        double durationSeconds,
        double sampleFps,
        double startSeconds,
        double? windowDuration,
        IProgress<double>? progress,
        CancellationToken cancellationToken)
    {
        if (asset.Type == ClipType.image || IsStillImagePath(sourcePath) || durationSeconds <= 0)
        {
            var single = await _frameSource.GetFrameAsync(sourcePath, 0.0, cancellationToken).ConfigureAwait(false);
            progress?.Report(0.5);
            return [(0.0, single)];
        }

        if (_useStreamingFfmpeg)
        {
            var streamed = await TryStreamFramesViaFfmpegAsync(
                sourcePath,
                sampleFps,
                startSeconds,
                windowDuration,
                durationSeconds,
                progress,
                cancellationToken).ConfigureAwait(false);
            if (streamed is { Count: > 0 })
                return streamed;
        }

        var effectiveEnd = windowDuration is { } w
            ? Math.Min(durationSeconds, startSeconds + w)
            : durationSeconds;
        var step = 1.0 / sampleFps;
        var timestamps = new List<double>();
        for (var t = startSeconds; t < effectiveEnd - 1e-6; t += step)
            timestamps.Add(t);
        if (timestamps.Count == 0)
            timestamps.Add(startSeconds);

        var frames = new List<(double TimestampSeconds, VideoFrame Frame)>(timestamps.Count);
        try
        {
            for (var i = 0; i < timestamps.Count; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var frame = await _frameSource.GetFrameAsync(sourcePath, timestamps[i], cancellationToken).ConfigureAwait(false);
                frames.Add((timestamps[i], frame));
                progress?.Report(0.5 * (i + 1) / timestamps.Count);
            }
        }
        catch
        {
            foreach (var (_, f) in frames)
                f.Dispose();
            throw;
        }

        return frames;
    }

    private static async Task<List<(double TimestampSeconds, VideoFrame Frame)>?> TryStreamFramesViaFfmpegAsync(
        string sourcePath,
        double sampleFps,
        double startSeconds,
        double? windowDuration,
        double totalDurationSeconds,
        IProgress<double>? progress,
        CancellationToken cancellationToken)
    {
        var ffmpegPath = FFmpegResolver.GetFFmpegPath();
        if (!File.Exists(ffmpegPath))
            return null;

        const int targetSize = SearchIndexConfig.TargetImageSize;
        var frameByteCount = targetSize * targetSize * 4;
        var fpsStr = sampleFps.ToString("0.####", CultureInfo.InvariantCulture);
        var seekArg = startSeconds > 0.001
            ? $"-ss {startSeconds.ToString("0.###", CultureInfo.InvariantCulture)} "
            : "";
        var durationArg = windowDuration is { } w && w > 0
            ? $"-t {w.ToString("0.###", CultureInfo.InvariantCulture)} "
            : "";
        var args = $"-hide_banner -loglevel error {seekArg}-i \"{sourcePath}\" {durationArg}"
            + $"-vf \"fps={fpsStr},scale={targetSize}:{targetSize}:flags=bilinear\" "
            + "-pix_fmt rgba -f rawvideo -";

        var expectedTotal = Math.Max(1, (int)Math.Ceiling((windowDuration ?? totalDurationSeconds) * sampleFps));
        var frames = new List<(double TimestampSeconds, VideoFrame Frame)>(Math.Min(expectedTotal, 4096));

        try
        {
            using var process = new Process();
            process.StartInfo.FileName = ffmpegPath;
            process.StartInfo.Arguments = args;
            process.StartInfo.UseShellExecute = false;
            process.StartInfo.RedirectStandardOutput = true;
            process.StartInfo.RedirectStandardError = true;
            process.StartInfo.CreateNoWindow = true;

            if (!process.Start())
                return null;

            using var killReg = ProcessCancellation.KillOnCancellation(process, cancellationToken);
            var stderrTask = process.StandardError.ReadToEndAsync(cancellationToken);
            var stdout = process.StandardOutput.BaseStream;

            var index = 0;
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var buffer = new byte[frameByteCount];
                var readTotal = 0;
                while (readTotal < frameByteCount)
                {
                    var n = await stdout.ReadAsync(buffer.AsMemory(readTotal, frameByteCount - readTotal), cancellationToken)
                        .ConfigureAwait(false);
                    if (n == 0)
                        break;
                    readTotal += n;
                }

                if (readTotal < frameByteCount)
                    break;

                var timestamp = startSeconds + index / sampleFps;
                frames.Add((timestamp, new VideoFrame(targetSize, targetSize, buffer, "rgba")));
                index++;
                progress?.Report(Math.Min(0.5, 0.5 * index / expectedTotal));
            }

            await process.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
            _ = await stderrTask.ConfigureAwait(false);
            if (process.ExitCode != 0 && frames.Count == 0)
                return null;

            return frames;
        }
        catch (OperationCanceledException)
        {
            foreach (var (_, f) in frames)
                f.Dispose();
            throw;
        }
        catch (Exception)
        {
            foreach (var (_, f) in frames)
                f.Dispose();
            return null;
        }
    }

    private async Task<(VideoFrame Frame, bool OwnsFrame)> LoadExampleFrameAsync(
        VisualSimilarityExample example,
        CancellationToken cancellationToken)
    {
        if (example.Frame is not null)
            return (example.Frame, false);

        if (!string.IsNullOrWhiteSpace(example.ImagePath))
        {
            var imagePath = example.ImagePath;
            if (!File.Exists(imagePath))
                throw new FileNotFoundException("Example image file was not found.", imagePath);

            try
            {
                var decoded = await _frameSource.GetFrameAsync(imagePath, 0.0, cancellationToken).ConfigureAwait(false);
                return (decoded, true);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                if (OperatingSystem.IsWindows() && TryLoadImageViaSystemDrawing(imagePath) is { } fallbackFrame)
                    return (fallbackFrame, true);
                throw;
            }
        }

        if (!string.IsNullOrWhiteSpace(example.MediaPath))
        {
            if (!File.Exists(example.MediaPath))
                throw new FileNotFoundException("Example media file was not found.", example.MediaPath);

            var decoded = await _frameSource.GetFrameAsync(
                example.MediaPath,
                Math.Max(0.0, example.TimeSeconds),
                cancellationToken).ConfigureAwait(false);
            return (decoded, true);
        }

        throw new ArgumentException(
            "VisualSimilarityExample must specify Frame, ImagePath, or MediaPath.",
            nameof(example));
    }

    [System.Diagnostics.CodeAnalysis.SuppressMessage("Interoperability", "CA1416:Validate platform compatibility", Justification = "Guarded by OperatingSystem.IsWindows().")]
    private static VideoFrame? TryLoadImageViaSystemDrawing(string imagePath)
    {
        if (!OperatingSystem.IsWindows())
            return null;

        try
        {
            using var src = new System.Drawing.Bitmap(imagePath);
            using var bgra = new System.Drawing.Bitmap(src.Width, src.Height, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
            using (var g = System.Drawing.Graphics.FromImage(bgra))
                g.DrawImage(src, 0, 0, src.Width, src.Height);

            var rect = new System.Drawing.Rectangle(0, 0, bgra.Width, bgra.Height);
            var locked = bgra.LockBits(rect, System.Drawing.Imaging.ImageLockMode.ReadOnly, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
            try
            {
                var bytes = new byte[checked(bgra.Width * bgra.Height * 4)];
                var stride = locked.Stride;
                var rowBytes = bgra.Width * 4;
                if (stride == rowBytes)
                {
                    Marshal.Copy(locked.Scan0, bytes, 0, bytes.Length);
                }
                else
                {
                    for (var y = 0; y < bgra.Height; y++)
                        Marshal.Copy(locked.Scan0 + y * stride, bytes, y * rowBytes, rowBytes);
                }

                return new VideoFrame(bgra.Width, bgra.Height, bytes, "bgra");
            }
            finally
            {
                bgra.UnlockBits(locked);
            }
        }
        catch (Exception)
        {
            return null;
        }
    }

    private ISemanticVisualEmbedder? ResolvePixelEmbedder(string? explicitModelPath)
    {
        if (_injectedEmbedder is not null && string.IsNullOrWhiteSpace(explicitModelPath))
            return _injectedEmbedder;

        var resolvedPath = !string.IsNullOrWhiteSpace(explicitModelPath)
            ? explicitModelPath.Trim()
            : SiglipModelStore.TryResolvePath();

        if (string.IsNullOrWhiteSpace(resolvedPath) || !File.Exists(resolvedPath) || !SiglipModelStore.IsOnnxFile(resolvedPath))
            return null;

        lock (_embedderLock)
        {
            if (_disposed)
                return null;
            if (_ownedEmbedder is not null
                && string.Equals(_ownedEmbedderPath, resolvedPath, StringComparison.OrdinalIgnoreCase))
            {
                return _ownedEmbedder;
            }

            _ownedEmbedder?.Dispose();
            var loaded = OnnxSiglipEmbedder.Load(resolvedPath);
            if (loaded.Status == SemanticEmbedderStatus.Ready && loaded.EncodesPixels)
            {
                _ownedEmbedder = loaded;
                _ownedEmbedderPath = resolvedPath;
                return loaded;
            }

            loaded.Dispose();
            _ownedEmbedder = null;
            _ownedEmbedderPath = null;
            return null;
        }
    }

    private static ExampleFeatures ExtractExampleFeatures(VideoFrame exampleFrame, ISemanticVisualEmbedder? embedder)
    {
        var hash = PerceptualHash.Compute(exampleFrame);
        var signature = VisualSignature.FromFrame(exampleFrame);
        if (embedder is OnnxSiglipEmbedder { EncodesPixels: true } onnx)
        {
            var dense = onnx.EncodeFrameDense(exampleFrame);
            return new ExampleFeatures(hash, signature, dense?.GlobalEmbedding, dense?.Center6x6);
        }

        var embedding = embedder is not null && embedder.EncodesPixels
            ? embedder.EncodeFrame(exampleFrame)
            : null;
        return new ExampleFeatures(hash, signature, embedding, SpatialGrid: null);
    }

    private static List<int> SelectCandidates(
        IReadOnlyList<WorkingFrame> entries,
        bool usePrefilter,
        bool useSiglip)
    {
        var all = new List<int>(entries.Count);
        if (!useSiglip || !usePrefilter || entries.Count <= FullEmbedFrameBudget)
        {
            for (var i = 0; i < entries.Count; i++)
                all.Add(i);
            return all;
        }

        // Long VOD fast first pass: keep frames in the top percentile OR above the high-similarity
        // floor (so videos with many matching scenes never clip), plus +/-1 temporal neighbors.
        var targetCount = Math.Max(FullEmbedFrameBudget, (int)Math.Ceiling(entries.Count * LongVodKeepFraction));
        var ranked = entries
            .Select((e, idx) => (idx, e.PerceptualScore))
            .OrderByDescending(x => x.PerceptualScore)
            .ToList();

        var cutoffScore = ranked[Math.Min(targetCount - 1, ranked.Count - 1)].PerceptualScore;

        var keep = new bool[entries.Count];
        for (var i = 0; i < entries.Count; i++)
        {
            if (entries[i].PerceptualScore >= cutoffScore || entries[i].PerceptualScore >= HighPerceptualKeepFloor)
            {
                keep[i] = true;
                if (i > 0) keep[i - 1] = true;
                if (i + 1 < entries.Count) keep[i + 1] = true;
            }
        }

        for (var i = 0; i < entries.Count; i++)
        {
            if (keep[i])
                all.Add(i);
        }

        return all;
    }

    private static bool IsNearDuplicate(PerceptualFrameHash a, PerceptualFrameHash b)
        => PerceptualHash.HammingDistance(a.DHash, b.DHash) <= NearDuplicateMaxHamming
            && PerceptualHash.HammingDistance(a.CenterDHash, b.CenterDHash) <= NearDuplicateMaxHamming;

    private static SiglipDenseFrameEmbedding?[] EncodeFramesWithEmbedder(
        ISemanticVisualEmbedder embedder,
        IReadOnlyList<VideoFrame> frames,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (embedder is OnnxSiglipEmbedder onnx)
            return onnx.EncodeFramesDense(frames, cancellationToken);

        var output = new SiglipDenseFrameEmbedding?[frames.Count];
        for (var i = 0; i < frames.Count; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (embedder.EncodeFrame(frames[i]) is { } vec)
                output[i] = new SiglipDenseFrameEmbedding(vec);
        }

        return output;
    }

    private static List<VisualSimilarityMatch> ScoreAndGroup(
        string mediaRef,
        IReadOnlyList<WorkingFrame> entries,
        ExampleFeatures example,
        bool useSiglip,
        double minScore,
        double mergeGapSeconds,
        double sampleStepSeconds)
    {
        var hits = new List<ScoredSample>();
        var exampleFlat = example.Signature.LuminanceContrast < 0.02;

        for (var i = 0; i < entries.Count; i++)
        {
            var entry = entries[i];
            var pScore = entry.PerceptualScore;
            double? embScore = null;
            double finalScore;

            if (useSiglip)
            {
                if (entry.Embedding is null || example.Embedding is null)
                    continue;

                var globalCos = Math.Clamp(SemanticConceptEmbedder.Cosine(example.Embedding, entry.Embedding), 0.0, 1.0);
                if (example.SpatialGrid is not null && entry.SpatialGrid is not null)
                {
                    // Combine SigLIP 2 global semantics with dense spatial patch alignment (3x3 pooled +
                    // 6x6 fine grid) from last_hidden_state. This preserves full-frame scene matching
                    // while separating recurring central overlays/banners (e.g. K.O. screens) across
                    // completely different stages and characters.
                    var c3Cos = Math.Clamp(QuantizedSpatialGrid.MeanPooled3x3Cosine(example.SpatialGrid, entry.SpatialGrid), 0.0, 1.0);
                    var c6Cos = Math.Clamp(QuantizedSpatialGrid.MeanCellCosine(example.SpatialGrid, entry.SpatialGrid), 0.0, 1.0);
                    finalScore = Math.Clamp(
                        0.10 * globalCos
                        + 0.45 * Math.Pow(c3Cos, 0.60)
                        + 0.45 * Math.Pow(c6Cos, 0.45),
                        0.0,
                        1.0);
                    embScore = finalScore;
                }
                else
                {
                    embScore = globalCos;
                    finalScore = globalCos;
                }
            }
            else
            {
                var sigDist = entry.Signature.DistanceTo(example.Signature);
                var sigSim = Math.Clamp(1.0 - sigDist * 1.4, 0.0, 1.0);
                var candidateFlat = entry.Signature.LuminanceContrast < 0.02;
                // Flat/solid frames produce all-zero gradient hashes; lean on VisualSignature there.
                finalScore = (exampleFlat || candidateFlat)
                    ? 0.20 * pScore + 0.80 * sigSim
                    : 0.78 * pScore + 0.22 * sigSim;
            }

            if (finalScore >= minScore)
                hits.Add(new ScoredSample(entry.TimestampSeconds, finalScore, pScore, embScore));
        }

        if (hits.Count == 0)
            return [];

        hits.Sort(static (a, b) => a.TimestampSeconds.CompareTo(b.TimestampSeconds));
        var effectiveMergeGap = Math.Max(mergeGapSeconds, sampleStepSeconds * 1.25);

        var grouped = new List<VisualSimilarityMatch>();
        var start = hits[0].TimestampSeconds;
        var end = hits[0].TimestampSeconds;
        var peak = hits[0];
        var count = 1;

        for (var i = 1; i < hits.Count; i++)
        {
            var current = hits[i];
            if (current.TimestampSeconds - end <= effectiveMergeGap)
            {
                end = current.TimestampSeconds;
                count++;
                if (current.Score > peak.Score)
                    peak = current;
            }
            else
            {
                grouped.Add(CreateMatch(mediaRef, start, end, peak, count));
                start = current.TimestampSeconds;
                end = current.TimestampSeconds;
                peak = current;
                count = 1;
            }
        }

        grouped.Add(CreateMatch(mediaRef, start, end, peak, count));
        return grouped;
    }

    private static VisualSimilarityMatch CreateMatch(
        string mediaRef,
        double startSeconds,
        double endSeconds,
        ScoredSample peak,
        int sampleCount)
        => new(
            MediaRef: mediaRef,
            StartSeconds: Math.Round(startSeconds, 3),
            EndSeconds: Math.Round(endSeconds, 3),
            PeakSeconds: Math.Round(peak.TimestampSeconds, 3),
            Score: Math.Round(Math.Clamp(peak.Score, 0.0, 1.0), 4),
            PerceptualScore: Math.Round(Math.Clamp(peak.PerceptualScore, 0.0, 1.0), 4),
            EmbeddingScore: peak.EmbeddingScore is { } e ? Math.Round(Math.Clamp(e, 0.0, 1.0), 4) : null,
            SampleCount: sampleCount,
            Label: "Visual match");

    private static IReadOnlyList<VisualSimilarityMatch> FinalizeMatches(
        List<VisualSimilarityMatch> matches,
        int? maxResults)
    {
        IEnumerable<VisualSimilarityMatch> seq = matches;
        if (maxResults is > 0 && matches.Count > maxResults.Value)
        {
            seq = matches
                .OrderByDescending(m => m.Score)
                .ThenBy(m => m.MediaRef, StringComparer.Ordinal)
                .ThenBy(m => m.StartSeconds)
                .Take(maxResults.Value);
        }

        return seq
            .OrderBy(m => m.MediaRef, StringComparer.Ordinal)
            .ThenBy(m => m.StartSeconds)
            .ThenByDescending(m => m.Score)
            .ToList();
    }

    private string GetSimilarityCachePath(
        string cacheScope,
        string modelId,
        VisualSourceFingerprint fingerprint,
        double sampleFps,
        double startSeconds,
        double? windowDuration)
    {
        var keyMaterial = string.Create(
            CultureInfo.InvariantCulture,
            $"{cacheScope}|{modelId}|{fingerprint.PathIdentity}|{fingerprint.ContentHash}|{sampleFps:F4}|{startSeconds:F3}|{(windowDuration.HasValue ? windowDuration.Value.ToString("F3", CultureInfo.InvariantCulture) : "full")}");
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(keyMaterial)));
        var safeModel = SanitizeKey(modelId);
        return Path.Combine(_cache.RootDirectory, $"visual-sim-v{CacheVersion}-{safeModel}-{hash}.json");
    }

    private static SimilarityAssetCacheEntry? TryLoadAssetCache(
        string path,
        VisualSourceFingerprint fingerprint,
        string modelId,
        double sampleFps,
        double startSeconds,
        double? windowDuration)
    {
        if (!File.Exists(path))
            return null;

        try
        {
            var entry = JsonSerializer.Deserialize<SimilarityAssetCacheEntry>(File.ReadAllText(path), CacheJsonOptions);
            if (entry is null || entry.Version != CacheVersion)
                return null;
            if (!string.Equals(entry.ModelId, modelId, StringComparison.Ordinal))
                return null;
            if (entry.Fingerprint is null || !entry.Fingerprint.Matches(fingerprint))
                return null;
            if (Math.Abs(entry.SampleFps - sampleFps) > 1e-4)
                return null;
            if (Math.Abs(entry.StartSeconds - startSeconds) > 1e-3)
                return null;
            if (entry.DurationSeconds.HasValue != windowDuration.HasValue
                || (windowDuration.HasValue && Math.Abs(entry.DurationSeconds!.Value - windowDuration.Value) > 1e-3))
                return null;

            entry.Frames ??= [];
            return entry;
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private void TrySaveAssetCache(string path, SimilarityAssetCacheEntry entry)
    {
        var tempPath = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            Directory.CreateDirectory(_cache.RootDirectory);
            File.WriteAllText(tempPath, JsonSerializer.Serialize(entry, CacheJsonOptions));
            File.Move(tempPath, path, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Best-effort cache write; detection result still returns cleanly.
        }
        finally
        {
            if (File.Exists(tempPath))
            {
                try { File.Delete(tempPath); } catch { /* ignore */ }
            }
        }
    }

    private static string? EncodeFloatArrayBase64(float[]? values)
    {
        if (values is null || values.Length == 0)
            return null;
        return Convert.ToBase64String(MemoryMarshal.AsBytes(values.AsSpan()));
    }

    private static float[]? DecodeFloatArrayBase64(string? base64)
    {
        if (string.IsNullOrWhiteSpace(base64))
            return null;

        try
        {
            var bytes = Convert.FromBase64String(base64);
            if (bytes.Length == 0 || (bytes.Length % sizeof(float)) != 0)
                return null;
            var floats = new float[bytes.Length / sizeof(float)];
            MemoryMarshal.Cast<byte, float>(bytes).CopyTo(floats);
            return floats;
        }
        catch (FormatException)
        {
            return null;
        }
    }

    private static string? EncodeSpatialGridBase64(QuantizedSpatialGrid? grid)
        => grid is null ? null : Convert.ToBase64String(grid.ToBytes());

    private static QuantizedSpatialGrid? DecodeSpatialGridBase64(string? base64)
    {
        if (string.IsNullOrWhiteSpace(base64))
            return null;

        try
        {
            return QuantizedSpatialGrid.FromBytes(Convert.FromBase64String(base64));
        }
        catch (FormatException)
        {
            return null;
        }
    }

    private static bool IsStillImagePath(string path)
    {
        var ext = Path.GetExtension(path);
        return ext.Equals(".png", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".jpg", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".jpeg", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".bmp", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".webp", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".tif", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".tiff", StringComparison.OrdinalIgnoreCase);
    }

    private static string SanitizeKey(string value)
    {
        var chars = value.Trim().ToCharArray();
        for (var i = 0; i < chars.Length; i++)
        {
            if (!char.IsAsciiLetterOrDigit(chars[i]) && chars[i] is not '-' and not '_')
                chars[i] = '-';
        }

        var key = new string(chars).Trim('-');
        return string.IsNullOrEmpty(key) ? "model" : key;
    }

    private sealed record ExampleFeatures(
        PerceptualFrameHash Hash,
        VisualSignature Signature,
        float[]? Embedding,
        QuantizedSpatialGrid? SpatialGrid = null);

    private sealed record WorkingFrame(
        double TimestampSeconds,
        PerceptualFrameHash Hash,
        VisualSignature Signature,
        double PerceptualScore,
        float[]? Embedding,
        QuantizedSpatialGrid? SpatialGrid = null);

    private readonly record struct ScoredSample(
        double TimestampSeconds,
        double Score,
        double PerceptualScore,
        double? EmbeddingScore);

    private sealed record AssetAnalysisOutcome(
        IReadOnlyList<VisualSimilarityMatch> Matches,
        bool FromCache,
        int SampledFrames,
        int PrefilteredCandidates,
        int EmbeddedFrames);

    private sealed class SimilarityAssetCacheEntry
    {
        public int Version { get; set; } = CacheVersion;
        public string ModelId { get; set; } = "";
        public VisualSourceFingerprint Fingerprint { get; set; } = new();
        public double SampleFps { get; set; }
        public double StartSeconds { get; set; }
        public double? DurationSeconds { get; set; }
        public List<CachedSimilarityFrame> Frames { get; set; } = [];
    }

    private sealed class CachedSimilarityFrame
    {
        public double TimestampSeconds { get; set; }
        public ulong DHash { get; set; }
        public ulong PHash { get; set; }
        public ulong CenterDHash { get; set; }
        public VisualSignature? Signature { get; set; }
        public string? EmbeddingBase64 { get; set; }
        public string? SpatialGridBase64 { get; set; }
    }
}
