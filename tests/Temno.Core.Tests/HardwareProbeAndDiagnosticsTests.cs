using System.Text.RegularExpressions;
using Temno.Core.Editing;
using Temno.Core.IO;
using Temno.Core.Models;
using Temno.Media;
using Temno.Media.Compositing;
using Temno.Media.Effects;
using Temno.Media.Export;
using Temno.Media.Hardware;
using Temno.Media.Playback;
using Vortice.Direct3D;
using Xunit;

namespace Temno.Core.Tests;

[Collection("EnvRegistry")]
public sealed class HardwareProbeAndDiagnosticsTests : IDisposable
{
    private readonly string? _prevCompositorEnv;
    private readonly string? _prevEffectsEnv;

    public HardwareProbeAndDiagnosticsTests()
    {
        _prevCompositorEnv = Environment.GetEnvironmentVariable(CompositorFactory.OverrideVariable);
        _prevEffectsEnv = Environment.GetEnvironmentVariable(EffectsRendererFactory.OverrideVariable);
        Environment.SetEnvironmentVariable(CompositorFactory.OverrideVariable, null);
        Environment.SetEnvironmentVariable(EffectsRendererFactory.OverrideVariable, null);
    }

    public void Dispose()
    {
        Environment.SetEnvironmentVariable(CompositorFactory.OverrideVariable, _prevCompositorEnv);
        Environment.SetEnvironmentVariable(EffectsRendererFactory.OverrideVariable, _prevEffectsEnv);
        HardwareCapabilities.D3D11ProbeOverride = null;
        HardwareCapabilities.D3D11ProbeTimeout = HardwareCapabilities.DefaultD3D11ProbeTimeout;
        HardwareCapabilities.ResetCache();
    }

    [Fact]
    public async Task HardwareCapabilities_Probe_EnforcesTimeout_AndDegradesCleanlyWithoutStallingCallers()
    {
        if (!OperatingSystem.IsWindows())
            return;

        using var blockGate = new ManualResetEventSlim(false);
        var probeInvocations = 0;

        HardwareCapabilities.ResetCache();
        HardwareCapabilities.D3D11ProbeTimeout = TimeSpan.FromMilliseconds(150);
        HardwareCapabilities.D3D11ProbeOverride = () =>
        {
            Interlocked.Increment(ref probeInvocations);
            blockGate.Wait(TimeSpan.FromSeconds(10));
            return new HardwareCapabilities.D3D11ProbeResult(
                Available: true,
                FeatureLevel: FeatureLevel.Level_11_0,
                AdapterDescription: "Late GPU",
                IsSoftwareAdapter: false,
                Error: null);
        };

        try
        {
            var sw = System.Diagnostics.Stopwatch.StartNew();
            var t1 = Task.Run(() => HardwareCapabilities.Probe());
            var t2 = Task.Run(() => HardwareCapabilities.Probe());
            var results = await Task.WhenAll(t1, t2);
            sw.Stop();

            Assert.True(sw.Elapsed < TimeSpan.FromSeconds(5), $"Probe stalled for {sw.Elapsed.TotalMilliseconds:F0} ms");
            Assert.Equal(1, Volatile.Read(ref probeInvocations));
            foreach (var caps in results)
            {
                Assert.False(caps.D3D11Available);
                Assert.True(caps.D3D11TimedOut);
                Assert.False(caps.D3D11ComputeAvailable);
                Assert.False(caps.CanGpuComposite);
                Assert.False(caps.CanGpuColorEffects);
                Assert.Contains("timed out", caps.D3D11Error, StringComparison.OrdinalIgnoreCase);
                Assert.Contains("did not respond", caps.DescribeUserUnavailableReason(), StringComparison.OrdinalIgnoreCase);
                Assert.DoesNotContain("0x", caps.DescribeUserUnavailableReason(), StringComparison.OrdinalIgnoreCase);
            }

            // Fallback is cached so subsequent callers return immediately without spawning another probe.
            Assert.True(HardwareCapabilities.TryGetCached(out var cached));
            Assert.NotNull(cached);
            Assert.True(cached!.D3D11TimedOut);
            var third = HardwareCapabilities.Probe();
            Assert.Same(cached, third);
            Assert.Equal(1, Volatile.Read(ref probeInvocations));
        }
        finally
        {
            blockGate.Set();
        }
    }

    [Fact]
    public void HardwareCapabilities_FeatureLevelBelow11_0_IsNotComputeCapable_AndMatchesSelection()
    {
        var legacy = new HardwareCapabilities
        {
            IsWindows = true,
            D3D11Available = true,
            D3D11FeatureLevel = FeatureLevel.Level_10_0,
            D3D11AdapterDescription = "Legacy DX10 Adapter",
            D3D11Error = "D3D11 feature level 10.0 is below 11.0 required for compute shaders",
        };

        Assert.False(legacy.D3D11ComputeAvailable);
        Assert.False(legacy.CanGpuComposite);
        Assert.False(legacy.CanGpuColorEffects);
        Assert.False(GpuCompositor.IsCapable(legacy));

        var desc = CompositorFactory.DescribeSelection(legacy);
        var compositor = CompositorFactory.CreateForCapabilities(legacy);
        Assert.StartsWith("CPU reference", desc);
        Assert.Contains("Direct3D 11.0 compute shaders", desc, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("0x", desc, StringComparison.OrdinalIgnoreCase);
        Assert.IsNotType<GpuCompositor>(compositor);

        // Even with TEMNO_COMPOSITOR=gpu, a sub-11.0 device cannot run cs_5_0 compute shaders.
        var forcedDesc = CompositorFactory.DescribeSelection(legacy, "gpu");
        var forcedCompositor = CompositorFactory.CreateForCapabilities(legacy, "gpu");
        Assert.StartsWith("CPU reference", forcedDesc);
        Assert.IsNotType<GpuCompositor>(forcedCompositor);

        using var gpu = new GpuCompositor(new CpuCompositor(), legacy);
        Assert.False(gpu.IsGpuReady);

        Assert.IsType<CpuEffectsRenderer>(EffectsRendererFactory.CreateForCapabilities(legacy));
    }

    [Fact]
    public void HardwareCapabilities_SoftwareAdapter_DefaultsToCpuReference()
    {
        var warp = new HardwareCapabilities
        {
            IsWindows = true,
            D3D11Available = true,
            D3D11FeatureLevel = FeatureLevel.Level_11_0,
            D3D11IsSoftwareAdapter = true,
            D3D11AdapterDescription = "Microsoft Basic Render Driver",
            D3D11Error = "D3D11 software adapter (Microsoft Basic Render Driver)",
        };

        Assert.True(warp.D3D11ComputeAvailable);
        Assert.False(warp.CanGpuComposite);
        Assert.False(warp.CanGpuColorEffects);

        var desc = CompositorFactory.DescribeSelection(warp);
        var compositor = CompositorFactory.CreateForCapabilities(warp);
        Assert.StartsWith("CPU reference", desc);
        Assert.Contains("no hardware Direct3D 11 GPU", desc, StringComparison.OrdinalIgnoreCase);
        Assert.IsNotType<GpuCompositor>(compositor);
        Assert.IsType<CpuEffectsRenderer>(EffectsRendererFactory.CreateForCapabilities(warp));
    }

    [Theory]
    [InlineData("0x887A0004")]
    [InlineData("DXGI_ERROR_UNSUPPORTED (0x887A0004)")]
    [InlineData("SharpGenException: HRESULT: [0x887A0005], Module: [SharpGen.Runtime]")]
    [InlineData("0x80070057")]
    public void CompositorFactory_DescribeSelection_NeverAppendsRawHexHresult(string diagnosticError)
    {
        var noDevice = new HardwareCapabilities
        {
            IsWindows = true,
            D3D11Available = false,
            D3D11Error = diagnosticError,
        };

        // Diagnostic summary preserves raw HRESULT for logs/troubleshooting.
        Assert.Contains(diagnosticError, noDevice.Summary);

        // User-facing Settings description never surfaces raw hex HRESULTs or exception type names.
        var userLine = CompositorFactory.DescribeSelection(noDevice);
        Assert.StartsWith("CPU reference — ", userLine);
        Assert.DoesNotMatch(@"0x[0-9A-Fa-f]{4,}", userLine);
        Assert.DoesNotContain("HRESULT", userLine, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("SharpGenException", userLine, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void CompositorDiagnostics_Summary_SanitizesHresultFallbackReason()
    {
        CompositorDiagnostics.ResetForTests();
        const string rawFallback = "SharpGenException: HRESULT: [0x887A0005], ApiCode: [DXGI_ERROR_DEVICE_REMOVED]";
        CompositorDiagnostics.RecordFrame(CompositorPath.Cpu, "fell back from GPU", rawFallback);

        Assert.Equal(rawFallback, CompositorDiagnostics.LastFallbackReason);
        var summary = CompositorDiagnostics.Summary;
        Assert.Contains("Fell back at least once:", summary);
        Assert.Contains("graphics device was removed", summary);
        Assert.DoesNotMatch(@"0x[0-9A-Fa-f]{4,}", summary);
        Assert.DoesNotContain("HRESULT", summary, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task PreviewAndExport_WithHardwareEncodingOff_SelectSameEffectsRenderer_AndProduceByteIdenticalColorFrames()
    {
        HardwareCapabilities.ResetCache();
        var (timeline, source, resolver) = BuildColorGradedTimeline(64, 64);

        using var preview = new PreviewFrameProvider(
            source,
            resolver,
            timelineLookup: null,
            maxDimension: null);

        // Export constructed with HardwareAccelerationMode.Software ("Prefer hardware encoding" OFF).
        using var exporter = new TimelineExporter(
            CompositorFactory.Create(),
            source,
            resolver,
            acceleration: HardwareAccelerationMode.Software);

        Assert.Equal(preview.EffectsRenderer.GetType(), exporter.EffectsRenderer.GetType());
        if (HardwareCapabilities.Probe().CanGpuColorEffects)
        {
            Assert.IsType<GpuEffectsRenderer>(preview.EffectsRenderer);
            Assert.IsType<GpuEffectsRenderer>(exporter.EffectsRenderer);
        }

        using var previewFrame = await preview.GetCompositedFrameAsync(timeline, 0);
        using var exportFrame = await exporter.RenderFrameAsync(timeline, 0, 64, 64);

        Assert.NotNull(previewFrame);
        Assert.NotNull(exportFrame);
        Assert.Equal(previewFrame!.Width, exportFrame!.Width);
        Assert.Equal(previewFrame.Height, exportFrame.Height);
        Assert.Equal(previewFrame.Data, exportFrame.Data);

        // Confirm forcing TEMNO_COMPOSITOR=cpu keeps both on CpuEffectsRenderer and still byte-identical.
        Environment.SetEnvironmentVariable(CompositorFactory.OverrideVariable, "cpu");
        using var cpuPreview = new PreviewFrameProvider(source, resolver, timelineLookup: null, maxDimension: null);
        using var cpuExporter = new TimelineExporter(
            CompositorFactory.Create(),
            source,
            resolver,
            acceleration: HardwareAccelerationMode.PreferHardware);

        Assert.IsType<CpuEffectsRenderer>(cpuPreview.EffectsRenderer);
        Assert.IsType<CpuEffectsRenderer>(cpuExporter.EffectsRenderer);

        using var cpuPreviewFrame = await cpuPreview.GetCompositedFrameAsync(timeline, 0);
        using var cpuExportFrame = await cpuExporter.RenderFrameAsync(timeline, 0, 64, 64);
        Assert.NotNull(cpuPreviewFrame);
        Assert.NotNull(cpuExportFrame);
        Assert.Equal(cpuPreviewFrame!.Data, cpuExportFrame!.Data);
    }

    [Fact]
    public void ProductionCallSites_DoNotPassEncoderModeToEffectsRendererFactory()
    {
        var root = FindRepoRoot();
        var targets = new[]
        {
            Path.Combine(root, "src", "Temno.Media", "Export", "TimelineExporter.cs"),
            Path.Combine(root, "src", "Temno.App", "Controls", "PreviewHostControl.xaml.cs"),
            Path.Combine(root, "src", "Temno.App", "Controls", "Export", "ExportCoordinator.cs"),
            Path.Combine(root, "src", "Temno.Mcp", "ToolExecutor.cs"),
            Path.Combine(root, "src", "Temno.Mcp", "ToolExecutor.Export.cs"),
        };

        var nonEmptyCall = new Regex(@"EffectsRendererFactory\.Create\(\s*[^)\s]", RegexOptions.CultureInvariant);
        foreach (var file in targets)
        {
            Assert.True(File.Exists(file), $"Expected source file not found: {file}");
            var text = File.ReadAllText(file);
            Assert.False(
                nonEmptyCall.IsMatch(text),
                $"{Path.GetFileName(file)} passes an explicit mode into EffectsRendererFactory.Create(...), which allows preview and export effects to diverge.");
        }
    }

    [Fact]
    public async Task SingleLayerOpaquePassthrough_RecordsPassthroughDiagnostics_AndLiveNotifiesSubscribers()
    {
        CompositorDiagnostics.ResetForTests();

        var transitions = 0;
        var activities = 0;
        void OnTransition(string _) => Interlocked.Increment(ref transitions);
        void OnActivity() => Interlocked.Increment(ref activities);

        CompositorDiagnostics.Transition += OnTransition;
        CompositorDiagnostics.ActivityChanged += OnActivity;
        try
        {
            var (timeline, source, resolver) = BuildPassthroughTimeline(64, 64);
            using var renderer = new TimelineFrameRenderer(source, resolver, CompositorFactory.Create());

            for (var i = 0; i < 10; i++)
            {
                using var rendered = await renderer.RenderAsync(timeline, i, 64, 64);
                Assert.NotNull(rendered);
            }

            Assert.Equal(10, CompositorDiagnostics.PassthroughFrames);
            Assert.Equal(0, CompositorDiagnostics.GpuFrames);
            Assert.Equal(0, CompositorDiagnostics.CpuFrames);
            Assert.Equal(CompositorPath.Passthrough, CompositorDiagnostics.LastPath);
            Assert.Equal(1, Volatile.Read(ref transitions));
            Assert.Equal(10, Volatile.Read(ref activities));

            var summary = CompositorDiagnostics.Summary;
            Assert.DoesNotContain("No frame composited yet", summary);
            Assert.Contains("10 frames direct passthrough", summary);
        }
        finally
        {
            CompositorDiagnostics.Transition -= OnTransition;
            CompositorDiagnostics.ActivityChanged -= OnActivity;
        }
    }

    [Fact]
    public void CompositorDiagnostics_MixedCompositeAndPassthrough_ReportsAllCounters()
    {
        CompositorDiagnostics.ResetForTests();
        CompositorDiagnostics.RecordFrame(CompositorPath.Gpu, "Test GPU");
        CompositorDiagnostics.RecordFrame(CompositorPath.Gpu, "Test GPU");
        CompositorDiagnostics.RecordPassthrough();
        CompositorDiagnostics.RecordPassthrough();
        CompositorDiagnostics.RecordPassthrough();

        var summary = CompositorDiagnostics.Summary;
        Assert.Equal("2 frames composited on the GPU path, 0 on the CPU reference, 3 direct passthrough.", summary);
    }

    [Fact]
    public void ExportTransportDiagnostics_ActivityChanged_FiresOnSteadyStateRepeatDecoders()
    {
        ExportTransportDiagnostics.ResetForTests();
        var transitions = 0;
        var activities = 0;
        void OnTransition(string _) => Interlocked.Increment(ref transitions);
        void OnActivity() => Interlocked.Increment(ref activities);

        ExportTransportDiagnostics.Transition += OnTransition;
        ExportTransportDiagnostics.ActivityChanged += OnActivity;
        try
        {
            ExportTransportDiagnostics.RecordDecoder(FrameTransport.NamedPipe, "1 MiB buffer", fellBack: false);
            ExportTransportDiagnostics.RecordDecoder(FrameTransport.NamedPipe, "1 MiB buffer", fellBack: false);
            ExportTransportDiagnostics.RecordDecoder(FrameTransport.NamedPipe, "1 MiB buffer", fellBack: false);

            Assert.Equal(3, ExportTransportDiagnostics.NamedPipeDecoders);
            Assert.Equal(1, Volatile.Read(ref transitions));
            Assert.Equal(3, Volatile.Read(ref activities));
            Assert.Contains("3 decode pipes on the sized transport", ExportTransportDiagnostics.Summary);
        }
        finally
        {
            ExportTransportDiagnostics.Transition -= OnTransition;
            ExportTransportDiagnostics.ActivityChanged -= OnActivity;
        }
    }

    [Fact]
    public void CompositorFactory_TryDescribeSelectionCached_NeverProbesWhenCold()
    {
        HardwareCapabilities.ResetCache();
        var probed = false;
        HardwareCapabilities.D3D11ProbeOverride = () =>
        {
            probed = true;
            throw new InvalidOperationException("Must not probe synchronously on TryDescribeSelectionCached");
        };

        Assert.False(CompositorFactory.TryDescribeSelectionCached(out _));
        Assert.False(probed);

        // Override=cpu is answerable immediately without probing.
        Environment.SetEnvironmentVariable(CompositorFactory.OverrideVariable, "cpu");
        Assert.True(CompositorFactory.TryDescribeSelectionCached(out var forced));
        Assert.Contains("TEMNO_COMPOSITOR=cpu", forced);
        Assert.False(probed);
    }

    [Fact]
    public async Task FullSingleLayerPassthroughExport_IncrementsPassthroughDiagnostics_AndRespectsSoftwareEncoder()
    {
        if (!FfmpegFixture.IsAvailable)
            return;

        CompositorDiagnostics.ResetForTests();
        var (timeline, source, resolver) = BuildPassthroughTimeline(64, 64);
        timeline.Tracks[0].Clips[0].DurationFrames = 12;

        var outPath = Path.Combine(Path.GetTempPath(), $"temno-passthrough-{Guid.NewGuid():N}.mp4");
        try
        {
            using var exporter = new TimelineExporter(
                CompositorFactory.Create(),
                source,
                resolver,
                acceleration: HardwareAccelerationMode.Software)
            {
                DisableSmartRender = true,
            };

            await exporter.ExportAsync(timeline, new ExportPreset("pass", VideoCodec.H264), outPath, overwrite: true);

            Assert.True(File.Exists(outPath));
            Assert.Equal(12, CompositorDiagnostics.PassthroughFrames);
            Assert.DoesNotContain("No frame composited yet", CompositorDiagnostics.Summary);
            Assert.Contains("12 frames direct passthrough", CompositorDiagnostics.Summary);
            Assert.DoesNotContain("nvenc", exporter.LastEncoderName ?? "", StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            try { if (File.Exists(outPath)) File.Delete(outPath); } catch { }
        }
    }

    private static (Timeline Timeline, StaticRgbaFrameSource Source, MediaResolver Resolver) BuildColorGradedTimeline(int width, int height)
    {
        var pixels = new byte[width * height * 4];
        for (var y = 0; y < height; y++)
        {
            for (var x = 0; x < width; x++)
            {
                var idx = (y * width + x) * 4;
                pixels[idx] = (byte)((x * 4 + y) & 0xFF);
                pixels[idx + 1] = (byte)((y * 4 + 37) & 0xFF);
                pixels[idx + 2] = (byte)(((x + y) * 3 + 91) & 0xFF);
                pixels[idx + 3] = 255;
            }
        }

        var source = new StaticRgbaFrameSource(width, height, pixels);
        var manifest = new MediaManifest
        {
            Entries =
            [
                new MediaManifestEntry
                {
                    Id = "m-grade",
                    Name = "grade.mp4",
                    Type = ClipType.video,
                    SourceWidth = width,
                    SourceHeight = height,
                    Duration = 2.0,
                    Source = new MediaSource.ExternalSource("C:\\grade.mp4"),
                },
            ],
        };
        var resolver = new MediaResolver(() => manifest, () => "C:\\");
        var timeline = new Timeline
        {
            Id = "tl-grade-parity",
            Width = width,
            Height = height,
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
                            MediaRef = "m-grade",
                            MediaType = ClipType.video,
                            StartFrame = 0,
                            DurationFrames = 30,
                            Effects =
                            [
                                new Effect
                                {
                                    Type = "color.exposure",
                                    Params = new() { ["ev"] = new EffectParam { Value = 0.5 } },
                                },
                                new Effect
                                {
                                    Type = "color.contrast",
                                    Params = new() { ["amount"] = new EffectParam { Value = 1.15 } },
                                },
                                new Effect
                                {
                                    Type = "color.saturation",
                                    Params = new() { ["amount"] = new EffectParam { Value = 1.25 } },
                                },
                            ],
                        },
                    ],
                },
            ],
        };

        return (timeline, source, resolver);
    }

    private static (Timeline Timeline, StaticRgbaFrameSource Source, MediaResolver Resolver) BuildPassthroughTimeline(int width, int height)
    {
        var pixels = new byte[width * height * 4];
        for (var i = 0; i < pixels.Length; i += 4)
        {
            pixels[i] = 90;
            pixels[i + 1] = 140;
            pixels[i + 2] = 210;
            pixels[i + 3] = 255;
        }

        var source = new StaticRgbaFrameSource(width, height, pixels);
        var manifest = new MediaManifest
        {
            Entries =
            [
                new MediaManifestEntry
                {
                    Id = "m-pass",
                    Name = "pass.mp4",
                    Type = ClipType.video,
                    SourceWidth = width,
                    SourceHeight = height,
                    Duration = 2.0,
                    Source = new MediaSource.ExternalSource("C:\\pass.mp4"),
                },
            ],
        };
        var resolver = new MediaResolver(() => manifest, () => "C:\\");
        var timeline = new Timeline
        {
            Id = "tl-passthrough",
            Width = width,
            Height = height,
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
                            MediaRef = "m-pass",
                            MediaType = ClipType.video,
                            StartFrame = 0,
                            DurationFrames = 30,
                        },
                    ],
                },
            ],
        };

        return (timeline, source, resolver);
    }

    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "TemnoWindows.sln")))
                return dir.FullName;
            dir = dir.Parent;
        }
        throw new DirectoryNotFoundException("Could not locate TemnoWindows.sln");
    }

    private sealed class StaticRgbaFrameSource(int width, int height, byte[] pixels) : IFrameSource
    {
        public Task<VideoFrame> GetFrameAsync(string mediaPath, double timeSeconds, CancellationToken cancellationToken = default)
            => Task.FromResult(new VideoFrame(width, height, (byte[])pixels.Clone(), "rgba"));
    }
}
