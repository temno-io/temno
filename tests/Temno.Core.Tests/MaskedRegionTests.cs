using Temno.Core.Editing;
using Temno.Core.Models;
using Temno.Media;
using Temno.Media.Compositing;
using Temno.Media.Effects;
using Temno.Media.Playback;
using Xunit;

namespace Temno.Core.Tests;

public sealed class MaskedRegionTests
{
    private const int Width = 541, Height = 137;

    private static Mask Panel() => new()
    {
        Shape = Mask.ShapeRectangle,
        Geometry = new MaskGeometry { Width = .27, Height = .89 },
        Feather = .032,
        Expansion = .013
    };

    private static ResolvedFrameClip Layer(Mask mask) =>
        new("clip", "source", ClipType.video, null, 0, 3, .76, new Transform(), "screen", null, 0, Masks: [mask]);

    [Theory]
    [InlineData(541, 137, 1, .5, false, false, "rgba")]
    [InlineData(547, 163, 1.010416666666667, .27107875, false, true, "bgra")]
    [InlineData(313, 189, .673, .531, true, false, "rgba")]
    [InlineData(223, 103, .635, .217, true, true, "bgra")]
    [InlineData(803, 217, 1.173, 1.067, false, false, "bgra")]
    [InlineData(641, 179, 1.23, -.08, true, true, "rgba")]
    public void MovingPanelMatchesFullPictureAtEveryEdge(
        int canvasWidth, int canvasHeight, double scale, double x, bool flipX, bool flipY, string format)
    {
        var pool = new FrameBufferPool();
        var random = new Random(5162);
        using var input = new VideoFrame(Width, Height, new byte[Width * Height * 4], format);
        random.NextBytes(input.Data);
        var pristine = input.Data.ToArray();
        using var backing = new VideoFrame(canvasWidth, canvasHeight, new byte[canvasWidth * canvasHeight * 4], "rgba");
        random.NextBytes(backing.Data);
        var backdrop = new CompositorLayer(backing);
        var panel = Panel();
        panel.GeometryTrack = new();
        panel.GeometryTrack.Upsert(new() { Frame = 0, Value = new() { CenterX = -.04, Width = .31, Height = .99 } });
        panel.GeometryTrack.Upsert(new() { Frame = 12, Value = new() { CenterX = 1.035, Width = .24, Height = .87 } });
        var effects = new CpuEffectsRenderer();
        var opaque = new CpuCompositor();
        var transparent = new CpuCompositor(transparentCanvas: true);
        using var gpu = new GpuCompositor();
        foreach (var frame in new[] { 0, 3, 6, 9, 12 })
        {
            var layer = Layer(panel) with
            {
                ClipRelativeFrame = frame,
                Transform = new Transform
                {
                    Width = scale, Height = scale, CenterX = x, CenterY = .467,
                    FlipHorizontal = flipX, FlipVertical = flipY
                }
            };
            using var masked = MaskedPicture.Render(effects, input, layer.Effects, layer.Masks,
                frame, MaskSpace.Whole(Width, Height));
            var full = new CompositorLayer(masked, layer.TrackOrderIndex, layer.Opacity, layer.Transform, layer.BlendMode);
            var compact = Assert.IsType<CompositorLayer>(
                TimelineFrameRenderer.TryMaskedRegion(input, layer, canvasWidth, canvasHeight, pool));
            using var owned = compact.Frame;
            Assert.True(owned.IsPooled);
            Assert.True(compact.PlacementIsFinal);
            Assert.Equal(256, owned.Width);
            Assert.Equal(Height, owned.Height);
            Assert.Equal(format, owned.PixelFormat);
            Assert.Equal(layer.TrackOrderIndex, compact.TrackIndex);
            Assert.Equal(layer.Opacity, compact.Opacity);
            Assert.Equal(layer.BlendMode, compact.BlendMode);
            Assert.True(input.Data.AsSpan().SequenceEqual(pristine));

            void Compare(ICompositor renderer, bool withBackdrop)
            {
                using var reference = renderer.Render(withBackdrop ? [backdrop, full] : [full], canvasWidth, canvasHeight);
                using var actual = renderer.Render(withBackdrop ? [backdrop, compact] : [compact], canvasWidth, canvasHeight);
                if (reference.Data.AsSpan().SequenceEqual(actual.Data)) return;
                for (var i = 0; i < reference.Data.Length; i++)
                {
                    var delta = Math.Abs(reference.Data[i] - actual.Data[i]);
                    if (delta != 0)
                        Assert.Fail($"{renderer.GetType().Name}, backdrop={withBackdrop}, frame={frame}, " +
                            $"pixel=({i / 4 % canvasWidth},{i / 4 / canvasWidth}), channel={i % 4}, " +
                            $"expected={reference.Data[i]} actual={actual.Data[i]}.");
                }
            }

            Compare(transparent, false);
            Compare(opaque, true);
            if (gpu.IsGpuReady) Compare(gpu, true);
        }
        Assert.Equal(1, pool.AllocatedCount);
        Assert.Equal(1, pool.RetainedCount);
    }

    [Fact]
    public void UnsupportedGeometryEffectsAndSmallSavingsUseTheFullPath()
    {
        var pool = new FrameBufferPool();
        using var source = new VideoFrame(Width, Height, new byte[Width * Height * 4], "rgba");
        var plain = Layer(Panel());
        Mask Configured(Action<Mask> modify)
        {
            var mask = Panel();
            modify(mask);
            return mask;
        }
        ResolvedFrameClip[] cases =
        [
            plain with { Masks = null },
            plain with { Masks = [Panel(), Panel()] },
            plain with { Masks = [Configured(m => m.Inverted = true)] },
            plain with { Masks = [Configured(m => m.Enabled = false)] },
            plain with { Masks = [Configured(m => m.Mode = Mask.ModeSubtract)] },
            plain with { Masks = [Configured(m => m.Shape = Mask.ShapeEllipse)] },
            plain with { Masks = [Configured(m => m.Opacity = .65)] },
            plain with { Masks = [Configured(m => m.Geometry.Rotation = 9)] },
            plain with { Masks = [Configured(m => m.Geometry.Width = .71)] },
            plain with { Masks = [Configured(m => m.Geometry.Width = .55)] },
            plain with { Effects = [new Effect { Type = "color.exposure" }] },
            plain with { Crop = new Crop { Left = .1 } },
            plain with { Transform = new Transform { Rotation = 8 } },
            plain with { Transform = new Transform { Width = .24 } }
        ];
        foreach (var layer in cases)
            Assert.Null(TimelineFrameRenderer.TryMaskedRegion(source, layer, Width, Height, pool));
        Assert.Throws<MaskRenderException>(() => TimelineFrameRenderer.TryMaskedRegion(
            source, Layer(Configured(m => m.Feather = double.NaN)), Width, Height, pool));
        Assert.Equal(0, pool.AllocatedCount);
    }
}
