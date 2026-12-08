using System.Diagnostics;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Temno.Core.IO;
using Temno.Core.Models;
using Temno.Core.Session;
using Temno.Mcp;
using Temno.Media;
using Xunit;

namespace Temno.Core.Tests.Mcp;

/// <summary>
/// MCP contract tests for marker kind/score extensions and detect_shot_cuts,
/// detect_audio_moments, and find_similar_frames (including path/external-media safety,
/// frame mapping, atomic one-undo marker writing, and D-4 zero auto-cutting).
/// </summary>
[Collection("EnvRegistry")]
public sealed class MomentDetectionMcpTests : IDisposable
{
    private static readonly byte[] OnePixelPng = Convert.FromBase64String(
        "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mNk+A8AAQUBAScY42YAAAAASUVORK5CYII=");

    private readonly string _tempDir;
    private readonly FakeMomentBackend _backend = new();

    public MomentDetectionMcpTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "temno-moment-mcp-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
        ProjectHub.ActiveSession = null;
        ToolExecutor.MomentDetectionBackendOverride = _backend;
    }

    public void Dispose()
    {
        ToolExecutor.MomentDetectionBackendOverride = null;
        ProjectHub.ActiveSession = null;
        try
        {
            if (Directory.Exists(_tempDir))
                Directory.Delete(_tempDir, recursive: true);
        }
        catch
        {
            // Best-effort temp cleanup.
        }
    }

    [Fact]
    public void MarkerTools_SupportKindScoreEndFrame_FilterAndBulkClearByKind()
    {
        var session = ProjectSession.CreateNew();
        ProjectHub.ActiveSession = session;

        var manual = Ok("add_marker", new JsonObject { ["frame"] = 10, ["name"] = "Intro" });
        Assert.Null(manual["kind"]);
        Assert.Null(manual["score"]);
        Assert.Null(manual["endFrame"]);

        var cut = Ok("add_marker", new JsonObject
        {
            ["frame"] = 60,
            ["name"] = "Cut 1",
            ["kind"] = "shot_cut",
            ["score"] = 0.91,
        });
        Assert.Equal("shot_cut", cut["kind"]!.GetValue<string>());
        Assert.Equal(0.91, cut["score"]!.GetValue<double>());
        Assert.Null(cut["endFrame"]);

        var audio = Ok("add_marker", new JsonObject
        {
            ["frame"] = 120,
            ["name"] = "Pop",
            ["kind"] = "audio_moment",
            ["score"] = 0.65,
            ["endFrame"] = 180,
        });
        Assert.Equal("audio_moment", audio["kind"]!.GetValue<string>());
        Assert.Equal(180, audio["endFrame"]!.GetValue<int>());

        // Filter by kind and minScore.
        var onlyManual = Ok("list_markers", new JsonObject { ["kind"] = "manual" })["markers"]!.AsArray();
        Assert.Single(onlyManual);
        Assert.Equal("Intro", onlyManual[0]!["name"]!.GetValue<string>());

        var onlyCuts = Ok("list_markers", new JsonObject { ["kind"] = "shot_cut" })["markers"]!.AsArray();
        Assert.Single(onlyCuts);
        Assert.Equal(60, onlyCuts[0]!["frame"]!.GetValue<int>());

        var highScore = Ok("list_markers", new JsonObject { ["minScore"] = 0.8 })["markers"]!.AsArray();
        Assert.Single(highScore);
        Assert.Equal("Cut 1", highScore[0]!["name"]!.GetValue<string>());

        // Update kind back to manual and adjust endFrame.
        var audioId = audio["markerId"]!.GetValue<string>();
        var updated = Ok("update_marker", new JsonObject
        {
            ["markerId"] = audioId,
            ["kind"] = "manual",
            ["score"] = 0.72,
            ["endFrame"] = 200,
        });
        Assert.Null(updated["kind"]);
        Assert.Equal(0.72, updated["score"]!.GetValue<double>());
        Assert.Equal(200, updated["endFrame"]!.GetValue<int>());

        // Remove by kind clears only that kind in one undo step.
        Ok("add_marker", new JsonObject { ["frame"] = 240, ["kind"] = "shot_cut", ["score"] = 0.85 });
        var cleared = Ok("remove_marker", new JsonObject { ["kind"] = "shot_cut" });
        Assert.Equal("shot_cut", cleared["kind"]!.GetValue<string>());
        Assert.Equal(2, cleared["removedCount"]!.GetValue<int>());
        Assert.Empty(Ok("list_markers", new JsonObject { ["kind"] = "shot_cut" })["markers"]!.AsArray());
        Assert.Equal(2, Ok("list_markers", new JsonObject { ["kind"] = "manual" })["markers"]!.AsArray().Count);

        // Undo restores both removed shot_cut markers at once.
        Ok("undo", new JsonObject());
        Assert.Equal(2, Ok("list_markers", new JsonObject { ["kind"] = "shot_cut" })["markers"]!.AsArray().Count);

        // Invalid remove_marker argument combinations.
        Assert.True(ToolExecutor.Execute("remove_marker", new JsonObject()).IsError);
        Assert.True(ToolExecutor.Execute("remove_marker", new JsonObject { ["markerId"] = audioId, ["kind"] = "shot_cut" }).IsError);
    }

    [Fact]
    public void DetectShotCuts_ReturnsScoredRanges_RespectsFadesAndCache_NeverCutsClips()
    {
        var (session, mediaId, _) = CreateSessionWithVideoClip(fps: 30, clipStartFrame: 100, trimStartFrame: 30, durationFrames: 300, speed: 1.0);
        session.ActiveTimeline.Markers.Add(new Marker { Frame = 5, Name = "Keep Manual", Color = "green" });
        session.ActiveTimeline.Markers.Add(new Marker { Frame = 20, Name = "Keep Audio", Kind = MarkerKinds.AudioMoment, Score = 0.9, EndFrame = 50 });

        _backend.ShotCutMoments =
        [
            new MomentDetectionItem(2.0, 2.0, 2.0, 0.93, MarkerKinds.ShotCut, "hard_cut", Label: "Hard cut"),
            new MomentDetectionItem(4.0, 5.0, 4.5, 0.78, MarkerKinds.ShotCut, "dissolve", Label: "Dissolve"),
            new MomentDetectionItem(0.2, 0.2, 0.2, 0.85, MarkerKinds.ShotCut, "hard_cut", Label: "Before trim"),
        ];

        // Default writeMarkers=false writes nothing and never mutates clips or undo stack.
        var first = Ok("detect_shot_cuts", new JsonObject
        {
            ["mediaRef"] = mediaId,
            ["sensitivity"] = 0.6,
            ["includeFades"] = true,
            ["minScore"] = 0.5,
        });
        Assert.Equal("media", first["subject"]!.GetValue<string>());
        Assert.Equal("shot_cut", first["kind"]!.GetValue<string>());
        Assert.False(first["cached"]!.GetValue<bool>());
        Assert.Equal(0, first["markersWritten"]!.GetValue<int>());
        Assert.Equal(3, first["count"]!.GetValue<int>());
        Assert.Equal(2, session.ActiveTimeline.Markers.Count);
        Assert.Single(session.ActiveTimeline.Tracks[0].Clips);
        Assert.Equal(300, session.ActiveTimeline.Tracks[0].Clips[0].DurationFrames);

        // includeFades=false filters out dissolve; second run reports cached=true.
        var second = Ok("detect_shot_cuts", new JsonObject
        {
            ["mediaRef"] = mediaId,
            ["includeFades"] = false,
            ["writeMarkers"] = true,
            ["replaceExistingKind"] = true,
        });
        Assert.True(second["cached"]!.GetValue<bool>());
        Assert.Equal(2, second["count"]!.GetValue<int>());
        // Only the cut at 2.0s falls inside the trimmed clip window [1.0s, 11.0s):
        // frame = 100 + (2.0 * 30 - 30) / 1.0 = 130.
        Assert.Equal(1, second["markersWritten"]!.GetValue<int>());
        var writtenCuts = session.ActiveTimeline.Markers.Where(m => m.Kind == MarkerKinds.ShotCut).ToList();
        Assert.Single(writtenCuts);
        Assert.Equal(130, writtenCuts[0].Frame);
        Assert.Equal(0.93, writtenCuts[0].Score);
        Assert.Null(writtenCuts[0].EndFrame);
        Assert.Equal("Hard cut · 93% · Match Set", writtenCuts[0].Note);
        Assert.DoesNotContain("hard_cut", writtenCuts[0].Note ?? "", StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(mediaId, writtenCuts[0].Note ?? "", StringComparison.OrdinalIgnoreCase);

        // Manual + audio markers and timeline clips remain untouched (D-4: zero auto-cutting).
        Assert.Single(session.ActiveTimeline.Markers, m => m.Kind is null);
        Assert.Single(session.ActiveTimeline.Markers, m => m.Kind == MarkerKinds.AudioMoment);
        Assert.Single(session.ActiveTimeline.Tracks[0].Clips);
        Assert.Equal(300, session.ActiveTimeline.Tracks[0].Clips[0].DurationFrames);
    }

    [Fact]
    public void DetectAudioMoments_ReturnsPerTrackBuckets_WritesSpanMarkersWithoutDuplicates()
    {
        var (session, mediaId, _) = CreateSessionWithVideoClip(fps: 30, clipStartFrame: 0, trimStartFrame: 0, durationFrames: 600, speed: 1.0);
        // Add linked audio clip at same range to ensure mediaRef mode doesn't double-write markers.
        var audioTrack = session.ActiveTimeline.Tracks.First(t => t.Type == ClipType.audio);
        var audioTrackIndex = session.ActiveTimeline.Tracks.IndexOf(audioTrack);
        audioTrack.Clips.Add(new Clip
        {
            Id = "AUDIO-CLIP-1",
            MediaRef = mediaId,
            MediaType = ClipType.audio,
            SourceClipType = ClipType.video,
            StartFrame = 0,
            DurationFrames = 600,
        });

        _backend.AudioMoments =
        [
            new MomentDetectionItem(3.0, 5.5, 4.1, 0.89, MarkerKinds.AudioMoment, "loudness_jump", TrackIndex: audioTrackIndex, Label: "Crowd pop"),
            new MomentDetectionItem(10.0, 12.0, 11.0, 0.74, MarkerKinds.AudioMoment, "loudness_jump", TrackIndex: audioTrackIndex, Label: "Commentary spike"),
        ];

        // Timeline mode per-track response + marker write.
        var timelineRes = Ok("detect_audio_moments", new JsonObject
        {
            ["timeline"] = true,
            ["perTrack"] = true,
            ["minScore"] = 0.5,
            ["minDurationSeconds"] = 0.4,
            ["mergeGapSeconds"] = 1.0,
            ["writeMarkers"] = true,
        });
        Assert.Equal("timeline", timelineRes["subject"]!.GetValue<string>());
        Assert.True(timelineRes["perTrack"]!.GetValue<bool>());
        Assert.Equal(2, timelineRes["count"]!.GetValue<int>());
        Assert.Equal(2, timelineRes["markersWritten"]!.GetValue<int>());
        var tracks = timelineRes["tracks"]!.AsArray();
        Assert.Single(tracks);
        Assert.Equal(audioTrackIndex, tracks[0]!["trackIndex"]!.GetValue<int>());
        Assert.Equal(2, tracks[0]!["count"]!.GetValue<int>());
        Assert.Equal("Crowd pop", timelineRes["moments"]![0]!["label"]!.GetValue<string>());

        var written = session.ActiveTimeline.Markers.Where(m => m.Kind == MarkerKinds.AudioMoment).OrderBy(m => m.Frame).ToList();
        Assert.Equal(2, written.Count);
        Assert.Equal(90, written[0].Frame);
        Assert.Equal(165, written[0].EndFrame);
        Assert.All(written, marker => Assert.Equal("Audio moment (A1)", marker.Name));
        Assert.Equal("89% · Track A1", written[0].Note);

        // Media mode with linked A/V clips writes only 2 markers (not 4) with human asset name.
        var mediaRes = Ok("detect_audio_moments", new JsonObject
        {
            ["mediaRef"] = mediaId,
            ["writeMarkers"] = true,
            ["replaceExistingKind"] = true,
        });
        Assert.Equal(2, mediaRes["markersWritten"]!.GetValue<int>());
        var mediaAudioMarkers = session.ActiveTimeline.Markers
            .Where(m => m.Kind == MarkerKinds.AudioMoment)
            .OrderBy(m => m.Frame)
            .ToList();
        Assert.Equal(2, mediaAudioMarkers.Count);
        Assert.All(mediaAudioMarkers, marker => Assert.Equal("Audio moment", marker.Name));
        Assert.Equal("89% · Match Set", mediaAudioMarkers[0].Note);
        Assert.DoesNotContain("loudness_jump", mediaAudioMarkers[0].Note ?? "", StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(mediaId, mediaAudioMarkers[0].Note ?? "", StringComparison.OrdinalIgnoreCase);

        // Invalid combinations.
        Assert.True(ToolExecutor.Execute("detect_audio_moments", new JsonObject { ["mediaRef"] = mediaId, ["trackIndex"] = audioTrackIndex }).IsError);
        Assert.True(ToolExecutor.Execute("detect_audio_moments", new JsonObject { ["timeline"] = true, ["trackIndex"] = 0 }).IsError); // V1 is video
    }

    [Fact]
    public void FindSimilarFrames_SupportsMediaRefAndExampleImagePath_EnforcesExternalMediaSafety()
    {
        var (session, mediaId, mediaPath) = CreateSessionWithVideoClip(fps: 30, clipStartFrame: 60, trimStartFrame: 0, durationFrames: 300, speed: 1.0);
        var examplePng = Path.Combine(_tempDir, "ko-example.png");
        File.WriteAllBytes(examplePng, OnePixelPng);

        _backend.VisualBackendName = "siglip2";
        _backend.VisualMatches =
        [
            new MomentDetectionItem(2.0, 3.0, 2.5, 0.94, MarkerKinds.VisualMatch, "visual_match", MediaRef: mediaId, Label: "K.O."),
        ];

        // Example via image path + timeline: true maps source [2s, 3s] -> timeline [120, 150].
        var byImage = Ok("find_similar_frames", new JsonObject
        {
            ["timeline"] = true,
            ["exampleImagePath"] = examplePng,
            ["minScore"] = 0.75,
            ["sampleFps"] = 2.0,
            ["maxResults"] = 20,
            ["writeMarkers"] = true,
        });
        Assert.Equal("siglip2", byImage["backend"]!.GetValue<string>());
        Assert.Equal("timeline", byImage["subject"]!.GetValue<string>());
        Assert.Equal(1, byImage["markersWritten"]!.GetValue<int>());
        var matchMarker = session.ActiveTimeline.Markers.Single(m => m.Kind == MarkerKinds.VisualMatch);
        Assert.Equal(120, matchMarker.Frame);
        Assert.Equal(150, matchMarker.EndFrame);
        Assert.Equal(0.94, matchMarker.Score);
        Assert.Equal("Visual match · 94% · Match Set", matchMarker.Note);
        Assert.DoesNotContain("visual_match", matchMarker.Note ?? "", StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(mediaId, matchMarker.Note ?? "", StringComparison.OrdinalIgnoreCase);

        // Example via short UUID prefix of exampleMediaRef expands cleanly via ToolIdShortener,
        // and outgoing UUIDs shorten back to their unique prefix.
        var shortPrefix = mediaId[..8];
        var byShortRef = Ok("find_similar_frames", new JsonObject
        {
            ["mediaRef"] = shortPrefix,
            ["exampleMediaRef"] = shortPrefix,
            ["exampleTimeSeconds"] = 2.5,
        });
        Assert.Equal(mediaId, _backend.LastVisualRequest!.Assets.Single().MediaRef);
        Assert.Equal(mediaPath, _backend.LastVisualRequest!.ExampleMediaPath);
        Assert.Equal(shortPrefix, byShortRef["mediaRef"]!.GetValue<string>());
        Assert.True(byShortRef["cached"]!.GetValue<bool>());

        // Untrusted exampleImagePath rejections.
        var txtPath = Path.Combine(_tempDir, "notes.txt");
        File.WriteAllText(txtPath, "not an image");
        foreach (var badPath in new[]
                 {
                     "relative/ko.png",
                     @"\\?\C:\temp\ko.png",
                     examplePng + ":ads",
                     txtPath,
                     _tempDir,
                     Path.Combine(_tempDir, "missing.png"),
                 })
        {
            var err = ToolExecutor.Execute("find_similar_frames", new JsonObject { ["exampleImagePath"] = badPath });
            Assert.True(err.IsError, $"Expected error for bad exampleImagePath: {badPath}");
        }

        // Reject both or neither example spec, and exampleImagePath + exampleTimeSeconds.
        Assert.True(ToolExecutor.Execute("find_similar_frames", new JsonObject()).IsError);
        Assert.True(ToolExecutor.Execute("find_similar_frames", new JsonObject
        {
            ["exampleMediaRef"] = mediaId,
            ["exampleImagePath"] = examplePng,
        }).IsError);
        Assert.True(ToolExecutor.Execute("find_similar_frames", new JsonObject
        {
            ["exampleImagePath"] = examplePng,
            ["exampleTimeSeconds"] = 1.0,
        }).IsError);
    }

    [Fact]
    public void FindSimilarFrames_TimelineMode_AppliesMaxResultsAfterClipMapping_NotBefore()
    {
        // Placed clip starts at frame 60, trimmed to source [3.0s, 13.0s) (TrimStartFrame=90 @ 30fps).
        var (session, mediaId, _) = CreateSessionWithVideoClip(
            fps: 30, clipStartFrame: 60, trimStartFrame: 90, durationFrames: 300, speed: 1.0);
        session.ActiveTimeline.Markers.Add(new Marker
        {
            Frame = 15,
            Name = "Prior Match",
            Kind = MarkerKinds.VisualMatch,
            Score = 0.7,
        });
        var examplePng = Path.Combine(_tempDir, "ko-ref.png");
        File.WriteAllBytes(examplePng, OnePixelPng);

        // Trimmed-away match (0.5..1.5s) scores higher than placed match (5.0..6.0s).
        _backend.VisualBackendName = "siglip2";
        _backend.VisualMatches =
        [
            new MomentDetectionItem(0.5, 1.5, 1.0, 0.99, MarkerKinds.VisualMatch, "visual_match", MediaRef: mediaId, Label: "Trimmed Out"),
            new MomentDetectionItem(5.0, 6.0, 5.5, 0.85, MarkerKinds.VisualMatch, "visual_match", MediaRef: mediaId, Label: "In Scope K.O."),
        ];

        var res = Ok("find_similar_frames", new JsonObject
        {
            ["timeline"] = true,
            ["exampleImagePath"] = examplePng,
            ["maxResults"] = 1,
            ["writeMarkers"] = true,
            ["replaceExistingKind"] = true,
        });

        // Source detector must not be prematurely capped before clip mapping.
        Assert.Null(_backend.LastVisualRequest!.MaxResults);
        Assert.Equal(1, res["count"]!.GetValue<int>());
        Assert.Equal(1, res["markersWritten"]!.GetValue<int>());

        // Source 5.0..6.0s -> timeline 60 + (150 - 90)..60 + (180 - 90) = 120..150.
        var row = Assert.Single(res["moments"]!.AsArray())!;
        Assert.Equal(120, row["startFrame"]!.GetValue<int>());
        Assert.Equal(150, row["endFrame"]!.GetValue<int>());
        Assert.Equal(0.85, row["score"]!.GetValue<double>());

        var written = Assert.Single(session.ActiveTimeline.Markers, m => m.Kind == MarkerKinds.VisualMatch);
        Assert.Equal(120, written.Frame);
        Assert.Equal(150, written.EndFrame);
        Assert.Equal(0.85, written.Score);
    }

    [Fact]
    public void FindSimilarFrames_ExampleImagePath_RejectsJunctionedAncestorDirectory()
    {
        CreateSessionWithVideoClip(fps: 30, clipStartFrame: 0, trimStartFrame: 0, durationFrames: 300, speed: 1.0);
        var realDir = Path.Combine(_tempDir, "real-images");
        var junctionDir = Path.Combine(_tempDir, "junction-images");
        Directory.CreateDirectory(realDir);
        var realPng = Path.Combine(realDir, "ko.png");
        File.WriteAllBytes(realPng, OnePixelPng);

        using (var mklink = Process.Start(new ProcessStartInfo("cmd.exe", $"/c mklink /J \"{junctionDir}\" \"{realDir}\"")
               {
                   UseShellExecute = false,
                   CreateNoWindow = true,
                   RedirectStandardOutput = true,
                   RedirectStandardError = true,
               })!)
        {
            mklink.WaitForExit();
            Assert.Equal(0, mklink.ExitCode);
        }

        try
        {
            // Direct path succeeds; path traversing a directory junction is rejected even though leaf is a regular file.
            var direct = Ok("find_similar_frames", new JsonObject { ["exampleImagePath"] = realPng });
            Assert.Equal("ok", direct["status"]!.GetValue<string>());

            var viaJunction = Path.Combine(junctionDir, "ko.png");
            Assert.True(File.Exists(viaJunction));
            var err = ToolExecutor.Execute("find_similar_frames", new JsonObject { ["exampleImagePath"] = viaJunction });
            Assert.True(err.IsError);
            Assert.Contains("reparse point", err.Content[0].Text, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            if (Directory.Exists(junctionDir))
                Directory.Delete(junctionDir);
        }
    }

    [Fact]
    public void RestrictedExternalMedia_IsRefusedOnExplicitRef_AndSkippedOnLibraryScan()
    {
        var packageDir = Path.Combine(_tempDir, "Restricted.temno");
        var externalVideo = Path.Combine(_tempDir, "outside.mp4");
        File.WriteAllBytes(externalVideo, [0, 1, 2, 3]);
        var examplePng = Path.Combine(_tempDir, "example.png");
        File.WriteAllBytes(examplePng, OnePixelPng);

        var creator = ProjectSession.CreateNew();
        var externalId = Guid.NewGuid().ToString().ToUpperInvariant();
        creator.Manifest.Entries.Add(new MediaManifestEntry
        {
            Id = externalId,
            Name = "Outside Clip",
            Type = ClipType.video,
            Source = MediaSource.External(externalVideo),
            Duration = 10.0,
            HasAudio = true,
        });
        creator.Save(packageDir);

        // Opening from disk enforces restricted external-media checks.
        var restricted = ProjectSession.Open(packageDir);
        ProjectHub.ActiveSession = restricted;

        var shotErr = ToolExecutor.Execute("detect_shot_cuts", new JsonObject { ["mediaRef"] = externalId });
        Assert.True(shotErr.IsError);
        Assert.Contains("outside the project", shotErr.Content[0].Text, StringComparison.OrdinalIgnoreCase);

        var audioErr = ToolExecutor.Execute("detect_audio_moments", new JsonObject { ["mediaRef"] = externalId });
        Assert.True(audioErr.IsError);
        Assert.Contains("outside the project", audioErr.Content[0].Text, StringComparison.OrdinalIgnoreCase);

        var simExplicitErr = ToolExecutor.Execute("find_similar_frames", new JsonObject
        {
            ["mediaRef"] = externalId,
            ["exampleImagePath"] = examplePng,
        });
        Assert.True(simExplicitErr.IsError);
        Assert.Contains("outside the project", simExplicitErr.Content[0].Text, StringComparison.OrdinalIgnoreCase);

        // Library scan skips the unallowed external file cleanly and reports skippedBlocked=1.
        _backend.VisualMatches = [];
        var scan = Ok("find_similar_frames", new JsonObject { ["exampleImagePath"] = examplePng });
        Assert.Equal("library", scan["subject"]!.GetValue<string>());
        Assert.Equal(1, scan["skippedBlocked"]!.GetValue<int>());
        Assert.Empty(_backend.LastVisualRequest!.Assets);
    }

    [Fact]
    public void MomentMarkers_UsePlainEditorLabelsForTransitionsAndOmitBlankMediaName()
    {
        var (session, mediaId, _) = CreateSessionWithVideoClip(fps: 30, clipStartFrame: 0, trimStartFrame: 0, durationFrames: 600, speed: 1.0);
        session.Manifest.Entries[0].Name = "   ";

        _backend.ShotCutMoments =
        [
            new MomentDetectionItem(1.0, 2.0, 1.5, 0.82, MarkerKinds.ShotCut, "fade_in", Label: "Fade in"),
            new MomentDetectionItem(3.0, 4.0, 3.5, 0.76, MarkerKinds.ShotCut, "fade_out", Label: "Fade out"),
            new MomentDetectionItem(5.0, 6.0, 5.5, 0.88, MarkerKinds.ShotCut, "dissolve", Label: "Dissolve"),
        ];

        var res = Ok("detect_shot_cuts", new JsonObject
        {
            ["mediaRef"] = mediaId,
            ["includeFades"] = true,
            ["writeMarkers"] = true,
        });
        Assert.Equal(3, res["markersWritten"]!.GetValue<int>());
        var notes = session.ActiveTimeline.Markers
            .Where(m => m.Kind == MarkerKinds.ShotCut)
            .OrderBy(m => m.Frame)
            .Select(m => m.Note)
            .ToList();

        Assert.Equal(["Fade in · 82%", "Fade out · 76%", "Dissolve · 88%"], notes);
        Assert.All(notes, n => Assert.DoesNotContain(mediaId, n ?? "", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void NewMomentTools_AreOffDispatcher_AndExcludedFromReadOnlyTools()
    {
        foreach (var tool in new[] { "detect_shot_cuts", "detect_audio_moments", "find_similar_frames" })
        {
            Assert.Contains(tool, ToolExecutor.ToolsThatRunOffDispatcher);
            Assert.False(McpExternalAccessPolicy.IsReadOnlyTool(tool), $"{tool} can write markers and must not be read-only.");
        }
    }

    [Fact]
    public async Task EndToEnd_RealDefaultBackend_CachesAndWritesAllThreeMomentKindsWithoutCutting()
    {
        var savedMomentCache = Environment.GetEnvironmentVariable("TEMNO_MOMENT_CACHE_DIR");
        var savedVisualCache = Environment.GetEnvironmentVariable("TEMNO_VISUAL_SEARCH_CACHE_DIR");
        var momentCacheDir = Path.Combine(_tempDir, "moment-cache");
        var visualCacheDir = Path.Combine(_tempDir, "visual-cache");
        Environment.SetEnvironmentVariable("TEMNO_MOMENT_CACHE_DIR", momentCacheDir);
        Environment.SetEnvironmentVariable("TEMNO_VISUAL_SEARCH_CACHE_DIR", visualCacheDir);
        ToolExecutor.MomentDetectionBackendOverride = null;

        try
        {
            var videoPath = Path.Combine(_tempDir, "e2e-moments.mp4");
            await CreateSyntheticAvFixtureAsync(videoPath);

            var session = ProjectSession.CreateNew(fps: 24);
            var mediaId = Guid.NewGuid().ToString().ToUpperInvariant();
            session.Manifest.Entries.Add(new MediaManifestEntry
            {
                Id = mediaId,
                Name = "Synthetic Match",
                Type = ClipType.video,
                Source = MediaSource.External(videoPath),
                Duration = 8.0,
                HasAudio = true,
            });
            session.ActiveTimeline.Tracks[0].Clips.Add(new Clip
            {
                Id = Guid.NewGuid().ToString().ToUpperInvariant(),
                MediaRef = mediaId,
                MediaType = ClipType.video,
                SourceClipType = ClipType.video,
                StartFrame = 0,
                DurationFrames = 192,
                Speed = 1.0,
            });
            // Leave A1 empty so a request for A2 distinguishes the header label from the detector's ordinal.
            var audioTrack = session.ActiveTimeline.Tracks.Where(t => t.Type == ClipType.audio).ElementAt(1);
            var audioTrackIndex = session.ActiveTimeline.Tracks.IndexOf(audioTrack);
            audioTrack.Clips.Add(new Clip
            {
                Id = Guid.NewGuid().ToString().ToUpperInvariant(),
                MediaRef = mediaId,
                MediaType = ClipType.audio,
                SourceClipType = ClipType.video,
                StartFrame = 0,
                DurationFrames = 192,
                Speed = 1.0,
            });
            session.ActiveTimeline.Markers.Add(new Marker { Frame = 3, Name = "Manual Anchor", Color = "green" });
            ProjectHub.ActiveSession = session;

            // 1) Shot cuts: cold -> warm cache hit + writeMarkers.
            var cutsCold = Ok("detect_shot_cuts", new JsonObject
            {
                ["mediaRef"] = mediaId,
                ["includeFades"] = false,
                ["writeMarkers"] = false,
            });
            Assert.False(cutsCold["cached"]!.GetValue<bool>());
            var cutMoments = cutsCold["moments"]!.AsArray();
            Assert.True(cutMoments.Count >= 3, $"Expected >= 3 hard cuts, got {cutMoments.Count}: {cutsCold.ToJsonString()}");
            Assert.Contains(cutMoments, m => Math.Abs(m!["peakSeconds"]!.GetValue<double>() - 2.0) <= 0.35);
            Assert.Contains(cutMoments, m => Math.Abs(m!["peakSeconds"]!.GetValue<double>() - 4.0) <= 0.35);
            Assert.Contains(cutMoments, m => Math.Abs(m!["peakSeconds"]!.GetValue<double>() - 6.0) <= 0.35);
            Assert.Equal(0, cutsCold["markersWritten"]!.GetValue<int>());

            var cutsWarm = Ok("detect_shot_cuts", new JsonObject
            {
                ["mediaRef"] = mediaId,
                ["includeFades"] = false,
                ["writeMarkers"] = true,
            });
            Assert.True(cutsWarm["cached"]!.GetValue<bool>());
            Assert.True(cutsWarm["markersWritten"]!.GetValue<int>() >= 3);

            // 2) Audio moments: cold -> warm cache hit + span markers.
            var audioCold = Ok("detect_audio_moments", new JsonObject
            {
                ["mediaRef"] = mediaId,
                ["minScore"] = 0.2,
                ["minDurationSeconds"] = 0.3,
                ["writeMarkers"] = false,
            });
            Assert.False(audioCold["cached"]!.GetValue<bool>());
            var audioMoments = audioCold["moments"]!.AsArray();
            Assert.NotEmpty(audioMoments);
            Assert.Contains(audioMoments, m =>
                m!["startSeconds"]!.GetValue<double>() <= 5.5 && m["endSeconds"]!.GetValue<double>() >= 4.0);

            var audioWarm = Ok("detect_audio_moments", new JsonObject
            {
                ["mediaRef"] = mediaId,
                ["minScore"] = 0.2,
                ["minDurationSeconds"] = 0.3,
                ["writeMarkers"] = true,
            });
            Assert.True(audioWarm["cached"]!.GetValue<bool>());
            AssertWrittenAudioMoments(session, audioWarm, "Track 1 (eng)", "Audio moment", "Synthetic Match");
            Assert.Contains(session.ActiveTimeline.Markers, m => m.Kind == MarkerKinds.AudioMoment && m.EndFrame > m.Frame);

            // 3) Similar frames: cold -> warm cache hit + visual_match markers.
            var simCold = Ok("find_similar_frames", new JsonObject
            {
                ["mediaRef"] = mediaId,
                ["exampleMediaRef"] = mediaId,
                ["exampleTimeSeconds"] = 3.0,
                ["sampleFps"] = 2.0,
                ["writeMarkers"] = false,
            });
            Assert.False(simCold["cached"]!.GetValue<bool>());
            var backendName = simCold["backend"]!.GetValue<string>();
            Assert.True(backendName is "siglip2" or "perceptual_hash_fallback", $"Unexpected backend '{backendName}'");
            var simMoments = simCold["moments"]!.AsArray();
            Assert.NotEmpty(simMoments);
            Assert.Contains(simMoments, m =>
                m!["startSeconds"]!.GetValue<double>() <= 4.0 && m["endSeconds"]!.GetValue<double>() >= 2.0);
            Assert.Contains(simMoments, m =>
                m!["startSeconds"]!.GetValue<double>() <= 8.0 && m["endSeconds"]!.GetValue<double>() >= 6.0);

            var simWarm = Ok("find_similar_frames", new JsonObject
            {
                ["mediaRef"] = mediaId,
                ["exampleMediaRef"] = mediaId,
                ["exampleTimeSeconds"] = 3.0,
                ["sampleFps"] = 2.0,
                ["writeMarkers"] = true,
            });
            Assert.True(simWarm["cached"]!.GetValue<bool>());
            Assert.True(simWarm["markersWritten"]!.GetValue<int>() >= 1);

            // 4) Timeline-mode dispatch through real ShotCutDetector.DetectTimelineAsync &
            // AudioMomentDetector.DetectTimelineAsync + timeline find_similar_frames.
            var tlCuts = Ok("detect_shot_cuts", new JsonObject { ["timeline"] = true, ["includeFades"] = false });
            Assert.Equal("timeline", tlCuts["subject"]!.GetValue<string>());
            Assert.True(tlCuts["count"]!.GetValue<int>() >= 3);

            var tlAudio = Ok("detect_audio_moments", new JsonObject
            {
                ["timeline"] = true,
                ["trackIndex"] = audioTrackIndex,
                ["minScore"] = 0.2,
                ["minDurationSeconds"] = 0.3,
                ["writeMarkers"] = true,
                ["replaceExistingKind"] = true,
            });
            Assert.Equal("timeline", tlAudio["subject"]!.GetValue<string>());
            AssertWrittenAudioMoments(session, tlAudio, "Audio 1", "Audio moment (A2)", "Track A2");

            var mixAudio = Ok("detect_audio_moments", new JsonObject
            {
                ["timeline"] = true,
                ["perTrack"] = false,
                ["minScore"] = 0.2,
                ["minDurationSeconds"] = 0.3,
                ["writeMarkers"] = true,
                ["replaceExistingKind"] = true,
            });
            AssertWrittenAudioMoments(session, mixAudio, "Timeline Mix", "Audio moment");

            var tlSim = Ok("find_similar_frames", new JsonObject
            {
                ["timeline"] = true,
                ["exampleMediaRef"] = mediaId,
                ["exampleTimeSeconds"] = 3.0,
                ["sampleFps"] = 2.0,
            });
            Assert.Equal("timeline", tlSim["subject"]!.GetValue<string>());
            Assert.True(tlSim["cached"]!.GetValue<bool>());
            Assert.NotEmpty(tlSim["moments"]!.AsArray());

            var unplacedId = Guid.NewGuid().ToString().ToUpperInvariant();
            session.Manifest.Entries.Add(new MediaManifestEntry
            {
                Id = unplacedId,
                Name = "Unplaced Match",
                Type = ClipType.video,
                Source = MediaSource.External(videoPath),
                Duration = 8.0,
                HasAudio = true,
            });
            var unplacedAudio = Ok("detect_audio_moments", new JsonObject
            {
                ["mediaRef"] = unplacedId,
                ["minScore"] = 0.2,
                ["minDurationSeconds"] = 0.3,
                ["writeMarkers"] = true,
                ["replaceExistingKind"] = true,
            });
            Assert.Contains("Media is not placed on the active timeline", unplacedAudio["note"]!.GetValue<string>());
            AssertWrittenAudioMoments(session, unplacedAudio, "Track 1 (eng)", "Audio moment", "Unplaced Match");

            // D-4 invariants: manual marker + all 3 detected kinds coexist, and ZERO clips were cut.
            Assert.Single(session.ActiveTimeline.Markers, m => m.Kind is null && m.Name == "Manual Anchor");
            Assert.Contains(session.ActiveTimeline.Markers, m => m.Kind == MarkerKinds.ShotCut);
            Assert.Contains(session.ActiveTimeline.Markers, m => m.Kind == MarkerKinds.AudioMoment);
            Assert.Contains(session.ActiveTimeline.Markers, m => m.Kind == MarkerKinds.VisualMatch);
            Assert.Single(session.ActiveTimeline.Tracks[0].Clips);
            Assert.Equal(192, session.ActiveTimeline.Tracks[0].Clips[0].DurationFrames);
            Assert.Single(audioTrack.Clips);
            Assert.Equal(192, audioTrack.Clips[0].DurationFrames);
        }
        finally
        {
            ToolExecutor.MomentDetectionBackendOverride = _backend;
            Environment.SetEnvironmentVariable("TEMNO_MOMENT_CACHE_DIR", savedMomentCache);
            Environment.SetEnvironmentVariable("TEMNO_VISUAL_SEARCH_CACHE_DIR", savedVisualCache);
        }
    }

    private static void AssertWrittenAudioMoments(
        ProjectSession session, JsonObject result, string detectorSource, string markerName, string? noteSource = null)
    {
        var moments = result["moments"]!.AsArray();
        Assert.NotEmpty(moments);
        Assert.All(moments, moment => Assert.Matches(
            $@"^{Regex.Escape(detectorSource)} \(\+\d+\.\d LU\)$",
            moment!["label"]!.GetValue<string>()));

        var markers = session.ActiveTimeline.Markers.Where(m => m.Kind == MarkerKinds.AudioMoment).ToArray();
        Assert.NotEmpty(markers);
        Assert.Equal(result["markersWritten"]!.GetValue<int>(), markers.Length);
        Assert.All(markers, marker =>
        {
            Assert.Equal(markerName, marker.Name);
            Assert.NotNull(marker.Note);
            Assert.DoesNotContain("Audio moment", marker.Note);
            if (noteSource is not null)
                Assert.EndsWith($" · {noteSource}", marker.Note);
        });
    }

    private static async Task CreateSyntheticAvFixtureAsync(string outputPath)
    {
        var ffmpeg = FFmpegResolver.GetFFmpegPath();
        // 8s @ 24fps: 0..2s red, 2..4s smptebars, 4..6s testsrc2, 6..8s smptebars (cuts at 2/4/6s; visual repeat at 2..4 & 6..8s)
        // plus steady quiet audio with a +24 dB hype burst at 4.0..5.5s.
        const string filter =
            "color=c=0xCC2222:s=320x180:d=2:r=24[v0];" +
            "smptebars=s=320x180:d=2:r=24[v1];" +
            "testsrc2=s=320x180:d=2:r=24[v2];" +
            "smptebars=s=320x180:d=2:r=24[v3];" +
            "[v0][v1][v2][v3]concat=n=4:v=1:a=0,format=yuv420p[v];" +
            "sine=f=440:sample_rate=48000:duration=8,aformat=channel_layouts=stereo," +
            "volume='if(between(t,4.0,5.5),0.75,0.03)':eval=frame[a]";

        var startInfo = new ProcessStartInfo(ffmpeg)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardError = true,
        };
        foreach (var arg in new[]
                 {
                     "-y", "-hide_banner", "-loglevel", "error",
                     "-filter_complex", filter,
                     "-map", "[v]", "-map", "[a]",
                     "-c:v", "libx264", "-preset", "ultrafast", "-g", "12",
                     "-c:a", "aac", "-b:a", "128k", "-metadata:s:a:0", "language=eng",
                     outputPath,
                 })
        {
            startInfo.ArgumentList.Add(arg);
        }

        using var process = Process.Start(startInfo) ?? throw new InvalidOperationException("Failed to start ffmpeg.");
        var stderr = await process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();
        Assert.True(process.ExitCode == 0, $"FFmpeg fixture generation failed ({process.ExitCode}): {stderr}");
    }

    private (ProjectSession Session, string MediaId, string FilePath) CreateSessionWithVideoClip(
        int fps, int clipStartFrame, int trimStartFrame, int durationFrames, double speed)
    {
        var session = ProjectSession.CreateNew(fps: fps);
        var mediaPath = Path.Combine(_tempDir, $"clip-{Guid.NewGuid():N}.mp4");
        File.WriteAllBytes(mediaPath, [0x00, 0x00, 0x00, 0x18]);
        var mediaId = Guid.NewGuid().ToString().ToUpperInvariant();
        session.Manifest.Entries.Add(new MediaManifestEntry
        {
            Id = mediaId,
            Name = "Match Set",
            Type = ClipType.video,
            Source = MediaSource.External(mediaPath),
            Duration = 30.0,
            HasAudio = true,
        });
        session.ActiveTimeline.Tracks[0].Clips.Add(new Clip
        {
            Id = Guid.NewGuid().ToString().ToUpperInvariant(),
            MediaRef = mediaId,
            MediaType = ClipType.video,
            SourceClipType = ClipType.video,
            StartFrame = clipStartFrame,
            TrimStartFrame = trimStartFrame,
            DurationFrames = durationFrames,
            Speed = speed,
        });
        ProjectHub.ActiveSession = session;
        return (session, mediaId, mediaPath);
    }

    private static JsonObject Ok(string tool, JsonObject args)
    {
        var res = ToolExecutor.Execute(tool, args);
        Assert.False(res.IsError, res.Content[0].Text);
        return JsonNode.Parse(res.Content[0].Text!)!.AsObject();
    }

    private sealed class FakeMomentBackend : IMomentDetectionBackend
    {
        private int _shotCalls;
        private int _audioCalls;
        private int _visualCalls;

        public IReadOnlyList<MomentDetectionItem> ShotCutMoments { get; set; } = [];
        public IReadOnlyList<MomentDetectionItem> AudioMoments { get; set; } = [];
        public IReadOnlyList<MomentDetectionItem> VisualMatches { get; set; } = [];
        public string VisualBackendName { get; set; } = "perceptual_hash_fallback";
        public VisualSimilarityMcpRequest? LastVisualRequest { get; private set; }

        public Task<MomentDetectionOutput> DetectShotCutsAsync(ShotCutMcpRequest request, CancellationToken cancellationToken = default)
        {
            var cached = Interlocked.Increment(ref _shotCalls) > 1;
            return Task.FromResult(new MomentDetectionOutput(cached, "shot-cut-v1", ShotCutMoments));
        }

        public Task<MomentDetectionOutput> DetectAudioMomentsAsync(AudioMomentMcpRequest request, CancellationToken cancellationToken = default)
        {
            var cached = Interlocked.Increment(ref _audioCalls) > 1;
            return Task.FromResult(new MomentDetectionOutput(cached, "audio-moment-v1", AudioMoments));
        }

        public Task<MomentDetectionOutput> FindSimilarFramesAsync(VisualSimilarityMcpRequest request, CancellationToken cancellationToken = default)
        {
            LastVisualRequest = request;
            var cached = Interlocked.Increment(ref _visualCalls) > 1;
            return Task.FromResult(new MomentDetectionOutput(
                cached,
                "visual-similarity-v1",
                VisualMatches,
                Backend: VisualBackendName,
                ModelId: VisualBackendName == "siglip2" ? "siglip2-base-patch16-256" : "perceptual-hash-v1"));
        }
    }
}
