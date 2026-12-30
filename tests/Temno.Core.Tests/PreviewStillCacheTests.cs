using Temno.Core.IO;
using Temno.Core.Models;
using Temno.Media;
using Temno.Media.Cache;
using Temno.Media.Playback;
using Xunit;

namespace Temno.Core.Tests;

public sealed class PreviewStillCacheTests : IDisposable
{
    private readonly string _root = FfmpegFixture.CreateTempDirectory();
    private readonly FrameBufferPool _pool = new();
    private int _decodes;

    [Fact]
    public async Task SimultaneousStillPrerollsLeaveCapacityForDemandAndCancelCleanly()
    {
        var probe = new HoldingProbe();
        using var source = new SequentialFrameSource(probe: probe);
        using var stop = new CancellationTokenSource();
        var plan = new PreviewPreroll(source, new Timeline(), new MediaResolver(() => new MediaManifest(), () => null), _ => null);
        var tasks = Enumerable.Range(0, 6).Select(i => plan.WarmAsync(
            new PrerollTarget(Source($"{i}.png", 1), 0, 154) { IsStill = true }, stop.Token)).ToArray();
        try
        {
            await probe.Pair.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(2, Volatile.Read(ref probe.Calls));
            var current = source.ShareStillFrameAsync(Source("current.png", 1), stop.Token);
            Assert.Equal(3, Volatile.Read(ref probe.Calls));
            stop.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => current);
            await Task.WhenAll(tasks).WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(3, probe.Calls);
        }
        finally { stop.Cancel(); }
    }

    private sealed class HoldingProbe : IMediaProbe
    {
        public int Calls;
        public readonly TaskCompletionSource Pair = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async Task<MediaProbeResult> ProbeAsync(string path, CancellationToken cancellationToken = default)
        {
            if (Interlocked.Increment(ref Calls) == 2) Pair.TrySetResult();
            await Task.Delay(Timeout.Infinite, cancellationToken);
            throw new InvalidOperationException();
        }
    }

    public void Dispose() => FfmpegFixture.DeleteTempDirectory(_root);

    private string Source(string name, byte pixel)
    {
        var path = Path.Combine(_root, name);
        File.WriteAllBytes(path, [pixel]);
        return path;
    }

    private Task<VideoFrame> Decode(string path, int dimension, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        Interlocked.Increment(ref _decodes);
        var frame = _pool.Rent(dimension, 1, "bgra");
        frame.Data.AsSpan().Fill(File.ReadAllBytes(path)[0]);
        return Task.FromResult(frame);
    }

    [Fact]
    public async Task LruTracksBytesAndNeverRecyclesHeldPixels()
    {
        var a = Source("a.png", 11);
        var b = Source("b.png", 22);
        var c = Source("c.png", 33);
        using var cache = new PreviewStillCache(12, Decode);
        var evictions = 0;
        cache.Evicted = () => evictions++;
        using var held = await cache.ReadAsync(a, 2, default);
        using var second = await cache.ReadAsync(b, 1, default);
        using (var hit = await cache.ReadAsync(a, 2, default))
        {
            Assert.NotSame(held, hit);
            Assert.Same(held.Data, hit.Data);
        }
        using var latest = await cache.ReadAsync(c, 1, default);
        Assert.Equal(1, evictions);
        Assert.Equal(12, cache.Bytes);
        using var reread = await cache.ReadAsync(b, 1, default);
        Assert.Equal(4, _decodes);
        Assert.Equal(2, evictions);
        Assert.Equal(8, cache.Bytes);
        Assert.Equal(11, held.Data[0]);
        Assert.Equal(22, second.Data[0]);
        Assert.Equal(33, latest.Data[0]);
        Assert.NotSame(second.Data, reread.Data);
        cache.Dispose();
        Assert.Equal(0, cache.Bytes);
        Assert.Equal(11, held.Data[0]);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cache.ReadAsync(a, 1, default));
    }

    [Fact]
    public async Task LargerThanBudgetIsReturnedButNeverRetained()
    {
        var path = Source("large.png", 4);
        using var cache = new PreviewStillCache(8, Decode);
        using var first = await cache.ReadAsync(path, 3, default);
        using var second = await cache.ReadAsync(path, 3, default);
        Assert.NotSame(first.Data, second.Data);
        Assert.Equal(2, _decodes);
        Assert.Equal(0, cache.Bytes);
    }

    [Fact]
    public async Task NewDimensionReplacementRelinkAndDeletionNeverServeStalePixels()
    {
        var path = Source("a.png", 5);
        var link = Source("b.png", 6);
        using var cache = new PreviewStillCache(64, Decode);
        using var original = await cache.ReadAsync(path, 2, default);
        using var larger = await cache.ReadAsync(path, 3, default);
        Assert.Equal(3, larger.Width);
        using var relinked = await cache.ReadAsync(link, 2, default);
        Assert.Equal(6, relinked.Data[0]);
        File.WriteAllBytes(path, [7, 8]);
        using var changed = await cache.ReadAsync(path, 2, default);
        Assert.Equal(7, changed.Data[0]);
        Assert.Equal(5, original.Data[0]);
        Assert.Equal(4, _decodes);
        File.Delete(path);
        await Assert.ThrowsAsync<FileNotFoundException>(() => cache.ReadAsync(path, 2, default));
    }

    [Fact]
    public async Task ConcurrentSubscribersShareOneFlightAndCancellationIsIndividual()
    {
        var path = Source("shared.png", 47);
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var cache = new PreviewStillCache(8, async (p, n, token) =>
        {
            await gate.Task.WaitAsync(token);
            return await Decode(p, n, token);
        });
        using var stop = new CancellationTokenSource();
        var first = cache.ReadAsync(path, 2, stop.Token);
        var tasks = Enumerable.Range(0, 64).Select(_ => cache.ReadAsync(path, 2, default)).ToArray();
        stop.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first);
        gate.SetResult();
        var frames = await Task.WhenAll(tasks).WaitAsync(TimeSpan.FromSeconds(5));
        try
        {
            Assert.Equal(1, _decodes);
            Assert.Equal(8, cache.Bytes);
            Assert.All(frames, f => Assert.Same(frames[0].Data, f.Data));
            Assert.Equal(64, frames.Distinct().Count());
            cache.Clear();
            Assert.Equal(0, _pool.RetainedCount);
        }
        finally { foreach (var frame in frames) frame.Dispose(); }
        Assert.Equal(1, _pool.RetainedCount);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ResetOrLastReaderCancelsTheWorkerAndRetryStartsFresh(bool reset)
    {
        var path = Source("restart.png", 1);
        var exited = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var runs = 0;
        using var cache = new PreviewStillCache(24, async (p, n, token) =>
        {
            if (Interlocked.Increment(ref runs) == 1)
            {
                try { await Task.Delay(Timeout.Infinite, token); }
                finally { exited.TrySetResult(); }
            }
            return await Decode(p, n, token);
        });
        using var stop = new CancellationTokenSource();
        var first = cache.ReadAsync(path, 1, stop.Token);
        if (reset) cache.Clear(); else stop.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first.WaitAsync(TimeSpan.FromSeconds(5)));
        await exited.Task.WaitAsync(TimeSpan.FromSeconds(5));
        using var retry = await cache.ReadAsync(path, 1, default);
        Assert.Equal(2, runs);
        Assert.Equal(4, cache.Bytes);
    }

    [Fact]
    public async Task ReplacementDuringDecodeRejectsTheResultAndReleasesIt()
    {
        var path = Source("pending.png", 1);
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var cache = new PreviewStillCache(8, async (p, n, token) =>
        {
            var stale = await Decode(p, n, token);
            await gate.Task;
            return stale;
        });
        var pending = cache.ReadAsync(path, 1, default);
        File.WriteAllBytes(path, [2, 2]);
        gate.SetResult();
        await Assert.ThrowsAsync<IOException>(() => pending);
        using var current = await cache.ReadAsync(path, 1, default);
        Assert.Equal(2, current.Data[0]);
        Assert.Equal(4, cache.Bytes);
    }

    [Fact]
    public async Task PublicFramesAreIndependentAndMultipleImageLayersDoNotEvictVideo()
    {
        if (!FfmpegFixture.IsAvailable) return;
        var path = Path.Combine(_root, "rgba.png");
        await FfmpegFixture.RunAsync("-v", "error", "-f", "lavfi", "-i",
            "color=c=0x77FF44@0.5:s=320x180:d=1,format=rgba", "-frames:v", "1", "-update", "1", path);
        var video = Path.Combine(_root, "indexed.mp4");
        await FfmpegFixture.WriteIndexedClipAsync(video, "60", 3);
        using var source = new SequentialFrameSource(maxDimension: 320);
        using var atStart = await source.GetFrameAsync(video, 0);
        var requests = Enumerable.Range(0, 8).Select(_ => source.GetFrameAsync(path, 0)).ToArray();
        var frames = await Task.WhenAll(requests);
        try
        {
            Assert.Equal(1, source.StillDecodeCount);
            Assert.Equal(320 * 180 * 4, source.StillCacheBytes);
            Assert.Equal(8, frames.Select(f => f.Data).Distinct().Count());
            var alpha = frames[0].Data[3];
            Assert.InRange(alpha, 126, 129);
            frames[0].Data[3] = 0;
            using var again = await source.GetStillFrameAsync(path);
            Assert.Equal(alpha, again.Data[3]);
            for (var i = 0; i < SequentialFrameSource.MaxLivePipes + 1; i++)
            {
                var copy = Path.Combine(_root, $"copy-{i}.png");
                File.Copy(path, copy);
                await source.PrerollAsync(copy, 0);
            }
            var count = source.RestartCount;
            using var next = await source.GetFrameAsync(video, 1 / 60d);
            Assert.Equal(1, FfmpegFixture.ReadFrameIndex(next));
            Assert.Equal(count, source.RestartCount);
            Assert.Equal(1, source.LivePipeCount);
            source.MaxDimension = 160;
            Assert.Equal(0, source.StillCacheBytes);
            Assert.Equal(0, source.LivePipeCount);
            using var resized = await source.GetStillFrameAsync(path);
            Assert.Equal(160, resized.Width);
            Assert.Equal(alpha, frames[1].Data[3]);
        }
        finally { foreach (var frame in frames) frame.Dispose(); }
    }

    [Fact]
    public async Task AlternatingDistantPositionsUseTwoDecodersWithoutPreroll()
    {
        if (!FfmpegFixture.IsAvailable) return;
        var path = Path.Combine(_root, "cut.mp4");
        await FfmpegFixture.WriteIndexedClipAsync(path, "60", 4);
        using var source = new SequentialFrameSource { OutputFps = 60 };
        for (var i = 0; i < 30; i++)
        {
            var a = Math.Min(i, 14);
            var b = Math.Max(0, i - 15) + 120;
            using var left = await source.GetFrameAsync(path, a / 60d);
            using var right = await source.GetFrameAsync(path, b / 60d);
            Assert.Equal(a, FfmpegFixture.ReadFrameIndex(left));
            Assert.Equal(b, FfmpegFixture.ReadFrameIndex(right));
        }
        Assert.Equal(2, source.RestartCount);
        Assert.Equal(2, source.LivePipeCount);
    }

    [Fact]
    public async Task LargeFrameReadAheadPreservesOrderAcrossSkipsHoldsAndReset()
    {
        if (!FfmpegFixture.IsAvailable) return;
        var path = Path.Combine(_root, "large.mp4");
        await FfmpegFixture.RunAsync("-v", "error", "-f", "lavfi", "-i",
            "nullsrc=s=128x16:r=60:d=1,format=gray,geq=lum='255*gt(bitand(N,pow(2,floor(X/8))),0)',pad=1280:720:0:352",
            "-c:v", "libx264", "-pix_fmt", "yuv420p", "-preset", "ultrafast", "-qp", "0", path);
        using var source = new SequentialFrameSource(maxDimension: 1280) { OutputFps = 60 };
        using var held = await source.GetFrameAsync(path, 1 / 60d);
        foreach (var i in new[] { 2, 2, 4, 5, 8, 17, 35, 59 })
        {
            using var frame = await source.GetFrameAsync(path, i / 60d);
            Assert.Equal(i, FfmpegFixture.ReadFrameIndex(frame));
        }
        using var end = await source.GetFrameAsync(path, 1);
        Assert.Equal(59, FfmpegFixture.ReadFrameIndex(end));
        Assert.Equal(1, source.RestartCount);
        source.Reset();
        using var active = await source.GetFrameAsync(path, .5);
        Assert.Equal(30, FfmpegFixture.ReadFrameIndex(active));
        source.Dispose();
        Assert.Equal(1, FfmpegFixture.ReadFrameIndex(held));
        Assert.Equal(30, FfmpegFixture.ReadFrameIndex(active));
        Assert.Equal(0, source.LivePipeCount);
    }

    [Fact]
    public void EnteringTrimmedNestWarmsTheFirstVisibleStillsAndMapsRetimedVideoCuts()
    {
        var image = Source("overlay.png", 5);
        var movie = Source("take.mov", 6);
        var manifest = new MediaManifest { Entries = [
            new MediaManifestEntry { Id = "image", Source = MediaSource.External(image) },
            new MediaManifestEntry { Id = "movie", Source = MediaSource.External(movie) }
        ] };
        var resolver = new MediaResolver(() => manifest, () => null);
        var nest = new Timeline
        {
            Id = "nest", Fps = 60, Tracks = [
                new Track { Type = ClipType.video, Clips = [
                    new Clip { MediaRef = "image", MediaType = ClipType.image, StartFrame = 0, DurationFrames = 200 }
                ] },
                new Track { Type = ClipType.video, Clips = [
                    new Clip { MediaRef = "movie", MediaType = ClipType.video, StartFrame = 22, DurationFrames = 30, TrimStartFrame = 180 },
                    new Clip { MediaRef = "movie", MediaType = ClipType.video, StartFrame = 72, DurationFrames = 20, TrimStartFrame = 2 }
                ] }
            ]
        };
        var parent = new Timeline { Fps = 30, Tracks = [
            new Track { Type = ClipType.video, Clips = [
                new Clip { MediaRef = "nest", MediaType = ClipType.sequence, StartFrame = 25,
                    TrimStartFrame = 6, Speed = 2, DurationFrames = 12 }
            ] }
        ] };
        var planned = PlaybackPreroll.Plan(parent, 0, 70, resolver, id => id == nest.Id ? nest : null);
        Assert.Equal(2, planned.Count);
        Assert.True(planned[0].IsStill);
        Assert.Equal(25, planned[0].NeededAtFrame);
        Assert.Equal(image, planned[0].MediaPath);
        Assert.Equal(0, planned[0].SourceSeconds);
        Assert.False(planned[1].IsStill);
        Assert.Equal(28, planned[1].NeededAtFrame);
        Assert.Equal(182 / 60d, planned[1].SourceSeconds, 9);
        var whilePlaying = Assert.Single(PlaybackPreroll.Plan(parent, 25, 10, resolver, _ => nest));
        Assert.Equal(planned[1], whilePlaying);
        Assert.Empty(PlaybackPreroll.Plan(parent, 28, 30, resolver, _ => nest));
    }

    [Fact]
    public void BlockedExternalStillCannotBePrerolledFromAnUntrustedProject()
    {
        var path = Source("blocked.png", 11);
        var access = ExternalMediaAccess.Restricted(() => _root, []);
        var manifest = new MediaManifest { Entries = [
            new MediaManifestEntry { Id = "image", Source = MediaSource.External(path) }
        ] };
        var resolver = new MediaResolver(() => manifest, () => _root, access);
        var timeline = new Timeline { Fps = 30, Tracks = [
            new Track { Type = ClipType.video, Clips = [
                new Clip { MediaRef = "image", MediaType = ClipType.image, StartFrame = 20, DurationFrames = 50 }
            ] }
        ] };
        Assert.Empty(PlaybackPreroll.Plan(timeline, 0, 30, resolver, _ => null));
    }


    [Fact]
    public async Task AbandonedPrerollsMakeRoomForNewCutWithoutWaitingForExpiry()
    {
        if (!FfmpegFixture.IsAvailable) return;
        var path = Path.Combine(_root, "jumps.mp4");
        await FfmpegFixture.WriteIndexedClipAsync(path, "60", SequentialFrameSource.MaxLivePipes + 2);
        using var source = new SequentialFrameSource { OutputFps = 60 };
        using var first = new CancellationTokenSource();
        for (var i = 0; i < SequentialFrameSource.MaxLivePipes; i++)
            await source.PrerollAsync(path, i, first.Token);
        Assert.Equal(SequentialFrameSource.MaxLivePipes, source.PrerollCount);
        first.Cancel();
        var cut = SequentialFrameSource.MaxLivePipes + 1;
        await source.PrerollAsync(path, cut);
        Assert.Equal(SequentialFrameSource.MaxLivePipes + 1, source.PrerollCount);
        using var atCut = await source.GetFrameAsync(path, cut);
        Assert.Equal(cut * 60, FfmpegFixture.ReadFrameIndex(atCut));
        Assert.Equal(0, source.RestartCount);
        Assert.Equal(SequentialFrameSource.MaxLivePipes, source.LivePipeCount);
    }

    [Fact]
    public async Task StoppedFrameKeysPreserveExactSourceSecondsAndEvictLeastRecent()
    {
        var path = Source("positions.mp4", 3);
        using var cache = new PreviewStillCache(8, (file, size, _, token) => Decode(file, size, token));
        var firstTime = 1d / 24;
        var nextTime = Math.BitIncrement(firstTime);
        using var first = await cache.ReadAsync(path, 1, default, firstTime);
        using var second = await cache.ReadAsync(path, 1, default, nextTime);
        Assert.NotSame(first.Data, second.Data);
        using var recent = await cache.ReadAsync(path, 1, default, firstTime);
        Assert.Same(first.Data, recent.Data);
        using var third = await cache.ReadAsync(path, 1, default, 7);
        using var reloaded = await cache.ReadAsync(path, 1, default, nextTime);
        Assert.NotSame(second.Data, reloaded.Data);
        Assert.Equal(4, _decodes);
        Assert.Equal(8, cache.Bytes);
        File.WriteAllBytes(path, [7, 4]);
        using var changed = await cache.ReadAsync(path, 1, default, nextTime);
        Assert.Equal(7, changed.Data[0]);
        Assert.Equal(3, reloaded.Data[0]);
        Assert.Equal(5, _decodes);
    }

    [Fact]
    public async Task StoppedSeeksReuseLeasesAfterVideoMovesAndSurviveResetOnlyForCurrentReaders()
    {
        if (!FfmpegFixture.IsAvailable) return;
        var path = Path.Combine(_root, "seeks.mp4");
        await FfmpegFixture.WriteIndexedClipAsync(path, "60", 2);
        using var source = new SequentialFrameSource { OutputFps = 60 };
        var hits = 0;
        source.SeekCacheHit = () => hits++;
        using var first = await source.GetSeekFrameAsync(path, 0, default);
        Assert.True(first.IsPooled);
        using var next = await source.GetFrameAsync(path, .5);
        Assert.Equal(30, FfmpegFixture.ReadFrameIndex(next));
        Assert.Equal(first.Data.LongLength, source.SeekCacheBytes);
        var starts = source.RestartCount;
        using var back = await source.GetSeekFrameAsync(path, 0, default);
        Assert.Equal(1, hits);
        Assert.NotSame(first, back);
        Assert.Same(first.Data, back.Data);
        Assert.Equal(starts, source.RestartCount);
        using var other = await source.GetSeekFrameAsync(path, 1, default);
        Assert.Equal(60, FfmpegFixture.ReadFrameIndex(other));
        Assert.Equal(first.Data.LongLength * 2, source.SeekCacheBytes);
        source.MaxDimension = 64;
        Assert.Equal(0, source.SeekCacheBytes);
        using var smaller = await source.GetSeekFrameAsync(path, 0, default);
        Assert.Equal(64, smaller.Width);
        source.Reset();
        Assert.Equal(0, source.SeekCacheBytes);
        Assert.Equal(0, FfmpegFixture.ReadFrameIndex(back));
        Assert.Equal(60, FfmpegFixture.ReadFrameIndex(other));
        source.Dispose();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => source.GetSeekFrameAsync(path, 0, default));
    }

    [Fact]
    public async Task ProxyEligibleSeekNeverPinsAnOriginalOverAFutureProxy()
    {
        if (!FfmpegFixture.IsAvailable) return;
        var path = Path.Combine(_root, "proxy.mp4");
        await FfmpegFixture.WriteIndexedClipAsync(path, "60", 1);
        var cache = new ProxyCache(new MediaCachePaths(Path.Combine(_root, "cache")));
        using var proxies = new ProxySourceSelector(cache, 64, (_, _, _, _) =>
            Task.FromException(new InvalidOperationException("Fixture keeps the original.")));
        using var source = new SequentialFrameSource(maxDimension: 64, proxies: proxies);
        using var frame = await source.GetSeekFrameAsync(path, 0, default);
        Assert.Equal(64, frame.Width);
        Assert.Equal(0, source.SeekCacheBytes);
    }
}
