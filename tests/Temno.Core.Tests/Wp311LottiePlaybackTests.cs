using System.Diagnostics;
using System.IO.Compression;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Temno.Core.Export;
using Temno.Core.IO;
using Temno.Core.Lottie;
using Temno.Core.Models;
using Temno.Core.Session;
using Temno.Mcp;
using Temno.Media;
using Temno.Media.Cache;
using Temno.Media.Compositing;
using Temno.Media.Effects;
using Temno.Media.Export;
using Temno.Media.Hardware;
using Temno.Media.Lottie;
using Temno.Media.Playback;
using Xunit;

namespace Temno.Core.Tests;

/// <summary>
/// WP-311 acceptance tests: ThorVG Lottie playback, timing across 24/30/60 fps timelines + hold-last-frame,
/// preview/export frame identity, 200% sharp vector scaling, D-3 font resolution &amp; missing-font honesty,
/// D-4 slots extraction, .lottie archives, thumbnails, MCP inspect_media, and 1080p60 render budget.
/// </summary>
[Collection("EnvRegistry")]
public sealed class Wp311LottiePlaybackTests : IDisposable
{
    private readonly string _tempDir;

    public Wp311LottiePlaybackTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "temno-wp311-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        ProjectHub.ActiveSession = null;
        try { Directory.Delete(_tempDir, recursive: true); } catch { }
    }

    private static string? FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "TemnoWindows.sln")))
                return dir.FullName;
            dir = dir.Parent;
        }
        return null;
    }

    [Fact]
    public void Timing_30fpsAnimation_On24And60FpsTimelines_MatchesNaturalLengthAndHoldsLastFrame()
    {
        // 30 fps animation, ip=0, op=60 -> 60 frames = 2.000 seconds.
        const double lottieFps = 30.0;
        const double ip = 0.0;
        const double op = 60.0;
        const double lastVisible = 59.0;

        // 24 fps timeline: 2.000 s is exactly 48 frames [0..47]; frame 48 is at 2.000 s (holds 59).
        var clip24 = new Clip
        {
            Id = "c24", MediaRef = "m", MediaType = ClipType.lottie, SourceClipType = ClipType.lottie,
            StartFrame = 0, DurationFrames = 96, Speed = 1.0,
        };
        var rate24 = new FrameRate(24);
        Assert.Equal(0.0, LottieTiming.SourceSecondsToFrame(TimelineFrameResolver.SourceSecondsAt(clip24, 0, rate24), lottieFps, ip, op), 4);
        Assert.Equal(30.0, LottieTiming.SourceSecondsToFrame(TimelineFrameResolver.SourceSecondsAt(clip24, 24, rate24), lottieFps, ip, op), 4);
        Assert.Equal(58.75, LottieTiming.SourceSecondsToFrame(TimelineFrameResolver.SourceSecondsAt(clip24, 47, rate24), lottieFps, ip, op), 4);
        Assert.Equal(lastVisible, LottieTiming.SourceSecondsToFrame(TimelineFrameResolver.SourceSecondsAt(clip24, 48, rate24), lottieFps, ip, op), 4);
        Assert.Equal(lastVisible, LottieTiming.SourceSecondsToFrame(TimelineFrameResolver.SourceSecondsAt(clip24, 95, rate24), lottieFps, ip, op), 4);

        // 60 fps timeline: 2.000 s is exactly 120 frames [0..119]; frame 118 is 59.0, 120..240 hold 59.0.
        var clip60 = new Clip
        {
            Id = "c60", MediaRef = "m", MediaType = ClipType.lottie, SourceClipType = ClipType.lottie,
            StartFrame = 0, DurationFrames = 240, Speed = 1.0,
        };
        var rate60 = new FrameRate(60);
        Assert.Equal(0.0, LottieTiming.SourceSecondsToFrame(TimelineFrameResolver.SourceSecondsAt(clip60, 0, rate60), lottieFps, ip, op), 4);
        Assert.Equal(30.0, LottieTiming.SourceSecondsToFrame(TimelineFrameResolver.SourceSecondsAt(clip60, 60, rate60), lottieFps, ip, op), 4);
        Assert.Equal(58.5, LottieTiming.SourceSecondsToFrame(TimelineFrameResolver.SourceSecondsAt(clip60, 117, rate60), lottieFps, ip, op), 4);
        Assert.Equal(lastVisible, LottieTiming.SourceSecondsToFrame(TimelineFrameResolver.SourceSecondsAt(clip60, 118, rate60), lottieFps, ip, op), 4);
        Assert.Equal(lastVisible, LottieTiming.SourceSecondsToFrame(TimelineFrameResolver.SourceSecondsAt(clip60, 120, rate60), lottieFps, ip, op), 4);
        Assert.Equal(lastVisible, LottieTiming.SourceSecondsToFrame(TimelineFrameResolver.SourceSecondsAt(clip60, 239, rate60), lottieFps, ip, op), 4);

        // Trim + 2x speed: TrimStartFrame=15 at 30fps (0.5 s) + 15 timeline frames * 2x speed (+1.0 s) = 1.5 s -> Lottie frame 45.
        var trimmed = new Clip
        {
            Id = "ct", MediaRef = "m", MediaType = ClipType.lottie, SourceClipType = ClipType.lottie,
            StartFrame = 10, TrimStartFrame = 15, DurationFrames = 60, Speed = 2.0,
        };
        var sec = TimelineFrameResolver.SourceSecondsAt(trimmed, 25, new FrameRate(30));
        Assert.Equal(45.0, LottieTiming.SourceSecondsToFrame(sec, lottieFps, ip, op), 4);
    }

    [Fact]
    public async Task HoldLastFrame_RenderedThroughTimeline_IsByteIdenticalBeyondEnd()
    {
        var lottiePath = WriteSlidingBoxLottie("slide.json", width: 256, height: 128, fps: 30, frames: 30);
        var (timeline, resolver) = BuildSingleLottieTimeline(lottiePath, timelineFps: 60, width: 256, height: 128, durationFrames: 120);

        using var renderer = new TimelineFrameRenderer(new DummyFrameSource(), resolver, new CpuCompositor());
        using var fStart = await renderer.RenderAsync(timeline, 0, 256, 128);
        using var fMid = await renderer.RenderAsync(timeline, 30, 256, 128);
        using var fLast = await renderer.RenderAsync(timeline, 58, 256, 128); // 58/60 s * 30 fps = frame 29 (last visible)
        using var fHold1 = await renderer.RenderAsync(timeline, 60, 256, 128);
        using var fHold2 = await renderer.RenderAsync(timeline, 115, 256, 128);

        Assert.NotNull(fStart);
        Assert.NotNull(fMid);
        Assert.NotNull(fLast);
        Assert.NotNull(fHold1);
        Assert.NotNull(fHold2);

        // Box moves across the animation so start != mid != last.
        Assert.NotEqual(fStart!.Data, fMid!.Data);
        Assert.NotEqual(fMid.Data, fLast!.Data);

        // Past the 1.0 s animation on a 2.0 s clip, every held frame is byte-identical to the last visible frame.
        Assert.Equal(fLast.Data, fHold1!.Data);
        Assert.Equal(fLast.Data, fHold2!.Data);
    }

    [Fact]
    public async Task PreviewAndExport_ProduceIdenticalLottieFrames()
    {
        var lottiePath = WriteSlidingBoxLottie("parity.json", width: 640, height: 360, fps: 30, frames: 60);
        var (timeline, resolver) = BuildSingleLottieTimeline(lottiePath, timelineFps: 30, width: 640, height: 360, durationFrames: 60);

        // Full-res preview provider (MaxDimension = null) vs export TimelineFrameRenderer path (same default compositor).
        using var preview = new PreviewFrameProvider(
            new DummyFrameSource(), resolver, timelineLookup: null,
            acceleration: HardwareAccelerationMode.PreferHardware, maxDimension: null);
        using var exportRenderer = new TimelineFrameRenderer(new DummyFrameSource(), resolver);

        foreach (var f in new[] { 0, 15, 30, 59 })
        {
            using var previewFrame = await preview.GetCompositedFrameAsync(timeline, f);
            using var exportFrame = await exportRenderer.RenderAsync(timeline, f, 640, 360);
            Assert.NotNull(previewFrame);
            Assert.NotNull(exportFrame);
            Assert.Equal(exportFrame!.Width, previewFrame!.Width);
            Assert.Equal(exportFrame.Height, previewFrame.Height);
            Assert.Equal(exportFrame.Data, previewFrame.Data);
        }
    }

    [Fact]
    public async Task ScaledTo200Percent_RendersNativelySharpVectorsWithoutBilinearBlur()
    {
        // A 400x200 lower-third Lottie with a sharp vertical white bar at x=200 (center) placed on an 800x400 timeline at 200% scale.
        var lottiePath = WriteSharpEdgeLottie("sharp.json", width: 400, height: 200);
        var (timeline, resolver) = BuildSingleLottieTimeline(
            lottiePath, timelineFps: 30, width: 800, height: 400, durationFrames: 30,
            transform: new Transform { CenterX = 0.5, CenterY = 0.5, Width = 2.0, Height = 2.0 });

        // Confirm placement math requests 2x vector rasterization (1600x800).
        var renderSize = LottieTiming.RenderSizeForPlacement(
            400, 200, new Transform { CenterX = 0.5, CenterY = 0.5, Width = 2.0, Height = 2.0 }, 800, 400);
        Assert.Equal((1600, 800), renderSize);

        using var renderer = new TimelineFrameRenderer(new DummyFrameSource(), resolver, new CpuCompositor());
        using var frame = await renderer.RenderAsync(timeline, 0, 800, 400);
        Assert.NotNull(frame);

        // Measure the sharpest horizontal red-channel step along mid-row y=200.
        // A natively rasterized edge transitions from 0 to 255 in 1 pixel (gradient >= 220);
        // a 2x-bilinearly-upscaled 400px bitmap would smear across 2+ pixels (max step <= 130).
        var maxStep = 0;
        var row = 200 * frame!.Width * 4;
        for (var x = 1; x < frame.Width; x++)
        {
            var prev = frame.Data[row + (x - 1) * 4];
            var curr = frame.Data[row + x * 4];
            var step = Math.Abs(curr - prev);
            if (step > maxStep) maxStep = step;
        }
        Assert.True(maxStep >= 220, $"Expected sharp vector edge at 200% scale (step >= 220), got {maxStep}.");
    }

    [Fact]
    public void Fonts_EmbeddedGlyphsAndInstalledResolve_MissingIsReportedAndNeverSwappedSilently()
    {
        // 1. Embedded glyph font renders even though its name is not installed on Windows.
        var embeddedPath = WriteEmbeddedGlyphLottie("embedded.json");
        var embeddedMeta = ThorVgLottieEngine.Shared.Inspect(embeddedPath);
        Assert.Empty(embeddedMeta.MissingFonts);
        Assert.Contains(embeddedMeta.Fonts, f => f.HasEmbeddedGlyphs && !f.IsMissing);
        using (var embFrame = ThorVgLottieEngine.Shared.RenderFrame(embeddedPath, 0, 256, 128))
        {
            Assert.True(CountOpaquePixels(embFrame) > 500, "Embedded glyph Lottie should draw visible pixels.");
        }

        // 2. Installed Windows font (Segoe UI Bold) resolves cleanly without being marked missing.
        var installedPath = WriteSystemFontLottie("installed.json", "SegoeUI-Bold", "Segoe UI", "Bold", "HELLO");
        var installedMeta = ThorVgLottieEngine.Shared.Inspect(installedPath);
        Assert.Empty(installedMeta.MissingFonts);
        Assert.Contains(installedMeta.Fonts, f => !f.IsMissing && !string.IsNullOrEmpty(f.ResolvedPath));
        using (var sysFrame = ThorVgLottieEngine.Shared.RenderFrame(installedPath, 0, 256, 128))
        {
            Assert.True(CountOpaquePixels(sysFrame) > 300, "Installed system font should render visible glyphs.");
        }

        // 3. Missing font is reported in MissingFonts AND NEVER silently swapped to SegoeUI-Bold even though
        //    SegoeUI-Bold was just registered in the exact same ThorVgLottieEngine instance!
        var missingPath = WriteSystemFontLottie("missing.json", "NonExistentTemnoFontXYZ", "NonExistentTemnoFontXYZ", "Regular", "SECRET");
        var missingMeta = ThorVgLottieEngine.Shared.Inspect(missingPath);
        Assert.NotEmpty(missingMeta.MissingFonts);
        Assert.Contains(missingMeta.MissingFonts, m => m.Contains("NonExistentTemnoFontXYZ", StringComparison.OrdinalIgnoreCase));
        using (var missFrame = ThorVgLottieEngine.Shared.RenderFrame(missingPath, 0, 256, 128))
        {
            Assert.Equal(0, CountNonZeroAlphaPixels(missFrame));
        }
    }

    [Fact]
    public void MissingFontStyle_DoesNotBlankInstalledSiblingStyleInSameFamily()
    {
        // T1 P1 regression test: Segoe UI Regular (fName="Segoe UI") is installed while a sibling
        // style ("SegoeUI-NonExistentStyle", fFamily="Segoe UI") is missing. The sanitizer must blank
        // only the missing style and keep the installed sibling text layer rendering cleanly.
        var json = """
        {
          "v":"5.9.6","fr":30,"ip":0,"op":30,"w":400,"h":200,"nm":"sibling_fonts","ddd":0,"assets":[],
          "fonts":{"list":[
            {"fName":"Segoe UI","fFamily":"Segoe UI","fStyle":"Regular","ascent":75},
            {"fName":"SegoeUI-NonExistentStyle","fFamily":"Segoe UI","fStyle":"UltraFake","ascent":75}
          ]},
          "layers":[
            {
              "ddd":0,"ind":1,"ty":5,"nm":"InstalledRegular","sr":1,"ao":0,"ip":0,"op":30,"st":0,"bm":0,
              "ks":{"o":{"a":0,"k":100},"r":{"a":0,"k":0},"p":{"a":0,"k":[200,80,0]},"a":{"a":0,"k":[0,0,0]},"s":{"a":0,"k":[100,100,100]}},
              "t":{"d":{"k":[{"s":{"s":56,"f":"Segoe UI","t":"VISIBLE","j":2,"tr":0,"lh":64,"ls":0,"fc":[1,1,1]},"t":0}]},"p":{},"m":{"g":1,"a":{"a":0,"k":[0,0]}},"a":[]}
            },
            {
              "ddd":0,"ind":2,"ty":5,"nm":"MissingSibling","sr":1,"ao":0,"ip":0,"op":30,"st":0,"bm":0,
              "ks":{"o":{"a":0,"k":100},"r":{"a":0,"k":0},"p":{"a":0,"k":[200,160,0]},"a":{"a":0,"k":[0,0,0]},"s":{"a":0,"k":[100,100,100]}},
              "t":{"d":{"k":[{"s":{"s":56,"f":"SegoeUI-NonExistentStyle","t":"HIDDEN","j":2,"tr":0,"lh":64,"ls":0,"fc":[1,1,1]},"t":0}]},"p":{},"m":{"g":1,"a":{"a":0,"k":[0,0]}},"a":[]}
            }
          ]
        }
        """;
        var path = Path.Combine(_tempDir, "sibling_fonts.json");
        File.WriteAllText(path, json, Encoding.UTF8);

        var meta = ThorVgLottieEngine.Shared.Inspect(path);
        Assert.Single(meta.MissingFonts);
        Assert.Contains("UltraFake", meta.MissingFonts[0], StringComparison.OrdinalIgnoreCase);

        using var frame = ThorVgLottieEngine.Shared.RenderFrame(path, 0.0, 400, 200);
        var topHalfOpaque = 0;
        var bottomHalfOpaque = 0;
        for (var y = 0; y < 200; y++)
        {
            for (var x = 0; x < 400; x++)
            {
                if (frame.Data[(y * 400 + x) * 4 + 3] > 200)
                {
                    if (y < 105) topHalfOpaque++;
                    else if (y > 110) bottomHalfOpaque++;
                }
            }
        }
        Assert.True(topHalfOpaque > 300, $"Installed sibling style should still draw pixels (got {topHalfOpaque}).");
        Assert.Equal(0, bottomHalfOpaque);
    }

    [Fact]
    public void DotLottieArchive_AndSlotsExtraction_ParseAndRender()
    {
        var json = BuildLowerThirdWithSlotsJson();
        var dotLottiePath = Path.Combine(_tempDir, "lower_third.lottie");
        using (var archive = ZipFile.Open(dotLottiePath, ZipArchiveMode.Create))
        {
            var manifestEntry = archive.CreateEntry("manifest.json");
            using (var w = new StreamWriter(manifestEntry.Open(), Encoding.UTF8))
                w.Write("""{"version":"1.0","animations":[{"id":"lt_main"}]}""");

            var animEntry = archive.CreateEntry("animations/lt_main.json");
            using (var w = new StreamWriter(animEntry.Open(), Encoding.UTF8))
                w.Write(json);
        }

        Assert.True(LottieArchiveReader.LooksLikeLottie(dotLottiePath));
        var meta = ThorVgLottieEngine.Shared.Inspect(dotLottiePath);
        Assert.True(meta.IsDotLottie);
        Assert.Equal(1920, meta.Width);
        Assert.Equal(1080, meta.Height);
        Assert.Equal(30, meta.Fps);
        Assert.Equal(90, meta.FrameCount);

        // D-4 slots extracted (accent_color + headline_text)
        Assert.Contains(meta.Slots, s => s.Id == "accent_color" && s.Kind == LottieSlotKind.Color && s.DisplayValue == "#6366F2");
        Assert.Contains(meta.Slots, s => s.Id == "headline_text" && s.Kind == LottieSlotKind.Text && s.DisplayValue == "ALEX RIVERA");
        Assert.Contains(meta.TextLayers, t => t.LayerName == "Headline" && t.Text == "ALEX RIVERA" && t.SlotId == "headline_text");

        using var frame = ThorVgLottieEngine.Shared.RenderFrame(dotLottiePath, 1.5, 960, 540);
        Assert.True(CountNonZeroAlphaPixels(frame) > 1500, $"Expected > 1500 visible lower-third pixels, got {CountNonZeroAlphaPixels(frame)}");
    }

    [Fact]
    public void DotLottieArchive_WithEmbeddedPngImage_ResolvesAndDrawsPixels()
    {
        // Minimal valid 2x2 solid red PNG (RGB = 255, 0, 0, alpha = 255).
        var redPng = Convert.FromBase64String(
            "iVBORw0KGgoAAAANSUhEUgAAAAIAAAACCAYAAABytg0kAAAAEUlEQVR4nGP4z8DwH4QZYAwAR8oH+WdZbrcAAAAASUVORK5CYII=");

        var json = """
        {
          "v":"5.9.6","fr":30,"ip":0,"op":30,"w":128,"h":128,"nm":"img_zip","ddd":0,
          "assets":[{"id":"img_0","w":2,"h":2,"u":"images/","p":"red.png","e":0}],
          "layers":[{
            "ddd":0,"ind":1,"ty":2,"nm":"RedImg","refId":"img_0","sr":1,"ao":0,"ip":0,"op":30,"st":0,"bm":0,
            "ks":{"o":{"a":0,"k":100},"r":{"a":0,"k":0},"p":{"a":0,"k":[64,64,0]},"a":{"a":0,"k":[1,1,0]},"s":{"a":0,"k":[3200,3200,100]}}
          }]
        }
        """;

        var dotLottiePath = Path.Combine(_tempDir, "embedded_img.lottie");
        using (var archive = ZipFile.Open(dotLottiePath, ZipArchiveMode.Create))
        {
            using (var w = new StreamWriter(archive.CreateEntry("manifest.json").Open(), Encoding.UTF8))
                w.Write("""{"version":"1.0","animations":[{"id":"img_main"}]}""");
            using (var w = new StreamWriter(archive.CreateEntry("animations/img_main.json").Open(), Encoding.UTF8))
                w.Write(json);
            using (var s = archive.CreateEntry("images/red.png").Open())
                s.Write(redPng, 0, redPng.Length);
        }

        using var frame = ThorVgLottieEngine.Shared.RenderFrame(dotLottiePath, 0.0, 128, 128);
        var centerIdx = (64 * 128 + 64) * 4;
        Assert.True(frame.Data[centerIdx] > 200, $"Expected red pixel from embedded PNG, got R={frame.Data[centerIdx]}");
        Assert.True(frame.Data[centerIdx + 3] > 200, $"Expected opaque center pixel, got A={frame.Data[centerIdx + 3]}");
    }

    [Fact]
    public void NonZeroInPoint_AnimatesAcrossRangeAndHoldsLastVisibleFrame()
    {
        // ip=30, op=60 -> 30 frames (1.0 s at 30 fps); box slides left-to-right between frames 30 and 59.
        var json = """
        {
          "v":"5.9.6","fr":30,"ip":30,"op":60,"w":256,"h":128,"nm":"nonzero_ip","ddd":0,"assets":[],
          "layers":[{
            "ddd":0,"ind":1,"ty":4,"nm":"Box","sr":1,"ao":0,"ip":30,"op":60,"st":0,"bm":0,
            "ks":{
              "o":{"a":0,"k":100},"r":{"a":0,"k":0},"a":{"a":0,"k":[0,0,0]},"s":{"a":0,"k":[100,100,100]},
              "p":{"a":1,"k":[
                {"t":30,"s":[32,64,0],"o":{"x":[0.33],"y":[0]},"i":{"x":[0.67],"y":[1]}},
                {"t":59,"s":[224,64,0]}
              ]}
            },
            "shapes":[{
              "ty":"gr","nm":"G","it":[
                {"ty":"rc","d":1,"s":{"a":0,"k":[48,48]},"p":{"a":0,"k":[0,0]},"r":{"a":0,"k":0},"nm":"R"},
                {"ty":"fl","c":{"a":0,"k":[0.95,0.35,0.25,1]},"o":{"a":0,"k":100},"r":1,"bm":0,"nm":"F"},
                {"ty":"tr","p":{"a":0,"k":[0,0]},"a":{"a":0,"k":[0,0]},"s":{"a":0,"k":[100,100]},"r":{"a":0,"k":0},"o":{"a":0,"k":100}}
              ]
            }]
          }]
        }
        """;
        var path = Path.Combine(_tempDir, "nonzero_ip.json");
        File.WriteAllText(path, json, Encoding.UTF8);

        var meta = ThorVgLottieEngine.Shared.Inspect(path);
        Assert.Equal(30, meta.InPoint);
        Assert.Equal(60, meta.OutPoint);
        Assert.Equal(30, meta.FrameCount);
        Assert.Equal(1.0, meta.DurationSeconds, 4);

        using var f0 = ThorVgLottieEngine.Shared.RenderFrame(path, 0.0, 256, 128);
        using var fMid = ThorVgLottieEngine.Shared.RenderFrame(path, 0.5, 256, 128);
        using var fLast = ThorVgLottieEngine.Shared.RenderFrame(path, 29.0 / 30.0, 256, 128);
        using var fHold = ThorVgLottieEngine.Shared.RenderFrame(path, 2.5, 256, 128);

        Assert.True(CountOpaquePixels(f0) > 1000, "Frame at source t=0 (ip=30) must draw the box.");
        Assert.NotEqual(f0.Data, fMid.Data);
        Assert.NotEqual(fMid.Data, fLast.Data);
        Assert.Equal(fLast.Data, fHold.Data);
    }

    [Fact]
    public async Task TransitionWithLottieClip_AnimatesAcrossTransitionFrames()
    {
        var lottiePath = WriteSlidingBoxLottie("trans.json", width: 256, height: 128, fps: 30, frames: 60);
        var manifest = new MediaManifest
        {
            Entries =
            [
                new MediaManifestEntry
                {
                    Id = "lottie-t",
                    Name = "trans.json",
                    Type = ClipType.lottie,
                    Source = MediaSource.External(lottiePath),
                    SourceWidth = 256,
                    SourceHeight = 128,
                    SourceFps = 30,
                    Duration = 2.0,
                },
            ],
        };
        var resolver = new MediaResolver(() => manifest, () => _tempDir);
        var timeline = new Timeline
        {
            Fps = 30,
            Width = 256,
            Height = 128,
            Tracks =
            [
                new Track
                {
                    Type = ClipType.video,
                    Clips =
                    [
                        new Clip
                        {
                            Id = "c1", MediaRef = "lottie-t", MediaType = ClipType.lottie, SourceClipType = ClipType.lottie,
                            StartFrame = 0, DurationFrames = 30,
                        },
                        new Clip
                        {
                            Id = "c2", MediaRef = "lottie-t", MediaType = ClipType.lottie, SourceClipType = ClipType.lottie,
                            StartFrame = 30, TrimStartFrame = 30, DurationFrames = 30,
                        },
                    ],
                },
            ],
            Transitions =
            [
                new Transition { Type = TransitionType.CrossDissolve, DurationFrames = 10, ClipIdA = "c1", ClipIdB = "c2" },
            ],
        };

        using var renderer = new TimelineFrameRenderer(new DummyFrameSource(), resolver, new CpuCompositor());
        using var fA = await renderer.RenderAsync(timeline, 26, 256, 128);
        using var fB = await renderer.RenderAsync(timeline, 32, 256, 128);
        Assert.NotNull(fA);
        Assert.NotNull(fB);
        Assert.NotEqual(fA!.Data, fB!.Data);
    }

    [Fact]
    public async Task TransitionWithLottieClip_WhenExportExceedsTimelineSize_RendersSharpAtOutputSize()
    {
        // T1 P1 regression test: 400x200 timeline exported at 1600x800 (4x output size) during a
        // cross-dissolve transition must rasterize the Lottie at outputWidth x outputHeight, not timeline.Width x Height.
        var lottiePath = WriteSharpEdgeLottie("trans_sharp.json", width: 400, height: 200);
        var manifest = new MediaManifest
        {
            Entries =
            [
                new MediaManifestEntry
                {
                    Id = "lottie-ts",
                    Name = "trans_sharp.json",
                    Type = ClipType.lottie,
                    Source = MediaSource.External(lottiePath),
                    SourceWidth = 400,
                    SourceHeight = 200,
                    SourceFps = 30,
                    Duration = 1.0,
                },
            ],
        };
        var resolver = new MediaResolver(() => manifest, () => _tempDir);
        var timeline = new Timeline
        {
            Fps = 30,
            Width = 400,
            Height = 200,
            Tracks =
            [
                new Track
                {
                    Type = ClipType.video,
                    Clips =
                    [
                        new Clip
                        {
                            Id = "c1", MediaRef = "lottie-ts", MediaType = ClipType.lottie, SourceClipType = ClipType.lottie,
                            StartFrame = 0, DurationFrames = 30,
                        },
                        new Clip
                        {
                            Id = "c2", MediaRef = "lottie-ts", MediaType = ClipType.lottie, SourceClipType = ClipType.lottie,
                            StartFrame = 30, DurationFrames = 30,
                        },
                    ],
                },
            ],
            Transitions =
            [
                new Transition { Type = TransitionType.CrossDissolve, DurationFrames = 10, ClipIdA = "c1", ClipIdB = "c2" },
            ],
        };

        using var renderer = new TimelineFrameRenderer(new DummyFrameSource(), resolver, new CpuCompositor());
        using var frame = await renderer.RenderAsync(timeline, 30, 1600, 800);
        Assert.NotNull(frame);

        var maxStep = 0;
        var row = 400 * frame!.Width * 4;
        for (var x = 1; x < frame.Width; x++)
        {
            var step = Math.Abs(frame.Data[row + x * 4] - frame.Data[row + (x - 1) * 4]);
            if (step > maxStep) maxStep = step;
        }
        Assert.True(maxStep >= 220, $"Expected sharp 4x vector edge inside transition (step >= 220), got {maxStep}.");
    }

    [Fact]
    public async Task ThumbnailCache_AndInspectMedia_ProduceRealLottieImagesAndMetadata()
    {
        var lottiePath = Path.Combine(_tempDir, "lt.json");
        File.WriteAllText(lottiePath, BuildLowerThirdWithSlotsJson(), Encoding.UTF8);

        // 1. ThumbnailCache renders Lottie via ThorVG directly to JPEG.
        var cacheDir = Path.Combine(_tempDir, "cache");
        var thumbCache = new ThumbnailCache(new MediaCachePaths(cacheDir));
        var thumbPath = await thumbCache.GetOrCreateAsync(lottiePath, 1.5, 160);
        Assert.True(File.Exists(thumbPath));
        var thumbBytes = await File.ReadAllBytesAsync(thumbPath);
        Assert.True(thumbBytes.Length > 500);
        // JPEG SOI marker FF D8
        Assert.Equal(0xFF, thumbBytes[0]);
        Assert.Equal(0xD8, thumbBytes[1]);

        // 2. MCP import_media + inspect_media returns sampled Lottie PNGs + metadata/slots/missingFonts.
        var projDir = Path.Combine(_tempDir, "proj.temno");
        var session = ProjectSession.CreateNew("WP311 Test");
        session.Save(projDir);
        ProjectHub.ActiveSession = session;
        var importRes = ToolExecutor.ImportMediaFile(session, lottiePath, referenceInPlace: false);
        Assert.False(importRes.IsError, importRes.Content.FirstOrDefault()?.Text);
        var imported = session.Manifest.Entries.Single(e => e.Type == ClipType.lottie);
        Assert.Equal(1920, imported.SourceWidth);
        Assert.Equal(1080, imported.SourceHeight);
        Assert.Equal(30, imported.SourceFps);

        var result = ToolExecutor.Execute(
            "inspect_media",
            new JsonObject { ["mediaRef"] = imported.Id, ["maxFrames"] = 3 });
        Assert.False(result.IsError);
        var imageBlocks = result.Content.Where(c => c.Type == "image").ToList();
        Assert.Equal(3, imageBlocks.Count);
        foreach (var img in imageBlocks)
        {
            Assert.Equal("image/png", img.MimeType);
            Assert.False(string.IsNullOrEmpty(img.Data));
            var raw = Convert.FromBase64String(img.Data!);
            // PNG signature 89 50 4E 47
            Assert.Equal(0x89, raw[0]);
            Assert.Equal(0x50, raw[1]);
        }

        var metaJson = JsonDocument.Parse(result.Content[0].Text!).RootElement;
        Assert.Equal(30, metaJson.GetProperty("framerate").GetDouble());
        Assert.Equal(90, metaJson.GetProperty("frameCount").GetInt32());
        Assert.Equal(3, metaJson.GetProperty("sampledFrameIndices").GetArrayLength());
        Assert.True(metaJson.GetProperty("slots").GetArrayLength() >= 2);
        Assert.Contains("composited over gray", metaJson.GetProperty("note").GetString(), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void TwelveFixtures_ParseAndRenderNonBlank_AndFullFrame1080p60ClearsBudget()
    {
        // Note: pixel-by-pixel lottie-web MAE/PSNR comparison across all 36 sampled frames is recorded
        // in docs/verification/wp-311/D1-BENCHMARK.md and d1-bench-results.json. This test verifies
        // every fixture parses and renders non-blank through ThorVgLottieEngine and clears the 1080p60 budget.
        var repoRoot = FindRepoRoot();
        Assert.NotNull(repoRoot);
        var verifyDir = Path.Combine(repoRoot!, "docs", "verification", "wp-311");
        var fixturesDir = Path.Combine(verifyDir, "fixtures");
        if (!Directory.Exists(fixturesDir))
            return; // Fixtures live in docs/ (not exported to public repo).

        var fixtureFiles = Directory.GetFiles(fixturesDir, "*.json")
            .Where(f => !Path.GetFileName(f).StartsWith("13-", StringComparison.Ordinal))
            .OrderBy(f => f, StringComparer.Ordinal)
            .ToList();
        Assert.True(fixtureFiles.Count >= 12, $"Expected >= 12 fixtures, found {fixtureFiles.Count}");

        foreach (var file in fixtureFiles)
        {
            var meta = ThorVgLottieEngine.Shared.Inspect(file);
            Assert.True(meta.Width > 0 && meta.Height > 0 && meta.FrameCount > 0);
            var midSec = (meta.FrameCount / 2) / meta.Fps;
            using var rendered = ThorVgLottieEngine.Shared.RenderFrame(file, midSec, meta.Width, meta.Height);
            Assert.True(CountNonZeroAlphaPixels(rendered) > 0, $"Fixture {Path.GetFileName(file)} rendered blank at mid frame.");
        }

        // Full-frame 1080p60 stress playback budget (< 16.67 ms per frame median).
        var stressPath = Path.Combine(fixturesDir, "13-perf-1080p60-stress.json");
        Assert.True(File.Exists(stressPath));

        // Warm up session
        for (var i = 0; i < 5; i++)
        {
            using var warm = ThorVgLottieEngine.Shared.RenderFrame(stressPath, i / 60.0, 1920, 1080);
        }

        var times = new double[60];
        var sw = new Stopwatch();
        for (var i = 0; i < 60; i++)
        {
            sw.Restart();
            using var frame = ThorVgLottieEngine.Shared.RenderFrame(stressPath, i / 60.0, 1920, 1080);
            sw.Stop();
            times[i] = sw.Elapsed.TotalMilliseconds;
        }
        Array.Sort(times);
        var medianMs = times[times.Length / 2];
        var p95Ms = times[(int)(times.Length * 0.95)];
        Assert.True(medianMs < 16.67, $"1080p60 full-frame Lottie median {medianMs:F2} ms (p95 {p95Ms:F2} ms) exceeded 16.67 ms frame budget.");
    }

    private string WriteSlidingBoxLottie(string name, int width, int height, int fps, int frames)
    {
        var json = $$$"""
        {
          "v":"5.9.6","fr":{{{fps}}},"ip":0,"op":{{{frames}}},"w":{{{width}}},"h":{{{height}}},"nm":"slide","ddd":0,"assets":[],
          "layers":[{
            "ddd":0,"ind":1,"ty":4,"nm":"Box","sr":1,"ao":0,"ip":0,"op":{{{frames}}},"st":0,"bm":0,
            "ks":{
              "o":{"a":0,"k":100},"r":{"a":0,"k":0},"a":{"a":0,"k":[0,0,0]},"s":{"a":0,"k":[100,100,100]},
              "p":{"a":1,"k":[
                {"t":0,"s":[32,{{{height / 2}}},0],"o":{"x":[0.33],"y":[0]},"i":{"x":[0.67],"y":[1]}},
                {"t":{{{frames - 1}}},"s":[{{{width - 32}}},{{{height / 2}}},0]}
              ]}
            },
            "shapes":[{
              "ty":"gr","nm":"G","it":[
                {"ty":"rc","d":1,"s":{"a":0,"k":[48,48]},"p":{"a":0,"k":[0,0]},"r":{"a":0,"k":0},"nm":"R"},
                {"ty":"fl","c":{"a":0,"k":[0.95,0.35,0.25,1]},"o":{"a":0,"k":100},"r":1,"bm":0,"nm":"F"},
                {"ty":"tr","p":{"a":0,"k":[0,0]},"a":{"a":0,"k":[0,0]},"s":{"a":0,"k":[100,100]},"r":{"a":0,"k":0},"o":{"a":0,"k":100}}
              ]
            }]
          }]
        }
        """;
        var path = Path.Combine(_tempDir, name);
        File.WriteAllText(path, json, Encoding.UTF8);
        return path;
    }

    private string WriteSharpEdgeLottie(string name, int width, int height)
    {
        var json = $$$"""
        {
          "v":"5.9.6","fr":30,"ip":0,"op":30,"w":{{{width}}},"h":{{{height}}},"nm":"sharp","ddd":0,"assets":[],
          "layers":[{
            "ddd":0,"ind":1,"ty":4,"nm":"WhiteBar","sr":1,"ao":0,"ip":0,"op":30,"st":0,"bm":0,
            "ks":{"o":{"a":0,"k":100},"r":{"a":0,"k":0},"p":{"a":0,"k":[{{{width / 2}}},{{{height / 2}}},0]},"a":{"a":0,"k":[0,0,0]},"s":{"a":0,"k":[100,100,100]}},
            "shapes":[{
              "ty":"gr","nm":"G","it":[
                {"ty":"rc","d":1,"s":{"a":0,"k":[100,120]},"p":{"a":0,"k":[0,0]},"r":{"a":0,"k":0},"nm":"R"},
                {"ty":"fl","c":{"a":0,"k":[1,1,1,1]},"o":{"a":0,"k":100},"r":1,"bm":0,"nm":"F"},
                {"ty":"tr","p":{"a":0,"k":[0,0]},"a":{"a":0,"k":[0,0]},"s":{"a":0,"k":[100,100]},"r":{"a":0,"k":0},"o":{"a":0,"k":100}}
              ]
            }]
          }]
        }
        """;
        var path = Path.Combine(_tempDir, name);
        File.WriteAllText(path, json, Encoding.UTF8);
        return path;
    }

    private string WriteEmbeddedGlyphLottie(string name)
    {
        var json = """
        {
          "v":"5.9.6","fr":30,"ip":0,"op":30,"w":256,"h":128,"nm":"emb","ddd":0,"assets":[],
          "fonts":{"list":[{"fName":"CustomEmbedded-Regular","fFamily":"CustomEmbedded","fStyle":"Regular","ascent":75}]},
          "chars":[{
            "ch":"A","style":"Regular","fFamily":"CustomEmbedded","size":100,"w":70,
            "data":{"shapes":[{"ty":"gr","nm":"G","it":[{"ty":"sh","d":1,"nm":"P","ks":{"a":0,"k":{"c":true,"v":[[5,-75],[65,-75],[65,0],[5,0]],"i":[[0,0],[0,0],[0,0],[0,0]],"o":[[0,0],[0,0],[0,0],[0,0]]}}}]}]}
          }],
          "layers":[{
            "ddd":0,"ind":1,"ty":5,"nm":"EmbText","sr":1,"ao":0,"ip":0,"op":30,"st":0,"bm":0,
            "ks":{"o":{"a":0,"k":100},"r":{"a":0,"k":0},"p":{"a":0,"k":[128,96,0]},"a":{"a":0,"k":[0,0,0]},"s":{"a":0,"k":[100,100,100]}},
            "t":{"d":{"k":[{"s":{"s":80,"f":"CustomEmbedded-Regular","t":"AAA","j":2,"tr":20,"lh":90,"ls":0,"fc":[1,1,1]},"t":0}]},"p":{},"m":{"g":1,"a":{"a":0,"k":[0,0]}},"a":[]}
          }]
        }
        """;
        var path = Path.Combine(_tempDir, name);
        File.WriteAllText(path, json, Encoding.UTF8);
        return path;
    }

    private string WriteSystemFontLottie(string name, string fName, string fFamily, string fStyle, string text)
    {
        var json = $$$"""
        {
          "v":"5.9.6","fr":30,"ip":0,"op":30,"w":256,"h":128,"nm":"sys","ddd":0,"assets":[],
          "fonts":{"list":[{"fName":"{{{fName}}}","fFamily":"{{{fFamily}}}","fStyle":"{{{fStyle}}}","ascent":75}]},
          "layers":[{
            "ddd":0,"ind":1,"ty":5,"nm":"SysText","sr":1,"ao":0,"ip":0,"op":30,"st":0,"bm":0,
            "ks":{"o":{"a":0,"k":100},"r":{"a":0,"k":0},"p":{"a":0,"k":[128,86,0]},"a":{"a":0,"k":[0,0,0]},"s":{"a":0,"k":[100,100,100]}},
            "t":{"d":{"k":[{"s":{"s":52,"f":"{{{fName}}}","t":"{{{text}}}","j":2,"tr":0,"lh":62,"ls":0,"fc":[1,1,1]},"t":0}]},"p":{},"m":{"g":1,"a":{"a":0,"k":[0,0]}},"a":[]}
          }]
        }
        """;
        var path = Path.Combine(_tempDir, name);
        File.WriteAllText(path, json, Encoding.UTF8);
        return path;
    }

    private static string BuildLowerThirdWithSlotsJson() => """
        {
          "v":"5.9.6","fr":30,"ip":0,"op":90,"w":1920,"h":1080,"nm":"LowerThird","ddd":0,"assets":[],
          "fonts":{"list":[{"fName":"SegoeUI-Bold","fFamily":"Segoe UI","fStyle":"Bold","ascent":75}]},
          "slots":{
            "accent_color":{"p":{"a":0,"k":[0.39,0.40,0.95,1]}},
            "headline_text":{"p":{"k":[{"s":{"s":52,"f":"SegoeUI-Bold","t":"ALEX RIVERA","j":0,"tr":20,"lh":62,"ls":0,"fc":[1,1,1]},"t":0}]}}
          },
          "layers":[
            {
              "ddd":0,"ind":1,"ty":5,"nm":"Headline","sr":1,"ao":0,"ip":0,"op":90,"st":0,"bm":0,
              "ks":{"o":{"a":0,"k":100},"r":{"a":0,"k":0},"p":{"a":0,"k":[200,880,0]},"a":{"a":0,"k":[0,0,0]},"s":{"a":0,"k":[100,100,100]}},
              "t":{"d":{"sid":"headline_text","k":[{"s":{"s":52,"f":"SegoeUI-Bold","t":"ALEX RIVERA","j":0,"tr":20,"lh":62,"ls":0,"fc":[1,1,1]},"t":0}]},"p":{},"m":{"g":1,"a":{"a":0,"k":[0,0]}},"a":[]}
            },
            {
              "ddd":0,"ind":2,"ty":4,"nm":"AccentBar","sr":1,"ao":0,"ip":0,"op":90,"st":0,"bm":0,
              "ks":{"o":{"a":0,"k":100},"r":{"a":0,"k":0},"p":{"a":0,"k":[148,888,0]},"a":{"a":0,"k":[0,0,0]},"s":{"a":0,"k":[100,100,100]}},
              "shapes":[{"ty":"gr","nm":"B","it":[
                {"ty":"rc","d":1,"s":{"a":0,"k":[16,136]},"p":{"a":0,"k":[0,0]},"r":{"a":0,"k":6},"nm":"R"},
                {"ty":"fl","c":{"a":0,"k":[0.39,0.40,0.95,1],"sid":"accent_color"},"o":{"a":0,"k":100},"r":1,"bm":0,"nm":"F"},
                {"ty":"tr","p":{"a":0,"k":[0,0]},"a":{"a":0,"k":[0,0]},"s":{"a":0,"k":[100,100]},"r":{"a":0,"k":0},"o":{"a":0,"k":100}}
              ]}]
            }
          ]
        }
        """;

    private (Timeline Timeline, MediaResolver Resolver) BuildSingleLottieTimeline(
        string lottiePath, int timelineFps, int width, int height, int durationFrames, Transform? transform = null)
    {
        var manifest = new MediaManifest
        {
            Entries =
            [
                new MediaManifestEntry
                {
                    Id = "lottie-1",
                    Name = Path.GetFileName(lottiePath),
                    Type = ClipType.lottie,
                    Source = MediaSource.External(lottiePath),
                    SourceWidth = width,
                    SourceHeight = height,
                    SourceFps = 30,
                    Duration = 2.0,
                },
            ],
        };
        var resolver = new MediaResolver(() => manifest, () => _tempDir);
        var timeline = new Timeline
        {
            Fps = timelineFps,
            Width = width,
            Height = height,
            Tracks =
            [
                new Track
                {
                    Type = ClipType.video,
                    Clips =
                    [
                        new Clip
                        {
                            Id = "clip-1",
                            MediaRef = "lottie-1",
                            MediaType = ClipType.lottie,
                            SourceClipType = ClipType.lottie,
                            StartFrame = 0,
                            DurationFrames = durationFrames,
                            Transform = transform ?? new Transform { CenterX = 0.5, CenterY = 0.5, Width = 1.0, Height = 1.0 },
                        },
                    ],
                },
            ],
        };
        return (timeline, resolver);
    }

    private static int CountNonZeroAlphaPixels(VideoFrame frame)
    {
        var count = 0;
        for (var i = 3; i < frame.Data.Length; i += 4)
            if (frame.Data[i] > 0) count++;
        return count;
    }

    private static int CountOpaquePixels(VideoFrame frame)
    {
        var count = 0;
        for (var i = 3; i < frame.Data.Length; i += 4)
            if (frame.Data[i] > 200) count++;
        return count;
    }

    private sealed class DummyFrameSource : IFrameSource
    {
        public Task<VideoFrame> GetFrameAsync(string mediaPath, double sourceSeconds, CancellationToken cancellationToken = default)
            => Task.FromResult(new VideoFrame(1, 1, [0, 0, 0, 255], "rgba"));
    }
}
