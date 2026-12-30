using Temno.Core.Captions;
using Temno.Core.IO;
using Temno.Core.Models;
using Temno.Media;
using Temno.Media.Compositing;
using Temno.Media.Export;
using Temno.Media.Playback;
using Xunit;

namespace Temno.Core.Tests;

public sealed class ExportCrossDissolveTests
{
    private const int Cut = 75;
    private const int Width = 256;
    private const int Height = 64;
    private const int CaptionPixel = (Height / 2 * Width + Width / 2) * 4;

    [Theory]
    [InlineData(15, false, false, false)]
    [InlineData(30, false, false, false)]
    [InlineData(60, true, true, false)]
    [InlineData(30, true, false, true)]
    public async Task SameRecording_HoldsBothEdgesAndBlendsExactRgba_WithTwoStarts(
        int length, bool backward, bool transparent, bool startInside)
    {
        if (!FfmpegFixture.IsAvailable) return;
        var directory = FfmpegFixture.CreateTempDirectory();
        try
        {
            var path = Path.Combine(directory, "indexed.mp4");
            await FfmpegFixture.WriteIndexedClipAsync(path, "30", seconds: 10);
            var frames = await ReadInOrderAsync(path, 270);
            var a = Picture(0, backward ? 185 : 7, Cut);
            var b = Picture(Cut, backward ? 7 : 185, Cut);
            a.Opacity = 0.75;
            a.Transform = new Transform { CenterX = 0.375, Width = 0.75 };
            b.Opacity = 0.625;
            b.Transform = new Transform { CenterX = 0.625, Width = 0.75, FlipHorizontal = true };
            var caption = new Clip
            {
                MediaType = ClipType.text, TextContent = "Caption", StartFrame = Cut - 2, DurationFrames = 8,
            };
            var timeline = Edit([a, b], length);
            timeline.Tracks.Insert(0, new Track { Type = ClipType.text, Clips = [caption] });
            var cpu = new CpuCompositor(transparent);
            using var source = new ExportFrameSource();
            using var renderer = new TimelineFrameRenderer(source, Resolver(path), cpu, textRasterizer: new Caption());
            var start = Cut - length / 2;
            for (var n = startInside ? Cut - 3 : start - 3; n < start + length + 3; n++)
            {
                using var rendered = await renderer.RenderAsync(timeline, n, Width, Height);
                Assert.NotNull(rendered);
                Assert.Equal("rgba", rendered.PixelFormat);
                var expected = Reference(n, 0);
                Assert.True(rendered.Data.AsSpan().SequenceEqual(expected), $"RGBA mismatch at frame {n}");
                if (n == Cut)
                    Assert.False(rendered.Data.AsSpan().SequenceEqual(Reference(n, 1)), "Undetected one-frame slip");
            }

            Assert.Equal(2, source.RestartCount);
            Assert.InRange(source.FramePool.AllocatedCount, 2, 4);

            // Pick from a linear, index-checked decode, independently of the seek and hold logic.
            byte[] Reference(int n, int incomingOffset)
            {
                var indexA = a.TrimStartFrame + Math.Min(n, Cut - 1);
                var indexB = b.TrimStartFrame + Math.Max(0, n - Cut) + incomingOffset;
                using var outgoing = cpu.Render([new(frames[indexA], opacity: a.Opacity, transform: a.Transform)], Width, Height);
                using var incoming = cpu.Render([new(frames[indexB], opacity: b.Opacity, transform: b.Transform)], Width, Height);
                var progress = Math.Clamp((n - start) / (double)length, 0, 1);
                var rgba = new byte[outgoing.Data.Length];
                for (var i = 0; i < rgba.Length; i++)
                    rgba[i] = (byte)Math.Round(outgoing.Data[i] * (1 - progress) + incoming.Data[i] * progress);
                if (caption.Contains(n))
                    new byte[] { 233, 49, 17, 255 }.CopyTo(rgba, CaptionPixel);
                return rgba;
            }
        }
        finally
        {
            FfmpegFixture.DeleteTempDirectory(directory);
        }
    }

    [Fact]
    public async Task RepeatedJumps_KeepReadersBounded_AndResetAndDisposeReleaseBothSides()
    {
        if (!FfmpegFixture.IsAvailable) return;
        var directory = FfmpegFixture.CreateTempDirectory();
        try
        {
            var path = Path.Combine(directory, "cuts.mp4");
            await FfmpegFixture.WriteIndexedClipAsync(path, "30", seconds: 10);
            const int duration = 12;
            var clips = Enumerable.Range(0, 12)
                .Select(i => Picture(i * duration, (i % 2 == 0 ? 0 : 180) + i / 2 * duration, duration))
                .ToList();
            var timeline = Edit(clips, length: 6);
            using var source = new ExportFrameSource();
            using var renderer = new TimelineFrameRenderer(source, Resolver(path), new CpuCompositor());
            for (var n = 0; n < timeline.TotalFrames; n++)
            {
                using var frame = await renderer.RenderAsync(timeline, n, 128, 16);
                Assert.NotNull(frame);
                if (n % duration == duration / 2)
                    Assert.Equal(clips[n / duration].TrimStartFrame + duration / 2, FfmpegFixture.ReadFrameIndex(frame));
                Assert.InRange(source.PipeCount, 1, 2);
            }

            Assert.InRange(source.RestartCount, 2, clips.Count);
            Assert.InRange(source.FramePool.AllocatedCount, 2, ExportFrameSource.MaxLivePipes + 2);
            source.Reset();
            Assert.Equal(0, source.PipeCount);
            Assert.Equal(0, source.FramePool.RetainedCount);
            using var again = await renderer.RenderAsync(timeline, duration - 3, 128, 16);
            Assert.NotNull(again);
            Assert.Equal(duration - 3, FfmpegFixture.ReadFrameIndex(again));
            Assert.Equal(2, source.RestartCount);
            source.Dispose();
            Assert.Equal(0, source.PipeCount);
            Assert.Equal(0, source.FramePool.RetainedCount);
        }
        finally
        {
            FfmpegFixture.DeleteTempDirectory(directory);
        }
    }

    [Fact]
    public async Task CancelDuringDissolveStartup_ThenRetryWithoutReset()
    {
        if (!FfmpegFixture.IsAvailable) return;
        var directory = FfmpegFixture.CreateTempDirectory();
        try
        {
            var path = Path.Combine(directory, "cancel.mp4");
            await FfmpegFixture.WriteIndexedClipAsync(path, "30", seconds: 10);
            var timeline = Edit([Picture(0, 0, Cut), Picture(Cut, 185, Cut)], length: 30);
            var probe = new PausedProbe();
            using var source = new ExportFrameSource(probe);
            using var renderer = new TimelineFrameRenderer(source, Resolver(path), new CpuCompositor());
            using var cancel = new CancellationTokenSource();
            var timeout = TimeSpan.FromSeconds(30);
            var render = renderer.RenderAsync(timeline, Cut - 15, 128, 16, cancel.Token);
            await probe.Started.Task.WaitAsync(timeout);
            cancel.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => render.WaitAsync(timeout));
            using var retry = await renderer.RenderAsync(timeline, Cut - 15, 128, 16).WaitAsync(timeout);
            Assert.NotNull(retry);
            Assert.Equal(Cut - 15, FfmpegFixture.ReadFrameIndex(retry));
            using var after = await renderer.RenderAsync(timeline, Cut + 15, 128, 16).WaitAsync(timeout);
            Assert.NotNull(after);
            Assert.Equal(200, FfmpegFixture.ReadFrameIndex(after));
        }
        finally
        {
            FfmpegFixture.DeleteTempDirectory(directory);
        }
    }

    [Fact]
    public async Task CancelWhileCatchingUp_DiscardsPartialReadBeforeRetry()
    {
        if (!FfmpegFixture.IsAvailable) return;
        var directory = FfmpegFixture.CreateTempDirectory();
        try
        {
            var path = Path.Combine(directory, "catchup.mp4");
            await FfmpegFixture.WriteTestClipAsync(path, 60, seconds: 2, width: 960, height: 540);
            using var source = new ExportFrameSource();
            using var first = await source.GetFrameAsync(path, 0);
            using var cancel = new CancellationTokenSource();
            // The warm pipe has to read through 90 frames, each larger than its transport buffer.
            var reading = source.GetFrameAsync(path, 1.5, cancel.Token);
            cancel.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => reading.WaitAsync(TimeSpan.FromSeconds(30)));
            using var retry = await source.GetFrameAsync(path, 1.5).WaitAsync(TimeSpan.FromSeconds(30));
            using var fresh = new ExportFrameSource();
            using var expected = await fresh.GetFrameAsync(path, 1.5);
            Assert.True(retry.Data.AsSpan().SequenceEqual(expected.Data));
            Assert.False(retry.Data.AsSpan().SequenceEqual(first.Data));
            Assert.Equal(2, source.RestartCount);
        }
        finally
        {
            FfmpegFixture.DeleteTempDirectory(directory);
        }
    }

    private static async Task<VideoFrame[]> ReadInOrderAsync(string path, int count)
    {
        using var decoder = await FfmpegPlaybackDecoder.StartAsync(path, 0, 30, 128, 16, 128, 16, pixelFormat: "rgba");
        var frames = new VideoFrame[count];
        for (var i = 0; i < frames.Length; i++)
        {
            frames[i] = await decoder.ReadFrameAsync();
            Assert.Equal(i, FfmpegFixture.ReadFrameIndex(frames[i]));
        }
        return frames;
    }

    private static Clip Picture(int start, int trim, int duration) => new()
    {
        MediaRef = "media", MediaType = ClipType.video, StartFrame = start, TrimStartFrame = trim, DurationFrames = duration,
    };

    private static Timeline Edit(List<Clip> clips, int length) => new()
    {
        Width = Width, Height = Height, Fps = 30, Tracks = [new Track { Clips = clips }],
        Transitions = clips.Zip(clips.Skip(1), (a, b) => new Transition
        {
            ClipIdA = a.Id, ClipIdB = b.Id, DurationFrames = length, Type = TransitionType.CrossDissolve,
        }).ToList(),
    };

    private static MediaResolver Resolver(string path)
    {
        var manifest = new MediaManifest
        {
            Entries = [new MediaManifestEntry { Id = "media", Type = ClipType.video, Source = MediaSource.External(path) }],
        };
        return new MediaResolver(() => manifest, () => null);
    }

    private sealed class Caption : ITextRasterizer
    {
        public TextRasterization Rasterize(string text, TextStyle style, int canvasWidth, int canvasHeight)
        {
            var bgra = new byte[canvasWidth * canvasHeight * 4];
            new byte[] { 17, 49, 233, 255 }.CopyTo(bgra, CaptionPixel);
            return new TextRasterization(canvasWidth, canvasHeight, bgra);
        }
    }

    private sealed class PausedProbe : IMediaProbe
    {
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async Task<MediaProbeResult> ProbeAsync(string path, CancellationToken cancellationToken = default)
        {
            if (Started.TrySetResult())
                await Task.Delay(Timeout.Infinite, cancellationToken);
            return await new FfmpegMediaProbe().ProbeAsync(path, cancellationToken);
        }
    }
}
