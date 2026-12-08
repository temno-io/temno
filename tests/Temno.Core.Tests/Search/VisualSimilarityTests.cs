using Temno.Core.Models;
using Temno.Media;
using Temno.Media.Search;
using Xunit;

namespace Temno.Core.Tests.Search;

[Collection("EnvRegistry")]
public sealed class VisualSimilarityTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "temno-vis-sim-" + Guid.NewGuid().ToString("N"));
    private readonly string? _prevModel;

    public VisualSimilarityTests()
    {
        Directory.CreateDirectory(_root);
        _prevModel = Environment.GetEnvironmentVariable(SiglipModelStore.EnvironmentVariableName);
        Environment.SetEnvironmentVariable(SiglipModelStore.EnvironmentVariableName, null);
        SiglipModelStore.SetPathsForTests(Path.Combine(_root, "bundled"), Path.Combine(_root, "user"));
        Directory.CreateDirectory(Path.Combine(_root, "bundled"));
        Directory.CreateDirectory(Path.Combine(_root, "user"));
    }

    public void Dispose()
    {
        SiglipModelStore.SetPathsForTests(null, null);
        Environment.SetEnvironmentVariable(SiglipModelStore.EnvironmentVariableName, _prevModel);
        try { Directory.Delete(_root, recursive: true); } catch { /* ignore */ }
    }

    [Fact]
    public void FindSimilarInFrames_SiglipBackend_GroupsContiguousRangesAndTracksPeak()
    {
        using var example = PerceptualHashTests.CreatePatternFrame(64, 64, seed: 1, withBanner: true);
        var timestamps = new[] { 0.0, 0.5, 1.0, 1.5, 2.0, 5.0, 5.5, 10.0, 10.5, 11.0, 11.5 };
        var frames = new List<(double, VideoFrame)>();
        var frameScores = new Dictionary<double, float[]>
        {
            [0.0] = [0.1f, 0.995f],
            [0.5] = [0.85f, 0.5268f],
            [1.0] = [0.98f, 0.199f],   // Peak of burst 1
            [1.5] = [0.88f, 0.475f],
            [2.0] = [0.2f, 0.98f],
            [5.0] = [0.1f, 0.995f],
            [5.5] = [0.15f, 0.9887f],
            [10.0] = [0.82f, 0.5724f],
            [10.5] = [0.94f, 0.3412f], // Peak of burst 2
            [11.0] = [0.2f, 0.98f],
            [11.5] = [0.1f, 0.995f],
        };

        // Tag each frame's first byte with its index so the stub embedder maps timestamps deterministically.
        for (var i = 0; i < timestamps.Length; i++)
        {
            var f = PerceptualHashTests.CreatePatternFrame(64, 64, seed: 10 + i, withBanner: i is 1 or 2 or 3 or 7 or 8);
            f.Data[0] = (byte)(i + 1);
            frames.Add((timestamps[i], f));
        }

        example.Data[0] = 0;

        try
        {
            var embedder = new StubSemanticEmbedder
            {
                ModelId = SearchIndexConfig.TargetModelId,
                EmbeddingDim = 2,
                Status = SemanticEmbedderStatus.Ready,
                Mode = SemanticSearchMode.Model,
                EncodesPixels = true,
                Frame = frame => frame.Data[0] == 0
                    ? [1.0f, 0.0f]
                    : frameScores[timestamps[frame.Data[0] - 1]],
            };

            using var detector = new VisualSimilarityDetector(cache: new VisualSearchCache(Path.Combine(_root, "cache")), embedder: embedder);
            var result = detector.FindSimilarInFrames(
                "match-set",
                frames,
                example,
                new VisualSimilarityOptions
                {
                    MinScore = 0.80,
                    MergeGapSeconds = 1.0,
                    SampleFps = 2.0,
                    UsePerceptualHashPrefilter = false,
                });

            Assert.Equal(VisualSimilarityBackends.Siglip2, result.Backend);
            Assert.Equal(SearchIndexConfig.TargetModelId, result.ModelId);
            Assert.Equal(VisualSimilarityDetector.DetectorVersion, result.DetectorVersion);
            Assert.Equal(timestamps.Length, result.SampledFrames);
            Assert.Equal(2, result.Matches.Count);

            var first = result.Matches[0];
            Assert.Equal("match-set", first.MediaRef);
            Assert.Equal(0.5, first.StartSeconds, 3);
            Assert.Equal(1.5, first.EndSeconds, 3);
            Assert.Equal(1.0, first.PeakSeconds, 3);
            Assert.Equal(0.98, first.Score, 2);
            Assert.Equal(0.98, first.EmbeddingScore!.Value, 2);
            Assert.Equal(3, first.SampleCount);

            var second = result.Matches[1];
            Assert.Equal(10.0, second.StartSeconds, 3);
            Assert.Equal(10.5, second.EndSeconds, 3);
            Assert.Equal(10.5, second.PeakSeconds, 3);
            Assert.Equal(0.94, second.Score, 2);
            Assert.Equal(2, second.SampleCount);
        }
        finally
        {
            foreach (var (_, f) in frames)
                f.Dispose();
        }
    }

    [Fact]
    public void FindSimilarInFrames_PerceptualHashFallback_DetectsBannerAcrossVariedBackgrounds()
    {
        using var example = PerceptualHashTests.CreatePatternFrame(128, 128, seed: 101, withBanner: true);
        var frames = new List<(double, VideoFrame)>
        {
            (0.0, PerceptualHashTests.CreatePatternFrame(128, 128, seed: 11, withBanner: false)),
            (0.5, PerceptualHashTests.CreatePatternFrame(128, 128, seed: 12, withBanner: false)),
            (1.0, PerceptualHashTests.CreatePatternFrame(128, 128, seed: 202, withBanner: true)),
            (1.5, PerceptualHashTests.CreatePatternFrame(128, 128, seed: 203, withBanner: true)),
            (2.0, PerceptualHashTests.CreatePatternFrame(128, 128, seed: 13, withBanner: false)),
            (5.0, PerceptualHashTests.CreatePatternFrame(128, 128, seed: 303, withBanner: true)),
            (5.5, PerceptualHashTests.CreatePatternFrame(128, 128, seed: 14, withBanner: false)),
        };

        try
        {
            using var detector = new VisualSimilarityDetector(cache: new VisualSearchCache(Path.Combine(_root, "fallback-cache")));
            var result = detector.FindSimilarInFrames(
                "tekken-clip",
                frames,
                example,
                new VisualSimilarityOptions
                {
                    MinScore = 0.76,
                    MergeGapSeconds = 1.0,
                    SampleFps = 2.0,
                });

            Assert.Equal(VisualSimilarityBackends.PerceptualHashFallback, result.Backend);
            Assert.Equal("perceptual-hash-v1", result.ModelId);
            Assert.Equal(0, result.EmbeddedFrames);
            Assert.Equal(2, result.Matches.Count);
            Assert.Equal(1.0, result.Matches[0].StartSeconds, 3);
            Assert.Equal(1.5, result.Matches[0].EndSeconds, 3);
            Assert.Equal(5.0, result.Matches[1].StartSeconds, 3);
            Assert.Null(result.Matches[0].EmbeddingScore);
        }
        finally
        {
            foreach (var (_, f) in frames)
                f.Dispose();
        }
    }

    [Fact]
    public async Task FindSimilarFramesAsync_SecondRunIsServedFromCacheAndInvalidatesWhenMediaChanges()
    {
        var mediaPath = Path.Combine(_root, "set.mp4");
        File.WriteAllText(mediaPath, "version-1-bytes");
        var cache = new VisualSearchCache(Path.Combine(_root, "cache-test"));

        var decodeCount = 0;
        var embedCount = 0;
        var source = new DelegateFrameSource((_, t) =>
        {
            decodeCount++;
            var isKo = t is >= 2.0 and <= 3.0;
            return PerceptualHashTests.CreatePatternFrame(64, 64, seed: (int)(t * 10) + 1, withBanner: isKo);
        });
        var embedder = new StubSemanticEmbedder
        {
            ModelId = SearchIndexConfig.TargetModelId,
            EmbeddingDim = 2,
            Status = SemanticEmbedderStatus.Ready,
            Mode = SemanticSearchMode.Model,
            EncodesPixels = true,
            Frame = frame =>
            {
                embedCount++;
                // Check banner pixel at center (32, 32)
                var centerIdx = (32 * 64 + 32) * 4;
                var isBanner = frame.Data[centerIdx] > 170 && frame.Data[centerIdx + 1] < 60 && frame.Data[centerIdx + 2] < 60;
                return isBanner ? [1.0f, 0.0f] : [0.0f, 1.0f];
            },
        };

        var asset = new VisualSearchAsset("set-1", "set.mp4", ClipType.video, mediaPath, DurationSeconds: 5.0);
        using var example = PerceptualHashTests.CreatePatternFrame(64, 64, seed: 77, withBanner: true);
        var options = new VisualSimilarityOptions
        {
            SampleFps = 2.0,
            MinScore = 0.80,
            UsePerceptualHashPrefilter = false,
            CacheScope = "cache-unit",
        };

        using var detector = new VisualSimilarityDetector(source, cache, embedder);

        // Run 1: cold
        var first = await detector.FindSimilarFramesAsync([asset], VisualSimilarityExample.FromFrame(example), options);
        Assert.False(first.FromCache);
        Assert.Equal(VisualSimilarityBackends.Siglip2, first.Backend);
        Assert.Single(first.Matches);
        Assert.Equal(2.0, first.Matches[0].StartSeconds, 3);
        Assert.Equal(3.0, first.Matches[0].EndSeconds, 3);
        var coldDecodes = decodeCount;
        var coldEmbeds = embedCount;
        Assert.True(coldDecodes >= 10);
        Assert.True(coldEmbeds >= 11); // 1 example + 10 frames

        // Run 2: warm cache (0 target decodes, only 1 example encode)
        var second = await detector.FindSimilarFramesAsync([asset], VisualSimilarityExample.FromFrame(example), options);
        Assert.True(second.FromCache);
        Assert.Equal(coldDecodes, decodeCount);
        Assert.Equal(coldEmbeds + 1, embedCount);
        Assert.Equal(0, second.EmbeddedFrames);
        Assert.Equal(first.Matches.Count, second.Matches.Count);
        Assert.Equal(first.Matches[0].PeakSeconds, second.Matches[0].PeakSeconds, 3);

        // Modify source file -> fingerprint changes -> cache invalidates cleanly
        File.WriteAllText(mediaPath, "version-2-bytes-longer-payload");
        var third = await detector.FindSimilarFramesAsync([asset], VisualSimilarityExample.FromFrame(example), options);
        Assert.False(third.FromCache);
        Assert.True(decodeCount > coldDecodes);
    }

    [Fact]
    public async Task FindSimilarFramesAsync_SupportsImagePathAndMediaTimestampExamples()
    {
        var mediaPath = Path.Combine(_root, "clip.mp4");
        var refImagePath = Path.Combine(_root, "ko-ref.png");
        File.WriteAllText(mediaPath, "clip-data");
        File.WriteAllText(refImagePath, "ref-img");

        var source = new DelegateFrameSource((path, t) =>
        {
            if (path == refImagePath)
                return PerceptualHashTests.CreatePatternFrame(96, 96, seed: 73, withBanner: true);
            return PerceptualHashTests.CreatePatternFrame(96, 96, seed: (int)(t * 10) + 5, withBanner: t is >= 1.0 and <= 1.5);
        });

        var asset = new VisualSearchAsset("clip-a", "clip.mp4", ClipType.video, mediaPath, DurationSeconds: 3.0);
        using var detector = new VisualSimilarityDetector(source, new VisualSearchCache(Path.Combine(_root, "ex-cache")));
        var opts = new VisualSimilarityOptions { SampleFps = 2.0, MinScore = 0.76, ForceRecompute = true };

        var byImage = await detector.FindSimilarFramesAsync([asset], VisualSimilarityExample.FromImagePath(refImagePath), opts);
        Assert.Single(byImage.Matches);
        Assert.Equal(1.0, byImage.Matches[0].StartSeconds, 3);

        var byMediaTimestamp = await detector.FindSimilarFramesAsync([asset], VisualSimilarityExample.FromMediaTimestamp(mediaPath, 1.0), opts);
        Assert.Single(byMediaTimestamp.Matches);
        Assert.Equal(1.0, byMediaTimestamp.Matches[0].StartSeconds, 3);
    }

    [Fact]
    public async Task FindSimilarFramesAsync_HonorsMaxResultsChronologicalOrderProgressAndCancellation()
    {
        var mediaPath = Path.Combine(_root, "multi.mp4");
        File.WriteAllText(mediaPath, "multi-data");

        var source = new DelegateFrameSource((_, t) =>
        {
            var f = PerceptualHashTests.CreatePatternFrame(32, 32, seed: 1, withBanner: true);
            // Encode timestamp index in pixel 0
            f.Data[0] = (byte)Math.Round(t * 2);
            return f;
        });

        var embedder = new StubSemanticEmbedder
        {
            ModelId = SearchIndexConfig.TargetModelId,
            EmbeddingDim = 2,
            Status = SemanticEmbedderStatus.Ready,
            Mode = SemanticSearchMode.Model,
            EncodesPixels = true,
            Frame = f => f.Data[0] switch
            {
                255 => [1.0f, 0.0f],
                0 => [0.85f, 0.5268f], // t=0.0
                6 => [0.99f, 0.1411f], // t=3.0 (highest)
                12 => [0.92f, 0.3919f], // t=6.0 (second highest)
                _ => [0.0f, 1.0f],
            },
        };

        using var example = PerceptualHashTests.CreatePatternFrame(32, 32, seed: 1, withBanner: true);
        example.Data[0] = 255;

        var asset = new VisualSearchAsset("m1", "multi.mp4", ClipType.video, mediaPath, DurationSeconds: 7.0);
        using var detector = new VisualSimilarityDetector(source, new VisualSearchCache(Path.Combine(_root, "order-cache")), embedder);

        var reported = new List<double>();
        var progress = new SyncProgress(reported.Add);

        var result = await detector.FindSimilarFramesAsync(
            [asset],
            VisualSimilarityExample.FromFrame(example),
            new VisualSimilarityOptions
            {
                SampleFps = 2.0,
                MinScore = 0.80,
                MaxResults = 2,
                MergeGapSeconds = 0.5,
                UsePerceptualHashPrefilter = false,
            },
            progress);

        // Keeps top 2 by score (t=3.0 and t=6.0), ordered chronologically.
        Assert.Equal(2, result.Matches.Count);
        Assert.Equal(3.0, result.Matches[0].PeakSeconds, 3);
        Assert.Equal(6.0, result.Matches[1].PeakSeconds, 3);
        Assert.NotEmpty(reported);
        Assert.Equal(1.0, reported[^1], 6);

        using var cts = new CancellationTokenSource();
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            detector.FindSimilarFramesAsync([asset], VisualSimilarityExample.FromFrame(example), cancellationToken: cts.Token));
    }

    [Fact]
    public void FindSimilarInFrames_LongSequencePrefilterShortlistsAndDeduplicatesWhileKeepingMatches()
    {
        // 300 frames (> FullEmbedFrameBudget = 240) with static stretches + 3 distinct banner bursts.
        using var example = PerceptualHashTests.CreatePatternFrame(64, 64, seed: 101, withBanner: true);
        var frames = new List<(double, VideoFrame)>(300);
        var bannerFrames = new HashSet<int> { 40, 41, 140, 141, 260, 261 };
        for (var i = 0; i < 300; i++)
        {
            var isBanner = bannerFrames.Contains(i);
            // Repeat non-banner background seeds in runs of 5 to simulate static gameplay/menu holds.
            var seed = isBanner ? 200 + i : (i / 5) + 1;
            var f = PerceptualHashTests.CreatePatternFrame(64, 64, seed: seed, withBanner: isBanner);
            // Tag channel 3 alpha? Keep 255; tag pixel(0,0) red slightly won't hurt, or check banner center.
            frames.Add((i * 0.5, f));
        }

        try
        {
            var embedCalls = 0;
            var embedder = new StubSemanticEmbedder
            {
                ModelId = SearchIndexConfig.TargetModelId,
                EmbeddingDim = 2,
                Status = SemanticEmbedderStatus.Ready,
                Mode = SemanticSearchMode.Model,
                EncodesPixels = true,
                Frame = frame =>
                {
                    embedCalls++;
                    var centerIdx = (32 * 64 + 32) * 4;
                    var isBanner = frame.Data[centerIdx] > 170 && frame.Data[centerIdx + 1] < 60 && frame.Data[centerIdx + 2] < 60;
                    return isBanner ? [1.0f, 0.0f] : [0.0f, 1.0f];
                },
            };

            using var detector = new VisualSimilarityDetector(cache: new VisualSearchCache(Path.Combine(_root, "long-cache")), embedder: embedder);
            var result = detector.FindSimilarInFrames(
                "long-vod",
                frames,
                example,
                new VisualSimilarityOptions
                {
                    SampleFps = 2.0,
                    MinScore = 0.85,
                    MergeGapSeconds = 1.0,
                    UsePerceptualHashPrefilter = true,
                });

            Assert.Equal(300, result.SampledFrames);
            Assert.True(result.EmbeddedFrames < result.SampledFrames,
                $"Expected perceptual-hash first pass + deduplication to embed fewer than {result.SampledFrames} frames, got {result.EmbeddedFrames}.");
            Assert.Equal(3, result.Matches.Count);
            Assert.Equal(20.0, result.Matches[0].StartSeconds, 3);
            Assert.Equal(70.0, result.Matches[1].StartSeconds, 3);
            Assert.Equal(130.0, result.Matches[2].StartSeconds, 3);
            Assert.True(embedCalls < 300);
        }
        finally
        {
            foreach (var (_, f) in frames)
                f.Dispose();
        }
    }

    [Fact]
    public async Task VisualSearchService_FindSimilarFramesAsync_WorksAlongsideExistingSearchAsync()
    {
        var bluePath = Path.Combine(_root, "blue.mp4");
        File.WriteAllText(bluePath, "blue-video");
        var source = new DelegateFrameSource((_, t) =>
            PerceptualHashTests.CreatePatternFrame(64, 64, seed: t < 1.0 ? 1 : 2, withBanner: t is >= 1.0 and <= 1.5));
        var service = new VisualSearchService(source, new VisualSearchCache(Path.Combine(_root, "svc-cache")));
        var asset = new VisualSearchAsset("v1", "blue.mp4", ClipType.video, bluePath, DurationSeconds: 2.5);

        using var example = PerceptualHashTests.CreatePatternFrame(64, 64, seed: 2, withBanner: true);
        var sim = await service.FindSimilarFramesAsync(
            [asset],
            VisualSimilarityExample.FromFrame(example),
            new VisualSimilarityOptions { SampleFps = 2.0, MinScore = 0.76 });

        Assert.Equal(VisualSimilarityBackends.PerceptualHashFallback, sim.Backend);
        Assert.Single(sim.Matches);
        Assert.Equal(1.0, sim.Matches[0].StartSeconds, 3);

        // Existing free-text semantic search continues working seamlessly.
        var semantic = await service.SearchAsync(new VisualSearchRequest("svc-text", [asset], "blue sky"));
        Assert.Equal("ok", semantic.Status);
        Assert.Equal("semantic", semantic.QueryKind);
    }

    private sealed class DelegateFrameSource(Func<string, double, VideoFrame> factory) : IFrameSource
    {
        public Task<VideoFrame> GetFrameAsync(string path, double sourceSeconds, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult(factory(path, sourceSeconds));
        }
    }

    private sealed class SyncProgress(Action<double> onReport) : IProgress<double>
    {
        public void Report(double value) => onReport(value);
    }
}
