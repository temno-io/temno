using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;
using Temno.Core.IO;
using Temno.Core.Models;
using Temno.Core.Session;
using Temno.Mcp;
using Temno.Media;
using Temno.Media.Compositing;
using Temno.Media.Export;
using Temno.Media.Hardware;
using Temno.Media.Playback;
using Xunit;
using Xunit.Abstractions;

namespace Temno.Core.Tests;

[Collection("EnvRegistry")]
public sealed class ExportQualityTests : IDisposable
{
    private readonly ITestOutputHelper _output;
    private readonly string _root = FfmpegFixture.CreateTempDirectory();
    private readonly List<string> _createdPresetIds = [];

    public ExportQualityTests(ITestOutputHelper output)
    {
        _output = output;
        UserPreferences.SetPathForTests(Path.Combine(_root, "prefs.json"));
    }

    public void Dispose()
    {
        foreach (var id in _createdPresetIds)
            PresetStore.Shared.RemoveExportPreset(id);
        ProjectHub.ActiveSession = null;
        UserPreferences.SetPathForTests(null);
        FfmpegFixture.DeleteTempDirectory(_root);
    }

    [Theory]
    [InlineData("libx264", VideoCodec.H264, ExportQuality.Standard, "-preset medium", "-crf 23", "-maxrate 18.66M")]
    [InlineData("libx264", VideoCodec.H264, ExportQuality.High, "-preset medium", "-crf 20", "-maxrate 24.88M")]
    [InlineData("libx264", VideoCodec.H264, ExportQuality.Maximum, "-preset medium", "-crf 18", "-maxrate 37.32M")]
    [InlineData("libx265", VideoCodec.H265, ExportQuality.Standard, "-preset medium", "-crf 23", "-maxrate 12.44M")]
    [InlineData("libx265", VideoCodec.H265, ExportQuality.High, "-preset medium", "-crf 20", "-maxrate 16.59M")]
    [InlineData("libx265", VideoCodec.H265, ExportQuality.Maximum, "-preset medium", "-crf 18", "-maxrate 24.88M")]
    [InlineData("h264_nvenc", VideoCodec.H264, ExportQuality.Standard, "-preset p5 -tune hq", "-rc vbr -cq 28 -b:v 0", "-maxrate 18.66M")]
    [InlineData("h264_nvenc", VideoCodec.H264, ExportQuality.High, "-preset p5 -tune hq", "-rc vbr -cq 26 -b:v 0", "-maxrate 24.88M")]
    [InlineData("h264_nvenc", VideoCodec.H264, ExportQuality.Maximum, "-preset p7 -tune hq", "-rc vbr -cq 24 -b:v 0", "-maxrate 37.32M")]
    [InlineData("hevc_nvenc", VideoCodec.H265, ExportQuality.Standard, "-preset p5 -tune hq", "-rc vbr -cq 28 -b:v 0", "-maxrate 12.44M")]
    [InlineData("hevc_nvenc", VideoCodec.H265, ExportQuality.High, "-preset p5 -tune hq", "-rc vbr -cq 25 -b:v 0", "-maxrate 16.59M")]
    [InlineData("hevc_nvenc", VideoCodec.H265, ExportQuality.Maximum, "-preset p7 -tune hq", "-rc vbr -cq 23 -b:v 0", "-maxrate 24.88M")]
    [InlineData("h264_amf", VideoCodec.H264, ExportQuality.Standard, "-quality quality", "-rc cqp -qp_i 28 -qp_p 28", "-profile:v high")]
    [InlineData("h264_amf", VideoCodec.H264, ExportQuality.High, "-quality quality", "-rc cqp -qp_i 26 -qp_p 26", "-profile:v high")]
    [InlineData("h264_amf", VideoCodec.H264, ExportQuality.Maximum, "-quality high_quality", "-rc cqp -qp_i 24 -qp_p 24", "-profile:v high")]
    [InlineData("hevc_amf", VideoCodec.H265, ExportQuality.Standard, "-quality quality", "-rc qvbr -qvbr_quality_level 38", "-maxrate 12.44M")]
    [InlineData("hevc_amf", VideoCodec.H265, ExportQuality.High, "-quality quality", "-rc qvbr -qvbr_quality_level 42", "-maxrate 16.59M")]
    [InlineData("hevc_amf", VideoCodec.H265, ExportQuality.Maximum, "-quality high_quality", "-rc qvbr -qvbr_quality_level 46", "-maxrate 24.88M")]
    [InlineData("h264_qsv", VideoCodec.H264, ExportQuality.Standard, "-preset slow", "-global_quality 26", "-profile:v high")]
    [InlineData("h264_qsv", VideoCodec.H264, ExportQuality.High, "-preset slower", "-global_quality 22", "-profile:v high")]
    [InlineData("h264_qsv", VideoCodec.H264, ExportQuality.Maximum, "-preset veryslow", "-global_quality 19", "-profile:v high")]
    [InlineData("hevc_qsv", VideoCodec.H265, ExportQuality.Standard, "-preset slow", "-global_quality 27", "-tag:v hvc1")]
    [InlineData("hevc_qsv", VideoCodec.H265, ExportQuality.High, "-preset slower", "-global_quality 23", "-tag:v hvc1")]
    [InlineData("hevc_qsv", VideoCodec.H265, ExportQuality.Maximum, "-preset veryslow", "-global_quality 20", "-tag:v hvc1")]
    public void BuildVideoPassArguments_MapsQualityLevelsPerEncoder(
        string encoder, VideoCodec codec, ExportQuality quality,
        string expectedPreset, string expectedRate, string expectedThird)
    {
        var baseMbps = ExportEncodeArguments.DefaultBitrateMbps(1920, 1080, codec);
        var args = ExportEncodeArguments.BuildVideoPassArguments(
            encoder, 1920, 1080, 30, codec, baseMbps, quality,
            explicitBitrate: false, writeFaststart: true, "out.mp4");

        Assert.Contains(expectedPreset, args);
        Assert.Contains(expectedRate, args);
        Assert.Contains(expectedThird, args);
    }

    [Theory]
    [InlineData("libx264", VideoCodec.H264, "-b:v 10M -maxrate 15M -bufsize 20M", "-crf")]
    [InlineData("libx265", VideoCodec.H265, "-b:v 10M -maxrate 15M -bufsize 20M", "-crf")]
    [InlineData("h264_nvenc", VideoCodec.H264, "-rc vbr -b:v 10M -maxrate 15M -bufsize 20M", "-cq")]
    [InlineData("hevc_nvenc", VideoCodec.H265, "-rc vbr -b:v 10M -maxrate 15M -bufsize 20M", "-cq")]
    [InlineData("h264_amf", VideoCodec.H264, "-rc vbr_peak -b:v 10M -maxrate 15M -bufsize 20M", "-qp_i")]
    [InlineData("hevc_amf", VideoCodec.H265, "-rc vbr_peak -b:v 10M -maxrate 15M -bufsize 20M", "-qvbr_quality_level")]
    [InlineData("h264_qsv", VideoCodec.H264, "-b:v 10M -maxrate 15M -bufsize 20M", "-global_quality")]
    [InlineData("libopenh264", VideoCodec.H264, "-b:v 10M", "-crf")]
    public void BuildVideoPassArguments_ExplicitBitrateOverridesQuality(
        string encoder, VideoCodec codec, string expectedRate, string forbiddenToken)
    {
        var argsMax = ExportEncodeArguments.BuildVideoPassArguments(
            encoder, 1920, 1080, 30, codec, 10, ExportQuality.Maximum,
            explicitBitrate: true, writeFaststart: true, "out.mp4");
        var argsStd = ExportEncodeArguments.BuildVideoPassArguments(
            encoder, 1920, 1080, 30, codec, 10, ExportQuality.Standard,
            explicitBitrate: true, writeFaststart: true, "out.mp4");

        Assert.Contains(expectedRate, argsMax);
        Assert.DoesNotContain(forbiddenToken, argsMax);
        Assert.Equal(argsStd, argsMax);
    }

    [Theory]
    [InlineData(ProResProfile.Proxy, 0, "yuv422p10le")]
    [InlineData(ProResProfile.Lt, 1, "yuv422p10le")]
    [InlineData(ProResProfile.Standard, 2, "yuv422p10le")]
    [InlineData(ProResProfile.Hq, 3, "yuv422p10le")]
    [InlineData(ProResProfile.Profile4444, 4, "yuva444p10le")]
    public void BuildVideoPassArguments_ProResUsesProfileAndNeverEmitsBitrate(
        ProResProfile profile, int expectedProfileNumber, string expectedPixFmt)
    {
        var args = ExportEncodeArguments.BuildVideoPassArguments(
            "prores_ks", 1920, 1080, 30, VideoCodec.ProRes, 80, ExportQuality.Maximum,
            explicitBitrate: true, writeFaststart: true, "out.mov", proresProfile: profile);

        Assert.Contains($"-profile:v {expectedProfileNumber}", args);
        Assert.Contains($"-pix_fmt {expectedPixFmt}", args);
        Assert.DoesNotContain("-b:v", args);
        Assert.DoesNotContain("-crf", args);
        Assert.DoesNotContain("  ", args);
    }

    [Theory]
    [InlineData("hevc_nvenc", "p010le")]
    [InlineData("hevc_amf", "p010le")]
    [InlineData("hevc_qsv", "p010le")]
    [InlineData("libx265", "yuv420p10le")]
    public void BuildVideoPassArguments_HdrUsesP010ForEveryHardwareEncoder(string encoder, string expectedPixFmt)
    {
        var args = ExportEncodeArguments.BuildVideoPassArguments(
            encoder, 1920, 1080, 30, VideoCodec.HevcHdr, 12.44, ExportQuality.Standard,
            explicitBitrate: false, writeFaststart: true, "hdr.mov");

        Assert.Contains($"-pix_fmt {expectedPixFmt}", args);
        Assert.Contains($"format={expectedPixFmt}", args);
        Assert.Contains("arib-std-b67", args);
    }

    [Fact]
    public void StoredPreset_WithLegacyMaxRenderQualityTrue_LoadsAsMaximum()
    {
        var dir = Path.Combine(_root, "legacy-presets");
        var presetDir = Path.Combine(dir, "presets");
        Directory.CreateDirectory(presetDir);
        File.WriteAllText(Path.Combine(presetDir, "export-presets.json"), """
            [
              {
                "id": "legacy-1",
                "name": "Legacy Max",
                "codec": "H.264",
                "resolution": "1080p",
                "bitrateMbps": null,
                "maxRenderQuality": true,
                "maxBitDepth": true
              },
              {
                "id": "legacy-2",
                "name": "Explicit Quality Wins A",
                "codec": "H.265",
                "resolution": "4K",
                "quality": "standard",
                "maxRenderQuality": true
              },
              {
                "id": "legacy-3",
                "name": "Explicit Quality Wins B",
                "codec": "H.265",
                "resolution": "4K",
                "maxRenderQuality": true,
                "quality": "high"
              }
            ]
            """);

        var store = new PresetStore(dir);

        var legacy = store.GetExportPreset("Legacy Max");
        Assert.NotNull(legacy);
        Assert.Equal(ExportQuality.Maximum, legacy!.Quality);
        Assert.Equal(VideoCodec.H264, legacy.Codec);
        Assert.Equal(ProResProfile.Hq, legacy.ProResProfile);

        var winA = store.GetExportPreset("Explicit Quality Wins A");
        Assert.Equal(ExportQuality.Standard, winA!.Quality);

        var winB = store.GetExportPreset("Explicit Quality Wins B");
        Assert.Equal(ExportQuality.High, winB!.Quality);
    }

    [Fact]
    public async Task TimelineExporter_SmartRenderBypassed_WhenExplicitBitrateOrNonStandardQualityRequested()
    {
        if (!FfmpegFixture.IsAvailable) return;

        var sourcePath = Path.Combine(_root, "smart-source.mp4");
        var sourceArgs = "-hide_banner -loglevel error -y -f lavfi "
                       + "-i testsrc2=size=320x240:rate=30/1:duration=4 "
                       + "-vf setparams=color_primaries=bt709:color_trc=bt709:colorspace=bt709:range=tv "
                       + $"-c:v libx264 -preset ultrafast -crf 10 -pix_fmt yuv420p -g 30 -keyint_min 30 -sc_threshold 0 -bf 0 \"{sourcePath}\"";
        await FfmpegFixture.RunAsync(sourceArgs);

        var manifest = new MediaManifest
        {
            Entries =
            [
                new MediaManifestEntry
                {
                    Id = "clip1",
                    Type = ClipType.video,
                    Source = MediaSource.External(sourcePath),
                },
            ],
        };
        var resolver = new MediaResolver(() => manifest, () => null);
        var timeline = new Timeline
        {
            Width = 320,
            Height = 240,
            Fps = 30,
            Tracks =
            [
                new Track
                {
                    Type = ClipType.video,
                    Clips =
                    [
                        new Clip
                        {
                            Id = "clip1",
                            MediaRef = "clip1",
                            MediaType = ClipType.video,
                            SourceClipType = ClipType.video,
                            StartFrame = 0,
                            DurationFrames = 120,
                            TrimStartFrame = 0,
                            Opacity = 1.0,
                            Speed = 1.0,
                            Transform = new Transform { CenterX = 0.5, CenterY = 0.5, Width = 1.0, Height = 1.0, Rotation = 0 },
                            Crop = new Crop { Left = 0, Top = 0, Right = 0, Bottom = 0 },
                        },
                    ],
                },
            ],
        };

        var defaultOut = Path.Combine(_root, "smart-default.mp4");
        var bitrateOut = Path.Combine(_root, "smart-bitrate.mp4");
        var maximumOut = Path.Combine(_root, "smart-maximum.mp4");

        using (var fs = new ExportFrameSource())
        using (var exporter = new TimelineExporter(new CpuCompositor(), fs, resolver, acceleration: HardwareAccelerationMode.Software))
        {
            await exporter.ExportAsync(timeline, new ExportPreset("std", VideoCodec.H264), defaultOut, overwrite: true);
            Assert.NotNull(exporter.LastSmartRenderPlan);
            Assert.True(exporter.LastSmartRenderPlan!.HasCopySegments);
            Assert.Null(exporter.LastSmartRenderFallbackReason);
        }

        using (var fs = new ExportFrameSource())
        using (var exporter = new TimelineExporter(new CpuCompositor(), fs, resolver, acceleration: HardwareAccelerationMode.Software))
        {
            await exporter.ExportAsync(
                timeline,
                new ExportPreset("br", VideoCodec.H264, bitrateMbps: 0.25),
                bitrateOut,
                overwrite: true);
            Assert.Null(exporter.LastSmartRenderPlan);
            Assert.Contains("target bitrate", exporter.LastSmartRenderFallbackReason, StringComparison.OrdinalIgnoreCase);
            // Source was encoded at ultrafast CRF 10 (~high bitrate); 0.25 Mbps re-encode must be substantially smaller.
            Assert.True(
                new FileInfo(bitrateOut).Length < new FileInfo(defaultOut).Length / 2,
                $"Expected bitrate-capped re-encode ({new FileInfo(bitrateOut).Length} B) to be < half of copied source ({new FileInfo(defaultOut).Length} B).");
        }

        using (var fs = new ExportFrameSource())
        using (var exporter = new TimelineExporter(new CpuCompositor(), fs, resolver, acceleration: HardwareAccelerationMode.Software))
        {
            await exporter.ExportAsync(
                timeline,
                new ExportPreset("max", VideoCodec.H264, quality: ExportQuality.Maximum),
                maximumOut,
                overwrite: true);
            Assert.Null(exporter.LastSmartRenderPlan);
            Assert.Contains("Maximum quality", exporter.LastSmartRenderFallbackReason, StringComparison.Ordinal);
            Assert.True(File.Exists(maximumOut));
        }
    }

    [Fact]
    public async Task TimelineExporter_MaxBitDepthDoesNotSilentlyPromoteCodec()
    {
        if (!FfmpegFixture.IsAvailable) return;

        var timeline = MakeTextTimeline(160, 90, 10);
        var output = Path.Combine(_root, "no-hdr-promote.mp4");
        var preset = new ExportPreset("Legacy", VideoCodec.H264, ExportResolution.MatchTimeline)
        {
            MaxBitDepth = true,
        };

        using var exporter = new TimelineExporter(
            new CpuCompositor(), new StubFrameSource(), acceleration: HardwareAccelerationMode.Software);
        await exporter.ExportAsync(timeline, preset, output, overwrite: true);

        var info = ProbeStream(output);
        Assert.Equal("h264", info["codec_name"]);
        Assert.Equal("yuv420p", info["pix_fmt"]);
        Assert.Equal("bt709", info["color_primaries"]);
        Assert.Equal("bt709", info["color_transfer"]);
    }

    [Fact]
    public void Mcp_SaveAndListExportPresets_SupportsQualityProResProfileAndDeprecatedFlags()
    {
        var highName = "QualityTest-High-" + Guid.NewGuid().ToString("N")[..8];
        var proresName = "QualityTest-ProRes-" + Guid.NewGuid().ToString("N")[..8];
        var legacyName = "QualityTest-Legacy-" + Guid.NewGuid().ToString("N")[..8];
        var hdrName = "QualityTest-Hdr-" + Guid.NewGuid().ToString("N")[..8];

        var savedHigh = Ok("save_export_preset", new JsonObject
        {
            ["name"] = highName,
            ["codec"] = "H.264",
            ["quality"] = "high",
            ["bitrateMbps"] = 14.5,
        });
        _createdPresetIds.Add(savedHigh["id"]!.GetValue<string>());
        Assert.Equal("high", savedHigh["quality"]!.GetValue<string>());
        Assert.Equal(14.5, savedHigh["bitrateMbps"]!.GetValue<double>());

        var savedProRes = Ok("save_export_preset", new JsonObject
        {
            ["name"] = proresName,
            ["codec"] = "ProRes",
            ["proresProfile"] = "4444",
        });
        _createdPresetIds.Add(savedProRes["id"]!.GetValue<string>());
        Assert.Equal("4444", savedProRes["proresProfile"]!.GetValue<string>());

        var savedLegacy = Ok("save_export_preset", new JsonObject
        {
            ["name"] = legacyName,
            ["codec"] = "H.264",
            ["maxRenderQuality"] = true,
            ["maxBitDepth"] = true,
        });
        _createdPresetIds.Add(savedLegacy["id"]!.GetValue<string>());
        Assert.Equal("maximum", savedLegacy["quality"]!.GetValue<string>());
        Assert.NotNull(savedLegacy["warnings"]);
        Assert.Contains("maxBitDepth", savedLegacy["warnings"]!.ToJsonString());

        var savedHdr = Ok("save_export_preset", new JsonObject
        {
            ["name"] = hdrName,
            ["codec"] = "HEVC 10-bit HDR",
            ["quality"] = "high",
        });
        _createdPresetIds.Add(savedHdr["id"]!.GetValue<string>());
        Assert.Null(savedHdr["warnings"]);

        var listed = Ok("list_export_presets", new JsonObject())["presets"]!.AsArray();
        var legacyRow = listed.Single(n => n!["name"]!.GetValue<string>() == legacyName)!.AsObject();
        Assert.Equal("H264", legacyRow["codec"]!.GetValue<string>());
        Assert.Equal("maximum", legacyRow["quality"]!.GetValue<string>());

        var proresRow = listed.Single(n => n!["name"]!.GetValue<string>() == proresName)!.AsObject();
        Assert.Equal("4444", proresRow["proresProfile"]!.GetValue<string>());

        // Validation errors
        Assert.Contains("proresProfile", Fail("save_export_preset", new JsonObject
        {
            ["name"] = "Invalid-Profile",
            ["codec"] = "H.264",
            ["proresProfile"] = "hq",
        }));
        Assert.Contains("bitrateMbps", Fail("save_export_preset", new JsonObject
        {
            ["name"] = "Invalid-Bitrate",
            ["codec"] = "ProRes",
            ["bitrateMbps"] = 50,
        }));
        Assert.Contains("Unknown quality", Fail("save_export_preset", new JsonObject
        {
            ["name"] = "Invalid-Quality",
            ["quality"] = "ultra",
        }));
    }

    [Fact]
    public void Mcp_ExportProject_SupportsQualityProResProfileAndDeprecatedFlags()
    {
        if (!FfmpegFixture.IsAvailable) return;

        var session = ProjectSession.CreateNew();
        session.ActiveTimeline.Width = 320;
        session.ActiveTimeline.Height = 180;
        session.ActiveTimeline.Fps = 30;
        session.ActiveTimeline.Tracks.Add(new Track
        {
            Type = ClipType.video,
            Clips =
            [
                new Clip
                {
                    MediaType = ClipType.text,
                    SourceClipType = ClipType.text,
                    TextContent = "EXPORT QUALITY",
                    StartFrame = 0,
                    DurationFrames = 15,
                },
            ],
        });
        ProjectHub.ActiveSession = session;

        // Non-video mode rejects quality / proresProfile / bitrateMbps
        Assert.Contains("video mode", Fail("export_project", new JsonObject
        {
            ["mode"] = "fcpxml",
            ["quality"] = "high",
            ["outputPath"] = Path.Combine(_root, "bad.fcpxml"),
        }));

        // Invalid combinations rejected
        Assert.Contains("proresProfile", Fail("export_project", new JsonObject
        {
            ["mode"] = "video",
            ["codec"] = "H.264",
            ["proresProfile"] = "lt",
            ["outputPath"] = Path.Combine(_root, "bad.mp4"),
        }));
        Assert.Contains("bitrateMbps", Fail("export_project", new JsonObject
        {
            ["mode"] = "video",
            ["codec"] = "ProRes",
            ["bitrateMbps"] = 20,
            ["outputPath"] = Path.Combine(_root, "bad.mov"),
        }));

        // quality='high' runs end-to-end
        var highPath = Path.Combine(_root, "mcp-high.mp4");
        var highRes = Ok("export_project", new JsonObject
        {
            ["mode"] = "video",
            ["codec"] = "H.264",
            ["quality"] = "high",
            ["preferHardware"] = false,
            ["outputPath"] = highPath,
        });
        Assert.Equal("high", highRes["quality"]!.GetValue<string>());
        Assert.True(File.Exists(highPath));

        // Legacy flags still parse: maxRenderQuality->maximum, maxBitDepth warns without promoting codec
        var legacyPath = Path.Combine(_root, "mcp-legacy.mp4");
        var legacyRes = Ok("export_project", new JsonObject
        {
            ["mode"] = "video",
            ["codec"] = "H.264",
            ["maxRenderQuality"] = true,
            ["maxBitDepth"] = true,
            ["preferHardware"] = false,
            ["outputPath"] = legacyPath,
        });
        Assert.Equal("maximum", legacyRes["quality"]!.GetValue<string>());
        Assert.Equal("H264", legacyRes["codec"]!.GetValue<string>());
        Assert.Contains("maxBitDepth", legacyRes["warnings"]!.ToJsonString());
        Assert.Equal("h264", ProbeStream(legacyPath)["codec_name"]);

        // Explicit quality wins over maxRenderQuality: true
        var overridePath = Path.Combine(_root, "mcp-override.mp4");
        var overrideRes = Ok("export_project", new JsonObject
        {
            ["mode"] = "video",
            ["codec"] = "H.264",
            ["quality"] = "standard",
            ["maxRenderQuality"] = true,
            ["preferHardware"] = false,
            ["outputPath"] = overridePath,
        });
        Assert.Equal("standard", overrideRes["quality"]!.GetValue<string>());

        // ProRes profile 4444
        var proresPath = Path.Combine(_root, "mcp-prores-4444.mov");
        var proresRes = Ok("export_project", new JsonObject
        {
            ["mode"] = "video",
            ["codec"] = "ProRes",
            ["proresProfile"] = "4444",
            ["outputPath"] = proresPath,
        });
        Assert.Equal("4444", proresRes["proresProfile"]!.GetValue<string>());
        var proresProbe = ProbeStream(proresPath);
        Assert.Equal("prores", proresProbe["codec_name"]);
        Assert.Equal("4444", proresProbe["profile"]);
        Assert.Equal("yuva444p12le", proresProbe["pix_fmt"]);
    }

    [Fact]
    public void FfprobeMatrix_AssertsCodecProfilePixFmtAndColorTags_AndNamesSkippedEncoders()
    {
        if (!FfmpegFixture.IsAvailable) return;

        var ffmpeg = FFmpegResolver.GetFFmpegPath();
        const int w = 320, h = 180, frames = 12;
        var rawFrame = BuildGradientRgbaFrame(w, h);

        var matrix = new (string Label, string Encoder, VideoCodec Codec, ProResProfile ProRes, bool Required,
            string ExpectedCodec, string ExpectedProfile, string ExpectedPixFmt, string ExpectedTag,
            string ExpectedPrimaries, string ExpectedTransfer, string ExpectedSpace)[]
        {
            ("libx264-sdr", "libx264", VideoCodec.H264, ProResProfile.Hq, true, "h264", "High", "yuv420p", "avc1", "bt709", "bt709", "bt709"),
            ("libx265-sdr", "libx265", VideoCodec.H265, ProResProfile.Hq, true, "hevc", "Main", "yuv420p", "hvc1", "bt709", "bt709", "bt709"),
            ("libx265-hdr", "libx265", VideoCodec.HevcHdr, ProResProfile.Hq, true, "hevc", "Main 10", "yuv420p10le", "hvc1", "bt2020", "arib-std-b67", "bt2020nc"),
            ("prores-proxy", "prores_ks", VideoCodec.ProRes, ProResProfile.Proxy, true, "prores", "Proxy", "yuv422p10le", "apco", "bt709", "bt709", "bt709"),
            ("prores-lt", "prores_ks", VideoCodec.ProRes, ProResProfile.Lt, true, "prores", "LT", "yuv422p10le", "apcs", "bt709", "bt709", "bt709"),
            ("prores-422", "prores_ks", VideoCodec.ProRes, ProResProfile.Standard, true, "prores", "Standard", "yuv422p10le", "apcn", "bt709", "bt709", "bt709"),
            ("prores-hq", "prores_ks", VideoCodec.ProRes, ProResProfile.Hq, true, "prores", "HQ", "yuv422p10le", "apch", "bt709", "bt709", "bt709"),
            ("prores-4444", "prores_ks", VideoCodec.ProRes, ProResProfile.Profile4444, true, "prores", "4444", "yuva444p12le", "ap4h", "bt709", "bt709", "bt709"),
            ("h264_nvenc-sdr", "h264_nvenc", VideoCodec.H264, ProResProfile.Hq, false, "h264", "High", "yuv420p", "avc1", "bt709", "bt709", "bt709"),
            ("hevc_nvenc-sdr", "hevc_nvenc", VideoCodec.H265, ProResProfile.Hq, false, "hevc", "Main", "yuv420p", "hvc1", "bt709", "bt709", "bt709"),
            ("hevc_nvenc-hdr", "hevc_nvenc", VideoCodec.HevcHdr, ProResProfile.Hq, false, "hevc", "Main 10", "yuv420p10le", "hvc1", "bt2020", "arib-std-b67", "bt2020nc"),
            ("h264_amf-sdr", "h264_amf", VideoCodec.H264, ProResProfile.Hq, false, "h264", "High", "yuv420p", "avc1", "bt709", "bt709", "bt709"),
            ("hevc_amf-sdr", "hevc_amf", VideoCodec.H265, ProResProfile.Hq, false, "hevc", "Main", "yuv420p", "hvc1", "bt709", "bt709", "bt709"),
            ("hevc_amf-hdr", "hevc_amf", VideoCodec.HevcHdr, ProResProfile.Hq, false, "hevc", "Main 10", "yuv420p10le", "hvc1", "bt2020", "arib-std-b67", "bt2020nc"),
            ("h264_qsv-sdr", "h264_qsv", VideoCodec.H264, ProResProfile.Hq, false, "h264", "High", "yuv420p", "avc1", "bt709", "bt709", "bt709"),
            ("hevc_qsv-sdr", "hevc_qsv", VideoCodec.H265, ProResProfile.Hq, false, "hevc", "Main", "yuv420p", "hvc1", "bt709", "bt709", "bt709"),
            ("hevc_qsv-hdr", "hevc_qsv", VideoCodec.HevcHdr, ProResProfile.Hq, false, "hevc", "Main 10", "yuv420p10le", "hvc1", "bt2020", "arib-std-b67", "bt2020nc"),
            ("libopenh264-sdr", "libopenh264", VideoCodec.H264, ProResProfile.Hq, false, "h264", "Constrained Baseline", "yuv420p", "avc1", "bt709", "bt709", "bt709"),
        };

        var passed = 0;
        var skipped = new List<string>();
        foreach (var row in matrix)
        {
            if (!FfmpegEncoderCapabilities.IsEncoderAvailable(row.Encoder))
            {
                Assert.False(row.Required, $"Required encoder '{row.Encoder}' is missing from FFmpeg.");
                skipped.Add($"{row.Label}: encoder '{row.Encoder}' not compiled into FFmpeg");
                continue;
            }

            var ext = row.Codec is VideoCodec.ProRes or VideoCodec.HevcHdr ? ".mov" : ".mp4";
            var outPath = Path.Combine(_root, $"{row.Label}{ext}");
            var baseMbps = ExportEncodeArguments.DefaultBitrateMbps(w, h, row.Codec);
            var args = ExportEncodeArguments.BuildVideoPassArguments(
                row.Encoder, w, h, 30, row.Codec, baseMbps, ExportQuality.Standard,
                explicitBitrate: false, writeFaststart: true, outPath, proresProfile: row.ProRes);

            var (exitCode, stderr) = RunRawVideoEncode(ffmpeg, args, rawFrame, frames);
            if (exitCode != 0)
            {
                Assert.False(row.Required, $"Required encoder '{row.Label}' failed (exit {exitCode}): {stderr}");
                Assert.False(string.IsNullOrWhiteSpace(stderr), $"Skipped hardware encoder '{row.Label}' must report a reason.");
                var reason = stderr.Split('\n', StringSplitOptions.RemoveEmptyEntries)[0].Trim();
                skipped.Add($"{row.Label}: {reason}");
                _output.WriteLine($"SKIP {row.Label}: {reason}");
                continue;
            }

            var probe = ProbeStream(outPath);
            Assert.Equal(row.ExpectedCodec, probe["codec_name"]);
            Assert.Equal(row.ExpectedProfile, probe["profile"]);
            Assert.Equal(row.ExpectedPixFmt, probe["pix_fmt"]);
            Assert.Equal(row.ExpectedTag, probe["codec_tag_string"]);
            Assert.Equal(row.ExpectedPrimaries, probe["color_primaries"]);
            Assert.Equal(row.ExpectedTransfer, probe["color_transfer"]);
            Assert.Equal(row.ExpectedSpace, probe["color_space"]);
            Assert.Equal("tv", probe["color_range"]);
            passed++;
            _output.WriteLine($"PASS {row.Label}: {probe["codec_name"]}/{probe["profile"]} {probe["pix_fmt"]} {probe["codec_tag_string"]} {probe["color_primaries"]}");
        }

        Assert.True(passed >= 8, $"Expected at least all 8 software/ProRes encoders to pass; got {passed}.");
        _output.WriteLine($"Matrix summary: {passed} passed, {skipped.Count} skipped ({string.Join("; ", skipped)})");
    }

    private static (int ExitCode, string Stderr) RunRawVideoEncode(string ffmpeg, string args, byte[] rawFrame, int frameCount)
    {
        using var proc = new Process();
        proc.StartInfo = new ProcessStartInfo
        {
            FileName = ffmpeg,
            Arguments = args,
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
        };
        proc.Start();
        var stderrTask = proc.StandardError.ReadToEndAsync();
        var stdoutTask = proc.StandardOutput.BaseStream.CopyToAsync(Stream.Null);
        try
        {
            for (var i = 0; i < frameCount; i++)
                proc.StandardInput.BaseStream.Write(rawFrame, 0, rawFrame.Length);
            proc.StandardInput.BaseStream.Flush();
            proc.StandardInput.Close();
        }
        catch (IOException)
        {
            // Hardware encoder rejected init before consuming frames; stderr holds the exact reason.
        }
        proc.WaitForExit(30_000);
        var stderr = stderrTask.GetAwaiter().GetResult();
        stdoutTask.GetAwaiter().GetResult();
        return (proc.ExitCode, stderr);
    }

    private static Dictionary<string, string> ProbeStream(string path)
    {
        using var proc = new Process();
        proc.StartInfo = new ProcessStartInfo
        {
            FileName = FFmpegResolver.GetFFprobePath(),
            Arguments = $"-v error -select_streams v:0 -show_entries stream=codec_name,profile,pix_fmt,color_range,color_space,color_transfer,color_primaries,codec_tag_string -of default=nw=1 \"{path}\"",
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
        };
        proc.Start();
        var stdout = proc.StandardOutput.ReadToEnd();
        var stderr = proc.StandardError.ReadToEnd();
        proc.WaitForExit(15_000);
        Assert.True(proc.ExitCode == 0, $"ffprobe failed on {path}: {stderr}");

        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var line in stdout.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var eq = line.IndexOf('=');
            if (eq > 0)
                map[line[..eq]] = line[(eq + 1)..];
        }
        return map;
    }

    private static byte[] BuildGradientRgbaFrame(int width, int height)
    {
        var buf = new byte[width * height * 4];
        for (var y = 0; y < height; y++)
        {
            for (var x = 0; x < width; x++)
            {
                var i = (y * width + x) * 4;
                buf[i] = (byte)(x * 255 / Math.Max(1, width - 1));
                buf[i + 1] = (byte)(y * 255 / Math.Max(1, height - 1));
                buf[i + 2] = (byte)((x + y) * 255 / Math.Max(1, width + height - 2));
                buf[i + 3] = 255;
            }
        }
        return buf;
    }

    private static Timeline MakeTextTimeline(int width, int height, int frames) => new()
    {
        Width = width,
        Height = height,
        Fps = 30,
        Tracks =
        [
            new Track
            {
                Type = ClipType.video,
                Clips =
                [
                    new Clip
                    {
                        MediaType = ClipType.text,
                        SourceClipType = ClipType.text,
                        TextContent = "TEST",
                        StartFrame = 0,
                        DurationFrames = frames,
                    },
                ],
            },
        ],
    };

    private static JsonObject Ok(string tool, JsonObject args)
    {
        var res = ToolExecutor.Execute(tool, args);
        var text = res.Content[0].Text ?? "";
        Assert.False(res.IsError, $"{tool} failed: {text}");
        return JsonNode.Parse(text)!.AsObject();
    }

    private static string Fail(string tool, JsonObject args)
    {
        var res = ToolExecutor.Execute(tool, args);
        var text = res.Content[0].Text ?? "";
        Assert.True(res.IsError, $"Expected {tool} to fail, but succeeded: {text}");
        return text;
    }

    private sealed class StubFrameSource : IFrameSource
    {
        public Task<VideoFrame> GetFrameAsync(string mediaPath, double timeSeconds, CancellationToken cancellationToken = default)
            => throw new FileNotFoundException(mediaPath);
    }
}
