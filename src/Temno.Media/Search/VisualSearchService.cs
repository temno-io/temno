using System.Diagnostics;
using System.Globalization;

namespace Temno.Media.Search;

/// <summary>
/// Private local visual search: deterministic signatures + free-text Moments
/// via <see cref="ISemanticVisualEmbedder"/> ( concept embedder by default
/// ONNX SigLIP when a real pixel encoder is Ready).
/// </summary>
public sealed class VisualSearchService : IVisualSearchService, IDisposable
{
    private const int DefaultSampleFrameCount = 5;
    private const int MaxSampleFrameCount = 12;
    private const double AdaptiveShortClipThresholdSeconds = 120.0;
    private const double AdaptiveShortClipIntervalSeconds = 1.0;
    private const double AdaptiveCoverageFloorSeconds = 3.0;
    private const int AdaptiveMaxCandidateProbes = 180;
    private const double AdaptiveStaticSkipDiff = 2.0;
    private const double AdaptiveShotPromoteDiff = 12.0;
    private const int StreamDecodeWidth = 512;
    private const int StreamDecodeHeight = 288;
    private const float HeuristicRelativeCutoff = 0.55f;
    private const float HeuristicMinScore = 0.08f;
    private const float OnnxRelativeCutoff = 0.85f;
    private const float OnnxMinScore = 0.08f;
    private const double OnnxPeakMinZScore = 2.2;
    private const double OnnxWholeCorpusMedianFloor = 0.105;
    private const double OnnxWholeCorpusMaxFloor = 0.115;

    private readonly IFrameSource _frameSource;
    private readonly VisualSearchCache _cache;
    private readonly ISemanticVisualEmbedder _embedder;
    private readonly bool _hasExplicitEmbedder;
    private readonly SemaphoreSlim _searchGate = new(1, 1);
    private readonly object _similarityLock = new();
    private readonly object _lifecycleLock = new();
    private VisualSimilarityDetector? _similarityDetector;
    private int _activeOperations;
    private bool _disposeRequested;
    private bool _disposed;

    public VisualSearchService(
        IFrameSource frameSource,
        VisualSearchCache? cache = null,
        ISemanticVisualEmbedder? semanticEmbedder = null)
    {
        _frameSource = frameSource ?? throw new ArgumentNullException(nameof(frameSource));
        _cache = cache ?? new VisualSearchCache();
        _hasExplicitEmbedder = semanticEmbedder is not null;
        _embedder = semanticEmbedder ?? SearchIndexConfig.CreateDefault();
    }

    public bool UsesSemanticModel
        => _embedder.Status == SemanticEmbedderStatus.Ready
            && _embedder.EncodesPixels
            && (_embedder is not OnnxSiglipEmbedder onnx || onnx.SupportsTextEncoding);

    public string EmbedderModelId => _embedder.ModelId;
    public VisualSearchCache Cache => _cache;

    public void Dispose()
    {
        bool shouldDisposeNow;
        lock (_lifecycleLock)
        {
            if (_disposeRequested) return;
            _disposeRequested = true;
            shouldDisposeNow = _activeOperations == 0 && !_disposed;
            if (shouldDisposeNow)
                _disposed = true;
        }

        if (shouldDisposeNow)
            DisposeResourcesCore();
    }

    private bool TryEnterOperation()
    {
        lock (_lifecycleLock)
        {
            if (_disposeRequested || _disposed)
                return false;
            _activeOperations++;
            return true;
        }
    }

    private void ExitOperation()
    {
        bool shouldDisposeNow;
        lock (_lifecycleLock)
        {
            _activeOperations--;
            shouldDisposeNow = _activeOperations == 0 && _disposeRequested && !_disposed;
            if (shouldDisposeNow)
                _disposed = true;
        }

        if (shouldDisposeNow)
            DisposeResourcesCore();
    }

    private void DisposeResourcesCore()
    {
        lock (_similarityLock)
        {
            _similarityDetector?.Dispose();
            _similarityDetector = null;
        }
        if (!_hasExplicitEmbedder && _embedder is IDisposable disposable)
            disposable.Dispose();
        _searchGate.Dispose();
    }

    /// <summary>
    /// Indexes a single asset into the shared on-disk cache if missing or invalidated, pausing
    /// cooperatively whenever <paramref name="shouldPause"/> returns <see langword="true"/>
    /// (e.g. during playback or export). Returns <see langword="true"/> if new frames were indexed.
    /// </summary>
    public async Task<bool> EnsureAssetIndexedAsync(
        string cacheScope,
        VisualSearchAsset asset,
        Func<bool>? shouldPause = null,
        TimeSpan? pausePollInterval = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(asset);
        if (!asset.IsVisual || string.IsNullOrWhiteSpace(asset.SourcePath) || !File.Exists(asset.SourcePath))
            return false;
        if (!TryEnterOperation())
            return false;

        try
        {
            VisualSourceFingerprint fingerprint;
            try
            {
                fingerprint = VisualSourceFingerprint.FromFile(asset.SourcePath);
            }
            catch (Exception ex) when (ex is FileNotFoundException or IOException or UnauthorizedAccessException or ArgumentException)
            {
                return false;
            }

            // Fast preflight check under gate before decoding.
            await _searchGate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                var existing = _cache.Load(cacheScope, _embedder.ModelId);
                if (IsCachedEntryFresh(existing, asset.MediaRef, fingerprint))
                    return false;
            }
            finally
            {
                _searchGate.Release();
            }

            await WaitWhilePausedAsync(shouldPause, pausePollInterval, cancellationToken).ConfigureAwait(false);
            if (_disposeRequested)
                return false;

            List<VisualIndexedFrame> frames;
            try
            {
                frames = await SampleAsync(
                    asset,
                    DefaultSampleFrameCount,
                    shouldPause,
                    pausePollInterval,
                    cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex) when (ex is FileNotFoundException or IOException or InvalidOperationException or NotSupportedException or ArgumentException)
            {
                return false;
            }

            if (frames.Count == 0 || _disposeRequested)
                return false;

            await WaitWhilePausedAsync(shouldPause, pausePollInterval, cancellationToken).ConfigureAwait(false);
            if (_disposeRequested)
                return false;

            await _searchGate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                var index = _cache.Load(cacheScope, _embedder.ModelId);
                index.ModelId = _embedder.ModelId;
                index.Entries[asset.MediaRef] = new VisualMediaIndexEntry
                {
                    MediaRef = asset.MediaRef,
                    Fingerprint = fingerprint,
                    Frames = frames,
                };
                try
                {
                    _cache.Save(cacheScope, index);
                }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
                return true;
            }
            finally
            {
                _searchGate.Release();
            }
        }
        finally
        {
            ExitOperation();
        }
    }

    private bool IsCachedEntryFresh(VisualSearchIndex cacheIndex, string mediaRef, VisualSourceFingerprint fingerprint)
        => cacheIndex.Entries.TryGetValue(mediaRef, out var cachedEntry)
            && cachedEntry is not null
            && cachedEntry.Fingerprint is not null
            && cachedEntry.Fingerprint.Matches(fingerprint)
            && cachedEntry.Frames is { Count: > 0 }
            && cachedEntry.Frames.All(frame => frame.Signature is not null)
            && (!_embedder.EncodesPixels
                || cachedEntry.Frames.All(frame => frame.Embedding is { Length: > 0 }));

    private static async Task WaitWhilePausedAsync(
        Func<bool>? shouldPause,
        TimeSpan? pausePollInterval,
        CancellationToken cancellationToken)
    {
        if (shouldPause is null)
            return;
        var delay = pausePollInterval ?? TimeSpan.FromMilliseconds(200);
        if (delay < TimeSpan.FromMilliseconds(5))
            delay = TimeSpan.FromMilliseconds(5);
        while (shouldPause())
        {
            cancellationToken.ThrowIfCancellationRequested();
            await Task.Delay(delay, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// D-3 query-by-example visual similarity ("find frames like this") on a single media file.
    /// Uses the SigLIP 2 ONNX image tower when installed (falling back cleanly to perceptual hash + VisualSignature).
    /// </summary>
    public async Task<VisualSimilarityResult> FindSimilarFramesAsync(
        string mediaPath,
        VisualSimilarityExample example,
        string? mediaRef = null,
        VisualSimilarityOptions? options = null,
        IProgress<double>? progress = null,
        CancellationToken cancellationToken = default)
    {
        if (!TryEnterOperation())
            throw new ObjectDisposedException(nameof(VisualSearchService));
        try
        {
            return await GetOrCreateSimilarityDetector()
                .FindSimilarFramesAsync(mediaPath, example, mediaRef, options, progress, cancellationToken)
                .ConfigureAwait(false);
        }
        finally
        {
            ExitOperation();
        }
    }

    /// <summary>
    /// D-3 query-by-example visual similarity ("find frames like this") across multiple visual assets.
    /// </summary>
    public async Task<VisualSimilarityResult> FindSimilarFramesAsync(
        IReadOnlyList<VisualSearchAsset> assets,
        VisualSimilarityExample example,
        VisualSimilarityOptions? options = null,
        IProgress<double>? progress = null,
        CancellationToken cancellationToken = default)
    {
        if (!TryEnterOperation())
            throw new ObjectDisposedException(nameof(VisualSearchService));
        try
        {
            return await GetOrCreateSimilarityDetector()
                .FindSimilarFramesAsync(assets, example, options, progress, cancellationToken)
                .ConfigureAwait(false);
        }
        finally
        {
            ExitOperation();
        }
    }

    private VisualSimilarityDetector GetOrCreateSimilarityDetector()
    {
        lock (_similarityLock)
        {
            return _similarityDetector ??= new VisualSimilarityDetector(
                _frameSource,
                _cache,
                embedder: _hasExplicitEmbedder && _embedder.EncodesPixels ? _embedder : null);
        }
    }

    public async Task<VisualSearchResponse> SearchAsync(VisualSearchRequest request, CancellationToken cancellationToken = default)
    {
        if (!TryEnterOperation())
            throw new ObjectDisposedException(nameof(VisualSearchService));
        try
        {
            await _searchGate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                return await SearchCoreAsync(request, cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                _searchGate.Release();
            }
        }
        finally
        {
            ExitOperation();
        }
    }

    private async Task<VisualSearchResponse> SearchCoreAsync(VisualSearchRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(request.Assets);
        cancellationToken.ThrowIfCancellationRequested();

        if (!VisualSearchQueryParser.TryParse(request.Query, out var query, out var parseError))
        {
            return new VisualSearchResponse
            {
                Status = "unsupported_query",
                Message = parseError ?? "Unsupported visual query.",
                QueryKind = "unsupported",
            };
        }

        var cacheIndex = _cache.Load(request.CacheScope, _embedder.ModelId);
        cacheIndex.ModelId = _embedder.ModelId;
        var indexed = new Dictionary<string, IndexedAsset>(StringComparer.Ordinal);
        var activeMediaRefs = new HashSet<string>(request.Assets.Select(asset => asset.MediaRef), StringComparer.Ordinal);
        var indexedAssets = 0;
        var cachedAssets = 0;
        var invalidatedAssets = 0;
        var skippedOffline = 0;
        var skippedNonVisual = 0;
        var skippedUnreadable = 0;
        var cacheChanged = false;

        foreach (var asset in request.Assets)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!asset.IsVisual)
            {
                skippedNonVisual++;
                continue;
            }

            if (string.IsNullOrWhiteSpace(asset.SourcePath) || !File.Exists(asset.SourcePath))
            {
                skippedOffline++;
                cacheChanged |= cacheIndex.Entries.Remove(asset.MediaRef);
                continue;
            }

            VisualSourceFingerprint fingerprint;
            try
            {
                fingerprint = VisualSourceFingerprint.FromFile(asset.SourcePath);
            }
            catch (FileNotFoundException)
            {
                skippedOffline++;
                cacheChanged |= cacheIndex.Entries.Remove(asset.MediaRef);
                continue;
            }
            catch (IOException)
            {
                skippedUnreadable++;
                continue;
            }
            catch (UnauthorizedAccessException)
            {
                skippedUnreadable++;
                continue;
            }
            catch (ArgumentException)
            {
                skippedUnreadable++;
                continue;
            }

            if (IsCachedEntryFresh(cacheIndex, asset.MediaRef, fingerprint))
            {
                indexed[asset.MediaRef] = new IndexedAsset(asset, cacheIndex.Entries[asset.MediaRef]);
                cachedAssets++;
                continue;
            }

            if (cacheIndex.Entries.ContainsKey(asset.MediaRef))
            {
                invalidatedAssets++;
                cacheIndex.Entries.Remove(asset.MediaRef);
                cacheChanged = true;
            }

            try
            {
                var frames = await SampleAsync(asset, request.SampleFrameCount, shouldPause: null, pausePollInterval: null, cancellationToken).ConfigureAwait(false);
                if (frames.Count == 0)
                {
                    skippedUnreadable++;
                    continue;
                }

                var entry = new VisualMediaIndexEntry
                {
                    MediaRef = asset.MediaRef,
                    Fingerprint = fingerprint,
                    Frames = frames,
                };
                cacheIndex.Entries[asset.MediaRef] = entry;
                indexed[asset.MediaRef] = new IndexedAsset(asset, entry);
                indexedAssets++;
                cacheChanged = true;
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (FileNotFoundException)
            {
                skippedOffline++;
            }
            catch (IOException)
            {
                skippedUnreadable++;
            }
            catch (InvalidOperationException)
            {
                skippedUnreadable++;
            }
            catch (NotSupportedException)
            {
                skippedUnreadable++;
            }
            catch (ArgumentException)
            {
                skippedUnreadable++;
            }
        }

        foreach (var staleMediaRef in cacheIndex.Entries.Keys.Where(key => !activeMediaRefs.Contains(key)).ToList())
        {
            cacheIndex.Entries.Remove(staleMediaRef);
            cacheChanged = true;
        }

        var cachePersisted = true;
        if (cacheChanged)
        {
            try
            {
                _cache.Save(request.CacheScope, cacheIndex);
            }
            catch (IOException)
            {
                cachePersisted = false;
            }
            catch (UnauthorizedAccessException)
            {
                cachePersisted = false;
            }
        }

        var baseResponse = new SearchCounters(
            indexedAssets,
            cachedAssets,
            invalidatedAssets,
            skippedOffline,
            skippedNonVisual,
            skippedUnreadable,
            cachePersisted);
        return query!.Kind switch
        {
            VisualQueryKind.Similar => SearchSimilar(query, request, indexed, baseResponse),
            VisualQueryKind.Semantic => SearchSemantic(query, request, indexed, baseResponse),
            _ => SearchVisual(query, request, indexed, baseResponse),
        };
    }

    private async Task<List<VisualIndexedFrame>> SampleAsync(
        VisualSearchAsset asset,
        int requestedSampleFrameCount,
        Func<bool>? shouldPause,
        TimeSpan? pausePollInterval,
        CancellationToken cancellationToken)
    {
        // When running real ONNX pixel embeddings on video with the default sample count,
        // use adaptive luma-diff shot-grouped sampling (mirroring Mac FrameSampler.swift) so
        // every scene change gets its own shot range and long static shots stay covered.
        if (_embedder.EncodesPixels
            && asset.Type == Temno.Core.Models.ClipType.video
            && asset.DurationSeconds > 0
            && (requestedSampleFrameCount <= 0 || requestedSampleFrameCount == DefaultSampleFrameCount))
        {
            return await SampleAdaptiveShotsAsync(asset, shouldPause, pausePollInterval, cancellationToken)
                .ConfigureAwait(false);
        }

        var path = asset.SourcePath!;
        var sampleFrameCount = Math.Clamp(
            requestedSampleFrameCount <= 0 ? DefaultSampleFrameCount : requestedSampleFrameCount,
            1,
            MaxSampleFrameCount);
        var timestamps = GetSampleTimestamps(asset, sampleFrameCount);
        var frames = new List<VisualIndexedFrame>(timestamps.Count);
        var duration = Math.Max(0, asset.DurationSeconds);
        var sliceWidth = asset.Type == Temno.Core.Models.ClipType.video && duration > 0 && timestamps.Count > 0
            ? duration / timestamps.Count
            : 0.0;

        for (var i = 0; i < timestamps.Count; i++)
        {
            await WaitWhilePausedAsync(shouldPause, pausePollInterval, cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            var timestamp = timestamps[i];
            using var frame = await _frameSource.GetFrameAsync(path, timestamp, cancellationToken).ConfigureAwait(false);
            await WaitWhilePausedAsync(shouldPause, pausePollInterval, cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            var signature = VisualSignature.FromFrame(frame);
            float[]? embedding = null;
            List<string>? tileEmbeddings = null;
            if (_embedder is OnnxSiglipEmbedder onnxEmbedder && onnxEmbedder.EncodesPixels)
            {
                (embedding, tileEmbeddings) = onnxEmbedder.EncodeFrameWithTiles(frame);
            }
            else if (_embedder.EncodesPixels)
            {
                embedding = _embedder.EncodeFrame(frame);
            }
            var shotStart = sliceWidth > 0 ? Math.Max(0, i * sliceWidth) : timestamp;
            var shotEnd = sliceWidth > 0 ? Math.Min(duration, (i + 1) * sliceWidth) : timestamp;
            frames.Add(new VisualIndexedFrame
            {
                TimestampSeconds = timestamp,
                ShotStartSeconds = shotStart,
                ShotEndSeconds = shotEnd,
                Signature = signature,
                Embedding = embedding,
                TileEmbeddingsBase64 = tileEmbeddings,
            });
        }

        return frames;
    }

    private async Task<List<VisualIndexedFrame>> SampleAdaptiveShotsAsync(
        VisualSearchAsset asset,
        Func<bool>? shouldPause,
        TimeSpan? pausePollInterval,
        CancellationToken cancellationToken)
    {
        var path = asset.SourcePath!;
        var duration = Math.Max(0.1, asset.DurationSeconds);
        var interval = duration <= AdaptiveShortClipThresholdSeconds
            ? AdaptiveShortClipIntervalSeconds
            : Math.Max(AdaptiveShortClipIntervalSeconds, duration / AdaptiveMaxCandidateProbes);

        // Prefer a single streaming FFmpeg pipe for real media files (10x faster than per-frame seeks).
        if (_frameSource is FfmpegFrameSource)
        {
            var streamed = await TrySampleViaStreamingFfmpegAsync(
                path, duration, interval, shouldPause, pausePollInterval, cancellationToken).ConfigureAwait(false);
            if (streamed is { Count: > 0 })
                return streamed;
        }

        var candidates = new List<double>();
        for (var t = interval * 0.5; t < duration; t += interval)
            candidates.Add(t);
        if (candidates.Count == 0)
            candidates.Add(duration * 0.5);

        var keptFrames = new List<(double Time, int ShotIndex, VisualSignature Signature, float[]? Embedding, List<string>? Tiles)>();
        var shotStarts = new List<double>();
        float[]? lastGrid = null;
        var lastKeptTime = double.NegativeInfinity;

        foreach (var t in candidates)
        {
            await WaitWhilePausedAsync(shouldPause, pausePollInterval, cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();

            using var frame = await _frameSource.GetFrameAsync(path, t, cancellationToken).ConfigureAwait(false);
            await WaitWhilePausedAsync(shouldPause, pausePollInterval, cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            ProcessCandidateFrame(
                frame,
                t,
                ref lastGrid,
                ref lastKeptTime,
                shotStarts,
                keptFrames);
        }

        return BuildAdaptiveResults(keptFrames, shotStarts, duration);
    }

    private async Task<List<VisualIndexedFrame>?> TrySampleViaStreamingFfmpegAsync(
        string sourcePath,
        double duration,
        double intervalSeconds,
        Func<bool>? shouldPause,
        TimeSpan? pausePollInterval,
        CancellationToken cancellationToken)
    {
        var ffmpegPath = FFmpegResolver.GetFFmpegPath();
        if (string.IsNullOrWhiteSpace(ffmpegPath) || !File.Exists(ffmpegPath))
            return null;

        var sampleFps = Math.Clamp(1.0 / Math.Max(0.25, intervalSeconds), 0.05, 2.0);
        var fpsStr = sampleFps.ToString("0.######", CultureInfo.InvariantCulture);
        var frameByteCount = StreamDecodeWidth * StreamDecodeHeight * 4;
        var maxFrames = Math.Clamp((int)Math.Ceiling(duration * sampleFps) + 2, 1, AdaptiveMaxCandidateProbes + 8);

        var args = $"-hide_banner -loglevel error -i \"{sourcePath}\" "
            + $"-vf \"fps={fpsStr},scale={StreamDecodeWidth}:{StreamDecodeHeight}:flags=bilinear\" "
            + "-pix_fmt rgba -f rawvideo -";

        using var process = new Process();
        process.StartInfo.FileName = ffmpegPath;
        process.StartInfo.Arguments = args;
        process.StartInfo.UseShellExecute = false;
        process.StartInfo.CreateNoWindow = true;
        process.StartInfo.RedirectStandardOutput = true;
        process.StartInfo.RedirectStandardError = true;

        try
        {
            if (!process.Start())
                return null;
        }
        catch
        {
            return null;
        }

        using var killReg = cancellationToken.Register(() =>
        {
            try { if (!process.HasExited) process.Kill(entireProcessTree: true); } catch { }
        });

        // Drain stderr asynchronously so ffmpeg never blocks on a full error buffer.
        var stderrTask = process.StandardError.ReadToEndAsync(cancellationToken);

        var keptFrames = new List<(double Time, int ShotIndex, VisualSignature Signature, float[]? Embedding, List<string>? Tiles)>();
        var shotStarts = new List<double>();
        float[]? lastGrid = null;
        var lastKeptTime = double.NegativeInfinity;

        try
        {
            var stdout = process.StandardOutput.BaseStream;
            var buffer = new byte[frameByteCount];
            var frameIndex = 0;

            while (frameIndex < maxFrames)
            {
                await WaitWhilePausedAsync(shouldPause, pausePollInterval, cancellationToken).ConfigureAwait(false);
                cancellationToken.ThrowIfCancellationRequested();

                var offset = 0;
                while (offset < frameByteCount)
                {
                    var read = await stdout.ReadAsync(
                        buffer.AsMemory(offset, frameByteCount - offset),
                        cancellationToken).ConfigureAwait(false);
                    if (read == 0)
                        break;
                    offset += read;
                }

                if (offset < frameByteCount)
                    break;

                await WaitWhilePausedAsync(shouldPause, pausePollInterval, cancellationToken).ConfigureAwait(false);
                cancellationToken.ThrowIfCancellationRequested();

                var timestamp = Math.Min(duration, (frameIndex + 0.5) / sampleFps);
                frameIndex++;

                var copy = new byte[frameByteCount];
                Buffer.BlockCopy(buffer, 0, copy, 0, frameByteCount);
                using var frame = new VideoFrame(StreamDecodeWidth, StreamDecodeHeight, copy, "rgba");
                ProcessCandidateFrame(
                    frame,
                    timestamp,
                    ref lastGrid,
                    ref lastKeptTime,
                    shotStarts,
                    keptFrames);
            }

            try { if (!process.HasExited) process.Kill(entireProcessTree: true); } catch { }
            try { await stderrTask.ConfigureAwait(false); } catch { }
        }
        catch (OperationCanceledException)
        {
            try { if (!process.HasExited) process.Kill(entireProcessTree: true); } catch { }
            throw;
        }
        catch
        {
            try { if (!process.HasExited) process.Kill(entireProcessTree: true); } catch { }
            return null;
        }

        return keptFrames.Count > 0 ? BuildAdaptiveResults(keptFrames, shotStarts, duration) : null;
    }

    private void ProcessCandidateFrame(
        VideoFrame frame,
        double timestamp,
        ref float[]? lastGrid,
        ref double lastKeptTime,
        List<double> shotStarts,
        List<(double Time, int ShotIndex, VisualSignature Signature, float[]? Embedding, List<string>? Tiles)> keptFrames)
    {
        var grid = ComputeLumaGrid8x8(frame);
        var diff = lastGrid is null ? float.MaxValue : LumaGridMeanDiff(grid, lastGrid);
        var isNewShot = lastGrid is null || diff > AdaptiveShotPromoteDiff;
        lastGrid = grid;

        // Only skip near-identical static frames (e.g. frozen title/pause cards) so subtle
        // foreground actions (weapon draws, gestures, objects) are always indexed.
        if (!isNewShot && diff < AdaptiveStaticSkipDiff && (timestamp - lastKeptTime) < AdaptiveCoverageFloorSeconds)
            return;

        if (isNewShot)
            shotStarts.Add(shotStarts.Count == 0 ? 0.0 : timestamp);

        lastKeptTime = timestamp;
        var signature = VisualSignature.FromFrame(frame);
        float[]? embedding;
        List<string>? tiles = null;
        if (_embedder is OnnxSiglipEmbedder onnx && onnx.EncodesPixels)
            (embedding, tiles) = onnx.EncodeFrameWithTiles(frame);
        else
            embedding = _embedder.EncodeFrame(frame);

        keptFrames.Add((timestamp, Math.Max(0, shotStarts.Count - 1), signature, embedding, tiles));
    }

    private static List<VisualIndexedFrame> BuildAdaptiveResults(
        List<(double Time, int ShotIndex, VisualSignature Signature, float[]? Embedding, List<string>? Tiles)> keptFrames,
        List<double> shotStarts,
        double duration)
    {
        var results = new List<VisualIndexedFrame>(keptFrames.Count);
        foreach (var item in keptFrames)
        {
            var start = shotStarts[item.ShotIndex];
            var end = item.ShotIndex + 1 < shotStarts.Count ? shotStarts[item.ShotIndex + 1] : duration;
            results.Add(new VisualIndexedFrame
            {
                TimestampSeconds = item.Time,
                ShotStartSeconds = start,
                ShotEndSeconds = Math.Max(end, start),
                Signature = item.Signature,
                Embedding = item.Embedding,
                TileEmbeddingsBase64 = item.Tiles,
            });
        }

        return results;
    }

    internal static float[] ComputeLumaGrid8x8(VideoFrame frame)
    {
        const int n = 8;
        var grid = new float[n * n];
        if (frame.Width <= 0 || frame.Height <= 0 || frame.Data.Length < frame.Width * frame.Height * 4)
            return grid;

        var isBgra = string.Equals(frame.PixelFormat.Trim(), "bgra", StringComparison.OrdinalIgnoreCase);
        var rOff = isBgra ? 2 : 0;
        var bOff = isBgra ? 0 : 2;
        var data = frame.Data;
        var w = frame.Width;
        var h = frame.Height;

        for (var gy = 0; gy < n; gy++)
        {
            var y0 = gy * h / n;
            var y1 = Math.Max(y0 + 1, (gy + 1) * h / n);
            for (var gx = 0; gx < n; gx++)
            {
                var x0 = gx * w / n;
                var x1 = Math.Max(x0 + 1, (gx + 1) * w / n);
                double sum = 0;
                var count = 0;
                var stepY = Math.Max(1, (y1 - y0) / 4);
                var stepX = Math.Max(1, (x1 - x0) / 4);
                for (var y = y0; y < y1; y += stepY)
                {
                    var row = y * w * 4;
                    for (var x = x0; x < x1; x += stepX)
                    {
                        var px = row + x * 4;
                        sum += data[px + rOff] * 0.299 + data[px + 1] * 0.587 + data[px + bOff] * 0.114;
                        count++;
                    }
                }
                grid[gy * n + gx] = count > 0 ? (float)(sum / count) : 0f;
            }
        }

        return grid;
    }

    internal static float LumaGridMeanDiff(float[] a, float[] b)
    {
        var len = Math.Min(a.Length, b.Length);
        if (len == 0) return 0f;
        float diff = 0f;
        for (var i = 0; i < len; i++)
            diff += Math.Abs(a[i] - b[i]);
        return diff / len;
    }

    private static IReadOnlyList<double> GetSampleTimestamps(VisualSearchAsset asset, int sampleFrameCount)
    {
        if (asset.Type == Temno.Core.Models.ClipType.image || asset.DurationSeconds <= 0)
            return [0.0];

        var duration = Math.Max(0, asset.DurationSeconds);
        var timestamps = new double[sampleFrameCount];
        for (var index = 0; index < sampleFrameCount; index++)
            timestamps[index] = duration * (index + 0.5) / sampleFrameCount;
        return timestamps;
    }

    private VisualSearchResponse SearchVisual(
        VisualSearchQuery query,
        VisualSearchRequest request,
        IReadOnlyDictionary<string, IndexedAsset> indexed,
        SearchCounters counters)
    {
        var hits = new List<VisualSearchHit>();
        foreach (var item in indexed.Values)
        {
            if (!MatchesMediaFilter(item.Asset, request.MediaRef)) continue;
            foreach (var frame in item.Entry.Frames)
            {
                var distance = QueryDistance(frame.Signature, query);
                hits.Add(new VisualSearchHit(
                    item.Asset.MediaRef,
                    item.Asset.Name,
                    frame.TimestampSeconds,
                    Score(distance),
                    frame.Signature.MeanColorHex,
                    frame.ShotStartSeconds,
                    frame.ShotEndSeconds));
            }
        }

        return MakeResponse(
            hits,
            request.Limit,
            "visual",
            counters,
            "No locally indexable visual media matched the query.");
    }

    private VisualSearchResponse SearchSemantic(
        VisualSearchQuery query,
        VisualSearchRequest request,
        IReadOnlyDictionary<string, IndexedAsset> indexed,
        SearchCounters counters)
    {
        if (_embedder.Status != SemanticEmbedderStatus.Ready)
        {
            return new VisualSearchResponse
            {
                Status = "model_not_installed",
                Message = _embedder.Message
                    ?? "Semantic visual search needs an embedding model.",
                QueryKind = "semantic",
                IndexStatus = "modelNotInstalled",
                IndexMode = "unavailable",
                EmbedderModelId = _embedder.ModelId,
                IndexedAssets = counters.IndexedAssets,
                CachedAssets = counters.CachedAssets,
                InvalidatedAssets = counters.InvalidatedAssets,
                SkippedOffline = counters.SkippedOffline,
                SkippedNonVisual = counters.SkippedNonVisual,
                SkippedUnreadable = counters.SkippedUnreadable,
                CachePersisted = counters.CachePersisted,
            };
        }

        var onnxActive = _embedder.EncodesPixels;
        var minScore = onnxActive ? OnnxMinScore : HeuristicMinScore;
        var relativeCutoff = onnxActive ? OnnxRelativeCutoff : HeuristicRelativeCutoff;

        var textVec = _embedder is OnnxSiglipEmbedder { SupportsTextEncoding: true } onnxText
            ? onnxText.EncodeSearchQuery(query.TextQuery ?? "")
            : _embedder.EncodeText(query.TextQuery ?? "");
        if (textVec is null && _embedder is OnnxSiglipEmbedder { SupportsTextEncoding: false })
        {
            // Image-tower-only ONNX cannot encode text queries; fall back cleanly to concept-space-v1.
            var fallback = new SemanticConceptEmbedder(
                "SigLIP2 ONNX is image-tower-only; free-text Moments search is using concept-space-v1.");
            var fallbackText = fallback.EncodeText(query.TextQuery ?? "");
            if (fallbackText is null)
            {
                return MakeResponse(
                    [],
                    request.Limit,
                    "semantic",
                    counters,
                    "Could not embed the query text — try a color word, scene cue, or similar:<mediaRef>.",
                    status: "unsupported_query",
                    indexStatus: "fallback",
                    modelId: fallback.ModelId);
            }

            var fallbackHits = new List<VisualSearchHit>();
            foreach (var item in indexed.Values)
            {
                if (!MatchesMediaFilter(item.Asset, request.MediaRef)) continue;
                foreach (var frame in item.Entry.Frames)
                {
                    var frameVec = fallback.EncodeSignature(frame.Signature);
                    if (frameVec is null) continue;
                    var score = SemanticConceptEmbedder.Cosine(fallbackText, frameVec);
                    if (score < HeuristicMinScore) continue;
                    fallbackHits.Add(new VisualSearchHit(
                        item.Asset.MediaRef,
                        item.Asset.Name,
                        frame.TimestampSeconds,
                        score,
                        frame.Signature.MeanColorHex,
                        frame.ShotStartSeconds,
                        frame.ShotEndSeconds));
                }
            }

            if (fallbackHits.Count > 0)
            {
                var top = fallbackHits.Max(h => h.Score);
                var floor = top * HeuristicRelativeCutoff;
                fallbackHits = fallbackHits.Where(h => h.Score >= floor).ToList();
            }

            var fallbackResponse = MakeResponse(
                fallbackHits,
                request.Limit,
                "semantic",
                counters,
                "No locally indexable visual media matched the Moments query.",
                indexStatus: "fallback",
                modelId: fallback.ModelId);
            fallbackResponse.IndexMode = "fallback";
            if (fallbackResponse.Status == "ok")
                fallbackResponse.Message = fallback.Message ?? fallbackResponse.Message;
            return fallbackResponse;
        }

        if (textVec is null)
        {
            return MakeResponse(
                [],
                request.Limit,
                "semantic",
                counters,
                "Could not embed the query text — try a color word, scene cue, or similar:<mediaRef>.",
                status: "unsupported_query");
        }

        var hits = new List<VisualSearchHit>();
        if (onnxActive)
        {
            hits = BuildOnnxSemanticHits(textVec, request, indexed, minScore, relativeCutoff);
        }
        else
        {
            foreach (var item in indexed.Values)
            {
                if (!MatchesMediaFilter(item.Asset, request.MediaRef)) continue;
                foreach (var frame in item.Entry.Frames)
                {
                    var frameVec = _embedder.EncodeSignature(frame.Signature);
                    if (frameVec is null) continue;
                    var score = SemanticConceptEmbedder.Cosine(textVec, frameVec);
                    if (score < minScore) continue;
                    hits.Add(new VisualSearchHit(
                        item.Asset.MediaRef,
                        item.Asset.Name,
                        frame.TimestampSeconds,
                        score,
                        frame.Signature.MeanColorHex,
                        frame.ShotStartSeconds,
                        frame.ShotEndSeconds));
                }
            }

            if (hits.Count > 0)
            {
                var top = hits.Max(h => h.Score);
                var floor = top * relativeCutoff;
                hits = hits.Where(h => h.Score >= floor).ToList();
            }
        }

        var response = MakeResponse(
            hits,
            request.Limit,
            "semantic",
            counters,
            "No locally indexable visual media matched the Moments query.");
        if (response.Status == "ok")
        {
            response.Message = onnxActive
                ? $"Moments search via {_embedder.ModelId} (on-device)."
                : $"Moments search via {_embedder.ModelId} (on-device; SigLIP2 ONNX not installed).";
        }

        return response;
    }

    private static List<VisualSearchHit> BuildOnnxSemanticHits(
        float[] textVec,
        VisualSearchRequest request,
        IReadOnlyDictionary<string, IndexedAsset> indexed,
        double minScore,
        double relativeCutoff)
    {
        var scoredAll = new List<(IndexedAsset Item, VisualIndexedFrame Frame, double Score)>();
        foreach (var item in indexed.Values)
        {
            if (!MatchesMediaFilter(item.Asset, request.MediaRef)) continue;
            foreach (var frame in item.Entry.Frames)
            {
                if (frame.Embedding is null) continue;
                var score = ScoreOnnxFrame(textVec, frame);
                if (double.IsFinite(score))
                    scoredAll.Add((item, frame, score));
            }
        }

        if (scoredAll.Count == 0)
            return [];

        var maxScore = scoredAll.Max(x => x.Score);
        if (maxScore < minScore)
            return [];

        double threshold;
        if (scoredAll.Count >= 6)
        {
            var sorted = scoredAll.Select(x => x.Score).OrderBy(s => s).ToArray();
            var median = sorted[sorted.Length / 2];
            var mad = sorted.Select(s => Math.Abs(s - median)).OrderBy(d => d).ElementAt(sorted.Length / 2);
            var robustStd = Math.Max(mad * 1.4826, 0.005);
            var topZ = (maxScore - median) / robustStd;

            if (topZ >= OnnxPeakMinZScore)
            {
                threshold = Math.Max(minScore, median + Math.Max(2.0 * robustStd, (maxScore - median) * 0.55));
            }
            else if (median >= OnnxWholeCorpusMedianFloor && maxScore >= OnnxWholeCorpusMaxFloor)
            {
                // Whole corpus strongly matches the query (e.g. a single-subject clip).
                threshold = Math.Max(minScore, maxScore * 0.90);
            }
            else
            {
                return [];
            }
        }
        else
        {
            threshold = Math.Max(minScore, maxScore * relativeCutoff);
        }

        var qualifying = scoredAll.Where(x => x.Score >= threshold).ToList();
        if (qualifying.Count == 0)
            return [];

        var hits = new List<VisualSearchHit>();
        foreach (var group in qualifying.GroupBy(x => x.Item.Asset.MediaRef, StringComparer.Ordinal))
        {
            var asset = group.First().Item.Asset;
            var totalFrames = group.First().Item.Entry.Frames.Count;

            if (asset.Type == Temno.Core.Models.ClipType.image || asset.DurationSeconds <= 0)
            {
                var best = group.OrderByDescending(x => x.Score).First();
                hits.Add(new VisualSearchHit(
                    asset.MediaRef,
                    asset.Name,
                    best.Frame.TimestampSeconds,
                    best.Score,
                    best.Frame.Signature.MeanColorHex,
                    best.Frame.ShotStartSeconds,
                    best.Frame.ShotEndSeconds));
                continue;
            }

            // Merge contiguous qualifying frames within the same video into crisp Moment spans
            // instead of flooding the Moments grid with fragmented 1-2s cards.
            var ordered = group.OrderBy(x => x.Frame.TimestampSeconds).ToList();
            var estInterval = totalFrames > 1
                ? Math.Clamp(asset.DurationSeconds / totalFrames, 0.5, 4.0)
                : 1.0;
            var mergeGap = Math.Max(2.5, estInterval * 2.25);

            var spanStartIdx = 0;
            while (spanStartIdx < ordered.Count)
            {
                var spanEndIdx = spanStartIdx;
                while (spanEndIdx + 1 < ordered.Count
                    && (ordered[spanEndIdx + 1].Frame.TimestampSeconds - ordered[spanEndIdx].Frame.TimestampSeconds) <= mergeGap)
                {
                    spanEndIdx++;
                }

                var best = ordered[spanStartIdx];
                for (var i = spanStartIdx + 1; i <= spanEndIdx; i++)
                {
                    if (ordered[i].Score > best.Score)
                        best = ordered[i];
                }

                var firstTime = ordered[spanStartIdx].Frame.TimestampSeconds;
                var lastTime = ordered[spanEndIdx].Frame.TimestampSeconds;
                var pad = Math.Clamp(estInterval * 0.5, 0.4, 0.75);
                var shotStart = Math.Max(0.0, firstTime - pad);
                var rawEnd = Math.Max(lastTime + pad, shotStart + 2.0);
                var shotEnd = Math.Min(asset.DurationSeconds, rawEnd);

                hits.Add(new VisualSearchHit(
                    asset.MediaRef,
                    asset.Name,
                    best.Frame.TimestampSeconds,
                    best.Score,
                    best.Frame.Signature.MeanColorHex,
                    shotStart,
                    Math.Max(shotEnd, shotStart)));

                spanStartIdx = spanEndIdx + 1;
            }
        }

        return hits;
    }

    private static double ScoreOnnxFrame(float[] textVec, VisualIndexedFrame frame)
    {
        if (frame.Embedding is null)
            return double.NegativeInfinity;

        var fullScore = SemanticConceptEmbedder.Cosine(textVec, frame.Embedding);
        if (frame.TileEmbeddingsBase64 is not { Count: > 0 } tiles)
            return fullScore;

        var maxTile = fullScore;
        for (var i = 0; i < tiles.Count; i++)
        {
            var tileScore = VisualIndexedFrame.DotUnitInt8Base64(textVec, tiles[i]);
            if (tileScore > maxTile)
                maxTile = tileScore;
        }

        // Preserve strong global scene matches while allowing localized objects in any quadrant to surface.
        return Math.Max(fullScore, 0.25 * fullScore + 0.75 * maxTile);
    }

    private VisualSearchResponse SearchSimilar(
        VisualSearchQuery query,
        VisualSearchRequest request,
        IReadOnlyDictionary<string, IndexedAsset> indexed,
        SearchCounters counters)
    {
        var referenceMediaRef = query.ReferenceMediaRef!;
        if (!indexed.TryGetValue(referenceMediaRef, out var reference))
        {
            return MakeResponse(
                [],
                request.Limit,
                "similar",
                counters,
                $"No locally indexed visual media exists for similar:{referenceMediaRef}.",
                status: "reference_not_found");
        }

        var hits = new List<VisualSearchHit>();
        foreach (var item in indexed.Values)
        {
            if (string.Equals(item.Asset.MediaRef, referenceMediaRef, StringComparison.Ordinal)) continue;
            if (!MatchesMediaFilter(item.Asset, request.MediaRef)) continue;

            foreach (var frame in item.Entry.Frames)
            {
                var distance = reference.Entry.Frames.Min(referenceFrame => frame.Signature.DistanceTo(referenceFrame.Signature));
                hits.Add(new VisualSearchHit(
                    item.Asset.MediaRef,
                    item.Asset.Name,
                    frame.TimestampSeconds,
                    Score(distance),
                    frame.Signature.MeanColorHex,
                    frame.ShotStartSeconds,
                    frame.ShotEndSeconds));
            }
        }

        return MakeResponse(
            hits,
            request.Limit,
            "similar",
            counters,
            "No other locally indexed visual media matched the similar-media query.");
    }

    private VisualSearchResponse MakeResponse(
        IReadOnlyList<VisualSearchHit> hits,
        int requestedLimit,
        string queryKind,
        SearchCounters counters,
        string noResultsMessage,
        string? status = null,
        string? indexStatus = null,
        string? modelId = null)
    {
        var limit = Math.Clamp(requestedLimit <= 0 ? 20 : requestedLimit, 1, 100);
        var results = hits
            .OrderByDescending(hit => hit.Score)
            .ThenBy(hit => hit.MediaRef, StringComparer.Ordinal)
            .ThenBy(hit => hit.TimestampSeconds)
            .Take(limit)
            .ToList();

        var mode = MapIndexMode(_embedder.Mode);
        return new VisualSearchResponse
        {
            Status = status ?? (results.Count > 0 ? "ok" : "no_results"),
            Message = results.Count > 0
                ? "Visual search ran locally with deterministic sampled-frame signatures."
                : noResultsMessage,
            QueryKind = queryKind,
            Results = results,
            IndexedAssets = counters.IndexedAssets,
            CachedAssets = counters.CachedAssets,
            InvalidatedAssets = counters.InvalidatedAssets,
            SkippedOffline = counters.SkippedOffline,
            SkippedNonVisual = counters.SkippedNonVisual,
            SkippedUnreadable = counters.SkippedUnreadable,
            CachePersisted = counters.CachePersisted,
            IndexMode = mode,
            IndexStatus = indexStatus ?? MapIndexStatus(_embedder.Mode),
            EmbedderModelId = modelId ?? _embedder.ModelId,
        };
    }

    private static string MapIndexStatus(SemanticSearchMode mode) => mode switch
    {
        SemanticSearchMode.Model => "model",
        SemanticSearchMode.Fallback => "fallback",
        _ => "modelNotInstalled",
    };

    private static string MapIndexMode(SemanticSearchMode mode) => mode switch
    {
        SemanticSearchMode.Model => "model",
        SemanticSearchMode.Fallback => "fallback",
        _ => "unavailable",
    };

    private static double QueryDistance(VisualSignature signature, VisualSearchQuery query)
    {
        var distance = 0.0;
        var weight = 0.0;
        if (query.TargetColor is { } color)
        {
            distance += signature.ColorDistance(color) * 0.75;
            distance += (1.0 - signature.DistributionPresence(color)) * 0.15;
            weight += 0.9;
        }
        if (query.TargetLuminance is { } luminance)
        {
            distance += Math.Abs(signature.MeanLuminance - luminance) * 0.7;
            weight += 0.7;
        }
        if (query.TargetContrast is { } contrast)
        {
            distance += Math.Abs(signature.LuminanceContrast - contrast) * 0.4;
            weight += 0.4;
        }

        return weight > 0 ? Math.Clamp(distance / weight, 0.0, 1.0) : 1.0;
    }

    private static bool MatchesMediaFilter(VisualSearchAsset asset, string? mediaRef)
        => string.IsNullOrWhiteSpace(mediaRef)
            || string.Equals(asset.MediaRef, mediaRef, StringComparison.Ordinal);

    private static double Score(double distance) => 1.0 / (1.0 + Math.Max(0.0, distance));

    private sealed record IndexedAsset(VisualSearchAsset Asset, VisualMediaIndexEntry Entry);

    private readonly record struct SearchCounters(
        int IndexedAssets,
        int CachedAssets,
        int InvalidatedAssets,
        int SkippedOffline,
        int SkippedNonVisual,
        int SkippedUnreadable,
        bool CachePersisted);
}
