using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Temno.Core.Agent;
using Temno.Core.Export;
using Temno.Core.IO;
using Temno.Core.Models;
using Temno.Core.Project;
using Temno.Core.Session;
using Temno.Mcp;
using Temno.Media;
using Temno.Media.Compositing;
using Temno.Media.Export;
using Temno.Media.Hardware;
using Temno.Media.Playback;
using Xunit;

namespace Temno.Core.Tests;

/// <summary>
/// WP-282: timeline In/Out marks, range export (picture + audio sync + preflight + smart render),
/// still-frame export (PNG/JPEG, colour parity with video export, sizing, naming).
/// </summary>
[Collection(SmartRenderMediaCollection.Name)]
public sealed class Wp282MarksRangeStillTests
{
    // --- 1. Timeline marks: serialization, round-trip, undo/redo, range resolution ---

    [Fact]
    public void TimelineMarks_Unset_OmitJsonKeys_AndRoundTrip_WithUndoRedo()
    {
        var tempDir = FfmpegFixture.CreateTempDirectory();
        try
        {
            var projectPath = Path.Combine(tempDir, "MarksRoundTrip.temno");
            var session = ProjectSession.CreateNew("MarksRoundTrip", fps: 30, width: 1920, height: 1080);
            var tl1 = session.ActiveTimeline;
            tl1.Tracks.Add(new Track
            {
                Type = ClipType.video,
                Clips =
                [
                    new Clip
                    {
                        Id = "clip-a",
                        MediaRef = "m1",
                        MediaType = ClipType.video,
                        SourceClipType = ClipType.video,
                        StartFrame = 30,
                        DurationFrames = 60,
                    },
                    new Clip
                    {
                        Id = "clip-b",
                        MediaRef = "m2",
                        MediaType = ClipType.video,
                        SourceClipType = ClipType.video,
                        StartFrame = 120,
                        DurationFrames = 45,
                    },
                ],
            });
            var tl2 = new Timeline { Name = "Timeline 2", Fps = 30, Width = 1920, Height = 1080 };
            session.ProjectFile.Timelines.Add(tl2);

            // Unset marks must write nothing to project.json (golden fixtures unchanged).
            session.Save(projectPath);
            var rawUnset = File.ReadAllText(Path.Combine(projectPath, ProjectConstants.TimelineFilename));
            Assert.DoesNotContain("\"inFrame\"", rawUnset, StringComparison.Ordinal);
            Assert.DoesNotContain("\"outFrame\"", rawUnset, StringComparison.Ordinal);
            Assert.False(tl1.HasMarks);

            // Invalid mark operations are rejected without mutating or polluting undo.
            Assert.False(EditCommands.SetInMark(session, -1).Ok);
            Assert.False(EditCommands.SetOutMark(session, 0).Ok);
            Assert.False(EditCommands.SetMarks(session, 50, 50).Ok);
            Assert.False(EditCommands.SetMarks(session, 60, 40).Ok);
            Assert.False(session.CanUndo());

            // Set In and Out, verify inversion auto-clears the opposing mark.
            Assert.True(EditCommands.SetInMark(session, 20).Ok);
            Assert.Equal(20, tl1.InFrame);
            Assert.Null(tl1.OutFrame);

            Assert.True(EditCommands.SetOutMark(session, 100).Ok);
            Assert.Equal((20, 100), (tl1.InFrame, tl1.OutFrame));

            // Setting In >= Out clears Out.
            Assert.True(EditCommands.SetInMark(session, 110).Ok);
            Assert.Equal(110, tl1.InFrame);
            Assert.Null(tl1.OutFrame);

            // Undo restores (20, 100); Redo restores (110, null).
            session.Undo();
            Assert.Equal((20, 100), (session.ActiveTimeline.InFrame, session.ActiveTimeline.OutFrame));
            session.Redo();
            Assert.Equal((110, (int?)null), (session.ActiveTimeline.InFrame, session.ActiveTimeline.OutFrame));

            // MarkClips marks the union [startFrame, endFrame) of selected clips.
            Assert.True(EditCommands.MarkClips(session, ["clip-a", "clip-b"]).Ok);
            Assert.Equal((30, 165), (session.ActiveTimeline.InFrame, session.ActiveTimeline.OutFrame));

            // No-op mark update does not mutate or push an extra undo entry.
            var revBeforeNoOp = session.Revision;
            Assert.True(EditCommands.SetMarks(session, 30, 165).Ok);
            Assert.Equal(revBeforeNoOp, session.Revision);

            // Per-timeline marks remain independent across timelines.
            Assert.True(EditCommands.SetMarks(session, 10, 40, tl2.Id).Ok);

            // Save and re-open: marks round-trip accurately on both timelines.
            session.Save();
            var reopened = ProjectSession.Open(projectPath);
            var reopened1 = reopened.ProjectFile.Timelines.Single(t => t.Id == tl1.Id);
            var reopened2 = reopened.ProjectFile.Timelines.Single(t => t.Id == tl2.Id);
            Assert.Equal((30, 165), (reopened1.InFrame, reopened1.OutFrame));
            Assert.Equal((10, 40), (reopened2.InFrame, reopened2.OutFrame));
            Assert.True(reopened1.HasMarks);

            // Clearing marks removes both keys from project.json again.
            Assert.True(EditCommands.ClearMarks(reopened, tl1.Id).Ok);
            Assert.True(EditCommands.ClearMarks(reopened, tl2.Id).Ok);
            reopened.Save();
            var rawCleared = File.ReadAllText(Path.Combine(projectPath, ProjectConstants.TimelineFilename));
            Assert.DoesNotContain("\"inFrame\"", rawCleared, StringComparison.Ordinal);
            Assert.DoesNotContain("\"outFrame\"", rawCleared, StringComparison.Ordinal);
        }
        finally
        {
            FfmpegFixture.DeleteTempDirectory(tempDir);
        }
    }

    [Fact]
    public void ExportRange_TryFromMarks_AndValidate_HandleHalfOpenBounds()
    {
        var timeline = new Timeline
        {
            Fps = 30,
            Width = 1920,
            Height = 1080,
            Tracks =
            [
                new Track
                {
                    Type = ClipType.video,
                    Clips = [new Clip { Id = "c1", MediaRef = "m1", StartFrame = 0, DurationFrames = 120 }],
                },
            ],
        };

        Assert.False(ExportRange.TryFromMarks(timeline, out _, out var noMarksErr));
        Assert.Contains("No In or Out mark", noMarksErr);

        timeline.InFrame = 30;
        Assert.True(ExportRange.TryFromMarks(timeline, out var inOnly, out _));
        Assert.Equal(new ExportRange(30, 120), inOnly);

        timeline.InFrame = null;
        timeline.OutFrame = 90;
        Assert.True(ExportRange.TryFromMarks(timeline, out var outOnly, out _));
        Assert.Equal(new ExportRange(0, 90), outOnly);

        timeline.InFrame = 25;
        timeline.OutFrame = 200; // past end clamps to TotalFrames
        Assert.True(ExportRange.TryFromMarks(timeline, out var clamped, out _));
        Assert.Equal(new ExportRange(25, 120), clamped);

        timeline.InFrame = 120;
        timeline.OutFrame = 150; // starts at/past end -> no content
        Assert.False(ExportRange.TryFromMarks(timeline, out _, out _));

        Assert.Equal(new ExportRange(10, 50), ExportRange.Validate(timeline, 10, 50));
        Assert.Throws<ArgumentOutOfRangeException>(() => ExportRange.Validate(timeline, -1, 50));
        Assert.Throws<ArgumentOutOfRangeException>(() => ExportRange.Validate(timeline, 50, 50));
        Assert.Throws<ArgumentOutOfRangeException>(() => ExportRange.Validate(timeline, 10, 121));
    }

    [Fact]
    public void StillFrameExport_DefaultFileName_AndSizeResolution_AreSafeAndAccurate()
    {
        // Colons/semicolons in timecode and invalid Windows chars in project name are sanitized.
        var name = StillFrameExport.DefaultFileName("My:Reel/Cut?", frame: 45, fps: 30, dropFrame: false, StillImageFormat.Png);
        Assert.Equal("My_Reel_Cut__00-00-01-15.png", name);
        Assert.DoesNotContain(':', name);
        Assert.DoesNotContain(';', name);
        Assert.DoesNotContain('/', name);

        var jpgName = StillFrameExport.DefaultFileName("Podcast", frame: 30 * 60 + 2, fps: 30, dropFrame: true, StillImageFormat.Jpeg);
        Assert.EndsWith(".jpg", jpgName, StringComparison.Ordinal);
        Assert.StartsWith("Podcast_", jpgName, StringComparison.Ordinal);

        // 16:9 timeline into 1280x720 thumbnail -> exact fit, no padding.
        var landscape = new Timeline { Width = 1920, Height = 1080 };
        var fitLandscape = StillFrameExport.ResolveSize(landscape, 1280, 720);
        Assert.Equal(new ExportOutputSize.FittedExport(1280, 720, 1280, 720, 0, 0), fitLandscape);
        Assert.False(fitLandscape.IsPadded);

        // 9:16 vertical timeline into 1280x720 thumbnail -> pillarboxed inside 1280x720.
        var portrait = new Timeline { Width = 1080, Height = 1920 };
        var fitPortrait = StillFrameExport.ResolveSize(portrait, 1280, 720);
        Assert.Equal(1280, fitPortrait.Width);
        Assert.Equal(720, fitPortrait.Height);
        Assert.Equal(404, fitPortrait.ContentWidth);
        Assert.Equal(720, fitPortrait.ContentHeight);
        Assert.True(fitPortrait.IsPadded);
    }

    [Fact]
    public void ExportMediaPreflight_RangeScope_IgnoresOfflineClipOutsideRange()
    {
        var tempDir = FfmpegFixture.CreateTempDirectory();
        try
        {
            var onlineFile = Path.Combine(tempDir, "online.mp4");
            File.WriteAllBytes(onlineFile, [0x01, 0x02]);
            var missingFile = Path.Combine(tempDir, "missing.mp4");

            var manifest = new MediaManifest
            {
                Entries =
                [
                    new MediaManifestEntry { Id = "offline-m", Name = "Offline Clip", Type = ClipType.video, Source = MediaSource.External(missingFile) },
                    new MediaManifestEntry { Id = "online-m", Name = "Online Clip", Type = ClipType.video, Source = MediaSource.External(onlineFile) },
                ],
            };
            var timeline = new Timeline
            {
                Fps = 30,
                Width = 320,
                Height = 240,
                Tracks =
                [
                    new Track
                    {
                        Type = ClipType.video,
                        Clips =
                        [
                            new Clip { Id = "c-off", MediaRef = "offline-m", MediaType = ClipType.video, StartFrame = 0, DurationFrames = 30 },
                            new Clip { Id = "c-on", MediaRef = "online-m", MediaType = ClipType.video, StartFrame = 30, DurationFrames = 60 },
                        ],
                    },
                ],
            };
            var resolver = new MediaResolver(() => manifest, () => null);

            var fullReport = ExportMediaPreflight.Inspect(timeline, manifest, resolver);
            Assert.True(fullReport.HasProblems);
            Assert.Single(fullReport.Problems);
            Assert.Equal("offline-m", fullReport.Problems[0].Reference);

            // Range [30, 90) touches only the online clip -> preflight is clean.
            var rangeReport = ExportMediaPreflight.Inspect(timeline, manifest, resolver, range: new ExportRange(30, 90));
            Assert.False(rangeReport.HasProblems);
            Assert.Empty(rangeReport.Problems);
        }
        finally
        {
            FfmpegFixture.DeleteTempDirectory(tempDir);
        }
    }

    [Fact]
    public void ExportMediaPreflight_NestedSequenceRangeScope_IgnoresOfflineClipOutsideParentRange()
    {
        // T1 P1 regression: 120-frame child sequence at parent frame 0 with online [0,60) and offline [60,120).
        // Exporting parent [0,30) must NOT warn about the offline clip in child [60,120).
        var tempDir = FfmpegFixture.CreateTempDirectory();
        try
        {
            var onlineFile = Path.Combine(tempDir, "online.mp4");
            File.WriteAllBytes(onlineFile, [0x01, 0x02]);
            var missingFile = Path.Combine(tempDir, "missing.mp4");

            var manifest = new MediaManifest
            {
                Entries =
                [
                    new MediaManifestEntry { Id = "on-m", Name = "Online", Type = ClipType.video, Source = MediaSource.External(onlineFile) },
                    new MediaManifestEntry { Id = "off-m", Name = "OfflineChild", Type = ClipType.video, Source = MediaSource.External(missingFile) },
                ],
            };
            var child = new Timeline
            {
                Id = "child-seq",
                Fps = 30,
                Width = 320,
                Height = 240,
                Tracks =
                [
                    new Track
                    {
                        Type = ClipType.video,
                        Clips =
                        [
                            new Clip { Id = "cc-on", MediaRef = "on-m", MediaType = ClipType.video, StartFrame = 0, DurationFrames = 60 },
                            new Clip { Id = "cc-off", MediaRef = "off-m", MediaType = ClipType.video, StartFrame = 60, DurationFrames = 60 },
                        ],
                    },
                ],
            };
            var parent = new Timeline
            {
                Id = "parent-seq",
                Fps = 30,
                Width = 320,
                Height = 240,
                Tracks =
                [
                    new Track
                    {
                        Type = ClipType.video,
                        Clips =
                        [
                            new Clip { Id = "carrier", MediaRef = child.Id, MediaType = ClipType.sequence, SourceClipType = ClipType.sequence, StartFrame = 0, DurationFrames = 120 },
                        ],
                    },
                ],
            };
            Timeline? Lookup(string id) => id == child.Id ? child : null;
            var resolver = new MediaResolver(() => manifest, () => null);

            var earlyRange = ExportMediaPreflight.Inspect(parent, manifest, resolver, Lookup, range: new ExportRange(0, 30));
            Assert.False(earlyRange.HasProblems);
            Assert.Empty(earlyRange.Problems);

            var overlappingRange = ExportMediaPreflight.Inspect(parent, manifest, resolver, Lookup, range: new ExportRange(30, 90));
            Assert.True(overlappingRange.HasProblems);
            Assert.Single(overlappingRange.Problems);
            Assert.Equal("off-m", overlappingRange.Problems[0].Reference);
        }
        finally
        {
            FfmpegFixture.DeleteTempDirectory(tempDir);
        }
    }

    [Fact]
    public void StillFrameExport_ValidateFileDestination_RejectsPackagesFoldersAndOpenProject()
    {
        // T1 P1 regression: editor still/video export shares WP-398 package and folder refusal.
        var tempDir = FfmpegFixture.CreateTempDirectory();
        try
        {
            var pkgDir = Path.Combine(tempDir, "Demo.temno");
            var openAliasDir = Path.Combine(tempDir, "CustomOpenProject");
            var existingFolder = Path.Combine(tempDir, "Shots");
            Directory.CreateDirectory(pkgDir);
            Directory.CreateDirectory(openAliasDir);
            Directory.CreateDirectory(existingFolder);

            Assert.NotNull(StillFrameExport.ValidateFileDestination(Path.Combine(pkgDir, "frame.png"), pkgDir));
            Assert.NotNull(StillFrameExport.ValidateFileDestination(Path.Combine(pkgDir, "sub", "frame.png"), null));
            Assert.NotNull(StillFrameExport.ValidateFileDestination(Path.Combine(openAliasDir, "frame.png"), openAliasDir));
            Assert.NotNull(StillFrameExport.ValidateFileDestination(existingFolder, pkgDir));
            Assert.Null(StillFrameExport.ValidateFileDestination(Path.Combine(existingFolder, "frame.png"), pkgDir));
        }
        finally
        {
            FfmpegFixture.DeleteTempDirectory(tempDir);
        }
    }

    [Fact]
    public async Task FfmpegPngEncoder_EncodeAsync_PreservesAlpha_WhileStillPngEmitsRgb24()
    {
        if (!FfmpegFixture.IsAvailable) return;

        var tempDir = FfmpegFixture.CreateTempDirectory();
        try
        {
            var rgba = new byte[16 * 16 * 4];
            for (var i = 0; i < rgba.Length; i += 4)
            {
                rgba[i] = 200; rgba[i + 1] = 100; rgba[i + 2] = 50; rgba[i + 3] = 128;
            }
            using var frame = new VideoFrame(16, 16, rgba, "rgba");

            var inspectBytes = await FfmpegPngEncoder.EncodeAsync(frame);
            var stillBytes = await FfmpegPngEncoder.EncodeStillAsync(frame, StillImageFormat.Png);
            var inspectPath = Path.Combine(tempDir, "inspect.png");
            var stillPath = Path.Combine(tempDir, "still.png");
            await File.WriteAllBytesAsync(inspectPath, inspectBytes);
            await File.WriteAllBytesAsync(stillPath, stillBytes);

            Assert.Equal("rgba", await ProbePixFmtAsync(inspectPath));
            Assert.Equal("rgb24", await ProbePixFmtAsync(stillPath));
        }
        finally
        {
            FfmpegFixture.DeleteTempDirectory(tempDir);
        }
    }

    // --- 2. Range export end-to-end: exact first/last frame index + click-track audio sync ---

    [Fact]
    public async Task RangeExport_VideoAndClickTrackAudio_MatchExactInToOutFramesInSync()
    {
        if (!FfmpegFixture.IsAvailable) return;

        var tempDir = FfmpegFixture.CreateTempDirectory();
        try
        {
            const int fps = 30;
            const int totalFrames = 90; // 3.0s
            const int width = 160;
            const int height = 120;
            const int inFrame = 25;
            const int outFrame = 70; // 45 frames = 1.500s
            const int sampleRate = 48000;

            var videoPath = Path.Combine(tempDir, "indexed_90f.mp4");
            var audioPath = Path.Combine(tempDir, "clicks_3s.wav");
            var outputPath = Path.Combine(tempDir, "range_25_70.mp4");

            await WriteFrameIndexedVideoAsync(videoPath, width, height, fps, totalFrames);
            // Clicks at frames 10 (before In), 35 (in-range -> +10f = 0.333s), 55 (in-range -> +30f = 1.000s), 80 (after Out).
            WriteClickTrackWav(audioPath, totalFrames, fps, sampleRate, clickFrames: [10, 35, 55, 80]);

            var manifest = new MediaManifest
            {
                Entries =
                [
                    new MediaManifestEntry { Id = "v1", Name = "Indexed", Type = ClipType.video, Duration = 3.0, Source = MediaSource.External(videoPath), SourceWidth = width, SourceHeight = height, SourceFps = fps },
                    new MediaManifestEntry { Id = "a1", Name = "Clicks", Type = ClipType.audio, Duration = 3.0, Source = MediaSource.External(audioPath), HasAudio = true },
                ],
            };
            var timeline = new Timeline
            {
                Fps = fps,
                Width = width,
                Height = height,
                InFrame = inFrame,
                OutFrame = outFrame,
                Tracks =
                [
                    new Track
                    {
                        Type = ClipType.video,
                        Clips = [new Clip { Id = "vc1", MediaRef = "v1", MediaType = ClipType.video, SourceClipType = ClipType.video, StartFrame = 0, DurationFrames = totalFrames }],
                    },
                    new Track
                    {
                        Type = ClipType.audio,
                        Clips = [new Clip { Id = "ac1", MediaRef = "a1", MediaType = ClipType.audio, SourceClipType = ClipType.audio, StartFrame = 0, DurationFrames = totalFrames }],
                    },
                ],
            };

            Assert.True(ExportRange.TryFromMarks(timeline, out var range, out _));
            Assert.Equal(new ExportRange(inFrame, outFrame), range);

            var resolver = new MediaResolver(() => manifest, () => null);
            using var frameSource = new ExportFrameSource();
            using var exporter = new TimelineExporter(
                new CpuCompositor(),
                frameSource,
                resolver,
                acceleration: HardwareAccelerationMode.Software)
            {
                DisableSmartRender = true,
            };

            var preset = new ExportPreset("range-test", VideoCodec.H264, ExportResolution.MatchTimeline, quality: ExportQuality.Maximum);
            await exporter.ExportAsync(timeline, preset, outputPath, overwrite: true, range: range);

            Assert.True(File.Exists(outputPath));
            var exportedFrames = await CountVideoFramesAsync(outputPath);
            Assert.Equal(outFrame - inFrame, exportedFrames);

            // Check first exported frame (index 0) matches timeline frame In (25),
            // and last exported frame (index 44) matches timeline frame Out-1 (69).
            var firstRgb = await DecodeSingleFrameCenterRgbAsync(outputPath, frameIndex: 0, width, height);
            var lastRgb = await DecodeSingleFrameCenterRgbAsync(outputPath, frameIndex: exportedFrames - 1, width, height);
            var expectedFirst = IndexedFrameColor(inFrame);
            var expectedLast = IndexedFrameColor(outFrame - 1);

            AssertRgbClose(expectedFirst, firstRgb, tolerance: 8, $"First frame should match timeline frame {inFrame}");
            AssertRgbClose(expectedLast, lastRgb, tolerance: 8, $"Last frame should match timeline frame {outFrame - 1}");

            // Decode output audio and check duration + click-peak timing in sync.
            var pcm = await DecodeMonoFloatAudioAsync(outputPath, sampleRate);
            var actualAudioSeconds = pcm.Length / (double)sampleRate;
            var expectedAudioSeconds = (outFrame - inFrame) / (double)fps;
            Assert.InRange(actualAudioSeconds, expectedAudioSeconds - 0.05, expectedAudioSeconds + 0.05);

            var peaksSeconds = FindClickPeakSeconds(pcm, sampleRate, threshold: 0.25f, minGapSeconds: 0.15);
            Assert.Equal(2, peaksSeconds.Count);
            Assert.InRange(peaksSeconds[0], (35 - inFrame) / (double)fps - 0.015, (35 - inFrame) / (double)fps + 0.015);
            Assert.InRange(peaksSeconds[1], (55 - inFrame) / (double)fps - 0.015, (55 - inFrame) / (double)fps + 0.015);
        }
        finally
        {
            FfmpegFixture.DeleteTempDirectory(tempDir);
        }
    }

    // --- 3. Smart render over a range: copies only in-range segments ---

    [Fact]
    public async Task SmartRenderRange_CopiesOnlyInRangeSegments_GopAlignedAndMixed()
    {
        if (!FfmpegFixture.IsAvailable) return;

        var tempDir = FfmpegFixture.CreateTempDirectory();
        try
        {
            var sourcePath = Path.Combine(tempDir, "gop30_180f.mp4");
            var alignedOut = Path.Combine(tempDir, "range_aligned.mp4");
            var mixedOut = Path.Combine(tempDir, "range_mixed.mp4");

            // 6s @ 30fps = 180 frames, keyframes every 30 frames (0, 30, 60, 90, 120, 150).
            await WriteGopAlignedTestSrcAsync(sourcePath, fps: 30, seconds: 6, width: 320, height: 240, gop: 30);

            var manifest = new MediaManifest
            {
                Entries = [new MediaManifestEntry { Id = "c1", Name = "GopClip", Type = ClipType.video, Source = MediaSource.External(sourcePath) }],
            };
            var timeline = new Timeline
            {
                Fps = 30,
                Width = 320,
                Height = 240,
                Tracks =
                [
                    new Track
                    {
                        Type = ClipType.video,
                        Clips =
                        [
                            new Clip
                            {
                                Id = "c1",
                                MediaRef = "c1",
                                MediaType = ClipType.video,
                                SourceClipType = ClipType.video,
                                StartFrame = 0,
                                DurationFrames = 180,
                                Transform = new Transform { CenterX = 0.5, CenterY = 0.5, Width = 1.0, Height = 1.0 },
                            },
                        ],
                    },
                ],
            };
            var resolver = new MediaResolver(() => manifest, () => null);

            // Case A: GOP-aligned range [30, 120) -> 100% stream-copied within [30, 120).
            using (var fs = new ExportFrameSource())
            using (var exporter = new TimelineExporter(new CpuCompositor(), fs, resolver, acceleration: HardwareAccelerationMode.Software))
            {
                await exporter.ExportAsync(timeline, new ExportPreset("sr-aligned", VideoCodec.H264), alignedOut, overwrite: true, range: new ExportRange(30, 120));

                var plan = exporter.LastSmartRenderPlan;
                Assert.NotNull(plan);
                Assert.Null(exporter.LastSmartRenderFallbackReason);
                Assert.Equal(30, plan.RangeStartFrame);
                Assert.Equal(120, plan.RangeEndFrame);
                Assert.Equal(90, plan.TotalFrames);
                Assert.Equal(90, plan.CopiedFrames);
                Assert.Equal(0, plan.TotalFrames - plan.CopiedFrames);
                Assert.All(plan.Segments, s =>
                {
                    Assert.True(s.StartFrame >= 30, $"Segment started before range: {s.StartFrame}");
                    Assert.True(s.StartFrame + s.FrameCount <= 120, $"Segment ended past range: {s.StartFrame + s.FrameCount}");
                });
                Assert.Equal(90, await CountVideoFramesAsync(alignedOut));
            }

            // Case B: Non-GOP-aligned range [45, 135) on a -bf 0 clip -> re-encodes [45, 60) up to keyframe 60,
            // then stream-copies [60, 135) (75 frames, truncating cleanly at Out with no out-of-range frames).
            using (var fs = new ExportFrameSource())
            using (var exporter = new TimelineExporter(new CpuCompositor(), fs, resolver, acceleration: HardwareAccelerationMode.Software))
            {
                await exporter.ExportAsync(timeline, new ExportPreset("sr-mixed", VideoCodec.H264), mixedOut, overwrite: true, range: new ExportRange(45, 135));

                var plan = exporter.LastSmartRenderPlan;
                Assert.NotNull(plan);
                Assert.Null(exporter.LastSmartRenderFallbackReason);
                Assert.Equal(45, plan.RangeStartFrame);
                Assert.Equal(135, plan.RangeEndFrame);
                Assert.Equal(90, plan.TotalFrames);
                Assert.True(plan.HasCopySegments);
                Assert.Equal(75, plan.CopiedFrames);
                Assert.Equal(15, plan.TotalFrames - plan.CopiedFrames);
                var encoded = Assert.Single(plan.Segments, s => s.Kind == SmartRenderSegmentKind.Encode);
                Assert.Equal((45, 15), (encoded.StartFrame, encoded.FrameCount));
                var copied = Assert.Single(plan.Segments, s => s.Kind == SmartRenderSegmentKind.Copy);
                Assert.Equal((60, 75), (copied.StartFrame, copied.FrameCount));
                Assert.InRange(copied.SourceStartSeconds, 1.99, 2.01); // frame 60 @ 30fps = 2.0s
                Assert.All(plan.Segments, s =>
                {
                    Assert.True(s.StartFrame >= 45);
                    Assert.True(s.StartFrame + s.FrameCount <= 135);
                });
                Assert.Equal(90, await CountVideoFramesAsync(mixedOut));

                // Verify frame alignment: exported frame 15 (start of copy) matches source frame 60,
                // and exported frame 89 (end of copy) matches source frame 134.
                var expCopyStart = await DecodeFrameToRgb24Async(mixedOut, frameIndex: 15, 320, 240);
                var srcCopyStart = await DecodeFrameToRgb24Async(sourcePath, frameIndex: 60, 320, 240);
                Assert.Equal(srcCopyStart, expCopyStart);

                var expCopyEnd = await DecodeFrameToRgb24Async(mixedOut, frameIndex: 89, 320, 240);
                var srcCopyEnd = await DecodeFrameToRgb24Async(sourcePath, frameIndex: 134, 320, 240);
                Assert.Equal(srcCopyEnd, expCopyEnd);
            }
        }
        finally
        {
            FfmpegFixture.DeleteTempDirectory(tempDir);
        }
    }

    // --- 4. Still frame export: matches video export colour within 1 level/channel + JPEG + custom size ---

    [Fact]
    public async Task StillFrameExport_MatchesVideoExportColorWithinOneLevel_AndSupportsJpegAndThumbnailPadding()
    {
        if (!FfmpegFixture.IsAvailable) return;

        var tempDir = FfmpegFixture.CreateTempDirectory();
        try
        {
            const int width = 320;
            const int height = 240;
            var sourcePng = Path.Combine(tempDir, "quadrants.png");
            await WriteFourQuadrantPngAsync(sourcePng, width, height);

            var manifest = new MediaManifest
            {
                Entries =
                [
                    new MediaManifestEntry
                    {
                        Id = "img1",
                        Name = "Quadrants",
                        Type = ClipType.image,
                        Duration = 2.0,
                        Source = MediaSource.External(sourcePng),
                        SourceWidth = width,
                        SourceHeight = height,
                    },
                ],
            };
            var timeline = new Timeline
            {
                Fps = 30,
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
                                Id = "c1",
                                MediaRef = "img1",
                                MediaType = ClipType.image,
                                SourceClipType = ClipType.image,
                                StartFrame = 0,
                                DurationFrames = 30,
                                Effects =
                                [
                                    new Effect
                                    {
                                        Type = "color.exposure",
                                        Enabled = true,
                                        Params = new Dictionary<string, EffectParam> { ["ev"] = new EffectParam { Value = 0.25 } },
                                    },
                                ],
                            },
                        ],
                    },
                ],
            };
            var resolver = new MediaResolver(() => manifest, () => null);

            var videoOut = Path.Combine(tempDir, "video.mov");
            var h264Out = Path.Combine(tempDir, "video.mp4");
            var pngOut = Path.Combine(tempDir, "still.png");
            var jpgOut = Path.Combine(tempDir, "still.jpg");
            var thumbOut = Path.Combine(tempDir, "thumb_1280x720.png");

            using (var fs = new ExportFrameSource())
            using (var exporter = new TimelineExporter(new CpuCompositor(), fs, resolver, acceleration: HardwareAccelerationMode.Software) { DisableSmartRender = true })
            {
                // ProRes 4444 (10-bit 4:4:4 BT.709) and H.264 (8-bit 4:2:0 BT.709) through the export colour pipeline.
                var proresPreset = new ExportPreset("prores", VideoCodec.ProRes, ExportResolution.MatchTimeline, proresProfile: ProResProfile.Profile4444);
                await exporter.ExportAsync(timeline, proresPreset, videoOut, overwrite: true, range: new ExportRange(10, 15));

                var h264Preset = new ExportPreset("h264", VideoCodec.H264, ExportResolution.MatchTimeline, quality: ExportQuality.Maximum);
                await exporter.ExportAsync(timeline, h264Preset, h264Out, overwrite: true, range: new ExportRange(10, 15));

                var pngRes = await exporter.ExportFrameAsync(timeline, frame: 12, pngOut, StillImageFormat.Png);
                Assert.Equal((width, height, StillImageFormat.Png), (pngRes.Width, pngRes.Height, pngRes.Format));
                Assert.True(pngRes.ByteSize > 0);

                var jpgRes = await exporter.ExportFrameAsync(timeline, frame: 12, jpgOut, StillImageFormat.Jpeg);
                Assert.Equal((width, height, StillImageFormat.Jpeg), (jpgRes.Width, jpgRes.Height, jpgRes.Format));
                Assert.True(jpgRes.ByteSize > 0);
                var jpgMeta = await ProbeImageAsync(jpgOut);
                Assert.Equal(("mjpeg", width, height), jpgMeta);

                // Custom 1280x720 thumbnail from 4:3 (320x240) timeline -> pillarboxed to exact 1280x720 with black bars.
                var thumbRes = await exporter.ExportFrameAsync(timeline, frame: 12, thumbOut, StillImageFormat.Png, customWidth: 1280, customHeight: 720);
                Assert.Equal((1280, 720), (thumbRes.Width, thumbRes.Height));
                Assert.Equal(("png", 1280, 720), await ProbeImageAsync(thumbOut));
            }

            // Compare the 4 quadrant interiors between both video exports (frame index 2 = timeline frame 12) and the PNG still export.
            var videoRgb = await DecodeFrameToRgb24Async(videoOut, frameIndex: 2, width, height);
            var h264Rgb = await DecodeFrameToRgb24Async(h264Out, frameIndex: 2, width, height);
            var stillRgb = await DecodeFrameToRgb24Async(pngOut, frameIndex: 0, width, height);
            var jpgRgb = await DecodeFrameToRgb24Async(jpgOut, frameIndex: 0, width, height);

            (int X, int Y)[] samplePoints = [(width / 4, height / 4), (3 * width / 4, height / 4), (width / 4, 3 * height / 4), (3 * width / 4, 3 * height / 4)];
            foreach (var (sx, sy) in samplePoints)
            {
                var vPx = PixelAt(videoRgb, width, sx, sy);
                var hPx = PixelAt(h264Rgb, width, sx, sy);
                var sPx = PixelAt(stillRgb, width, sx, sy);
                var jPx = PixelAt(jpgRgb, width, sx, sy);

                Assert.True(MaxChannelDelta(vPx, sPx) <= 1,
                    $"Still PNG at ({sx},{sy}) differed from ProRes video export by more than 1 level: video={vPx}, still={sPx}");
                // 8-bit TV-range YUV420p + H.264 CRF quantization adds up to ~3 levels on saturated colours,
                // whereas a matrix/range mismatch (BT.601 vs BT.709 or TV vs PC) shifts by 15-30 levels.
                Assert.True(MaxChannelDelta(hPx, sPx) <= 4,
                    $"Still PNG at ({sx},{sy}) drifted from H.264 video export: h264={hPx}, still={sPx}");
                Assert.True(MaxChannelDelta(vPx, jPx) <= 4,
                    $"Still JPEG at ({sx},{sy}) drifted unexpectedly from video export: video={vPx}, jpeg={jPx}");
            }

            // Verify thumbnail 1280x720 has black pillarbox bars on the left/right edges and picture in the center.
            var thumbRgb = await DecodeFrameToRgb24Async(thumbOut, frameIndex: 0, 1280, 720);
            Assert.Equal((0, 0, 0), PixelAt(thumbRgb, 1280, 10, 360));
            Assert.Equal((0, 0, 0), PixelAt(thumbRgb, 1280, 1269, 360));
            var thumbCenterTopLeft = PixelAt(thumbRgb, 1280, 480, 200);
            Assert.True(thumbCenterTopLeft.R > 150, $"Expected red quadrant content inside padded thumbnail, got {thumbCenterTopLeft}");
        }
        finally
        {
            FfmpegFixture.DeleteTempDirectory(tempDir);
        }
    }

    // --- Shared FFmpeg test helpers ---

    private static (byte R, byte G, byte B) IndexedFrameColor(int frameIndex)
        => ((byte)(20 + frameIndex * 2), (byte)(220 - frameIndex * 2), (byte)(frameIndex % 2 == 0 ? 70 : 190));

    private static async Task WriteFrameIndexedVideoAsync(string path, int width, int height, int fps, int totalFrames)
    {
        var args = $"-hide_banner -loglevel error -y -f rawvideo -pix_fmt rgb24 -s {width}x{height} -r {fps} -i pipe:0 "
                 + "-vf setparams=color_primaries=bt709:color_trc=bt709:colorspace=bt709:range=tv "
                 + "-c:v libx264 -preset ultrafast -crf 10 -pix_fmt yuv420p -g 15 -bf 0 "
                 + $"\"{path}\"";
        using var proc = Process.Start(new ProcessStartInfo(FFmpegResolver.GetFFmpegPath(), args)
        {
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
        }) ?? throw new InvalidOperationException("Failed to start ffmpeg.");

        var stderrTask = proc.StandardError.ReadToEndAsync();
        var frameBuf = new byte[width * height * 3];
        for (var f = 0; f < totalFrames; f++)
        {
            var (r, g, b) = IndexedFrameColor(f);
            for (var p = 0; p < frameBuf.Length; p += 3)
            {
                frameBuf[p] = r;
                frameBuf[p + 1] = g;
                frameBuf[p + 2] = b;
            }
            await proc.StandardInput.BaseStream.WriteAsync(frameBuf).ConfigureAwait(false);
        }
        proc.StandardInput.Close();
        await proc.WaitForExitAsync().ConfigureAwait(false);
        var stderr = await stderrTask.ConfigureAwait(false);
        if (proc.ExitCode != 0)
            throw new InvalidOperationException($"WriteFrameIndexedVideoAsync failed: {stderr}");
    }

    private static void WriteClickTrackWav(string path, int totalFrames, int fps, int sampleRate, int[] clickFrames)
    {
        var totalSamples = (int)Math.Round(totalFrames * (sampleRate / (double)fps));
        var samples = new short[totalSamples * 2]; // stereo 16-bit PCM
        const int clickSamples = 240; // 5 ms @ 48 kHz
        foreach (var cf in clickFrames)
        {
            var start = (int)Math.Round(cf * (sampleRate / (double)fps));
            for (var i = 0; i < clickSamples && start + i < totalSamples; i++)
            {
                // Sharp 1 kHz burst with Hann envelope at high amplitude.
                var env = 0.5 * (1.0 - Math.Cos(2.0 * Math.PI * i / (clickSamples - 1)));
                var val = (short)Math.Round(Math.Sin(2.0 * Math.PI * 1000.0 * i / sampleRate) * env * 28000.0);
                samples[(start + i) * 2] = val;
                samples[(start + i) * 2 + 1] = val;
            }
        }

        using var fs = File.Create(path);
        using var bw = new BinaryWriter(fs);
        var dataBytes = samples.Length * sizeof(short);
        bw.Write("RIFF"u8);
        bw.Write(36 + dataBytes);
        bw.Write("WAVE"u8);
        bw.Write("fmt "u8);
        bw.Write(16);
        bw.Write((short)1); // PCM
        bw.Write((short)2); // stereo
        bw.Write(sampleRate);
        bw.Write(sampleRate * 2 * sizeof(short));
        bw.Write((short)(2 * sizeof(short)));
        bw.Write((short)16);
        bw.Write("data"u8);
        bw.Write(dataBytes);
        foreach (var s in samples) bw.Write(s);
    }

    private static async Task WriteFourQuadrantPngAsync(string path, int width, int height)
    {
        var rgba = new byte[width * height * 4];
        for (var y = 0; y < height; y++)
        {
            for (var x = 0; x < width; x++)
            {
                var (r, g, b) = (x < width / 2, y < height / 2) switch
                {
                    (true, true) => ((byte)180, (byte)40, (byte)55),
                    (false, true) => ((byte)35, (byte)160, (byte)70),
                    (true, false) => ((byte)45, (byte)85, (byte)190),
                    (false, false) => ((byte)150, (byte)150, (byte)150),
                };
                var idx = (y * width + x) * 4;
                rgba[idx] = r;
                rgba[idx + 1] = g;
                rgba[idx + 2] = b;
                rgba[idx + 3] = 255;
            }
        }
        using var frame = new VideoFrame(width, height, rgba, "rgba");
        var bytes = await FfmpegPngEncoder.EncodeStillAsync(frame, StillImageFormat.Png).ConfigureAwait(false);
        await File.WriteAllBytesAsync(path, bytes).ConfigureAwait(false);
    }

    private static async Task WriteGopAlignedTestSrcAsync(string path, int fps, int seconds, int width, int height, int gop)
    {
        var args = $"-hide_banner -loglevel error -y -f lavfi "
                 + $"-i testsrc2=size={width}x{height}:rate={fps}:duration={seconds} "
                 + "-vf setparams=color_primaries=bt709:color_trc=bt709:colorspace=bt709:range=tv "
                 + $"-c:v libx264 -preset ultrafast -pix_fmt yuv420p -g {gop} -keyint_min {gop} -sc_threshold 0 -bf 0 "
                 + $"\"{path}\"";
        await FfmpegFixture.RunAsync(args).ConfigureAwait(false);
    }

    internal static async Task<int> CountVideoFramesAsync(string path)
    {
        var args = $"-v error -select_streams v:0 -count_frames -show_entries stream=nb_read_frames -of csv=p=0 \"{path}\"";
        using var proc = Process.Start(new ProcessStartInfo(FFmpegResolver.GetFFprobePath(), args)
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
        }) ?? throw new InvalidOperationException("Failed to start ffprobe.");

        var stdout = await proc.StandardOutput.ReadToEndAsync().ConfigureAwait(false);
        await proc.WaitForExitAsync().ConfigureAwait(false);
        Assert.Equal(0, proc.ExitCode);
        return int.Parse(stdout.Trim(), CultureInfo.InvariantCulture);
    }

    internal static async Task<(string Codec, int Width, int Height)> ProbeImageAsync(string path)
    {
        var args = $"-v error -select_streams v:0 -show_entries stream=codec_name,width,height -of csv=p=0 \"{path}\"";
        using var proc = Process.Start(new ProcessStartInfo(FFmpegResolver.GetFFprobePath(), args)
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
        }) ?? throw new InvalidOperationException("Failed to start ffprobe.");

        var stdout = (await proc.StandardOutput.ReadToEndAsync().ConfigureAwait(false)).Trim();
        await proc.WaitForExitAsync().ConfigureAwait(false);
        Assert.Equal(0, proc.ExitCode);
        var parts = stdout.Split(',');
        return (parts[0], int.Parse(parts[1], CultureInfo.InvariantCulture), int.Parse(parts[2], CultureInfo.InvariantCulture));
    }

    private static async Task<string> ProbePixFmtAsync(string path)
    {
        var args = $"-v error -select_streams v:0 -show_entries stream=pix_fmt -of csv=p=0 \"{path}\"";
        using var proc = Process.Start(new ProcessStartInfo(FFmpegResolver.GetFFprobePath(), args)
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
        }) ?? throw new InvalidOperationException("Failed to start ffprobe.");

        var stdout = (await proc.StandardOutput.ReadToEndAsync().ConfigureAwait(false)).Trim();
        await proc.WaitForExitAsync().ConfigureAwait(false);
        Assert.Equal(0, proc.ExitCode);
        return stdout;
    }

    private static async Task<byte[]> DecodeFrameToRgb24Async(string path, int frameIndex, int width, int height)
    {
        var filter = frameIndex > 0
            ? $"-vf \"select=eq(n\\,{frameIndex}),scale=in_color_matrix=auto:out_range=full,format=rgb24\""
            : "-vf \"scale=in_color_matrix=auto:out_range=full,format=rgb24\"";
        var args = $"-hide_banner -loglevel error -i \"{path}\" {filter} -frames:v 1 -f rawvideo -pix_fmt rgb24 pipe:1";
        using var proc = Process.Start(new ProcessStartInfo(FFmpegResolver.GetFFmpegPath(), args)
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
        }) ?? throw new InvalidOperationException("Failed to start ffmpeg.");

        using var ms = new MemoryStream();
        var stdoutTask = proc.StandardOutput.BaseStream.CopyToAsync(ms);
        var stderrTask = proc.StandardError.ReadToEndAsync();
        await proc.WaitForExitAsync().ConfigureAwait(false);
        await stdoutTask.ConfigureAwait(false);
        var stderr = await stderrTask.ConfigureAwait(false);
        Assert.True(proc.ExitCode == 0, $"DecodeFrameToRgb24Async failed: {stderr}");
        var bytes = ms.ToArray();
        Assert.Equal(width * height * 3, bytes.Length);
        return bytes;
    }

    private static async Task<(byte R, byte G, byte B)> DecodeSingleFrameCenterRgbAsync(string path, int frameIndex, int width, int height)
    {
        var rgb = await DecodeFrameToRgb24Async(path, frameIndex, width, height).ConfigureAwait(false);
        return PixelAt(rgb, width, width / 2, height / 2);
    }

    private static (byte R, byte G, byte B) PixelAt(byte[] rgb, int width, int x, int y)
    {
        var i = (y * width + x) * 3;
        return (rgb[i], rgb[i + 1], rgb[i + 2]);
    }

    private static int MaxChannelDelta((byte R, byte G, byte B) a, (byte R, byte G, byte B) b)
        => Math.Max(Math.Abs(a.R - b.R), Math.Max(Math.Abs(a.G - b.G), Math.Abs(a.B - b.B)));

    private static void AssertRgbClose((byte R, byte G, byte B) expected, (byte R, byte G, byte B) actual, int tolerance, string message)
        => Assert.True(MaxChannelDelta(expected, actual) <= tolerance, $"{message}: expected={expected}, actual={actual}");

    private static async Task<float[]> DecodeMonoFloatAudioAsync(string path, int sampleRate)
    {
        var args = $"-hide_banner -loglevel error -i \"{path}\" -vn -ac 1 -ar {sampleRate} -f f32le pipe:1";
        using var proc = Process.Start(new ProcessStartInfo(FFmpegResolver.GetFFmpegPath(), args)
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
        }) ?? throw new InvalidOperationException("Failed to start ffmpeg.");

        using var ms = new MemoryStream();
        var stdoutTask = proc.StandardOutput.BaseStream.CopyToAsync(ms);
        var stderrTask = proc.StandardError.ReadToEndAsync();
        await proc.WaitForExitAsync().ConfigureAwait(false);
        await stdoutTask.ConfigureAwait(false);
        var stderr = await stderrTask.ConfigureAwait(false);
        Assert.True(proc.ExitCode == 0, $"DecodeMonoFloatAudioAsync failed: {stderr}");
        var raw = ms.ToArray();
        var pcm = new float[raw.Length / sizeof(float)];
        Buffer.BlockCopy(raw, 0, pcm, 0, pcm.Length * sizeof(float));
        return pcm;
    }

    private static List<double> FindClickPeakSeconds(float[] pcm, int sampleRate, float threshold, double minGapSeconds)
    {
        var minGapSamples = (int)Math.Round(minGapSeconds * sampleRate);
        var peaks = new List<double>();
        var i = 0;
        while (i < pcm.Length)
        {
            if (MathF.Abs(pcm[i]) >= threshold)
            {
                var windowEnd = Math.Min(pcm.Length, i + sampleRate / 50); // 20 ms window
                var bestIdx = i;
                var bestAmp = MathF.Abs(pcm[i]);
                for (var j = i + 1; j < windowEnd; j++)
                {
                    var amp = MathF.Abs(pcm[j]);
                    if (amp > bestAmp) { bestAmp = amp; bestIdx = j; }
                }
                peaks.Add(bestIdx / (double)sampleRate);
                i = bestIdx + minGapSamples;
            }
            else
            {
                i++;
            }
        }
        return peaks;
    }
}

/// <summary>
/// WP-282 MCP tool surface tests: set_timeline_marks, get_timeline marks, export_project range,
/// export_frame, and AgentToolGate / McpExternalAccessPolicy consent gating.
/// </summary>
[Collection("EnvRegistry")]
public sealed class Wp282McpMarksAndExportTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "temno-wp282-mcp-" + Guid.NewGuid().ToString("N"));
    private readonly string _downloads;

    public Wp282McpMarksAndExportTests()
    {
        _downloads = Path.Combine(_root, "Downloads");
        Directory.CreateDirectory(_root);
        Directory.CreateDirectory(_downloads);
        Environment.SetEnvironmentVariable("TEMNO_PROJECTS_DIR", Path.Combine(_root, "Projects"));
        Environment.SetEnvironmentVariable("TEMNO_REGISTRY_PATH", Path.Combine(_root, "registry.json"));
        Environment.SetEnvironmentVariable("TEMNO_DOWNLOADS_DIR", _downloads);
    }

    public void Dispose()
    {
        ProjectHub.ActiveSession = null;
        Environment.SetEnvironmentVariable("TEMNO_PROJECTS_DIR", null);
        Environment.SetEnvironmentVariable("TEMNO_REGISTRY_PATH", null);
        Environment.SetEnvironmentVariable("TEMNO_DOWNLOADS_DIR", null);
        try { Directory.Delete(_root, recursive: true); } catch { /* temp */ }
    }

    private static JsonObject Call(string tool, JsonObject? args = null)
    {
        var result = ToolExecutor.Execute(tool, args ?? []);
        Assert.False(result.IsError, $"{tool} failed: {result.Content.FirstOrDefault()?.Text}");
        var text = result.Content.First().Text!;
        return JsonNode.Parse(text)!.AsObject();
    }

    private static string Fail(string tool, JsonObject? args = null)
    {
        var result = ToolExecutor.Execute(tool, args ?? []);
        Assert.True(result.IsError, $"{tool} should have failed, got: {result.Content.FirstOrDefault()?.Text}");
        return result.Content.First().Text!;
    }

    [Fact]
    public void AgentToolGate_AndExternalAccess_GateExportFrameAndMarksProperly()
    {
        Assert.False(McpExternalAccessPolicy.IsReadOnlyTool("export_frame"));
        Assert.False(McpExternalAccessPolicy.IsReadOnlyTool("set_timeline_marks"));
        Assert.Null(AgentToolGate.ConsentFor("set_timeline_marks", "{\"inFrame\":10,\"outFrame\":40}"));

        var defaultReq = AgentToolGate.ConsentFor("export_frame", "{}")!;
        Assert.Equal(AgentToolConsentKind.Export, defaultReq.Kind);
        Assert.Contains(defaultReq.Details, d => d.Key == "Export as" && d.Value.Contains("PNG", StringComparison.Ordinal));
        Assert.Contains(defaultReq.Details, d => d.Key == "Frame" && d.Value == "Current playhead");
        Assert.Contains(defaultReq.Details, d => d.Key == "Folder" && d.Value.Contains("Downloads", StringComparison.Ordinal));

        var customReq = AgentToolGate.ConsentFor(
            "export_frame",
            "{\"frame\":42,\"format\":\"jpeg\",\"width\":1280,\"height\":720,\"outputPath\":\"D:/shots/thumb.jpg\",\"overwrite\":true}")!;
        Assert.Equal(AgentToolConsentKind.Export, customReq.Kind);
        Assert.Contains(customReq.Details, d => d.Value.Contains("JPEG", StringComparison.Ordinal));
        Assert.Contains(customReq.Details, d => d.Key == "Frame" && d.Value == "42");
        Assert.Contains(customReq.Details, d => d.Key == "Size" && d.Value == "1280 × 720");
        Assert.Contains(customReq.Details, d => d.Key == "If it exists" && d.Value == "Replaced");

        var noOverwrite = AgentToolGate.ConsentFor(
            "export_frame",
            "{\"outputPath\":\"D:/shots/thumb.png\",\"overwrite\":false}")!;
        Assert.DoesNotContain(noOverwrite.Details, d => d.Value == "Replaced");

        var rangeExportReq = AgentToolGate.ConsentFor("export_project", "{\"range\":\"inToOut\"}")!;
        Assert.Contains(rangeExportReq.Details, d => d.Key == "Range" && d.Value.Contains("In to Out", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Mcp_SetTimelineMarks_RangeExport_AndExportFrame_WorkEndToEnd()
    {
        if (!FfmpegFixture.IsAvailable) return;

        Call("new_project", new JsonObject { ["name"] = "Wp282Mcp", ["fps"] = 30, ["aspectRatio"] = "16:9", ["quality"] = "720p" });
        var matte = Call("import_media", new JsonObject
        {
            ["source"] = new JsonObject { ["matte"] = new JsonObject { ["hex"] = "#2C6BED" } },
            ["name"] = "BlueMatte",
        });
        var mediaRef = matte["mediaRef"]!.GetValue<string>();
        Call("add_clips", new JsonObject
        {
            ["entries"] = new JsonArray
            {
                new JsonObject { ["mediaRef"] = mediaRef, ["startFrame"] = 0, ["endFrame"] = 90 },
            },
        });

        // Initially get_timeline omits inFrame/outFrame.
        var tl0 = Call("get_timeline");
        Assert.Null(tl0["inFrame"]);
        Assert.Null(tl0["outFrame"]);
        var clipId = tl0["tracks"]![0]!["clips"]![0]!["id"]!.GetValue<string>();

        // Set marks, read them via get_timeline, undo, re-set by clipId.
        var marked = Call("set_timeline_marks", new JsonObject { ["inFrame"] = 15, ["outFrame"] = 60 });
        Assert.True(marked["hasMarks"]!.GetValue<bool>());
        Assert.Equal(15, marked["inFrame"]!.GetValue<int>());
        Assert.Equal(60, marked["outFrame"]!.GetValue<int>());
        Assert.Equal(15, marked["effectiveRange"]!["startFrame"]!.GetValue<int>());
        Assert.Equal(60, marked["effectiveRange"]!["endFrame"]!.GetValue<int>());

        var tl1 = Call("get_timeline");
        Assert.Equal(15, tl1["inFrame"]!.GetValue<int>());
        Assert.Equal(60, tl1["outFrame"]!.GetValue<int>());

        Call("undo");
        var tlUndone = Call("get_timeline");
        Assert.Null(tlUndone["inFrame"]);
        Assert.Null(tlUndone["outFrame"]);

        var markedClip = Call("set_timeline_marks", new JsonObject { ["clipId"] = clipId });
        Assert.Equal(0, markedClip["inFrame"]!.GetValue<int>());
        Assert.Equal(90, markedClip["outFrame"]!.GetValue<int>());

        Call("set_timeline_marks", new JsonObject { ["inFrame"] = 20, ["outFrame"] = 50 });

        // Range validation refusals.
        Assert.Contains("only to video mode", Fail("export_project", new JsonObject
        {
            ["mode"] = "fcpxml",
            ["range"] = "inToOut",
            ["outputPath"] = Path.Combine(_root, "bad.fcpxml"),
        }));
        Assert.Contains("do not combine", Fail("export_project", new JsonObject
        {
            ["mode"] = "video",
            ["range"] = "inToOut",
            ["startFrame"] = 10,
            ["outputPath"] = Path.Combine(_root, "bad.mp4"),
        }));

        // Export marked In-to-Out range [20, 50) -> 30 frames.
        var rangeOut = Path.Combine(_root, "marked_range.mp4");
        var exportRes = Call("export_project", new JsonObject
        {
            ["mode"] = "video",
            ["range"] = "inToOut",
            ["preferHardware"] = false,
            ["outputPath"] = rangeOut,
        });
        Assert.Equal("success", exportRes["status"]!.GetValue<string>());
        Assert.Equal(20, exportRes["range"]!["startFrame"]!.GetValue<int>());
        Assert.Equal(50, exportRes["range"]!["endFrame"]!.GetValue<int>());
        Assert.Equal(30, await Wp282MarksRangeStillTests.CountVideoFramesAsync(rangeOut));

        // Export explicit [10, 25) -> 15 frames, and explicit range="entire" reports [0, 90).
        var explicitOut = Path.Combine(_root, "explicit_range.mp4");
        var explicitRes = Call("export_project", new JsonObject
        {
            ["mode"] = "video",
            ["startFrame"] = 10,
            ["endFrame"] = 25,
            ["preferHardware"] = false,
            ["outputPath"] = explicitOut,
        });
        Assert.Equal(10, explicitRes["range"]!["startFrame"]!.GetValue<int>());
        Assert.Equal(25, explicitRes["range"]!["endFrame"]!.GetValue<int>());
        Assert.Equal(15, await Wp282MarksRangeStillTests.CountVideoFramesAsync(explicitOut));

        var entireOut = Path.Combine(_root, "entire_range.mp4");
        var entireRes = Call("export_project", new JsonObject
        {
            ["mode"] = "video",
            ["range"] = "entire",
            ["preferHardware"] = false,
            ["outputPath"] = entireOut,
        });
        Assert.Equal(0, entireRes["range"]!["startFrame"]!.GetValue<int>());
        Assert.Equal(90, entireRes["range"]!["endFrame"]!.GetValue<int>());
        Assert.Equal(90, await Wp282MarksRangeStillTests.CountVideoFramesAsync(entireOut));

        // export_frame with default path -> writes <project>_<timecode>.png into TEMNO_DOWNLOADS_DIR.
        var defaultFrame = Call("export_frame", new JsonObject { ["frame"] = 45 });
        var defaultPath = defaultFrame["outputPath"]!.GetValue<string>();
        Assert.StartsWith(_downloads, defaultPath, StringComparison.OrdinalIgnoreCase);
        Assert.Equal("Wp282Mcp_00-00-01-15.png", Path.GetFileName(defaultPath));
        Assert.Equal("png", defaultFrame["format"]!.GetValue<string>());
        Assert.Equal(1280, defaultFrame["width"]!.GetValue<int>());
        Assert.Equal(720, defaultFrame["height"]!.GetValue<int>());
        Assert.True(File.Exists(defaultPath));

        // Second default call does not overwrite; gains " 2".
        var defaultFrame2 = Call("export_frame", new JsonObject { ["frame"] = 45 });
        Assert.Equal("Wp282Mcp_00-00-01-15 2.png", Path.GetFileName(defaultFrame2["outputPath"]!.GetValue<string>()));

        // Custom JPEG 640x360 + overwrite=false refusal + folder refusal + inside-package refusal.
        var customJpg = Path.Combine(_root, "thumb.jpg");
        var jpgRes = Call("export_frame", new JsonObject
        {
            ["frame"] = 12,
            ["format"] = "jpeg",
            ["width"] = 640,
            ["height"] = 360,
            ["outputPath"] = customJpg,
        });
        Assert.Equal(("jpeg", 640, 360), (jpgRes["format"]!.GetValue<string>(), jpgRes["width"]!.GetValue<int>(), jpgRes["height"]!.GetValue<int>()));
        Assert.Equal(("mjpeg", 640, 360), await Wp282MarksRangeStillTests.ProbeImageAsync(customJpg));

        Assert.Contains("overwrite=false", Fail("export_frame", new JsonObject
        {
            ["frame"] = 12,
            ["outputPath"] = customJpg,
            ["overwrite"] = false,
        }));
        Assert.Contains("is a folder", Fail("export_frame", new JsonObject
        {
            ["frame"] = 12,
            ["outputPath"] = _downloads,
        }));
        Assert.Contains("project package folder", Fail("export_frame", new JsonObject
        {
            ["frame"] = 12,
            ["outputPath"] = Path.Combine(ProjectHub.ActiveSession!.PackagePath!, "inside.png"),
        }));
        Assert.Contains("does not match format", Fail("export_frame", new JsonObject
        {
            ["frame"] = 12,
            ["format"] = "jpeg",
            ["outputPath"] = Path.Combine(_root, "mismatch.png"),
        }));

        // Clear marks removes both.
        var cleared = Call("set_timeline_marks", new JsonObject { ["clear"] = "both" });
        Assert.False(cleared["hasMarks"]!.GetValue<bool>());
        Assert.Null(cleared["inFrame"]);
        Assert.Null(cleared["outFrame"]);
    }
}
