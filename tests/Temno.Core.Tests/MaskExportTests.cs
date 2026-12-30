using System.Globalization;
using Temno.Core.IO;
using Temno.Core.Models;
using Temno.Media;
using Temno.Media.Compositing;
using Temno.Media.Export;
using Temno.Media.Hardware;
using Temno.Media.Playback;
using Xunit;
using Xunit.Abstractions;

namespace Temno.Core.Tests;

/// <summary>
/// The redaction proof: a mosaic limited by a mask hides a username in every exported frame, on
/// both compositors, with smart render on and off, and smart render never copies the masked span.
/// </summary>
[Collection(SmartRenderMediaCollection.Name)]
public sealed class MaskExportTests(ITestOutputHelper output)
{
    private const int W = 320, H = 240, Fps = 30, Frames = 90, MaskedFrom = 30;

    private sealed class NoFrames : IFrameSource
    {
        public Task<VideoFrame> GetFrameAsync(string path, double seconds, CancellationToken cancellationToken = default)
            => throw new InvalidOperationException("the text fixture has no media");
    }

    /// <summary>
    /// A GOP-aligned BT.709 H.264 clip of a username that changes every frame ("player_000" ...),
    /// drawn by Temno's own text rasteriser. Returns the box holding every glyph pixel.
    /// </summary>
    private static async Task<(int X0, int Y0, int X1, int Y1)> WriteUsernameFixtureAsync(string path)
    {
        var raw = Path.ChangeExtension(path, ".rgba");
        int x0 = W, y0 = H, x1 = -1, y1 = -1;
        using (var renderer = new TimelineFrameRenderer(new NoFrames(), compositor: new CpuCompositor()))
        await using (var file = File.Create(raw))
        {
            for (var f = 0; f < Frames; f++)
            {
                var text = new Clip
                {
                    MediaType = ClipType.text, SourceClipType = ClipType.text,
                    TextContent = $"player_{f:000}", StartFrame = 0, DurationFrames = Frames,
                    Transform = new Transform { CenterX = 0.3, CenterY = 0.2, Width = 0.5, Height = 0.15 },
                };
                var timeline = new Timeline { Width = W, Height = H, Tracks = [new Track { Type = ClipType.text, Clips = [text] }] };
                using var frame = (await renderer.RenderAsync(timeline, f, W, H))!;
                for (var y = 0; y < H; y++)
                for (var x = 0; x < W; x++)
                {
                    if (Luma(frame.Data, (y * W + x) * 4) <= 128) continue;
                    x0 = Math.Min(x0, x); y0 = Math.Min(y0, y);
                    x1 = Math.Max(x1, x); y1 = Math.Max(y1, y);
                }
                await file.WriteAsync(frame.Data.AsMemory(0, W * H * 4));
            }
        }

        await FfmpegFixture.RunAsync(
            "-hide_banner -loglevel error -y "
            + $"-f rawvideo -pix_fmt rgba -s {W}x{H} -r {Fps} -i \"{raw}\" "
            + "-vf scale=out_color_matrix=bt709:out_range=tv,format=yuv420p,setparams=color_primaries=bt709:color_trc=bt709:colorspace=bt709:range=tv "
            + $"-c:v libx264 -preset ultrafast -crf 12 -g {Fps} -keyint_min {Fps} -sc_threshold 0 -bf 0 \"{path}\"");
        File.Delete(raw);
        Assert.True(x1 > x0 && y1 > y0, "the fixture drew no text");
        return (x0, y0, x1, y1);
    }

    private static double Luma(byte[] rgba, int o) => 0.2126 * rgba[o] + 0.7152 * rgba[o + 1] + 0.0722 * rgba[o + 2];

    private static (Timeline Timeline, MediaResolver Resolver) RedactedTimeline(string fixture, (int X0, int Y0, int X1, int Y1) box)
    {
        var manifest = new MediaManifest
        {
            Entries = [new MediaManifestEntry { Id = "username", Type = ClipType.video, Source = MediaSource.External(fixture) }],
        };
        Clip Piece(int start, int duration) => new()
        {
            Id = $"piece{start}", MediaRef = "username", MediaType = ClipType.video, SourceClipType = ClipType.video,
            StartFrame = start, DurationFrames = duration, TrimStartFrame = start,
        };
        var open = Piece(0, MaskedFrom);
        var redacted = Piece(MaskedFrom, Frames - MaskedFrom);
        const int pad = 4;
        redacted.Effects =
        [
            new Effect
            {
                Type = "blur.mosaic",
                Params = new() { ["size"] = new EffectParam { Value = 5 } },
                Masks =
                [
                    new Mask
                    {
                        Shape = Mask.ShapeRectangle,
                        Geometry = new MaskGeometry
                        {
                            CenterX = (box.X0 + box.X1 + 1) / 2.0 / W,
                            CenterY = (box.Y0 + box.Y1 + 1) / 2.0 / H,
                            Width = (box.X1 - box.X0 + 1 + 2 * pad) / (double)W,
                            Height = (box.Y1 - box.Y0 + 1 + 2 * pad) / (double)H,
                        },
                    },
                ],
            },
        ];
        var timeline = new Timeline { Width = W, Height = H, Tracks = [new Track { Clips = [open, redacted] }] };
        timeline.Fps = Fps;
        return (timeline, new MediaResolver(() => manifest, () => null));
    }

    [Fact]
    public async Task MaskedMosaic_HidesTheUsernameInEveryExportedFrame()
    {
        Assert.True(FfmpegFixture.IsAvailable, "the redaction proof needs ffmpeg");
        var dir = FfmpegFixture.CreateTempDirectory();
        try
        {
            var fixture = Path.Combine(dir, "username.mp4");
            var box = await WriteUsernameFixtureAsync(fixture);
            output.WriteLine($"username glyphs inside x {box.X0}..{box.X1}, y {box.Y0}..{box.Y1}");

            var caps = HardwareCapabilities.Probe();
            var legs = new List<(string Name, Func<ICompositor> Compositor, HardwareAccelerationMode Effects)>
            {
                ("cpu", () => new CpuCompositor(), HardwareAccelerationMode.Software),
            };
            using (var probe = new GpuCompositor(new CpuCompositor(), caps))
            {
                output.WriteLine($"gpu ready={probe.IsGpuReady} canGpu={caps.CanGpuComposite} ({caps.D3D11AdapterDescription})");
                if (caps.CanGpuComposite)
                {
                    Assert.True(probe.IsGpuReady, $"a hardware D3D11 GPU is present but the GPU compositor is not ready: {probe.LastGpuError}");
                    legs.Add(("gpu", () => new GpuCompositor(new CpuCompositor(), caps), HardwareAccelerationMode.PreferHardware));
                }
            }

            foreach (var (name, makeCompositor, effects) in legs)
            foreach (var smart in new[] { true, false })
            {
                var (timeline, resolver) = RedactedTimeline(fixture, box);
                var exported = Path.Combine(dir, $"{name}-{(smart ? "smart" : "full")}.mp4");
                using (var exporter = new TimelineExporter(makeCompositor(), new ExportFrameSource(), resolver, acceleration: effects, ownsFrameSource: true))
                {
                    exporter.DisableSmartRender = !smart;
                    await exporter.ExportAsync(timeline, new ExportPreset("redaction", codec: VideoCodec.H264), exported);
                    var plan = exporter.LastSmartRenderPlan;
                    if (smart)
                    {
                        Assert.NotNull(plan);
                        Assert.True(plan!.HasCopySegments, $"{name}: the open span should still stream-copy ({exporter.LastSmartRenderFallbackReason})");
                        Assert.DoesNotContain(plan.Segments, s => s.Kind == SmartRenderSegmentKind.Copy && s.StartFrame + s.FrameCount > MaskedFrom);
                        output.WriteLine($"{name} smart plan: {string.Join(", ", plan.Segments.Select(s => $"{s.Kind} {s.StartFrame}+{s.FrameCount}"))}");
                    }
                    else
                    {
                        Assert.True(plan is null || !plan.HasCopySegments);
                    }
                }

                await AssertRedactedAsync(name, smart, fixture, exported, box);
            }
        }
        finally
        {
            FfmpegFixture.DeleteTempDirectory(dir);
        }
    }

    private async Task AssertRedactedAsync(string name, bool smart, string fixture, string exported, (int X0, int Y0, int X1, int Y1) box)
    {
        using var source = new ExportFrameSource();
        using var result = new ExportFrameSource();
        double worstRedacted = double.MaxValue, worstOpen = 0;
        for (var f = 0; f < Frames; f++)
        {
            var seconds = f / (double)Fps;
            using var original = await source.GetFrameAsync(fixture, seconds);
            using var written = await result.GetFrameAsync(exported, seconds);
            Assert.Equal((W, H), (written.Width, written.Height));

            int glyphs = 0, changed = 0;
            for (var y = box.Y0; y <= box.Y1; y++)
            for (var x = box.X0; x <= box.X1; x++)
            {
                var o = (y * W + x) * 4;
                if (Luma(original.Data, o) <= 128) continue;
                glyphs++;
                if (Math.Abs(Luma(original.Data, o) - Luma(written.Data, o)) > 40) changed++;
            }
            Assert.True(glyphs > 50, $"frame {f}: only {glyphs} glyph pixels in the fixture");
            var share = changed / (double)glyphs;
            if (f >= MaskedFrom)
            {
                worstRedacted = Math.Min(worstRedacted, share);
                Assert.True(share >= 0.9, $"{name} smart={smart} frame {f}: only {share:P1} of the username's glyph pixels were hidden");
            }
            else
            {
                worstOpen = Math.Max(worstOpen, share);
                Assert.True(share <= 0.02, $"{name} smart={smart} frame {f}: {share:P1} of an unmasked frame's glyph pixels changed");
            }
        }
        output.WriteLine(string.Create(CultureInfo.InvariantCulture,
            $"{name} smart={smart}: every masked frame hid >= {worstRedacted:P1} of the glyph pixels; open frames changed <= {worstOpen:P1}"));
    }
}
