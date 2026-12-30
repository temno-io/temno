using Temno.Core.Editing;
using Temno.Core.Models;
using Temno.Media;
using Temno.Media.Effects;
using Temno.Media.Hardware;
using Xunit;

namespace Temno.Core.Tests;

public sealed class GlowPreviewTests
{
    private static Effect Glow(double radius = 22, double threshold = .18, double strength = .86, double warmth = .02) => new()
    {
        Type = "stylize.glow",
        Params = new()
        {
            ["radius"] = new() { Value = radius },
            ["threshold"] = new() { Value = threshold },
            ["intensity"] = new() { Value = strength },
            ["warmth"] = new() { Value = warmth }
        }
    };

    private static VideoFrame Pattern(int w, int h, string format)
    {
        var data = new byte[w * h * 4];
        new Random(56587).NextBytes(data);
        data.AsSpan(0, 4).Fill(255);
        data[3] = 0;
        return new VideoFrame(w, h, data, format);
    }

    private static void Compare(byte[] expected, byte[] actual, int tolerance = 0)
    {
        Assert.Equal(expected.Length, actual.Length);
        for (var i = 0; i < expected.Length; i++)
            if (Math.Abs(expected[i] - actual[i]) > (i % 4 == 3 ? 0 : tolerance))
                Assert.Fail($"Byte {i}, expected {expected[i]} but got {actual[i]}.");
    }

    [Theory]
    [InlineData("rgba")]
    [InlineData("bgra")]
    public void SeparablePassesMatchReferenceAtEdgesThroughResizes(string format)
    {
        var pool = new FrameBufferPool();
        var cpu = new CpuEffectsRenderer { OutputPool = pool };
        using var gpu = new GpuEffectsRenderer { OutputPool = pool };
        var available = gpu.IsGpuReady;
        var expectedDispatches = 0;
        foreach (var (width, height, radius, threshold, warmth) in new[]
                 {
                     (17, 21, 0.0, .1, .5), (33, 34, 2.5, .85, 1.0), (129, 65, 100.0, .1, .8),
                     (65, 129, 22.0, .18, .02), (17, 21, 1.0, .999999999, .9), (32, 1, 15.0, 1.0, 0.0),
                     (1, 63, 4.0, .28, 0.0), (64, 64, 18.0, .28, .0)
                 })
        {
            using var source = Pattern(width, height, format);
            var original = (byte[])source.Data.Clone();
            var fx = Glow(radius, threshold, warmth: warmth);
            var expected = Reference(source, radius, threshold, .86, warmth);
            using var software = cpu.Apply(source, [fx], 0);
            using var device = gpu.Apply(source, [fx], 0);
            Compare(expected, software.Data);
            Compare(expected, device.Data, 1);
            Compare(original, source.Data);
            if (available)
            {
                Assert.Null(gpu.LastGpuError);
                Assert.Equal(++expectedDispatches, gpu.GlowDispatchCount);
            }
        }
    }

    [Theory]
    [InlineData("rgba")]
    [InlineData("bgra")]
    public void GradeBeforeAndAfterGlowKeepsEffectOrderAndMaskedAlpha(string format)
    {
        using var source = Pattern(131, 87, format);
        var grade = new Effect { Type = "color.contrast", Params = new() { ["amount"] = new() { Value = 1.1 } } };
        var saturation = new Effect { Type = "color.saturation", Params = new() { ["amount"] = new() { Value = .85 } } };
        Effect[] effects = [grade, Glow(4), saturation];
        var mask = new Mask { Shape = Mask.ShapeEllipse, Feather = .36 };
        var frame = MaskSpace.Whole(source.Width, source.Height);
        var cpu = new CpuEffectsRenderer();
        using var gpu = new GpuEffectsRenderer();
        var available = gpu.IsGpuReady;
        using var reference = MaskedPicture.Render(cpu, source, effects, [mask], 10, frame);
        using var device = MaskedPicture.Render(gpu, source, effects, [mask], 10, frame);
        Compare(reference.Data, device.Data, 1);
        if (available) Assert.Equal(1, gpu.GlowDispatchCount);
        effects[1].Masks = [new Mask { Shape = Mask.ShapeRectangle, Feather = .1 }];
        using var masked = MaskedPicture.Render(gpu, source, effects, [mask], 10, frame);
        using var maskedCpu = MaskedPicture.Render(cpu, source, effects, [mask], 10, frame);
        Compare(maskedCpu.Data, masked.Data);
        Assert.False(masked.Data.AsSpan().SequenceEqual(reference.Data));
        if (available) Assert.Equal(1, gpu.GlowDispatchCount);
    }

    [Fact]
    public void MissingComputeAndDisposedDeviceReturnExactCpuPixels()
    {
        using var source = Pattern(73, 29, "bgra");
        var reference = Reference(source, 22, .18, .86, .02);
        using var gpu = new GpuEffectsRenderer(caps: new HardwareCapabilities());
        using var fallback = gpu.Apply(source, [Glow()], 0);
        Compare(reference, fallback.Data);
        using var other = new GpuEffectsRenderer();
        using var result = other.Apply(source, [Glow()], 0);
        other.Dispose();
        using var after = other.Apply(source, [Glow()], 0);
        Compare(reference, after.Data);
    }

    [Theory]
    [InlineData(Mask.ShapeRectangle)]
    [InlineData(Mask.ShapeEllipse)]
    public void AnimatedAlphaMatchesCoverageBytesExactlyOnCroppedAndOversizedShapes(string shape)
    {
        var space = new MaskSpace(1301, 587, 101, 99, 391, 235);
        var pool = new FrameBufferPool();
        var renderer = new CpuEffectsRenderer { OutputPool = pool };
        using var source = Pattern(space.Width, space.Height, "rgba");
        var original = (byte[])source.Data.Clone();
        var mask = new Mask { Shape = shape, GeometryTrack = new() };
        mask.GeometryTrack.Upsert(new() { Frame = 0, Value = new() { CenterX = .21, CenterY = .32, Width = .31, Height = .18 } });
        mask.GeometryTrack.Upsert(new() { Frame = 10, Value = new() { CenterX = .5, CenterY = .47, Width = 1.04, Height = 1.1 } });
        foreach (var (feather, expansion) in new[] { (0.0, .0), (.003, -.05), (.36, .1), (.5, 0.0) })
        {
            mask.Feather = feather;
            mask.Expansion = expansion;
            foreach (var frame in new[] { 0, 1, 2, 5, 9, 10 })
            {
                var reference = (byte[])original.Clone();
                MaskedPicture.MultiplyAlpha(reference, MaskRasterizer.CoverageBytes([mask], frame, space)!);
                using var actual = MaskedPicture.Render(renderer, source, null, [mask], frame, space);
                Assert.True(actual.IsPooled);
                Compare(reference, actual.Data);
                Compare(original, source.Data);
            }
        }
    }

    [Fact]
    public void FastMaskLeavesSharedPictureUntouchedOnInvalidInput()
    {
        var pool = new FrameBufferPool();
        var renderer = new CpuEffectsRenderer { OutputPool = pool };
        using var source = Pattern(17, 15, "bgra");
        var original = (byte[])source.Data.Clone();
        var mask = new Mask { Geometry = new() { Width = 0 } };
        Assert.Throws<MaskRenderException>(() =>
            MaskedPicture.Render(renderer, source, null, [mask], 0, MaskSpace.Whole(17, 15)));
        Compare(original, source.Data);
        Assert.Equal(1, pool.RetainedCount);
    }

    // Direct convolution is deliberately independent of both the rolling CPU sum and GPU tile.
    private static byte[] Reference(VideoFrame source, double radius, double threshold, double intensity, double warmth)
    {
        int w = source.Width, h = source.Height;
        var data = source.Data;
        var red = source.PixelFormat == "rgba" ? 0 : 2;
        var bright = new byte[data.Length];
        for (var i = 0; i < data.Length; i += 4)
        {
            var r = data[i + red] / 255d;
            var g = data[i + 1] / 255d;
            var b = data[i + 2 - red] / 255d;
            var luma = r * .2126 + g * .7152 + b * .0722;
            var t = Math.Clamp((luma - threshold) / Math.Max(1e-9, Math.Min(1, threshold + .2) - threshold), 0, 1);
            var m = t * t * (3 - 2 * t) * intensity;
            bright[i + red] = Quantize(r * m * (1 + warmth * .3));
            bright[i + 1] = Quantize(g * m * (1 + warmth * .1));
            bright[i + 2 - red] = Quantize(b * m * (1 - warmth * .2));
        }
        var rad = Math.Clamp((int)Math.Round(radius), 0, Math.Max(1, Math.Min(64, Math.Max(w, h) / 2)));
        for (var pass = 0; pass < 4; pass++)
        {
            var horizontal = pass % 2 == 0;
            var scratch = new byte[data.Length];
            for (var y = 0; y < h; y++)
            for (var x = 0; x < w; x++)
            for (var c = 0; c < 3; c++)
            {
                int count = 0, sum = 0;
                for (var j = -rad; j <= rad; j++)
                {
                    var sx = x + (horizontal ? j : 0);
                    var sy = y + (horizontal ? 0 : j);
                    if ((uint)sx >= w || (uint)sy >= h) continue;
                    sum += bright[(sy * w + sx) * 4 + c];
                    count++;
                }
                scratch[(y * w + x) * 4 + c] = (byte)(sum / count);
            }
            bright = scratch;
        }
        for (var i = 0; i < bright.Length; i++) bright[i] = (byte)Math.Min(255, bright[i] + data[i]);
        return bright;

        static byte Quantize(double v) => (byte)Math.Round(Math.Clamp(v, 0, 1) * 255, MidpointRounding.AwayFromZero);
    }
}
