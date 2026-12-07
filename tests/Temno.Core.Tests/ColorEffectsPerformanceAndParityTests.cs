using Temno.Core.Editing;
using Temno.Core.Models;
using Temno.Media;
using Temno.Media.Effects;
using Temno.Media.Hardware;
using Temno.Media.Playback;
using Xunit;

namespace Temno.Core.Tests;

public sealed class ColorEffectsPerformanceAndParityTests
{
    private static VideoFrame BuildColorSweepFrame(string pixelFormat)
    {
        // 32x32 = 1,024 diverse pixels: full RGB cube ramp, pure primaries, near-black/white,
        // exact grays, and varying alpha values (0, 64, 128, 200, 255).
        const int w = 32;
        const int h = 32;
        var data = new byte[w * h * 4];
        var alphas = new byte[] { 0, 64, 128, 200, 255 };
        var idx = 0;
        for (var y = 0; y < h; y++)
        for (var x = 0; x < w; x++)
        {
            byte r, g, b;
            if (y == 0)
            {
                // Exact gray ramp 0..255
                var gray = (byte)(x * 255 / (w - 1));
                r = g = b = gray;
            }
            else if (y == 1)
            {
                // Extreme corners and saturated primaries
                r = (x & 1) != 0 ? (byte)255 : (byte)0;
                g = (x & 2) != 0 ? (byte)255 : (byte)0;
                b = (x & 4) != 0 ? (byte)255 : (byte)0;
            }
            else
            {
                r = (byte)((x * 8 + y * 3) & 255);
                g = (byte)((y * 8 + x * 5) & 255);
                b = (byte)(((x * 13) ^ (y * 17)) & 255);
            }

            var a = alphas[(x + y) % alphas.Length];
            if (pixelFormat == "bgra")
            {
                data[idx++] = b;
                data[idx++] = g;
                data[idx++] = r;
                data[idx++] = a;
            }
            else
            {
                data[idx++] = r;
                data[idx++] = g;
                data[idx++] = b;
                data[idx++] = a;
            }
        }

        return new VideoFrame(w, h, data, pixelFormat);
    }

    private static string WriteTempCubeLut(int dim = 9)
    {
        var path = Path.Combine(Path.GetTempPath(), $"temno_color_lut_{Guid.NewGuid():N}.cube");
        using var sw = new StreamWriter(path);
        sw.WriteLine("TITLE \"Color Effects Test LUT\"");
        sw.WriteLine($"LUT_3D_SIZE {dim}");
        for (var b = 0; b < dim; b++)
        for (var g = 0; g < dim; g++)
        for (var r = 0; r < dim; r++)
        {
            var rf = r / (double)(dim - 1);
            var gf = g / (double)(dim - 1);
            var bf = b / (double)(dim - 1);
            // Warm filmic cross-channel curve
            var outR = Math.Clamp(Math.Pow(rf, 0.92) * 1.04 + gf * 0.03, 0, 1);
            var outG = Math.Clamp(gf * 0.97 + bf * 0.02, 0, 1);
            var outB = Math.Clamp(Math.Pow(bf, 1.08) * 0.93 + 0.02, 0, 1);
            sw.WriteLine($"{outR:F6} {outG:F6} {outB:F6}");
        }
        return path;
    }

    private static GradeCurve SampleGradeCurve() => new()
    {
        Master = [new(0, 0), new(0.25, 0.18), new(0.75, 0.84), new(1, 1)],
        Red = [new(0, 0), new(0.5, 0.56), new(1, 1)],
        Green = [new(0, 0), new(0.5, 0.49), new(1, 1)],
        Blue = [new(0, 0), new(0.5, 0.43), new(1, 1)],
    };

    private static HueCurves SampleHueCurves() => new()
    {
        HueVsHue = [new(0, 0.5), new(0.2, 0.55), new(0.6, 0.45), new(1, 0.5)],
        HueVsSat = [new(0, 0.5), new(0.33, 0.72), new(0.7, 0.35), new(1, 0.5)],
        HueVsLum = [new(0, 0.5), new(0.5, 0.58), new(1, 0.5)],
    };

    private static void AssertFramesMatchWithinTolerance(VideoFrame cpuOut, VideoFrame gpuOut, int maxRgbDelta, string context)
    {
        Assert.Equal(cpuOut.Width, gpuOut.Width);
        Assert.Equal(cpuOut.Height, gpuOut.Height);
        Assert.Equal(cpuOut.PixelFormat, gpuOut.PixelFormat);
        Assert.Equal(cpuOut.Data.Length, gpuOut.Data.Length);

        var worst = 0;
        var worstIndex = -1;
        for (var i = 0; i < cpuOut.Data.Length; i++)
        {
            if (i % 4 == 3)
            {
                Assert.True(
                    cpuOut.Data[i] == gpuOut.Data[i],
                    $"{context}: alpha mismatch at byte {i}: cpu={cpuOut.Data[i]} gpu={gpuOut.Data[i]}");
                continue;
            }
            var delta = Math.Abs(cpuOut.Data[i] - gpuOut.Data[i]);
            if (delta > worst)
            {
                worst = delta;
                worstIndex = i;
            }
        }

        Assert.True(
            worst <= maxRgbDelta,
            $"{context}: max RGB delta {worst} > {maxRgbDelta} at byte {worstIndex} "
            + $"(cpu={(worstIndex >= 0 ? cpuOut.Data[worstIndex] : -1)}, gpu={(worstIndex >= 0 ? gpuOut.Data[worstIndex] : -1)})");
    }

    [Fact]
    public void GpuEffectsRenderer_SupportsAllElevenColorEffects()
    {
        var allColorTypes = EffectRegistry.CanonicalOrder
            .Where(t => t.StartsWith("color.", StringComparison.Ordinal))
            .ToList();

        Assert.Equal(11, allColorTypes.Count);
        foreach (var type in allColorTypes)
        {
            Assert.Contains(type, GpuEffectsRenderer.GpuSupportedTypes);
            Assert.True(GpuEffectsRenderer.CanAccelerate([new Effect { Type = type }]));
        }
    }

    [Theory]
    [InlineData("rgba")]
    [InlineData("bgra")]
    public void GpuEffectsRenderer_AllElevenColorEffects_MatchCpuOracleIndividuallyAndStacked(string pixelFormat)
    {
        var lutPath = WriteTempCubeLut();
        try
        {
            var curveJson = SampleGradeCurve().Encoded()!;
            var hueJson = SampleHueCurves().Encoded()!;

            var allEleven = new List<Effect>
            {
                new() { Type = "color.exposure", Params = new() { ["ev"] = new() { Value = 0.45 } } },
                new() { Type = "color.contrast", Params = new() { ["amount"] = new() { Value = 1.18 } } },
                new() { Type = "color.highlightsShadows", Params = new() { ["highlights"] = new() { Value = -0.35 }, ["shadows"] = new() { Value = 0.42 } } },
                new() { Type = "color.blacksWhites", Params = new() { ["blacks"] = new() { Value = 0.18 }, ["whites"] = new() { Value = 0.14 } } },
                new() { Type = "color.temperature", Params = new() { ["temperature"] = new() { Value = 7800 }, ["tint"] = new() { Value = 15 } } },
                new() { Type = "color.vibrance", Params = new() { ["amount"] = new() { Value = 0.4 } } },
                new() { Type = "color.saturation", Params = new() { ["amount"] = new() { Value = 1.22 } } },
                new()
                {
                    Type = "color.wheels",
                    Params = new()
                    {
                        ["lift_x"] = new() { Value = 0.12 }, ["lift_y"] = new() { Value = -0.08 }, ["lift_m"] = new() { Value = 0.03 },
                        ["gamma_x"] = new() { Value = -0.06 }, ["gamma_y"] = new() { Value = 0.09 }, ["gamma_m"] = new() { Value = 1.12 },
                        ["gain_x"] = new() { Value = 0.08 }, ["gain_y"] = new() { Value = 0.04 }, ["gain_m"] = new() { Value = 1.07 },
                    },
                },
                new() { Type = "color.curves", Params = new() { ["curve"] = new() { String = curveJson } } },
                new() { Type = "color.hueCurves", Params = new() { ["curves"] = new() { String = hueJson } } },
                new() { Type = "color.lut", Params = new() { ["path"] = new() { String = lutPath }, ["intensity"] = new() { Value = 0.8 } } },
            };

            using var source = BuildColorSweepFrame(pixelFormat);
            var sourceCopy = (byte[])source.Data.Clone();

            var cpu = new CpuEffectsRenderer();
            using var gpu = new GpuEffectsRenderer(cpu, HardwareCapabilities.Probe());

            // 1. Each of the 11 effects individually must match CPU within ±1 LSB and preserve alpha.
            foreach (var fx in allEleven)
            {
                using var cpuOut = cpu.Apply(source, [fx], clipRelativeFrame: 0);
                using var gpuOut = gpu.Apply(source, [fx], clipRelativeFrame: 0);
                AssertFramesMatchWithinTolerance(cpuOut, gpuOut, maxRgbDelta: 1, $"{pixelFormat}/{fx.Type}");
                Assert.False(cpuOut.Data.SequenceEqual(sourceCopy), $"{fx.Type} should visibly transform the sweep frame.");
            }

            // 2. All 11 stacked (>8 ops — verifies removal of the old 8-op constant-buffer truncation).
            using (var cpuAll = cpu.Apply(source, allEleven, clipRelativeFrame: 0))
            using (var gpuAll = gpu.Apply(source, allEleven, clipRelativeFrame: 0))
            {
                AssertFramesMatchWithinTolerance(cpuAll, gpuAll, maxRgbDelta: 1, $"{pixelFormat}/all-11-stacked");
            }

            // 3. Re-running with the same LUT hits the cached GPU LUT buffer and produces identical pixels.
            using (var gpuRepeat1 = gpu.Apply(source, allEleven, clipRelativeFrame: 0))
            using (var gpuRepeat2 = gpu.Apply(source, allEleven, clipRelativeFrame: 0))
            {
                Assert.Equal(gpuRepeat1.Data, gpuRepeat2.Data);
            }

            // Source pixels must never be mutated.
            Assert.Equal(sourceCopy, source.Data);
        }
        finally
        {
            try { File.Delete(lutPath); } catch { }
        }
    }

    [Fact]
    public void GpuEffectsRenderer_MixedColorAndSpatialStack_PreservesExactOrderAndParity()
    {
        var effects = new List<Effect>
        {
            new() { Type = "color.exposure", Params = new() { ["ev"] = new() { Value = 0.5 } } },
            new() { Type = "color.temperature", Params = new() { ["temperature"] = new() { Value = 7600 }, ["tint"] = new() { Value = 10 } } },
            new() { Type = "stylize.vignette", Params = new() { ["amount"] = new() { Value = 0.6 }, ["midpoint"] = new() { Value = 0.4 }, ["feather"] = new() { Value = 0.4 } } },
            new() { Type = "color.contrast", Params = new() { ["amount"] = new() { Value = 1.25 } } },
            new() { Type = "color.saturation", Params = new() { ["amount"] = new() { Value = 1.3 } } },
        };

        Assert.False(GpuEffectsRenderer.CanAccelerate(effects));

        using var source = BuildColorSweepFrame("bgra");
        var cpu = new CpuEffectsRenderer();
        using var gpu = new GpuEffectsRenderer(cpu, HardwareCapabilities.Probe());

        using var cpuOut = cpu.Apply(source, effects, clipRelativeFrame: 0);
        using var gpuOut = gpu.Apply(source, effects, clipRelativeFrame: 0);

        AssertFramesMatchWithinTolerance(cpuOut, gpuOut, maxRgbDelta: 1, "mixed-color-spatial");
    }

    [Fact]
    public void GpuEffectsRenderer_TemperatureWithDefaultRegistryKelvin_IsNotSkippedAsIdentityOnWindows()
    {
        // Regression guard: EffectRegistry defaults color.temperature to NeutralKelvin (6000 K on
        // Windows), whereas ColorTemperature.ApplyRgb uses D65Kelvin (6500 K) as identity.
        var fx = new[] { new Effect { Type = "color.temperature" } };
        using var source = BuildColorSweepFrame("rgba");
        var cpu = new CpuEffectsRenderer();
        using var gpu = new GpuEffectsRenderer(cpu, HardwareCapabilities.Probe());

        using var cpuOut = cpu.Apply(source, fx, clipRelativeFrame: 0);
        using var gpuOut = gpu.Apply(source, fx, clipRelativeFrame: 0);

        AssertFramesMatchWithinTolerance(cpuOut, gpuOut, maxRgbDelta: 1, "default-temperature");
        if (OperatingSystem.IsWindows())
            Assert.False(source.Data.SequenceEqual(gpuOut.Data));
    }

    [Fact]
    public void GpuEffectsRenderer_IdentityColorEffects_ReturnsSourceWithoutGpuWork()
    {
        var identityStack = new List<Effect>
        {
            new() { Type = "color.exposure", Params = new() { ["ev"] = new() { Value = 0 } } },
            new() { Type = "color.contrast", Params = new() { ["amount"] = new() { Value = 1 } } },
            new() { Type = "color.saturation", Params = new() { ["amount"] = new() { Value = 1 } } },
            new() { Type = "color.temperature", Params = new() { ["temperature"] = new() { Value = ColorTemperature.D65Kelvin }, ["tint"] = new() { Value = 0 } } },
            new() { Type = "color.highlightsShadows", Params = new() { ["highlights"] = new() { Value = 0 }, ["shadows"] = new() { Value = 0 } } },
            new() { Type = "color.blacksWhites", Params = new() { ["blacks"] = new() { Value = 0 }, ["whites"] = new() { Value = 0 } } },
            new() { Type = "color.vibrance", Params = new() { ["amount"] = new() { Value = 0 } } },
            new() { Type = "color.wheels" },
            new() { Type = "color.curves", Params = new() { ["curve"] = new() { String = new GradeCurve().Encoded() } } },
            new() { Type = "color.hueCurves", Params = new() { ["curves"] = new() { String = new HueCurves().Encoded() } } },
        };

        using var source = BuildColorSweepFrame("bgra");
        using var gpu = new GpuEffectsRenderer(new CpuEffectsRenderer(), HardwareCapabilities.Probe());
        var result = gpu.Apply(source, identityStack, clipRelativeFrame: 0);
        Assert.Same(source, result);
    }

    [Fact]
    public void GpuAndCpuEffectsRenderers_WithOutputPool_RecycleBuffersWithoutSteadyStateAllocation()
    {
        var effects = new List<Effect>
        {
            new() { Type = "color.exposure", Params = new() { ["ev"] = new() { Value = 0.3 } } },
            new() { Type = "color.wheels", Params = new() { ["lift_m"] = new() { Value = 0.05 }, ["gamma_m"] = new() { Value = 1.05 }, ["gain_m"] = new() { Value = 1.04 } } },
            new() { Type = "color.vibrance", Params = new() { ["amount"] = new() { Value = 0.25 } } },
        };

        using var source = BuildColorSweepFrame("bgra");

        var gpuPool = new FrameBufferPool();
        using var gpu = new GpuEffectsRenderer(new CpuEffectsRenderer(), HardwareCapabilities.Probe()) { OutputPool = gpuPool };
        for (var i = 0; i < 10; i++)
        {
            using var frame = gpu.Apply(source, effects, clipRelativeFrame: i);
            Assert.True(frame.IsPooled);
        }
        Assert.Equal(1, gpuPool.AllocatedCount);
        Assert.Equal(1, gpuPool.RetainedCount);

        var cpuPool = new FrameBufferPool();
        var cpu = new CpuEffectsRenderer { OutputPool = cpuPool };
        for (var i = 0; i < 10; i++)
        {
            using var frame = cpu.Apply(source, effects, clipRelativeFrame: i);
            Assert.True(frame.IsPooled);
        }
        Assert.Equal(1, cpuPool.AllocatedCount);
        Assert.Equal(1, cpuPool.RetainedCount);
    }

    [Fact]
    public void CpuEffectsRenderer_ChannelIndependentLutFastPath_MatchesDirectDoubleReferenceExactly()
    {
        // Verify that combining exposure + contrast + temperature + blacksWhites + wheels + curves
        // through the 256-byte per-channel LUT fast path matches applying the exact same ops inside
        // a cross-channel run (which bypasses the 256-byte LUT fast path via saturation=1.000001).
        var curveJson = SampleGradeCurve().Encoded()!;
        var channelIndependent = new List<Effect>
        {
            new() { Type = "color.exposure", Params = new() { ["ev"] = new() { Value = 0.35 } } },
            new() { Type = "color.contrast", Params = new() { ["amount"] = new() { Value = 1.15 } } },
            new() { Type = "color.temperature", Params = new() { ["temperature"] = new() { Value = 7400 }, ["tint"] = new() { Value = -12 } } },
            new() { Type = "color.blacksWhites", Params = new() { ["blacks"] = new() { Value = 0.1 }, ["whites"] = new() { Value = 0.12 } } },
            new() { Type = "color.wheels", Params = new() { ["lift_x"] = new() { Value = 0.1 }, ["gamma_m"] = new() { Value = 1.1 }, ["gain_m"] = new() { Value = 1.05 } } },
            new() { Type = "color.curves", Params = new() { ["curve"] = new() { String = curveJson } } },
        };
        var forcedPixelLoop = new List<Effect>(channelIndependent)
        {
            new() { Type = "color.saturation", Params = new() { ["amount"] = new() { Value = 1.0000001 } } },
        };

        using var source = BuildColorSweepFrame("rgba");
        var cpu = new CpuEffectsRenderer();
        using var fastOut = cpu.Apply(source, channelIndependent, 0);
        using var directOut = cpu.Apply(source, forcedPixelLoop, 0);

        Assert.Equal(directOut.Data, fastOut.Data);
    }

    [Fact]
    public void GpuEffectsRenderer_MultipleDistinctLutsInOneStack_ProduceExactOrderAndCacheSwitch()
    {
        var lutA = WriteTempCubeLut(dim: 5);
        var lutB = WriteTempCubeLut(dim: 7);
        try
        {
            var stackAB = new List<Effect>
            {
                new() { Type = "color.lut", Params = new() { ["path"] = new() { String = lutA }, ["intensity"] = new() { Value = 0.7 } } },
                new() { Type = "color.lut", Params = new() { ["path"] = new() { String = lutB }, ["intensity"] = new() { Value = 0.6 } } },
            };
            var stackBOnly = new List<Effect>
            {
                new() { Type = "color.lut", Params = new() { ["path"] = new() { String = lutB }, ["intensity"] = new() { Value = 0.9 } } },
            };

            using var source = BuildColorSweepFrame("rgba");
            var cpu = new CpuEffectsRenderer();
            using var gpu = new GpuEffectsRenderer(cpu, HardwareCapabilities.Probe());

            using (var cpuAB = cpu.Apply(source, stackAB, 0))
            using (var gpuAB = gpu.Apply(source, stackAB, 0))
                AssertFramesMatchWithinTolerance(cpuAB, gpuAB, maxRgbDelta: 1, "dual-lut-AB");

            using (var cpuB = cpu.Apply(source, stackBOnly, 0))
            using (var gpuB = gpu.Apply(source, stackBOnly, 0))
                AssertFramesMatchWithinTolerance(cpuB, gpuB, maxRgbDelta: 1, "single-lut-B");
        }
        finally
        {
            try { File.Delete(lutA); } catch { }
            try { File.Delete(lutB); } catch { }
        }
    }

    [Fact]
    public async Task PreviewFrameProvider_WithColorAdjustments_RendersCorrectlyAndReturnsPooledFrames()
    {
        var fakeFrame = BuildColorSweepFrame("bgra");
        var frameSource = new FakeStaticFrameSource(fakeFrame);
        var manifest = new MediaManifest
        {
            Entries =
            [
                new MediaManifestEntry
                {
                    Id = "m1",
                    Name = "fake.mp4",
                    Type = ClipType.video,
                    SourceWidth = 32,
                    SourceHeight = 32,
                    Duration = 2.0,
                    Source = new MediaSource.ExternalSource("C:\\fake.mp4"),
                }
            ],
        };
        var resolver = new Temno.Core.IO.MediaResolver(() => manifest, () => "C:\\");
        using var provider = new PreviewFrameProvider(
            frameSource,
            mediaResolver: resolver,
            timelineLookup: null,
            HardwareAccelerationMode.PreferHardware,
            maxDimension: 1280);

        var timeline = new Timeline
        {
            Id = "tl-color-perf",
            Width = 32,
            Height = 32,
            Rate = 30,
            Tracks =
            [
                new Track
                {
                    Id = "v1",
                    Type = ClipType.video,
                    Clips =
                    [
                        new Clip
                        {
                            Id = "c1",
                            MediaRef = "m1",
                            MediaType = ClipType.video,
                            StartFrame = 0,
                            DurationFrames = 30,
                            Effects =
                            [
                                new Effect { Type = "color.exposure", Params = new() { ["ev"] = new() { Value = 0.4 } } },
                                new Effect { Type = "color.wheels", Params = new() { ["lift_m"] = new() { Value = 0.08 }, ["gamma_m"] = new() { Value = 1.1 }, ["gain_m"] = new() { Value = 1.05 } } },
                                new Effect { Type = "color.hueCurves", Params = new() { ["curves"] = new() { String = SampleHueCurves().Encoded() } } },
                            ],
                        }
                    ],
                }
            ],
        };

        using var f0 = await provider.GetCompositedFrameAsync(timeline, 0);
        using var f1 = await provider.GetCompositedFrameAsync(timeline, 1);
        Assert.NotNull(f0);
        Assert.NotNull(f1);
        Assert.Equal(f0!.Data, f1!.Data);

        // Compare against ungraded render to verify the grade actually applied.
        timeline.Tracks[0].Clips[0].Effects = null;
        provider.Invalidate();
        using var ungraded = await provider.GetCompositedFrameAsync(timeline, 0);
        Assert.NotNull(ungraded);
        Assert.False(ungraded!.Data.SequenceEqual(f0.Data));
    }

    [Fact]
    public void GpuEffectsRenderer_DisposedBeforeOrAfterRender_FallsBackCleanlyWithoutThrowing()
    {
        var fx = new[] { new Effect { Type = "color.exposure", Params = new() { ["ev"] = new() { Value = 0.5 } } } };
        using var source = BuildColorSweepFrame("rgba");
        var cpu = new CpuEffectsRenderer();
        using var cpuOut = cpu.Apply(source, fx, 0);

        var disposedEarly = new GpuEffectsRenderer(cpu, HardwareCapabilities.Probe());
        disposedEarly.Dispose();
        using var outEarly = disposedEarly.Apply(source, fx, 0);
        Assert.Equal(cpuOut.Data, outEarly.Data);

        var disposedAfter = new GpuEffectsRenderer(cpu, HardwareCapabilities.Probe());
        using (var first = disposedAfter.Apply(source, fx, 0))
            AssertFramesMatchWithinTolerance(cpuOut, first, maxRgbDelta: 1, "before-dispose");
        disposedAfter.Dispose();
        using var outAfter = disposedAfter.Apply(source, fx, 0);
        Assert.Equal(cpuOut.Data, outAfter.Data);
    }

    [Fact]
    public void GpuEffectsRenderer_KeyframedColorParams_ResolvePerFrameAndMatchCpu()
    {
        var fx = new[]
        {
            new Effect
            {
                Type = "color.exposure",
                Params = new()
                {
                    ["ev"] = new EffectParam
                    {
                        Track = new KeyframeTrack<double>
                        {
                            Keyframes =
                            [
                                new Keyframe<double> { Frame = 0, Value = -0.5, InterpolationOut = Interpolation.linear },
                                new Keyframe<double> { Frame = 10, Value = 0.8, InterpolationOut = Interpolation.linear },
                            ],
                        },
                    },
                },
            },
            new Effect
            {
                Type = "color.vibrance",
                Params = new()
                {
                    ["amount"] = new EffectParam
                    {
                        Track = new KeyframeTrack<double>
                        {
                            Keyframes =
                            [
                                new Keyframe<double> { Frame = 0, Value = -0.3, InterpolationOut = Interpolation.linear },
                                new Keyframe<double> { Frame = 10, Value = 0.7, InterpolationOut = Interpolation.linear },
                            ],
                        },
                    },
                },
            },
        };

        using var source = BuildColorSweepFrame("bgra");
        var cpu = new CpuEffectsRenderer();
        using var gpu = new GpuEffectsRenderer(cpu, HardwareCapabilities.Probe());

        using var cpu0 = cpu.Apply(source, fx, 0);
        using var gpu0 = gpu.Apply(source, fx, 0);
        using var cpu5 = cpu.Apply(source, fx, 5);
        using var gpu5 = gpu.Apply(source, fx, 5);
        using var cpu10 = cpu.Apply(source, fx, 10);
        using var gpu10 = gpu.Apply(source, fx, 10);

        AssertFramesMatchWithinTolerance(cpu0, gpu0, maxRgbDelta: 1, "kf-0");
        AssertFramesMatchWithinTolerance(cpu5, gpu5, maxRgbDelta: 1, "kf-5");
        AssertFramesMatchWithinTolerance(cpu10, gpu10, maxRgbDelta: 1, "kf-10");
        Assert.False(gpu0.Data.SequenceEqual(gpu10.Data));
    }

    private sealed class FakeStaticFrameSource(VideoFrame template) : IFrameSource
    {
        public Task<VideoFrame> GetFrameAsync(string path, double sourceSeconds, CancellationToken cancellationToken = default)
            => Task.FromResult(new VideoFrame(template.Width, template.Height, (byte[])template.Data.Clone(), template.PixelFormat));
    }
}
