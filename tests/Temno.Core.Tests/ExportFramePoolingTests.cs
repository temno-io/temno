using System.Security.Cryptography;
using Temno.Core.IO;
using Temno.Core.Models;
using Temno.Media;
using Temno.Media.Compositing;
using Temno.Media.Export;
using Xunit;

namespace Temno.Core.Tests;

/// <summary>
/// Export decoding reads into recycled buffers and decodes distinct media paths at the same time.
/// <para>
/// The pipe keeps its own handle on the last frame it read and every caller gets a share of it,
/// so a caller's dispose can never return pixels to the pool that the pipe will hand out again,
/// and a buffer somebody still holds is never overwritten. The indexed clips burn the source frame
/// number into every picture, so a recycled buffer shows up as the wrong number, not as a
/// statistical difference.
/// </para>
/// </summary>
public sealed class ExportFramePoolingTests
{
    private const int Fps = 30;

    [Fact]
    public async Task HeldFrames_KeepTheirPixels_WhileThePipeReadsOn_AndReleasedBuffersAreReused()
    {
        if (!FfmpegFixture.IsAvailable) return;

        var directory = FfmpegFixture.CreateTempDirectory();
        try
        {
            var clip = Path.Combine(directory, "indexed.mp4");
            await FfmpegFixture.WriteIndexedClipAsync(clip, "30", seconds: 3);

            using var source = new ExportFrameSource();
            var held = new Queue<(VideoFrame Frame, int Index)>();
            for (var n = 0; n < 60; n++)
            {
                var frame = await source.GetFrameAsync(clip, n / (double)Fps);
                Assert.True(frame.IsPooled, "export frames must come from the pool");
                Assert.Equal(n, FfmpegFixture.ReadFrameIndex(frame));
                held.Enqueue((frame, n));

                foreach (var (still, index) in held)
                    Assert.Equal(index, FfmpegFixture.ReadFrameIndex(still));

                if (held.Count > 5)
                    held.Dequeue().Frame.Dispose();
            }

            while (held.Count > 0)
                held.Dequeue().Frame.Dispose();

            // Five held, the pipe's last frame, and the one being read: without the pool this is 60.
            Assert.InRange(source.FramePool.AllocatedCount, 1, 8);
            Assert.Equal(1, source.RestartCount);
        }
        finally
        {
            FfmpegFixture.DeleteTempDirectory(directory);
        }
    }

    [Fact]
    public async Task Duplicates_AndEndOfStream_SharePixels_AndSurviveAnyDisposalOrder()
    {
        if (!FfmpegFixture.IsAvailable) return;

        var directory = FfmpegFixture.CreateTempDirectory();
        try
        {
            var clip = Path.Combine(directory, "indexed.mp4");
            await FfmpegFixture.WriteIndexedClipAsync(clip, "30", seconds: 1);

            var source = new ExportFrameSource();
            VideoFrame? first = null;
            for (var n = 0; n <= 10; n++)
            {
                first?.Dispose();
                first = await source.GetFrameAsync(clip, n / (double)Fps);
            }

            // A duplicate timestamp is a second handle on the same pixels, not a copy.
            var again = await source.GetFrameAsync(clip, 10 / (double)Fps);
            Assert.Same(first!.Data, again.Data);
            first.Dispose();
            first.Dispose();   // idempotent per handle: must not release the pipe's or again's
            Assert.Equal(10, FfmpegFixture.ReadFrameIndex(again));

            var next = await source.GetFrameAsync(clip, 11 / (double)Fps);
            Assert.NotSame(again.Data, next.Data);
            Assert.Equal(10, FfmpegFixture.ReadFrameIndex(again));
            Assert.Equal(11, FfmpegFixture.ReadFrameIndex(next));
            again.Dispose();

            // Walk well past the end of the 1 s clip. Every frame from there on is the last picture,
            // shared rather than copied.
            var tail = new List<VideoFrame>();
            for (var n = 12; n < 50; n++)
            {
                var frame = await source.GetFrameAsync(clip, n / (double)Fps);
                if (n < 35) frame.Dispose();
                else tail.Add(frame);
            }

            next.Dispose();
            var final = FfmpegFixture.ReadFrameIndex(tail[0]);
            Assert.InRange(final, 28, 30);
            Assert.All(tail, frame => Assert.Same(tail[0].Data, frame.Data));
            var order = Enumerable.Range(0, tail.Count).OrderBy(i => (i * 7) % tail.Count).ToList();
            foreach (var i in order.Take(order.Count / 2))
            {
                tail[i].Dispose();
                foreach (var j in order.Skip(order.Count / 2))
                    Assert.Equal(final, FfmpegFixture.ReadFrameIndex(tail[j]));
            }

            // Disposing the source while callers hold frames leaves those frames whole.
            source.Dispose();
            foreach (var j in order.Skip(order.Count / 2))
            {
                Assert.Equal(final, FfmpegFixture.ReadFrameIndex(tail[j]));
                tail[j].Dispose();
            }
        }
        finally
        {
            FfmpegFixture.DeleteTempDirectory(directory);
        }
    }

    /// <summary>
    /// Recycling buffers must not change a single byte: a decode that holds every frame (nothing can
    /// be recycled) and one that disposes each frame at once (every buffer is reused) hash the same.
    /// 960x540 RGBA is larger than the 1 MiB pipe buffer, so every read wraps it.
    /// </summary>
    [Fact]
    public async Task RecycledBuffers_DecodeByteIdenticalFrames()
    {
        if (!FfmpegFixture.IsAvailable) return;

        var directory = FfmpegFixture.CreateTempDirectory();
        try
        {
            var clip = Path.Combine(directory, "clip.mp4");
            await FfmpegFixture.WriteTestClipAsync(clip, Fps, seconds: 2, width: 960, height: 540);

            var heldHashes = new List<string>();
            var held = new List<VideoFrame>();
            using (var source = new ExportFrameSource())
            {
                for (var n = 0; n < 2 * Fps; n++)
                {
                    var frame = await source.GetFrameAsync(clip, n / (double)Fps);
                    held.Add(frame);
                    heldHashes.Add(Convert.ToHexString(SHA256.HashData(frame.Data)));
                }

                Assert.Equal(2 * Fps, held.Select(f => f.Data).Distinct().Count());
            }

            var recycledHashes = new List<string>();
            long allocated;
            using (var source = new ExportFrameSource())
            {
                for (var n = 0; n < 2 * Fps; n++)
                {
                    using var frame = await source.GetFrameAsync(clip, n / (double)Fps);
                    recycledHashes.Add(Convert.ToHexString(SHA256.HashData(frame.Data)));
                }

                allocated = source.FramePool.AllocatedCount;
            }

            Assert.Equal(heldHashes, recycledHashes);
            Assert.True(heldHashes.Distinct().Count() > Fps, "the clip must change from frame to frame");
            Assert.InRange(allocated, 1, 3);
            for (var i = 0; i < held.Count; i++)
                Assert.Equal(heldHashes[i], Convert.ToHexString(SHA256.HashData(held[i].Data)));
            held.ForEach(f => f.Dispose());
        }
        finally
        {
            FfmpegFixture.DeleteTempDirectory(directory);
        }
    }

    /// <summary>
    /// Pipes that have gone quiet are trimmed back to the idle limit, oldest first, and a frame a
    /// caller still holds outlives the pipe that read it.
    /// </summary>
    [Fact]
    public async Task Eviction_TrimsQuietPipes_AndHeldFramesOutliveTheirPipe()
    {
        if (!FfmpegFixture.IsAvailable) return;

        var directory = FfmpegFixture.CreateTempDirectory();
        try
        {
            var clips = await WriteIndexedClipsAsync(directory, ExportFrameSource.MaxLivePipes + 2, seconds: 3);

            using var source = new ExportFrameSource();
            using var oldest = await source.GetFrameAsync(clips[0], 0);
            for (var k = 1; k < clips.Length; k++)
                (await source.GetFrameAsync(clips[k], k / (double)Fps)).Dispose();

            // Read the last clip on alone until the others fall out of the recent window.
            var last = clips[^1];
            for (var n = clips.Length; n < clips.Length + ExportFrameSource.RecentRentsPerPipe * clips.Length + 2; n++)
            {
                using var frame = await source.GetFrameAsync(last, n / (double)Fps);
                Assert.Equal(n, FfmpegFixture.ReadFrameIndex(frame));
            }

            Assert.Equal(ExportFrameSource.MaxLivePipes, source.PipeCount);
            Assert.Equal(clips.Length, source.RestartCount);
            Assert.Equal(0, FfmpegFixture.ReadFrameIndex(oldest));

            using var reopened = await source.GetFrameAsync(clips[0], 1 / (double)Fps);
            Assert.Equal(1, FfmpegFixture.ReadFrameIndex(reopened));
            Assert.Equal(clips.Length + 1, source.RestartCount);
            Assert.Equal(0, FfmpegFixture.ReadFrameIndex(oldest));
        }
        finally
        {
            FfmpegFixture.DeleteTempDirectory(directory);
        }
    }

    /// <summary>
    /// A composite with more paths than the idle limit keeps one pipe per path while it plays, rather
    /// than evicting one every layer and restarting it on the next frame; once only one path is
    /// read, the others are trimmed back to the limit.
    /// </summary>
    [Fact]
    public async Task CompositeWiderThanTheIdleLimit_KeepsItsPipes_ThenTrimsWhenTheyGoQuiet()
    {
        if (!FfmpegFixture.IsAvailable) return;

        var directory = FfmpegFixture.CreateTempDirectory();
        try
        {
            var clips = await WriteIndexedClipsAsync(directory, ExportFrameSource.MaxLivePipes + 2, seconds: 3);
            using var source = new ExportFrameSource(new BarrierProbe(clips.Length));

            for (var n = 0; n < 20; n++)
            {
                var frames = await Task.WhenAll(clips.Select(clip =>
                    Task.Run(() => source.GetFrameAsync(clip, n / (double)Fps))));
                foreach (var frame in frames)
                {
                    Assert.Equal(n, FfmpegFixture.ReadFrameIndex(frame));
                    frame.Dispose();
                }
            }

            Assert.Equal(clips.Length, source.RestartCount);
            Assert.Equal(clips.Length, source.PipeCount);

            for (var n = 20; n < 20 + ExportFrameSource.RecentRentsPerPipe * clips.Length + 2; n++)
                (await source.GetFrameAsync(clips[0], n / (double)Fps)).Dispose();

            Assert.Equal(ExportFrameSource.MaxLivePipes, source.PipeCount);
            Assert.Equal(clips.Length, source.RestartCount);
        }
        finally
        {
            FfmpegFixture.DeleteTempDirectory(directory);
        }
    }

    [Fact]
    public async Task CancelledRequest_OpensNoPipe_AndEvictsNothing()
    {
        if (!FfmpegFixture.IsAvailable) return;

        var directory = FfmpegFixture.CreateTempDirectory();
        try
        {
            var clips = await WriteIndexedClipsAsync(directory, ExportFrameSource.MaxLivePipes + 1, seconds: 1);
            using var source = new ExportFrameSource();
            for (var k = 0; k < ExportFrameSource.MaxLivePipes; k++)
                (await source.GetFrameAsync(clips[k], 0)).Dispose();

            using var cancelled = new CancellationTokenSource();
            cancelled.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(
                () => source.GetFrameAsync(clips[^1], 0, cancelled.Token));

            Assert.Equal(ExportFrameSource.MaxLivePipes, source.PipeCount);
            using var again = await source.GetFrameAsync(clips[0], 1 / (double)Fps);
            Assert.Equal(1, FfmpegFixture.ReadFrameIndex(again));
            Assert.Equal(ExportFrameSource.MaxLivePipes, source.RestartCount);
        }
        finally
        {
            FfmpegFixture.DeleteTempDirectory(directory);
        }
    }

    /// <summary>
    /// The probe at each pipe's start waits until every path has reached it. Behind one
    /// source-wide gate only the first request could ever get there, so it would time out.
    /// </summary>
    [Theory]
    [InlineData(2)]
    [InlineData(4)]
    public async Task DistinctPaths_DecodeAtTheSameTime(int paths)
    {
        if (!FfmpegFixture.IsAvailable) return;

        var directory = FfmpegFixture.CreateTempDirectory();
        try
        {
            var clips = await WriteIndexedClipsAsync(directory, paths, seconds: 1);
            var probe = new BarrierProbe(paths);
            using var source = new ExportFrameSource(probe);

            var frames = await Task.WhenAll(clips.Select((clip, k) =>
                Task.Run(() => source.GetFrameAsync(clip, k / (double)Fps))));

            Assert.Equal(paths, probe.MaxInFlight);
            for (var k = 0; k < paths; k++)
            {
                Assert.Equal(k, FfmpegFixture.ReadFrameIndex(frames[k]));
                frames[k].Dispose();
            }
        }
        finally
        {
            FfmpegFixture.DeleteTempDirectory(directory);
        }
    }

    /// <summary>
    /// The renderer's layer fan-out reaches the decoders through the export source: two layers
    /// of a composite, and two layers inside a nested sequence, are decoding at the same moment.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ExportRender_DecodesLayersConcurrently(bool nested)
    {
        if (!FfmpegFixture.IsAvailable) return;

        var directory = FfmpegFixture.CreateTempDirectory();
        try
        {
            var clips = await WriteIndexedClipsAsync(directory, 2, seconds: 1);
            var manifest = new MediaManifest
            {
                Entries =
                [
                    new MediaManifestEntry { Id = "left", Type = ClipType.video, Source = MediaSource.External(clips[0]) },
                    new MediaManifestEntry { Id = "right", Type = ClipType.video, Source = MediaSource.External(clips[1]) },
                ],
            };
            Track Layer(string media, double centerX) => new()
            {
                Type = ClipType.video,
                Clips =
                [
                    new Clip
                    {
                        MediaRef = media, MediaType = ClipType.video, DurationFrames = Fps,
                        Transform = new Transform { CenterX = centerX, Width = 0.5 },
                    },
                ],
            };
            var layers = new Timeline { Id = "layers", Fps = Fps, Width = 256, Height = 16, Tracks = [Layer("left", 0.25), Layer("right", 0.75)] };
            var root = nested
                ? new Timeline
                {
                    Id = "root", Fps = Fps, Width = 256, Height = 16,
                    Tracks =
                    [
                        new Track
                        {
                            Type = ClipType.video,
                            Clips = [new Clip { MediaRef = layers.Id, MediaType = ClipType.sequence, SourceClipType = ClipType.video, DurationFrames = Fps }],
                        },
                    ],
                }
                : layers;

            var probe = new BarrierProbe(2);
            using var exporter = new TimelineExporter(
                new CpuCompositor(), new ExportFrameSource(probe), new MediaResolver(() => manifest, () => null),
                timelineLookup: id => id == layers.Id ? layers : null, ownsFrameSource: true);

            using var frame = await exporter.RenderFrameAsync(root, 5, 256, 16);
            Assert.NotNull(frame);
            Assert.Equal(2, probe.MaxInFlight);
        }
        finally
        {
            FfmpegFixture.DeleteTempDirectory(directory);
        }
    }

    /// <summary>
    /// Many layers at once, more paths than the source keeps idle, timestamps that repeat, step
    /// back and jump, and frames held across later reads then disposed out of order (some twice).
    /// Every held frame must still show the source frame it was returned for when it is let go.
    /// </summary>
    [Fact]
    public async Task ConcurrentLayers_WithEvictionRestartsAndOutOfOrderDisposal_NeverSeeRecycledPixels()
    {
        if (!FfmpegFixture.IsAvailable) return;

        var directory = FfmpegFixture.CreateTempDirectory();
        try
        {
            const int seconds = 4;
            var clips = await WriteIndexedClipsAsync(directory, ExportFrameSource.MaxLivePipes + 2, seconds);
            var random = new Random(20261217);
            var positions = new int[clips.Length];
            var held = new List<(VideoFrame Frame, int Index)>();

            using var source = new ExportFrameSource();
            for (var step = 0; step < 90; step++)
            {
                var requests = new List<(string Clip, int Index)>();
                foreach (var k in Enumerable.Range(0, clips.Length).OrderBy(_ => random.Next()).Take(random.Next(2, clips.Length + 1)))
                {
                    var roll = random.Next(100);
                    positions[k] = roll switch
                    {
                        < 10 => Math.Max(0, positions[k] - random.Next(1, 20)),   // back: restart
                        < 20 => positions[k],                                      // duplicate
                        < 25 => positions[k] + random.Next(70, 100),              // far jump: restart
                        _ => positions[k] + 1,                                     // forward
                    };
                    positions[k] = Math.Min(positions[k], seconds * Fps - 1);
                    requests.Add((clips[k], positions[k]));
                    if (random.Next(10) == 0)   // the same path twice in one frame
                        requests.Add((clips[k], Math.Max(0, positions[k] - random.Next(0, 3))));
                }

                var frames = await Task.WhenAll(requests.Select(r =>
                    Task.Run(() => source.GetFrameAsync(r.Clip, r.Index / (double)Fps))));
                for (var i = 0; i < frames.Length; i++)
                {
                    Assert.Equal(requests[i].Index, FfmpegFixture.ReadFrameIndex(frames[i]));
                    held.Add((frames[i], requests[i].Index));
                }

                foreach (var (frame, index) in held)
                    Assert.Equal(index, FfmpegFixture.ReadFrameIndex(frame));

                foreach (var victim in held.OrderBy(_ => random.Next()).Take(held.Count - random.Next(0, 6)).ToList())
                {
                    victim.Frame.Dispose();
                    if (random.Next(4) == 0) victim.Frame.Dispose();
                    held.Remove(victim);
                }
            }

            foreach (var (frame, index) in held)
            {
                Assert.Equal(index, FfmpegFixture.ReadFrameIndex(frame));
                frame.Dispose();
            }

            Assert.InRange(source.PipeCount, 1, clips.Length);
        }
        finally
        {
            FfmpegFixture.DeleteTempDirectory(directory);
        }
    }

    [Fact]
    public async Task Reset_WhileAPipeIsStarting_CancelsTheStart_AndServesTheRequestFromAFreshPipe()
    {
        if (!FfmpegFixture.IsAvailable) return;

        var directory = FfmpegFixture.CreateTempDirectory();
        try
        {
            var clip = (await WriteIndexedClipsAsync(directory, 1, seconds: 1))[0];
            var probe = new FirstCallPausedProbe();
            using var source = new ExportFrameSource(probe);

            var request = Task.Run(() => source.GetFrameAsync(clip, 5 / (double)Fps));
            await probe.Started.Task.WaitAsync(TimeSpan.FromSeconds(30));
            source.Reset();

            // The paused probe is never released: Reset cancels the start it belongs to.
            using var frame = await request.WaitAsync(TimeSpan.FromSeconds(30));
            Assert.False(probe.Release.Task.IsCompleted);
            Assert.Equal(5, FfmpegFixture.ReadFrameIndex(frame));
            Assert.Equal(1, source.PipeCount);
            Assert.Equal(1, source.RestartCount);
            Assert.Equal(2, probe.Calls);
        }
        finally
        {
            FfmpegFixture.DeleteTempDirectory(directory);
        }
    }

    [Fact]
    public async Task Dispose_WhileAPipeIsStarting_CancelsTheStart_AndFailsTheRequest()
    {
        if (!FfmpegFixture.IsAvailable) return;

        var directory = FfmpegFixture.CreateTempDirectory();
        try
        {
            var clip = (await WriteIndexedClipsAsync(directory, 1, seconds: 1))[0];
            var probe = new FirstCallPausedProbe();
            var source = new ExportFrameSource(probe);

            var request = Task.Run(() => source.GetFrameAsync(clip, 5 / (double)Fps));
            await probe.Started.Task.WaitAsync(TimeSpan.FromSeconds(30));
            source.Dispose();

            // The paused probe is never released: Dispose cancels the start, so no ffmpeg is launched.
            await Assert.ThrowsAsync<ObjectDisposedException>(() => request.WaitAsync(TimeSpan.FromSeconds(30)));
            Assert.Equal(0, source.PipeCount);
            Assert.Equal(0, source.RestartCount);
            Assert.Equal(1, probe.Calls);
            await Assert.ThrowsAsync<ObjectDisposedException>(() => source.GetFrameAsync(clip, 0));
        }
        finally
        {
            FfmpegFixture.DeleteTempDirectory(directory);
        }
    }

    /// <summary>A 60 fps source on a 30 fps timeline discards every other frame, into the pool.</summary>
    [Fact]
    public async Task Discards_UseThePool_NotABufferOfTheirOwn()
    {
        if (!FfmpegFixture.IsAvailable) return;

        var directory = FfmpegFixture.CreateTempDirectory();
        try
        {
            var clip = Path.Combine(directory, "sixty.mp4");
            await FfmpegFixture.WriteIndexedClipAsync(clip, "60", seconds: 1);
            var pool = new FrameBufferPool();

            using var decoder = await FfmpegPlaybackDecoder.StartAsync(
                clip, 0, 60, 128, 16, 128, 16, pixelFormat: "rgba", sizedTransport: true, framePool: pool);
            for (var n = 0; n < 20; n++)
                await decoder.DiscardFrameAsync();
            using var frame = await decoder.ReadFrameAsync();

            Assert.Equal(20, FfmpegFixture.ReadFrameIndex(frame));
            Assert.False(decoder.HasOwnDiscardBuffer);
            Assert.InRange(pool.AllocatedCount, 1, 2);

            using var source = new ExportFrameSource();
            for (var n = 0; n < Fps; n++)
            {
                using var exported = await source.GetFrameAsync(clip, n / (double)Fps);
                Assert.Equal(2 * n, FfmpegFixture.ReadFrameIndex(exported));
            }

            Assert.InRange(source.FramePool.AllocatedCount, 1, 3);
        }
        finally
        {
            FfmpegFixture.DeleteTempDirectory(directory);
        }
    }

    private static async Task<string[]> WriteIndexedClipsAsync(string directory, int count, int seconds)
    {
        var clips = Enumerable.Range(0, count).Select(k => Path.Combine(directory, $"indexed-{k}.mp4")).ToArray();
        await Task.WhenAll(clips.Select(clip => FfmpegFixture.WriteIndexedClipAsync(clip, "30", seconds)));
        return clips;
    }

    /// <summary>Holds every probe until <paramref name="parties"/> are inside at once.</summary>
    private sealed class BarrierProbe(int parties) : IMediaProbe
    {
        private readonly FfmpegMediaProbe _inner = new();
        private readonly TaskCompletionSource _all = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _entered;
        private int _inFlight;
        private int _maxInFlight;

        public int MaxInFlight => Volatile.Read(ref _maxInFlight);

        public async Task<MediaProbeResult> ProbeAsync(string path, CancellationToken cancellationToken = default)
        {
            var now = Interlocked.Increment(ref _inFlight);
            int seen;
            while ((seen = Volatile.Read(ref _maxInFlight)) < now
                   && Interlocked.CompareExchange(ref _maxInFlight, now, seen) != seen)
            {
            }

            try
            {
                if (Interlocked.Increment(ref _entered) >= parties)
                    _all.TrySetResult();
                await _all.Task.WaitAsync(TimeSpan.FromSeconds(15), cancellationToken);
                return await _inner.ProbeAsync(path, cancellationToken);
            }
            finally
            {
                Interlocked.Decrement(ref _inFlight);
            }
        }
    }

    /// <summary>Pauses the first probe until released; later probes run straight through.</summary>
    private sealed class FirstCallPausedProbe : IMediaProbe
    {
        private readonly FfmpegMediaProbe _inner = new();
        private int _calls;

        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int Calls => Volatile.Read(ref _calls);

        public async Task<MediaProbeResult> ProbeAsync(string path, CancellationToken cancellationToken = default)
        {
            if (Interlocked.Increment(ref _calls) == 1)
            {
                Started.SetResult();
                await Release.Task.WaitAsync(cancellationToken);
            }

            return await _inner.ProbeAsync(path, cancellationToken);
        }
    }
}
