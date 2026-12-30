using Temno.Core.Models;
using Temno.Media;
using Temno.Media.Compositing;
using Temno.Media.Effects;
using Temno.Core.Editing;
using Temno.Media.Hardware;
using Xunit;

namespace Temno.Core.Tests;

public sealed class PreviewCompositionTests
{
    private static VideoFrame Pixels(int w, int h, int seed, string format = "rgba", bool opaque = false)
    {
        var bytes = new byte[checked(w * h * 4)];
        new Random(seed).NextBytes(bytes);
        if (opaque)
            for (var i = 3; i < bytes.Length; i += 4) bytes[i] = 255;
        return new VideoFrame(w, h, bytes, format);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(7)]
    [InlineData(8)]
    [InlineData(257)]
    public void OpaqueTestChecksBothEndsEveryChannelAndShortBuffers(int width)
    {
        using var frame = Pixels(width, 1, 19, "bgra", true);
        Assert.True(CpuCompositor.IsOpaque(frame));
        for (var offset = 3; offset < frame.Data.Length; offset += 4)
        {
            frame.Data[offset] = 254;
            Assert.False(CpuCompositor.IsOpaque(frame));
            frame.Data[offset] = 255;
        }
        Assert.False(CpuCompositor.IsOpaque(new VideoFrame(width, 1, frame.Data[..^1], "rgba")));
    }

    [Theory]
    [InlineData("rgba", "rgba")]
    [InlineData("bgra", "rgba")]
    [InlineData("rgba", "bgra")]
    [InlineData("bgra", "bgra")]
    public void LookupPreservesScalarRoundingForEveryPairThroughACompleteDissolve(string fa, string fb)
    {
        const int width = 257, height = 257;
        var pool = new FrameBufferPool();
        using var a = Pixels(width, height, 7, fa);
        using var b = Pixels(width, height, 13, fb);
        for (var i = 0; i < 65536; i++)
        {
            a.Data[4 * i + 3] = (byte)(i >> 8);
            b.Data[4 * i + 3] = (byte)i;
        }

        var expected = new byte[a.Data.Length];
        for (var i = -1; i <= 30; i++)
        {
            var p = Math.Clamp(i / 29.0, 0, 1);
            using var frame = TransitionRenderer.Render(new(a), new(b), TransitionType.CrossDissolve, i / 29.0, pool);
            Assert.True(frame.IsPooled);
            Assert.Equal("rgba", frame.PixelFormat);
            for (var j = 0; j < expected.Length; j++)
            {
                var aj = fa == "bgra" && (j & 1) == 0 ? j ^ 2 : j;
                var bj = fb == "bgra" && (j & 1) == 0 ? j ^ 2 : j;
                expected[j] = (byte)Math.Round(a.Data[aj] * (1 - p) + b.Data[bj] * p);
            }
            Assert.True(expected.AsSpan().SequenceEqual(frame.Data), $"Dissolve failed at {i}/29.");
        }
        Assert.Equal(1, pool.AllocatedCount);
    }

    [Fact]
    public void FailedTransitionReturnsRentedBufferAndKeepsInputsAlive()
    {
        var pool = new FrameBufferPool();
        using var source = pool.Rent(3, 2, "rgba");
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            TransitionRenderer.Render(new(source), new(source), TransitionType.EqualGain, .5, pool));
        Assert.Equal(1, pool.RetainedCount);
        using var lease = source.Share();
        Assert.Equal(1, pool.RetainedCount);
    }

    [Fact]
    public void GpuDissolveMatchesBothFlattenedCanvasesForEveryFrameAndAdjacentHandles()
    {
        using var gpu = new GpuCompositor { OutputPool = new FrameBufferPool() };
        if (!gpu.IsGpuReady) return;
        using var a = Pixels(257, 131, 312, "bgra");
        using var b = Pixels(203, 113, 43, "rgba");
        var from = new CompositorLayer(a, opacity: .68, transform: new Transform
        {
            Width = .73, Height = .94, CenterX = .35, FlipHorizontal = true
        });
        var to = new CompositorLayer(b, opacity: .91, transform: new Transform
        {
            Width = 1.16, Height = 1.2, CenterY = .37, Rotation = 13.5
        }, blendMode: "screen");

        foreach (var (w, h) in new[] { (383, 195), (41, 23), (513, 275), (111, 35) })
        {
            using var left = gpu.Render([from], w, h);
            using var right = gpu.Render([to], w, h);
            for (var i = -1; i <= 30; i++)
            {
                var p = i / 29.0;
                using var expected = TransitionRenderer.Render(new(left), new(right), TransitionType.CrossDissolve, p);
                Assert.True(gpu.TryRenderDissolve(from, to, p, w, h, out var result), gpu.LastGpuError);
                using var actual = Assert.IsType<VideoFrame>(result);
                Assert.True(actual.IsPooled);
                Assert.Equal("rgba", actual.PixelFormat);
                Assert.True(expected.Data.AsSpan().SequenceEqual(actual.Data), $"GPU dissolve {w}×{h} at {i}/29.");
            }
        }
    }

    [Fact]
    public void MonitorSwizzleIsExactForNestedSizesAndDoesNotChangeRgbaOutput()
    {
        using var gpu = new GpuCompositor { OutputPool = new FrameBufferPool() };
        if (!gpu.IsGpuReady) return;
        using var frame = Pixels(143, 97, 3, "bgra");
        var layers = new[] { new CompositorLayer(frame, opacity: .84) };
        foreach (var (w, h) in new[] { (261, 113), (38, 19), (173, 139), (261, 113) })
        {
            using var first = gpu.Render(layers, w, h);
            var expected = new byte[4 * w * h];
            PreviewPixels.CopyToBgra(first, expected);
            using var monitor = gpu.RenderBgra(layers, w, h);
            using var second = gpu.Render(layers, w, h);
            Assert.Equal("bgra", monitor.PixelFormat);
            Assert.True(monitor.IsPooled);
            Assert.True(expected.AsSpan().SequenceEqual(monitor.Data));
            Assert.True(first.Data.AsSpan().SequenceEqual(second.Data));
        }
    }

    [Fact]
    public void GpuAdjustmentInputIsExactBeforeThresholdAndCallerOwnsTheResult()
    {
        var pool = new FrameBufferPool();
        using var gpu = new GpuCompositor { OutputPool = pool };
        if (!gpu.IsGpuReady) return;
        using var source = Pixels(381, 197, 83, "bgra", true);
        var picture = new CompositorLayer(source, transform: new Transform
        {
            CenterX = .513, CenterY = .417, Width = 1.162, Height = 1.162, FlipVertical = true
        });
        using var expected = new CpuCompositor().Render([picture], 407, 233);
        var adjustment = new CompositorLayer(0, 1, null, input => input);
        using var result = gpu.Render([picture, adjustment], 407, 233);
        Assert.True(result.IsPooled);
        Assert.Equal(0, pool.RetainedCount);
        Assert.True(expected.Data.AsSpan().SequenceEqual(result.Data));
        using var monitor = gpu.RenderBgra([picture, adjustment], 407, 233);
        var expectedBgra = new byte[expected.Data.Length];
        PreviewPixels.CopyToBgra(expected, expectedBgra);
        Assert.True(expectedBgra.AsSpan().SequenceEqual(monitor.Data));
        Assert.True(expected.Data.AsSpan().SequenceEqual(result.Data));
    }

    [Fact]
    public void UnavailableGpuReturnsControlForDissolveAndLabelsCpuFallback()
    {
        var pool = new FrameBufferPool();
        using var source = pool.Rent(17, 5, "rgba");
        source.Data.AsSpan().Fill(255);
        var layer = new CompositorLayer(source);
        using var gpu = new GpuCompositor(caps: new HardwareCapabilities { D3D11Available = false });
        Assert.False(gpu.TryRenderDissolve(layer, layer, .5, 17, 5, out var none));
        Assert.Null(none);
        using var cpu = gpu.RenderBgra([layer], 17, 5);
        Assert.Equal("rgba", cpu.PixelFormat);
        Assert.True(source.Data.AsSpan().SequenceEqual(cpu.Data));
        Assert.Equal(0, pool.RetainedCount);
    }

    [Theory]
    [InlineData("rgba", 1, 1.16, 0, true)]
    [InlineData("bgra", .72, 1.16, 0, true)]
    [InlineData("rgba", 1, .97, 0, false)]
    [InlineData("bgra", 1, 1.16, 12.5, false)]
    public void CompositorGradeMatchesIndependentColorAndMaskPasses(
        string format, double opacity, double maskHeight, double rotation, bool accelerated)
    {
        var pool = new FrameBufferPool();
        using var gpu = new GpuCompositor { OutputPool = pool };
        using var effects = new GpuEffectsRenderer { OutputPool = pool };
        if (!gpu.IsGpuReady || !effects.IsGpuReady) return;
        using var source = Pixels(193, 107, 84, format, true);
        using var overlay = Pixels(62, 35, 777, format);
        var basePicture = new CompositorLayer(source, transform: new Transform
        {
            Width = 1.03, Height = 1.03, CenterX = .495, CenterY = .512
        });
        var upperPicture = new CompositorLayer(overlay, opacity: .75, blendMode: "screen");
        var rectangle = new Mask
        {
            Shape = Mask.ShapeRectangle, Feather = .015, Expansion = .005,
            Geometry = new() { CenterX = .16, CenterY = .5, Width = .7, Height = maskHeight, Rotation = rotation }
        };
        Effect[] stack =
        [
            new() { Type = "color.contrast", Params = new() { ["amount"] = new() { Value = 1.21 } } },
            new() { Type = "color.saturation", Params = new() { ["amount"] = new() { Value = 1.25 } } },
            new() { Type = "color.highlightsShadows", Params = new()
                { ["highlights"] = new() { Value = -.29 }, ["shadows"] = new() { Value = .07 } } },
            new() { Type = "color.vibrance", Params = new() { ["amount"] = new() { Value = .2 } } }
        ];
        foreach (var width in new[] { 353, 211, 281 })
        {
            const int height = 157;
            foreach (var phase in new[] { .09, .48, .93 })
            {
                rectangle.Geometry.CenterX = phase;
                var calls = 0;
                VideoFrame Adjust(VideoFrame canvas)
                {
                    calls++;
                    return MaskedPicture.Render(effects, canvas, stack, [rectangle], 0, MaskSpace.Whole(width, height));
                }
                var reference = new CompositorLayer(1, opacity, null, Adjust);
                var candidate = new CompositorLayer(1, opacity, null, Adjust)
                {
                    GpuEffects = effects, AdjustmentEffects = stack, AdjustmentMasks = [rectangle]
                };
                using var expected = gpu.Render([basePicture, reference, upperPicture], width, height);
                using var actual = gpu.Render([basePicture, candidate, upperPicture], width, height);
                Assert.Equal(accelerated ? 1 : 2, calls);
                Assert.True(expected.Data.AsSpan().SequenceEqual(actual.Data));
                using var monitor = gpu.RenderBgra([basePicture, candidate, upperPicture], width, height);
                var swizzled = new byte[expected.Data.Length];
                PreviewPixels.CopyToBgra(expected, swizzled);
                Assert.True(swizzled.AsSpan().SequenceEqual(monitor.Data));
                Assert.True(CpuCompositor.IsOpaque(monitor));
            }
        }
    }

}
