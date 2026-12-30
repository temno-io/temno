using Temno.Core.IO;
using Temno.Core.Models;
using Temno.Media;
using Temno.Media.Compositing;
using Temno.Media.Export;
using Temno.Media.Hardware;
using Temno.Media.Playback;
using Xunit;

namespace Temno.Core.Tests;

public sealed class ExactSeekTests
{
    [Theory]
    [InlineData("ts", 30, false)]
    [InlineData("ts", 180, false)] // Longer than the transport-stream seek margin.
    [InlineData("mp4", 30, true)]
    public async Task ColdAndPrerolledSeeks_ReturnRequestedPictureAndItsSuccessors(
        string extension, int gop, bool open)
    {
        if (!FfmpegFixture.IsAvailable) return;
        var directory = FfmpegFixture.CreateTempDirectory();
        try
        {
            var path = Path.Combine(directory, $"indexed.{extension}");
            await FfmpegFixture.RunAsync("-v", "error", "-f", "lavfi", "-i",
                "nullsrc=s=128x64:r=30:d=20,format=gray,geq=lum='255*gt(bitand(N,pow(2,floor(X/8))),0)'",
                "-f", "lavfi", "-i", "sine=sample_rate=48000:duration=20", "-c:a", "aac",
                "-c:v", "libx264", "-pix_fmt", "yuv420p", "-bf", "3", "-x264-params",
                $"b-adapt=0:scenecut=0:keyint={gop}:min-keyint={gop}:open-gop={(open ? 1 : 0)}", path);

            using var preview = new SequentialFrameSource();
            using var export = new ExportFrameSource();
            foreach (var start in new[] { 428, 149, 98, 89, 88, 59, 29, 4, 0 })
            {
                if (start == 98) await preview.PrerollAsync(path, start / 30d);
                for (var i = start; i < start + 3; i++)
                    await AssertAtAsync(preview, export, path, i / 30d, i);
            }
            Assert.Equal(1, preview.PrerollCount);

            // Also verify the encoded result of a real edit, with stream copy disabled.
            var trim = open ? 89 : 98;
            var manifest = new MediaManifest
            {
                Entries = [new MediaManifestEntry { Id = "input", Source = MediaSource.External(path) }],
            };
            var timeline = new Timeline
            {
                Fps = 30, Width = 128, Height = 64,
                Tracks = [new Track { Type = ClipType.video, Clips = [new Clip
                {
                    MediaType = ClipType.video, MediaRef = "input", TrimStartFrame = trim, DurationFrames = 3,
                }] }],
            };
            var output = Path.Combine(directory, "trim.mp4");
            using var exporter = new TimelineExporter(new CpuCompositor(), new ExportFrameSource(),
                new MediaResolver(() => manifest, () => null), ownsFrameSource: true,
                acceleration: HardwareAccelerationMode.Software) { DisableSmartRender = true };
            await exporter.ExportAsync(timeline, new ExportPreset("trim"), output);
            using var decoded = await FfmpegPlaybackDecoder.StartAsync(output, 0, 30, 128, 64);
            for (var i = 0; i < 3; i++)
            {
                using var frame = await decoded.ReadFrameAsync();
                Assert.Equal(trim + i, FfmpegFixture.ReadFrameIndex(frame));
            }
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Theory]
    [InlineData(24000)]
    [InlineData(30000)]
    [InlineData(60000)]
    public async Task BothPipes_SelectNearestOnThirtyFpsTimeline_EvenAfterNonAlignedTrim(int numerator)
    {
        if (!FfmpegFixture.IsAvailable) return;
        var directory = FfmpegFixture.CreateTempDirectory();
        try
        {
            var path = Path.Combine(directory, "indexed.mp4");
            await FfmpegFixture.WriteIndexedClipAsync(path, $"{numerator}/1001", 62);
            using var preview = new SequentialFrameSource { OutputFps = 30 };
            using var export = new ExportFrameSource();
            for (var i = 0; i <= 1800; i++)
                await AssertAtAsync(preview, export, path, i / 30d, (2 * i * numerator + 30030) / 60060);
            Assert.Equal(1, preview.RestartCount);
            Assert.Equal(1, export.RestartCount);

            // A cold seek and a very slow retime cross the midpoint within a fraction
            // of a frame. Reuse depends on the emitted frame, not the previous request.
            foreach (var fraction in new[] { 0.49, 0.51, 0.9, 0.4 })
                await AssertAtAsync(preview, export, path, (250 + fraction) * 1001 / numerator,
                    fraction < 0.5 ? 250 : 251);

            // Remux the very same pictures onto the 90 kHz transport clock. Exercise
            // the preferred decoder (including software fallback) on a nonzero seek.
            var transport = Path.Combine(directory, "indexed.ts");
            await FfmpegFixture.RunAsync("-v", "error", "-i", path, "-c", "copy", "-f", "mpegts", transport);
            using var preferred = new SequentialFrameSource(preferHardware: true) { OutputFps = 30 };
            foreach (var start in new[] { 1487, 912, 223 })
                for (var i = start; i < start + 8; i++)
                    await AssertAtAsync(preferred, export, transport, i / 30d, (2 * i * numerator + 30030) / 60060);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    private static async Task AssertAtAsync(SequentialFrameSource preview, ExportFrameSource export,
        string path, double seconds, int expected)
    {
        using var p = await preview.GetFrameAsync(path, seconds);
        using var e = await export.GetFrameAsync(path, seconds);
        Assert.Equal(expected, FfmpegFixture.ReadFrameIndex(p));
        Assert.Equal(expected, FfmpegFixture.ReadFrameIndex(e));
    }

    [Fact]
    public async Task ConcurrentNestedRenders_CancelWhenSourceRetiresDuringProbe()
    {
        var manifest = new MediaManifest
        {
            Entries = [new MediaManifestEntry { Id = "video", Source = MediaSource.External("/media/clip.mp4") }],
        };
        static Track Layer(ClipType type, string id) => new()
        {
            Type = ClipType.video,
            Clips = [new Clip { MediaRef = id, MediaType = type, DurationFrames = 10 }],
        };
        var nested = new Timeline { Fps = 30, Tracks = [Layer(ClipType.video, "video")] };
        var outer = new Timeline
        {
            Fps = 30, Tracks = [Layer(ClipType.sequence, "nest"), Layer(ClipType.video, "video")],
        };
        var probe = new PausedProbe();
        using var source = new SequentialFrameSource(probe: probe);
        using var renderer = new TimelineFrameRenderer(source, new MediaResolver(() => manifest, () => null),
            new CpuCompositor(), timelineLookup: _ => nested);
        var pending = Enumerable.Range(0, 4).Select(i => renderer.RenderAsync(outer, i, 16, 16)).ToArray();
        await probe.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        source.Dispose();
        probe.Finish.SetResult();
        foreach (var task in pending)
        {
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => task.WaitAsync(TimeSpan.FromSeconds(5)));
            Assert.True(task.IsCanceled);
        }
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => renderer.RenderAsync(outer, 0, 16, 16));
        Assert.Equal(0, source.LivePipeCount);
    }

    private sealed class PausedProbe : IMediaProbe
    {
        public readonly TaskCompletionSource Started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly TaskCompletionSource Finish = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public async Task<MediaProbeResult> ProbeAsync(string path, CancellationToken cancellationToken = default)
        {
            Started.TrySetResult();
            await Finish.Task.WaitAsync(cancellationToken);
            return new MediaProbeResult(1, 16, 16, 30, false, true);
        }
    }
}
