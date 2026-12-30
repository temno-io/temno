using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Temno.Core.Account;
using Temno.Core.Agent;
using Temno.Core.Editing;
using Temno.Core.Generation;
using Temno.Core.IO;
using Temno.Core.Models;
using Temno.Core.Session;
using Temno.Mcp;
using Temno.Media.Text;
using Xunit;

namespace Temno.Core.Tests;

/// <summary>
/// MCP tool schemas, ToolExecutor handlers, short-ID expansion, external access/consent
/// gating, undo atomicity, and contract behaviors for batch update_text, multi-domain
/// set_clip_properties, copy_clip_attributes, update_transition, link/unlink/trim clips,
/// manage_tracks.set.locked, export customWidth/customHeight, relink_media, cancel_generation,
/// get_credit_balance, list_effects, list_fonts, and remove_silence options + dryRun.
/// </summary>
[Collection("EnvRegistry")]
public sealed class ClipEnableAndBatchMcpTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "temno-clip-mcp-" + Guid.NewGuid().ToString("N"));

    public ClipEnableAndBatchMcpTests()
    {
        Directory.CreateDirectory(_root);
        UserPreferences.SetPathForTests(Path.Combine(_root, "prefs.json"));
        HostedRuntime.Session = null;
        ToolExecutor.ResetGenerationService();
        McpActivity.Reset();
        ProjectHub.ActiveSession = null;
    }

    public void Dispose()
    {
        ToolExecutor.ResetGenerationService();
        HostedRuntime.Session = null;
        ProjectHub.ActiveSession = null;
        McpActivity.Reset();
        UserPreferences.SetPathForTests(null);
        try { Directory.Delete(_root, recursive: true); } catch { /* temp */ }
    }

    [Fact]
    public void AdjustmentLayer_CreatedWithShortId_AcceptsGradeAndEffects_AndSavesWithoutMedia()
    {
        var session = NewSession();
        var old = session.ProjectFile.Encode();
        var result = Ok("add_adjustment_layer", new() { ["startFrame"] = 8, ["endFrame"] = 55 });
        var id = result["clipId"]!.GetValue<string>();
        Assert.Equal(id, result["clips"]![0]!["id"]!.GetValue<string>());
        Assert.True(Ok("get_timeline", new())["tracks"]![0]!["clips"]![0]!["adjustmentLayer"]!.GetValue<bool>());
        Assert.Equal(0, Ok("validate_timeline", new())["issueCount"]!.GetValue<int>());
        session.Undo();
        Assert.Equal(old, session.ProjectFile.Encode());
        session.Redo();

        Assert.Contains("Adjustment", Fail("set_clip_properties", new()
        {
            ["clipIds"] = new JsonArray(id), ["transform"] = new JsonObject { ["rotation"] = 90.0 },
        }));
        Assert.Contains("opacity", Fail("set_keyframes", new()
        {
            ["clipId"] = id, ["property"] = "rotation", ["keyframes"] = new JsonArray(new JsonArray(0, 90)),
        }));
        Ok("apply_color", new() { ["clipIds"] = new JsonArray(id), ["exposure"] = 1.0 });
        Ok("apply_effect", new() { ["clipIds"] = new JsonArray(id), ["effects"] = new JsonArray(
            new JsonObject { ["type"] = "blur.gaussian", ["params"] = new JsonObject { ["radius"] = 5.0 } }) });
        Ok("set_clip_properties", new() { ["clipIds"] = new JsonArray(id), ["opacity"] = 0.5, ["blendMode"] = "screen" });
        var path = Path.Combine(_root, "layer.temno");
        session.Save(path);
        var saved = ProjectSession.Open(path);
        Assert.Empty(saved.Manifest.Entries);
        var layer = Assert.Single(saved.ActiveTimeline.Tracks[0].Clips);
        Assert.True(layer.IsAdjustmentLayer);
        Assert.Equal((8, 55, 0.5, "screen"), (layer.StartFrame, layer.EndFrame, layer.Opacity, layer.BlendMode));
        Assert.Contains(layer.Effects!, e => e.Type == "color.exposure" && e.Params["ev"].Value == 1);
        Assert.Contains(layer.Effects!, e => e.Type == "blur.gaussian" && e.Params["radius"].Value == 5);
        Assert.Equal(session.ProjectFile.Encode(), saved.ProjectFile.Encode());
    }

    [Fact]
    public void AdjustmentLayer_RefusesInvalidSpansTracksLocksAndOverlapsWithoutOverwrite()
    {
        var session = NewSession();
        session.ActiveTimeline.Tracks[1].Locked = true;
        AddVideoClip(session, 0, 20, 30);
        var before = session.ProjectFile.Encode();
        foreach (var (start, end, track) in new[] { (-1, 1, 0), (2, 2, 0), (2, 1, 0), (0, 4, 1), (0, 4, 2), (0, 4, 99), (5, 21, 0) })
            Fail("add_adjustment_layer", new() { ["startFrame"] = start, ["endFrame"] = end, ["trackIndex"] = track });
        Assert.Equal(before, session.ProjectFile.Encode());
        Assert.False(session.CanUndo());
        Ok("add_adjustment_layer", new() { ["startFrame"] = 5, ["endFrame"] = 20, ["trackIndex"] = 0 });
        var clips = session.ActiveTimeline.Tracks[0].Clips;
        Assert.Equal(2, clips.Count);
        Assert.True(clips[0].IsAdjustmentLayer);
        Assert.Null(session.ActiveTimeline.AdjacentVideoClipPair(clips[0].Id, clips[1].Id));
        session.Undo();
        Assert.Equal(before, session.ProjectFile.Encode());
    }

    // --- 1. update_text batch entries (120 caption clips in 1 undo step) ---

    [Fact]
    public void UpdateText_BatchEntries_120Captions_UpdatesAllInOneUndoStep_AndSupportsShortIds()
    {
        var session = NewSession();
        var groupId = Timeline.NewId();
        var videoTrack = session.ActiveTimeline.Tracks[0];
        var clipIds = new List<string>(120);

        for (var i = 0; i < 120; i++)
        {
            var clip = new Clip
            {
                MediaRef = "",
                MediaType = ClipType.text,
                SourceClipType = ClipType.text,
                StartFrame = i * 30,
                DurationFrames = 25,
                TextContent = $"Original line {i}",
                CaptionGroupId = groupId,
                TextStyle = JsonSerializer.SerializeToElement(new TextStyle { FontSize = 48, FontName = "Arial" }, JsonOptions.ForProject),
                Transform = new Transform { CenterX = 0.5, CenterY = 0.85, Width = 0.6, Height = 0.1, Rotation = 7.5 },
            };
            videoTrack.Clips.Add(clip);
            clipIds.Add(clip.Id);
        }

        // Read shortened clip IDs from get_timeline(captionDetail: true) just like an agent does.
        var timelineRes = Ok("get_timeline", new JsonObject { ["captionDetail"] = true });
        var capRows = timelineRes["tracks"]![0]!["captionGroups"]![0]!["clips"]!.AsArray();
        Assert.Equal(120, capRows.Count);

        var entries = new JsonArray();
        for (var i = 0; i < capRows.Count; i++)
        {
            var shortId = capRows[i]![0]!.GetValue<string>();
            var entry = new JsonObject
            {
                ["clipId"] = shortId,
                ["content"] = $"Linea traducida {i}",
            };
            if (i == 0)
            {
                entry["fontSize"] = 60;
                entry["color"] = "#FFCC00";
                entry["animation"] = "highlightPop";
                entry["highlightColor"] = "#00FFAA";
                entry["transform"] = new JsonObject { ["centerY"] = 0.80 };
            }
            entries.Add(entry);
        }

        var updated = Ok("update_text", new JsonObject { ["entries"] = entries });
        Assert.Equal(120, updated["updatedCount"]!.GetValue<int>());

        for (var i = 0; i < 120; i++)
        {
            var c = ClipById(session, clipIds[i]);
            Assert.Equal($"Linea traducida {i}", c.TextContent);
            Assert.Equal(7.5, c.Transform.Rotation, 3);
        }
        Assert.Equal(0.80, ClipById(session, clipIds[0]).Transform.CenterY, 3);
        Assert.Equal(0.5, ClipById(session, clipIds[0]).Transform.CenterX, 3);

        // One single agent undo reverts all 120 clips atomically.
        var undone = Ok("undo", new JsonObject());
        Assert.Equal("update_text", undone["undoneAction"]!.GetValue<string>());
        for (var i = 0; i < 120; i++)
            Assert.Equal($"Original line {i}", ClipById(session, clipIds[i]).TextContent);

        // Redo re-applies all 120 clips.
        Ok("redo", new JsonObject());
        for (var i = 0; i < 120; i++)
            Assert.Equal($"Linea traducida {i}", ClipById(session, clipIds[i]).TextContent);
    }

    [Fact]
    public void UpdateText_BatchEntries_RefusesMixingWithLegacyTargetArgs_AndKeepsSingleClipCompatible()
    {
        var session = NewSession();
        var textClip = AddTextClip(session, "Hello", 0, 30);

        var mixed = Fail("update_text", new JsonObject
        {
            ["clipIds"] = new JsonArray(textClip.Id),
            ["entries"] = new JsonArray(new JsonObject { ["clipId"] = textClip.Id, ["content"] = "Hi" }),
        });
        Assert.Contains("do not combine", mixed, StringComparison.OrdinalIgnoreCase);

        var mixedStyle = Fail("update_text", new JsonObject
        {
            ["fontSize"] = 72,
            ["entries"] = new JsonArray(new JsonObject { ["clipId"] = textClip.Id, ["content"] = "Hi" }),
        });
        Assert.Contains("do not combine", mixedStyle, StringComparison.OrdinalIgnoreCase);

        // Legacy single-clip call still works.
        Ok("update_text", new JsonObject
        {
            ["clipIds"] = new JsonArray(textClip.Id),
            ["content"] = "World",
        });
        Assert.Equal("World", ClipById(session, textClip.Id).TextContent);
    }

    [Fact]
    public void UpdateText_StrictTypeValidation_RejectsMalformedEntriesAtomically()
    {
        var session = NewSession();
        var clipA = AddTextClip(session, "Keep A", 0, 30);
        var clipB = AddTextClip(session, "Keep B", 30, 30);
        clipA.Transform = new Transform { CenterX = 0.5, CenterY = 0.85, Width = 0.6, Height = 0.1 };
        clipB.Transform = new Transform { CenterX = 0.5, CenterY = 0.85, Width = 0.6, Height = 0.1 };

        // Each case pairs a valid entry[0] with a malformed entry[1] to verify upfront atomic rejection.
        var badEntry2Cases = new (string Label, JsonObject BadEntry)[]
        {
            ("transform.centerY bool", new JsonObject
            {
                ["clipId"] = clipB.Id,
                ["transform"] = new JsonObject { ["centerY"] = true },
            }),
            ("transform empty object", new JsonObject
            {
                ["clipId"] = clipB.Id,
                ["transform"] = new JsonObject(),
            }),
            ("transform non-object", new JsonObject
            {
                ["clipId"] = clipB.Id,
                ["transform"] = "top",
            }),
            ("transform null", new JsonObject
            {
                ["clipId"] = clipB.Id,
                ["transform"] = null,
            }),
            ("fontSize string", new JsonObject
            {
                ["clipId"] = clipB.Id,
                ["fontSize"] = "large",
            }),
            ("fontSize bool", new JsonObject
            {
                ["clipId"] = clipB.Id,
                ["fontSize"] = true,
            }),
            ("isBold string", new JsonObject
            {
                ["clipId"] = clipB.Id,
                ["isBold"] = "yes",
            }),
            ("content number", new JsonObject
            {
                ["clipId"] = clipB.Id,
                ["content"] = 123,
            }),
            ("content null", new JsonObject
            {
                ["clipId"] = clipB.Id,
                ["content"] = null,
            }),
            ("clipId number", new JsonObject
            {
                ["clipId"] = 42,
                ["content"] = "Changed B",
            }),
            ("alignment number", new JsonObject
            {
                ["clipId"] = clipB.Id,
                ["alignment"] = 5,
            }),
            ("animation bool", new JsonObject
            {
                ["clipId"] = clipB.Id,
                ["animation"] = true,
            }),
            ("highlightColor bool", new JsonObject
            {
                ["clipId"] = clipB.Id,
                ["highlightColor"] = false,
            }),
            ("fontName null", new JsonObject
            {
                ["clipId"] = clipB.Id,
                ["fontName"] = null,
            }),
        };

        foreach (var (label, badEntry) in badEntry2Cases)
        {
            var err = Fail("update_text", new JsonObject
            {
                ["entries"] = new JsonArray(
                    new JsonObject { ["clipId"] = clipA.Id, ["content"] = "Should Not Commit" },
                    badEntry),
            });
            Assert.False(string.IsNullOrWhiteSpace(err), label);
            Assert.Equal("Keep A", ClipById(session, clipA.Id).TextContent);
            Assert.Equal("Keep B", ClipById(session, clipB.Id).TextContent);
            Assert.Equal(0.85, ClipById(session, clipB.Id).Transform.CenterY, 4);
            Assert.False(session.CanUndo(), $"Malformed batch ({label}) must not push an undo step.");
        }

        // Legacy top-level malformed args also fail cleanly without touching the timeline.
        Fail("update_text", new JsonObject
        {
            ["clipIds"] = new JsonArray(clipA.Id),
            ["transform"] = new JsonObject { ["centerY"] = true },
        });
        Fail("update_text", new JsonObject
        {
            ["clipIds"] = new JsonArray(123),
            ["content"] = "Nope",
        });
        Fail("update_text", new JsonObject
        {
            ["clipIds"] = new JsonArray(clipA.Id),
            ["fontSize"] = "big",
        });
        Assert.Equal("Keep A", ClipById(session, clipA.Id).TextContent);
        Assert.Equal(0.85, ClipById(session, clipA.Id).Transform.CenterY, 4);
        Assert.False(session.CanUndo());
    }

    // --- 2. set_clip_properties (partial crop, fades, curves, rotation, enabled) & get_timeline ---

    [Fact]
    public void SetClipProperties_PartialCropFadesCurvesRotationAndEnabled_AndGetTimelineReportsDisabled()
    {
        var session = NewSession();
        var (video, audio) = PlaceLinkedPair(session, durationFrames: 120);
        video.Crop = new Crop { Top = 0.05, Right = 0.10, Bottom = 0.15, Left = 0.20 };
        video.Transform = new Transform { CenterX = 0.4, CenterY = 0.6, Width = 0.8, Height = 0.8, Rotation = 5 };
        video.Opacity = 0.85;
        audio.Volume = 0.7;

        // Enabled clips omit "enabled" in get_timeline.
        var before = Ok("get_timeline", new JsonObject());
        var beforeClip = before["tracks"]![0]!["clips"]![0]!.AsObject();
        Assert.Null(beforeClip["enabled"]);

        // Partial crop, fades + curves, transform.rotation, enabled: false.
        Ok("set_clip_properties", new JsonObject
        {
            ["clipIds"] = new JsonArray(video.Id),
            ["crop"] = new JsonObject { ["left"] = 0.12, ["top"] = 0.08 },
            ["fadeInFrames"] = 15,
            ["fadeOutFrames"] = 20,
            ["fadeInCurve"] = "smooth",
            ["fadeOutCurve"] = "hold",
            ["transform"] = new JsonObject { ["rotation"] = 22.5 },
            ["enabled"] = false,
        });

        var updatedVideo = ClipById(session, video.Id);
        Assert.Equal(0.08, updatedVideo.Crop.Top, 4);
        Assert.Equal(0.10, updatedVideo.Crop.Right, 4);   // preserved
        Assert.Equal(0.15, updatedVideo.Crop.Bottom, 4);  // preserved
        Assert.Equal(0.12, updatedVideo.Crop.Left, 4);
        Assert.Equal(15, updatedVideo.FadeInFrames);
        Assert.Equal(20, updatedVideo.FadeOutFrames);
        Assert.Equal(Interpolation.smooth, updatedVideo.FadeInInterpolation);
        Assert.Equal(Interpolation.hold, updatedVideo.FadeOutInterpolation);
        Assert.Equal(22.5, updatedVideo.Transform.Rotation, 4);
        Assert.Equal(0.4, updatedVideo.Transform.CenterX, 4); // preserved
        Assert.False(updatedVideo.Enabled);
        Assert.Equal(0.85, updatedVideo.Opacity, 4); // unchanged by disable

        // Per-clip enabled does NOT propagate to linked audio partner.
        Assert.True(ClipById(session, audio.Id).Enabled);

        // get_timeline reports enabled: false on disabled video clip.
        var afterVideoDisable = Ok("get_timeline", new JsonObject());
        var clipSummary = afterVideoDisable["tracks"]![0]!["clips"]![0]!.AsObject();
        Assert.False(clipSummary["enabled"]!.GetValue<bool>());
        Assert.Null(clipSummary["audio"]!["enabled"]);

        // Disabling the linked audio partner surfaces enabled: false in folded audio summary too.
        Ok("set_clip_properties", new JsonObject
        {
            ["clipIds"] = new JsonArray(audio.Id),
            ["enabled"] = false,
        });
        Assert.Equal(0.7, ClipById(session, audio.Id).Volume, 4);
        var afterAudioDisable = Ok("get_timeline", new JsonObject());
        Assert.False(afterAudioDisable["tracks"]![0]!["clips"]![0]!["audio"]!["enabled"]!.GetValue<bool>());

        // Invalid curve or audio crop rejected cleanly.
        Assert.Contains("unknown curve",
            Fail("set_clip_properties", new JsonObject { ["clipIds"] = new JsonArray(video.Id), ["fadeInCurve"] = "bounce" }),
            StringComparison.OrdinalIgnoreCase);
        Assert.Contains("audio",
            Fail("set_clip_properties", new JsonObject { ["clipIds"] = new JsonArray(audio.Id), ["crop"] = new JsonObject { ["left"] = 0.1 } }),
            StringComparison.OrdinalIgnoreCase);
    }

    // --- 3. copy_clip_attributes (including short-ID expansion and deep clone) ---

    [Fact]
    public void CopyClipAttributes_DeepClonesAllDomains_ExpandsShortIds_AndRespectsLocks()
    {
        var session = NewSession();
        var source = AddVideoClip(session, 0, 0, 90);
        var target = AddVideoClip(session, 0, 100, 90);
        source.Transform = new Transform { CenterX = 0.35, CenterY = 0.45, Width = 0.7, Height = 0.7, Rotation = 18 };
        source.Crop = new Crop { Left = 0.1, Right = 0.1, Top = 0.05, Bottom = 0.05 };
        source.FadeInFrames = 12;
        source.FadeOutFrames = 15;
        source.FadeInInterpolation = Interpolation.smooth;
        source.FadeOutInterpolation = Interpolation.hold;
        source.Volume = 0.6;
        source.Effects =
        [
            new Effect
            {
                Id = Timeline.NewId(),
                Type = "color.exposure",
                Enabled = true,
                Params = new Dictionary<string, EffectParam> { ["ev"] = new() { Value = 1.25 } },
            },
            new Effect
            {
                Id = Timeline.NewId(),
                Type = "blur.gaussian",
                Enabled = true,
                Params = new Dictionary<string, EffectParam> { ["radius"] = new() { Value = 14 } },
            },
        ];

        // Use 8-char shortened IDs to exercise ToolIdShortener.ScalarIdKeys["fromClipId"] & ArrayIdKeys["toClipIds"].
        var idMap = ToolIdShortener.ShortIdMap(new HashSet<string> { source.Id, target.Id });
        Ok("copy_clip_attributes", new JsonObject
        {
            ["fromClipId"] = idMap[source.Id],
            ["toClipIds"] = new JsonArray(idMap[target.Id]),
            ["domains"] = new JsonArray("color", "effects", "transform", "crop", "fades", "audio"),
        });

        var copied = ClipById(session, target.Id);
        Assert.Equal(18, copied.Transform.Rotation, 4);
        Assert.Equal(0.1, copied.Crop.Left, 4);
        Assert.Equal(12, copied.FadeInFrames);
        Assert.Equal(Interpolation.smooth, copied.FadeInInterpolation);
        Assert.Equal(0.6, copied.Volume, 4);
        Assert.NotNull(copied.Effects);
        Assert.Equal(2, copied.Effects!.Count);
        Assert.NotEqual(source.Effects[0].Id, copied.Effects[0].Id);

        // Deep-clone check: mutating source does not alias target.
        source.Transform.Rotation = 90;
        source.Effects[0].Params["ev"].Value = -2.0;
        Assert.Equal(18, copied.Transform.Rotation, 4);
        Assert.Equal(1.25, copied.Effects.Single(e => e.Type == "color.exposure").Params["ev"].Value!.Value, 4);

        // Single undo reverts everything.
        Ok("undo", new JsonObject());
        var reverted = ClipById(session, target.Id);
        Assert.Equal(0, reverted.Transform.Rotation, 4);
        Assert.Null(reverted.Effects);

        // Locked target track refuses cleanly.
        session.ActiveTimeline.Tracks[0].Locked = true;
        Assert.Contains("locked",
            Fail("copy_clip_attributes", new JsonObject
            {
                ["fromClipId"] = source.Id,
                ["toClipIds"] = new JsonArray(target.Id),
                ["domains"] = new JsonArray("transform"),
            }),
            StringComparison.OrdinalIgnoreCase);
    }

    // --- 4. update_transition ---

    [Fact]
    public void UpdateTransition_ChangesTypeAndDurationInOneUndo_AndRefusesLockedTrack()
    {
        var session = NewSession();
        var clipA = AddVideoClip(session, 0, 0, 60);
        var clipB = AddVideoClip(session, 0, 60, 60);

        Ok("add_transition", new JsonObject
        {
            ["clipIdA"] = clipA.Id,
            ["clipIdB"] = clipB.Id,
            ["type"] = "crossDissolve",
            ["durationFrames"] = 12,
        });
        var transitionId = Assert.Single(session.ActiveTimeline.Transitions).Id;
        var shortTransitionId = ToolIdShortener.ShortIdMap(new HashSet<string> { transitionId })[transitionId];

        var updated = Ok("update_transition", new JsonObject
        {
            ["transitionId"] = shortTransitionId,
            ["type"] = "wipe",
            ["durationFrames"] = 24,
        });

        Assert.Equal("wipe", updated["transition"]!["type"]!.GetValue<string>());
        Assert.Equal(24, updated["transition"]!["durationFrames"]!.GetValue<int>());
        var live = Assert.Single(session.ActiveTimeline.Transitions);
        Assert.Equal(TransitionType.Wipe, live.Type);
        Assert.Equal(24, live.DurationFrames);

        // Single undo restores both type and duration.
        Ok("undo", new JsonObject());
        var restored = Assert.Single(session.ActiveTimeline.Transitions);
        Assert.Equal(TransitionType.CrossDissolve, restored.Type);
        Assert.Equal(12, restored.DurationFrames);

        // Locked track refused.
        session.ActiveTimeline.Tracks[0].Locked = true;
        Assert.Contains("locked",
            Fail("update_transition", new JsonObject { ["transitionId"] = transitionId, ["durationFrames"] = 18 }),
            StringComparison.OrdinalIgnoreCase);
    }

    // --- 5. link_clips / unlink_clips ---

    [Fact]
    public void LinkAndUnlinkClips_RoundTripWithUndo_AndRejectUnknownClip()
    {
        var session = NewSession();
        var video = AddVideoClip(session, 0, 0, 60);
        var audioTrack = session.ActiveTimeline.Tracks.FindIndex(t => t.Type == ClipType.audio);
        var audio = AddAudioClip(session, audioTrack, 0, 60);

        var linked = Ok("link_clips", new JsonObject
        {
            ["clipIds"] = new JsonArray(video.Id, audio.Id),
        });
        Assert.False(string.IsNullOrEmpty(linked["linkGroupId"]?.GetValue<string>()));
        Assert.NotNull(ClipById(session, video.Id).LinkGroupId);
        Assert.Equal(ClipById(session, video.Id).LinkGroupId, ClipById(session, audio.Id).LinkGroupId);

        var unlinked = Ok("unlink_clips", new JsonObject
        {
            ["clipIds"] = new JsonArray(video.Id),
        });
        Assert.Equal(2, unlinked["unlinkedCount"]!.GetValue<int>());
        Assert.Null(ClipById(session, video.Id).LinkGroupId);
        Assert.Null(ClipById(session, audio.Id).LinkGroupId);

        // Undo restores the link group.
        Ok("undo", new JsonObject());
        Assert.NotNull(ClipById(session, video.Id).LinkGroupId);
        Assert.Equal(ClipById(session, video.Id).LinkGroupId, ClipById(session, audio.Id).LinkGroupId);

        // Unknown clip id fails cleanly on unlink_clips.
        Assert.Contains("not found",
            Fail("unlink_clips", new JsonObject { ["clipIds"] = new JsonArray("00000000-0000-0000-0000-000000000000") }),
            StringComparison.OrdinalIgnoreCase);
    }

    // --- 6. trim_clips ---

    [Fact]
    public void TrimClips_TrimsStartAndEndEdgesAtomicallyInOneUndoStep()
    {
        var session = NewSession();
        var clipA = AddVideoClip(session, 0, 0, 100);
        var clipB = AddVideoClip(session, 0, 120, 100);
        var idMap = ToolIdShortener.ShortIdMap(new HashSet<string> { clipA.Id, clipB.Id });

        Ok("trim_clips", new JsonObject
        {
            ["trims"] = new JsonArray(
                new JsonObject { ["clipId"] = idMap[clipA.Id], ["edge"] = "start", ["toFrame"] = 15 },
                new JsonObject { ["clipId"] = idMap[clipB.Id], ["edge"] = "end", ["toFrame"] = 180 }),
        });

        Assert.Equal(15, ClipById(session, clipA.Id).StartFrame);
        Assert.Equal(85, ClipById(session, clipA.Id).DurationFrames);
        Assert.Equal(15, ClipById(session, clipA.Id).TrimStartFrame);
        Assert.Equal(120, ClipById(session, clipB.Id).StartFrame);
        Assert.Equal(60, ClipById(session, clipB.Id).DurationFrames);

        // One undo restores both clips.
        Ok("undo", new JsonObject());
        Assert.Equal(0, ClipById(session, clipA.Id).StartFrame);
        Assert.Equal(100, ClipById(session, clipA.Id).DurationFrames);
        Assert.Equal(100, ClipById(session, clipB.Id).DurationFrames);

        // Invalid edge rejected.
        Assert.Contains("edge",
            Fail("trim_clips", new JsonObject
            {
                ["trims"] = new JsonArray(new JsonObject { ["clipId"] = clipA.Id, ["edge"] = "middle", ["toFrame"] = 10 }),
            }),
            StringComparison.OrdinalIgnoreCase);
    }

    // --- 7. manage_tracks.set.locked & get_timeline track summaries ---

    [Fact]
    public void ManageTracks_SetLocked_UpdatesTrackAndExposesLockedInGetTimeline()
    {
        var session = NewSession();
        var clip = AddVideoClip(session, 0, 0, 60);

        var lockedRes = Ok("manage_tracks", new JsonObject
        {
            ["set"] = new JsonArray(new JsonObject { ["index"] = 0, ["locked"] = true }),
        });
        Assert.True(lockedRes["tracks"]![0]!["locked"]!.GetValue<bool>());
        Assert.True(session.ActiveTimeline.Tracks[0].Locked);

        var timeline = Ok("get_timeline", new JsonObject());
        Assert.True(timeline["tracks"]![0]!["locked"]!.GetValue<bool>());

        // Locked track now refuses clip edits.
        Assert.Contains("locked",
            Fail("set_clip_properties", new JsonObject { ["clipIds"] = new JsonArray(clip.Id), ["opacity"] = 0.5 }),
            StringComparison.OrdinalIgnoreCase);

        // Unlocking clears locked in get_timeline and allows edits again.
        Ok("manage_tracks", new JsonObject
        {
            ["set"] = new JsonArray(new JsonObject { ["index"] = 0, ["locked"] = false }),
        });
        Assert.False(session.ActiveTimeline.Tracks[0].Locked);
        Assert.Null(Ok("get_timeline", new JsonObject())["tracks"]![0]!["locked"]);
        Ok("set_clip_properties", new JsonObject { ["clipIds"] = new JsonArray(clip.Id), ["opacity"] = 0.5 });
    }

    // --- 8. export_project & save_export_preset customWidth / customHeight ---

    [Fact]
    public void ExportPresetAndProject_CustomWidthAndHeight_PersistsAndValidates()
    {
        var presetName = $"custom-preset-{Guid.NewGuid():N}";
        try
        {
            var saved = Ok("save_export_preset", new JsonObject
            {
                ["name"] = presetName,
                ["codec"] = "H.264",
                ["customWidth"] = 1080,
                ["customHeight"] = 1350,
                ["audio"] = new JsonObject { ["codec"] = "pcm_s24le", ["sampleRate"] = 44100, ["channels"] = 1,
                    ["targetLufs"] = -18.5, ["limiter"] = false },
            });
            Assert.Equal(1080, saved["customWidth"]!.GetValue<int>());
            Assert.Equal(1350, saved["customHeight"]!.GetValue<int>());

            var listed = Ok("list_export_presets", new JsonObject());
            var row = listed["presets"]!.AsArray().Single(p => p!["name"]!.GetValue<string>() == presetName)!;
            Assert.Equal(1080, row["customWidth"]!.GetValue<int>());
            Assert.Equal(1350, row["customHeight"]!.GetValue<int>());
            Assert.Equal("pcm_s24le", row["audio"]!["codec"]!.GetValue<string>());
            Assert.Equal(44100, row["audio"]!["sampleRate"]!.GetValue<int>());
            Assert.Equal(-18.5, row["audio"]!["targetLufs"]!.GetValue<double>());
            Assert.False(row["audio"]!["limiter"]!.GetValue<bool>());

            // Single custom dimension or odd dimension refused on both tools.
            Assert.Contains("together",
                Fail("save_export_preset", new JsonObject { ["name"] = presetName, ["customWidth"] = 1080 }),
                StringComparison.OrdinalIgnoreCase);
            Assert.Contains("even",
                Fail("save_export_preset", new JsonObject { ["name"] = presetName, ["customWidth"] = 1081, ["customHeight"] = 1350 }),
                StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            ToolExecutor.Execute("remove_export_preset", new JsonObject { ["presetId"] = presetName });
        }

        // export_project validates customWidth/customHeight pairing, evenness, and video-only mode.
        var session = NewSession();
        AddTextClip(session, "Export check", 0, 30);
        Assert.Contains("audio", Fail("export_project", new JsonObject
        {
            ["mode"] = "xml", ["audio"] = new JsonObject { ["channels"] = 1 },
        }), StringComparison.OrdinalIgnoreCase);
        Assert.Contains("MOV", Fail("export_project", new JsonObject
        {
            ["mode"] = "video", ["outputPath"] = Path.Combine(_root, "pcm.mp4"),
            ["audio"] = new JsonObject { ["codec"] = "pcm_s24le" },
        }));

        Assert.Contains("together",
            Fail("export_project", new JsonObject { ["mode"] = "video", ["customWidth"] = 1280 }),
            StringComparison.OrdinalIgnoreCase);
        Assert.Contains("even",
            Fail("export_project", new JsonObject { ["mode"] = "video", ["customWidth"] = 1281, ["customHeight"] = 720 }),
            StringComparison.OrdinalIgnoreCase);
        Assert.Contains("video mode",
            Fail("export_project", new JsonObject
            {
                ["mode"] = "xml",
                ["customWidth"] = 1280,
                ["customHeight"] = 720,
                ["outputPath"] = Path.Combine(_root, "bad.xml"),
            }),
            StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void ExportAudioMeasurements_AgreeBetweenSynchronousResultAndQueue()
    {
        if (!ExportAudioTests.IsFfmpegAvailable()) return;
        var session = ProjectSession.CreateNew(width: 64, height: 64);
        ProjectHub.ActiveSession = session;
        var package = Path.Combine(_root, "mix.temno");
        session.Save(package);
        AddAudioClip(session, 2, 0, 60);
        WritePcm16Wav(Path.Combine(package, "media", "audio-0.wav"), 48000, [(2, 0.25f)]);
        var result = Ok("export_project", new JsonObject
        {
            ["outputPath"] = Path.Combine(_root, "mix.mov"), ["preferHardware"] = false,
            ["audio"] = new JsonObject { ["codec"] = "pcm_s24le", ["targetLufs"] = -16, ["channels"] = 1, ["sampleRate"] = 44100 },
        });
        var measurement = result["audioMeasurement"]!.AsObject();
        Assert.InRange(measurement["integratedLufs"]!.GetValue<double>(), -16.5, -15.5);
        Assert.True(measurement["truePeakDbtp"]!.GetValue<double>() <= -1);
        var jobs = Ok("manage_exports", new JsonObject { ["action"] = "list" })["exports"]!.AsArray();
        var job = jobs.Single(j => j!["jobId"]!.ToString() == result["jobId"]!.ToString());
        Assert.True(JsonNode.DeepEquals(measurement, job!["audioMeasurement"]));
    }

    // --- 9. relink_media + AgentToolGate & McpServer Ask/ReadOnly consent gating ---

    [Fact]
    public async Task RelinkMedia_RequiresConsentInAskMode_RefusedInReadOnly_AndRelinksWhenApproved()
    {
        var session = NewSession();
        var missingPath = Path.Combine(_root, "missing.mp4");
        var entry = new MediaManifestEntry
        {
            Id = Timeline.NewId(),
            Name = "interview.mp4",
            Type = ClipType.video,
            Source = MediaSource.External(missingPath),
        };
        session.Manifest.Entries.Add(entry);

        var replacement = Path.Combine(_root, "interview-restored.mp4");
        File.WriteAllBytes(replacement, [0, 0, 0, 1]);

        // 1. Read-only mode hides and refuses relink_media.
        await using (var roHost = await McpHost.StartAsync(McpExternalAccess.ReadOnly))
        {
            var listed = (await roHost.Rpc("tools/list", null))["result"]!["tools"]!.AsArray()
                .Select(t => t!["name"]!.GetValue<string>()).ToHashSet(StringComparer.Ordinal);
            Assert.DoesNotContain("relink_media", listed);

            var roRefused = await roHost.Tool("relink_media", new JsonObject
            {
                ["mediaRef"] = entry.Id,
                ["path"] = replacement,
            });
            Assert.True(roRefused.IsError);
            Assert.Contains("Read-only inspection", roRefused.Text);
        }

        // 2. Ask mode with no consent handler refuses before running.
        await using (var noConsentHost = await McpHost.StartAsync(McpExternalAccess.Ask, consent: null))
        {
            var refused = await noConsentHost.Tool("relink_media", new JsonObject
            {
                ["mediaRef"] = entry.Id,
                ["path"] = replacement,
            });
            Assert.True(refused.IsError);
            Assert.Contains("needs the user's approval in Temno", refused.Text);
        }

        // 3. Ask mode with scripted consent prompts OutsideFile; decline refuses, allow executes.
        var consent = new ScriptedConsent(allow: false);
        await using (var askHost = await McpHost.StartAsync(McpExternalAccess.Ask, consent))
        {
            var declined = await askHost.Tool("relink_media", new JsonObject
            {
                ["mediaRef"] = entry.Id,
                ["path"] = replacement,
            });
            Assert.True(declined.IsError);
            Assert.Contains("declined", declined.Text, StringComparison.OrdinalIgnoreCase);
            var req = Assert.Single(consent.Requests);
            Assert.Equal("relink_media", req.ToolName);
            Assert.Equal(AgentToolConsentKind.OutsideFile, req.Kind);

            // Allow runs relink_media with shortened mediaRef too.
            consent.Allow = true;
            var shortRef = ToolIdShortener.ShortIdMap(new HashSet<string> { entry.Id })[entry.Id];
            var allowed = await askHost.Tool("relink_media", new JsonObject
            {
                ["mediaRef"] = shortRef,
                ["path"] = replacement,
            });
            Assert.False(allowed.IsError, allowed.Text);
            var payload = JsonNode.Parse(allowed.Text)!.AsObject();
            Assert.Equal("success", payload["status"]!.GetValue<string>());
            Assert.Equal(Path.GetFullPath(replacement), payload["path"]!.GetValue<string>());
        }

        var external = Assert.IsType<MediaSource.ExternalSource>(entry.Source);
        Assert.Equal(Path.GetFullPath(replacement), external.AbsolutePath);
        Assert.True(session.ExternalMedia.IsAllowed(replacement));

        // Validation guards: missing file, incompatible type, device namespace rejected.
        Assert.Contains("file not found",
            Fail("relink_media", new JsonObject { ["mediaRef"] = entry.Id, ["path"] = Path.Combine(_root, "nope.mp4") }),
            StringComparison.OrdinalIgnoreCase);
        var pngPath = Path.Combine(_root, "wrong-type.png");
        File.WriteAllBytes(pngPath, [1, 2, 3, 4]);
        Assert.Contains("cannot relink",
            Fail("relink_media", new JsonObject { ["mediaRef"] = entry.Id, ["path"] = pngPath }),
            StringComparison.OrdinalIgnoreCase);
        Assert.Contains("fully qualified",
            Fail("relink_media", new JsonObject { ["mediaRef"] = entry.Id, ["path"] = @"\\?\C:\foo.mp4" }),
            StringComparison.OrdinalIgnoreCase);
    }

    // --- 10. cancel_generation (pending free vs rendering/landed/failed/non-gen) ---

    [Fact]
    public void CancelGeneration_ReportsPendingFreeVsRenderingAndLandedHonestly()
    {
        var session = NewSession();

        var pendingEntry = new MediaManifestEntry
        {
            Id = Timeline.NewId(),
            Name = "Pending Shot",
            Type = ClipType.image,
            Source = MediaSource.Project("media/pending.png"),
            GenerationStatus = "generating",
            GenerationInput = new GenerationInput
            {
                Operation = "generate_image",
                QuoteId = "quote-1",
                SubmitKey = Guid.NewGuid().ToString(),
                BackendJobId = "job-pending",
            },
        };
        var renderingEntry = new MediaManifestEntry
        {
            Id = Timeline.NewId(),
            Name = "Rendering Shot",
            Type = ClipType.video,
            Source = MediaSource.Project("media/rendering.mp4"),
            GenerationStatus = HostedJobPhases.CantCancelStatus,
            GenerationInput = new GenerationInput
            {
                Operation = "text_to_video",
                QuoteId = "quote-2",
                BackendJobId = "job-rendering",
            },
        };
        var landedEntry = new MediaManifestEntry
        {
            Id = Timeline.NewId(),
            Name = "Landed Shot",
            Type = ClipType.image,
            Source = MediaSource.Project("media/landed.png"),
            GenerationStatus = null,
            GenerationStamp = 2,
            GenerationInput = new GenerationInput
            {
                Operation = "generate_image",
                QuoteId = "quote-3",
                BackendJobId = "job-landed",
            },
        };
        var plainEntry = new MediaManifestEntry
        {
            Id = Timeline.NewId(),
            Name = "Imported.mp4",
            Type = ClipType.video,
            Source = MediaSource.Project("media/imported.mp4"),
        };
        session.Manifest.Entries.AddRange([pendingEntry, renderingEntry, landedEntry, plainEntry]);

        // Pending hosted job: free to cancel.
        var pendingRes = Ok("cancel_generation", new JsonObject { ["mediaRef"] = pendingEntry.Id });
        Assert.Equal("canceling", pendingRes["status"]!.GetValue<string>());
        Assert.True(pendingRes["canceled"]!.GetValue<bool>());
        Assert.True(pendingRes["freeCancel"]!.GetValue<bool>());
        Assert.Equal(HostedJobPhases.Pending, pendingRes["generationPhase"]!.GetValue<string>());
        Assert.True(pendingEntry.GenerationInput.CancelRequested);

        // Rendering job: NOT canceled, NOT free.
        var renderingRes = Ok("cancel_generation", new JsonObject { ["mediaRef"] = renderingEntry.Id });
        Assert.Equal("already_rendering", renderingRes["status"]!.GetValue<string>());
        Assert.False(renderingRes["canceled"]!.GetValue<bool>());
        Assert.False(renderingRes["freeCancel"]!.GetValue<bool>());
        Assert.Equal(HostedJobPhases.Rendering, renderingRes["generationPhase"]!.GetValue<string>());

        // Landed job: NOT canceled, NOT free, and CancelRequested stays untouched.
        var landedRes = Ok("cancel_generation", new JsonObject { ["mediaRef"] = landedEntry.Id });
        Assert.Equal("already_landed", landedRes["status"]!.GetValue<string>());
        Assert.False(landedRes["canceled"]!.GetValue<bool>());
        Assert.False(landedRes["freeCancel"]!.GetValue<bool>());
        Assert.Equal(HostedJobPhases.Landed, landedRes["generationPhase"]!.GetValue<string>());
        Assert.Null(landedEntry.GenerationInput.CancelRequested);

        // Plain non-generation media asset refused cleanly.
        Assert.Contains("not a generation job",
            Fail("cancel_generation", new JsonObject { ["mediaRef"] = plainEntry.Id }),
            StringComparison.OrdinalIgnoreCase);
    }

    // --- 11. get_credit_balance, list_effects, list_fonts (and Read-only mode) ---

    [Fact]
    public async Task DiscoveryAndCreditTools_ReturnLiveData_AndWorkInReadOnlyMode()
    {
        NewSession();

        // Signed-out credit balance (offline-safe).
        HostedRuntime.Session = null;
        var signedOut = Ok("get_credit_balance", new JsonObject());
        Assert.False(signedOut["signedIn"]!.GetValue<bool>());
        Assert.Null(signedOut["availableCredits"]);

        // Signed-in fake account session (verifies strictly read-only cache read, credits, expiry, and no PII leak).
        var expiryAt = new DateTimeOffset(2026, 12, 31, 0, 0, 0, TimeSpan.Zero);
        var fakeAccount = new FakeAccountSessionSource
        {
            IsSignedIn = true,
            UserId = "secret-user-id",
            Email = "private@example.invalid",
            Balance = new CreditBalance(Total: 1500, Reserved: 120, Available: 1380)
            {
                NextExpiry = new CreditExpiry(200, expiryAt),
            },
        };
        HostedRuntime.Session = fakeAccount;

        var signedIn = Ok("get_credit_balance", new JsonObject());
        Assert.Equal(0, fakeAccount.RefreshCalls);
        Assert.True(signedIn["signedIn"]!.GetValue<bool>());
        Assert.Equal(1380, signedIn["availableCredits"]!.GetValue<long>());
        Assert.Equal(1500, signedIn["totalCredits"]!.GetValue<long>());
        Assert.Equal(120, signedIn["reservedCredits"]!.GetValue<long>());
        Assert.Equal(200, signedIn["nextExpiry"]!["credits"]!.GetValue<long>());
        Assert.DoesNotContain("private@example.invalid", signedIn.ToJsonString());
        Assert.DoesNotContain("secret-user-id", signedIn.ToJsonString());

        // list_effects matches EffectRegistry live descriptors.
        var effectsRes = Ok("list_effects", new JsonObject());
        var effects = effectsRes["effects"]!.AsArray();
        Assert.Equal(EffectRegistry.Descriptors.Count, effects.Count);
        var blur = effects.Single(e => e!["id"]!.GetValue<string>() == "blur.gaussian")!;
        Assert.Equal("Gaussian Blur", blur["name"]!.GetValue<string>());
        Assert.Equal("apply_effect", blur["tool"]!.GetValue<string>());
        var radius = blur["params"]!.AsArray().Single()!;
        Assert.Equal("radius", radius["key"]!.GetValue<string>());
        Assert.Equal(0, radius["min"]!.GetValue<double>());
        Assert.Equal(100, radius["max"]!.GetValue<double>());
        Assert.Equal(8, radius["default"]!.GetValue<double>());

        // list_fonts matches SystemFontCatalog.
        var fontsRes = Ok("list_fonts", new JsonObject());
        var fonts = fontsRes["fonts"]!.AsArray().Select(f => f!.GetValue<string>()).ToList();
        Assert.NotEmpty(fonts);
        Assert.Equal(SystemFontCatalog.FamilyNames().ToList(), fonts);

        // External MCP Read-only mode advertises and allows all three tools without triggering a balance refresh.
        await using var host = await McpHost.StartAsync(McpExternalAccess.ReadOnly);
        var listed = (await host.Rpc("tools/list", null))["result"]!["tools"]!.AsArray()
            .Select(t => t!["name"]!.GetValue<string>()).ToHashSet(StringComparer.Ordinal);
        Assert.Contains("get_credit_balance", listed);
        Assert.Contains("list_effects", listed);
        Assert.Contains("list_fonts", listed);

        foreach (var tool in new[] { "get_credit_balance", "list_effects", "list_fonts" })
        {
            var res = await host.Tool(tool, new JsonObject());
            Assert.False(res.IsError, $"{tool} failed in ReadOnly mode: {res.Text}");
        }
        Assert.Equal(0, fakeAccount.RefreshCalls);
    }

    // --- 12. remove_silence options, trackIndex, dryRun: true, and skipping disabled clips ---

    [Fact]
    public void RemoveSilence_DryRunAndOptions_PreviewWithoutCutting_AndSkipsDisabledClips()
    {
        var session = NewSession();
        var wavPath = Path.Combine(_root, "speech-pause-speech.wav");
        // 1s loud 440Hz tone + 1.2s silence + 1s loud 440Hz tone = 3.2s at 16kHz mono PCM16.
        WritePcm16Wav(wavPath, sampleRate: 16_000, segments:
        [
            (1.0, 0.5f),
            (1.2, 0.0f),
            (1.0, 0.5f),
        ]);

        var entry = new MediaManifestEntry
        {
            Id = Timeline.NewId(),
            Name = "speech.wav",
            Type = ClipType.audio,
            Source = MediaSource.External(wavPath),
            Duration = 3.2,
            HasAudio = true,
        };
        session.Manifest.Entries.Add(entry);
        session.ExternalMedia.Allow(wavPath);

        var audioTrackIndex = session.ActiveTimeline.Tracks.FindIndex(t => t.Type == ClipType.audio);
        var clip = new Clip
        {
            MediaRef = entry.Id,
            MediaType = ClipType.audio,
            SourceClipType = ClipType.audio,
            StartFrame = 0,
            DurationFrames = 96, // 3.2s at 30fps
        };
        session.ActiveTimeline.Tracks[audioTrackIndex].Clips.Add(clip);

        // dryRun: true returns ranges + totalRemovedFrames WITHOUT mutating timeline or recording undo.
        var dry = Ok("remove_silence", new JsonObject
        {
            ["minPauseMs"] = 500,
            ["paddingMs"] = 150,
            ["thresholdDb"] = -28,
            ["trackIndex"] = audioTrackIndex,
            ["dryRun"] = true,
        });
        Assert.True(dry["dryRun"]!.GetValue<bool>());
        Assert.Equal(audioTrackIndex, dry["trackIndex"]!.GetValue<int>());
        var ranges = dry["ranges"]!.AsArray();
        Assert.Single(ranges);
        var totalRemoved = dry["totalRemovedFrames"]!.GetValue<int>();
        Assert.InRange(totalRemoved, 20, 34); // ~0.9s = 27 frames at 30fps
        Assert.Single(session.ActiveTimeline.Tracks[audioTrackIndex].Clips);
        Assert.Equal(96, session.ActiveTimeline.Tracks[audioTrackIndex].Clips[0].DurationFrames);
        Assert.False(session.CanUndo());

        // Raising minPauseMs above 1200ms yields 0 ranges in dryRun.
        var noRanges = Ok("remove_silence", new JsonObject
        {
            ["minPauseMs"] = 2000,
            ["trackIndex"] = audioTrackIndex,
            ["dryRun"] = true,
        });
        Assert.Equal(0, noRanges["totalRemovedFrames"]!.GetValue<int>());
        Assert.Empty(noRanges["ranges"]!.AsArray());

        // Disabled clip is skipped by remove_silence.
        clip.Enabled = false;
        var disabledDry = Ok("remove_silence", new JsonObject
        {
            ["trackIndex"] = audioTrackIndex,
            ["dryRun"] = true,
        });
        Assert.Equal(0, disabledDry["totalRemovedFrames"]!.GetValue<int>());
        Assert.Empty(disabledDry["ranges"]!.AsArray());
        clip.Enabled = true;

        // Invalid trackIndex rejected.
        Assert.Contains("out of range",
            Fail("remove_silence", new JsonObject { ["trackIndex"] = 99, ["dryRun"] = true }),
            StringComparison.OrdinalIgnoreCase);

        // Non-dryRun cuts the timeline and matches dryRun's totalRemovedFrames.
        var cut = Ok("remove_silence", new JsonObject
        {
            ["minPauseMs"] = 500,
            ["paddingMs"] = 150,
            ["thresholdDb"] = -28,
            ["trackIndex"] = audioTrackIndex,
            ["dryRun"] = false,
        });
        Assert.Equal(totalRemoved, cut["removedFrames"]!.GetValue<int>());
        Assert.True(session.CanUndo());
        Assert.Equal(96 - totalRemoved, session.ActiveTimeline.TotalFrames);
    }

    // --- Helpers ---

    private static ProjectSession NewSession()
    {
        var session = ProjectSession.CreateNew();
        ProjectHub.ActiveSession = session;
        return session;
    }

    private static Clip AddVideoClip(ProjectSession session, int trackIndex, int startFrame, int durationFrames)
    {
        var media = new MediaManifestEntry
        {
            Id = Timeline.NewId(),
            Name = $"clip-{startFrame}.mp4",
            Type = ClipType.video,
            Source = MediaSource.Project($"media/clip-{startFrame}.mp4"),
            Duration = 10,
            SourceWidth = 1920,
            SourceHeight = 1080,
            HasAudio = true,
        };
        session.Manifest.Entries.Add(media);
        var clip = new Clip
        {
            MediaRef = media.Id,
            MediaType = ClipType.video,
            SourceClipType = ClipType.video,
            StartFrame = startFrame,
            DurationFrames = durationFrames,
        };
        session.ActiveTimeline.Tracks[trackIndex].Clips.Add(clip);
        return clip;
    }

    private static Clip AddAudioClip(ProjectSession session, int trackIndex, int startFrame, int durationFrames)
    {
        var media = new MediaManifestEntry
        {
            Id = Timeline.NewId(),
            Name = $"audio-{startFrame}.wav",
            Type = ClipType.audio,
            Source = MediaSource.Project($"media/audio-{startFrame}.wav"),
            Duration = 10,
            HasAudio = true,
        };
        session.Manifest.Entries.Add(media);
        var clip = new Clip
        {
            MediaRef = media.Id,
            MediaType = ClipType.audio,
            SourceClipType = ClipType.audio,
            StartFrame = startFrame,
            DurationFrames = durationFrames,
        };
        session.ActiveTimeline.Tracks[trackIndex].Clips.Add(clip);
        return clip;
    }

    private static Clip AddTextClip(ProjectSession session, string content, int startFrame, int durationFrames)
    {
        var clip = new Clip
        {
            MediaRef = "",
            MediaType = ClipType.text,
            SourceClipType = ClipType.text,
            StartFrame = startFrame,
            DurationFrames = durationFrames,
            TextContent = content,
            TextStyle = JsonSerializer.SerializeToElement(new TextStyle(), JsonOptions.ForProject),
        };
        session.ActiveTimeline.Tracks[0].Clips.Add(clip);
        return clip;
    }

    private static (Clip Video, Clip Audio) PlaceLinkedPair(ProjectSession session, int durationFrames = 90)
    {
        var video = AddVideoClip(session, 0, 0, durationFrames);
        var audioTrack = session.ActiveTimeline.Tracks.FindIndex(t => t.Type == ClipType.audio);
        var audio = AddAudioClip(session, audioTrack, 0, durationFrames);
        var groupId = Timeline.NewId();
        video.LinkGroupId = groupId;
        audio.LinkGroupId = groupId;
        return (video, audio);
    }

    private static Clip ClipById(ProjectSession session, string id)
        => session.ActiveTimeline.Tracks.SelectMany(t => t.Clips).Single(c => c.Id == id);

    private static JsonObject Ok(string tool, JsonObject args)
    {
        var result = ToolExecutor.Execute(tool, args);
        Assert.False(result.IsError, $"{tool} failed: {result.Content[0].Text}");
        return JsonNode.Parse(result.Content[0].Text!)!.AsObject();
    }

    private static string Fail(string tool, JsonObject args)
    {
        var result = ToolExecutor.Execute(tool, args);
        Assert.True(result.IsError, $"{tool} unexpectedly succeeded: {result.Content[0].Text}");
        return result.Content[0].Text ?? "";
    }

    private static void WritePcm16Wav(string path, int sampleRate, (double Seconds, float Amplitude)[] segments)
    {
        var samples = new List<short>();
        foreach (var (seconds, amplitude) in segments)
        {
            var count = (int)Math.Round(seconds * sampleRate);
            for (var i = 0; i < count; i++)
            {
                var v = amplitude <= 0f ? 0f : amplitude * (float)Math.Sin(2.0 * Math.PI * 440.0 * i / sampleRate);
                samples.Add((short)Math.Clamp((int)Math.Round(v * short.MaxValue), short.MinValue, short.MaxValue));
            }
        }

        var dataBytes = samples.Count * 2;
        using var fs = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None);
        using var bw = new BinaryWriter(fs, Encoding.ASCII);
        bw.Write(Encoding.ASCII.GetBytes("RIFF"));
        bw.Write(36 + dataBytes);
        bw.Write(Encoding.ASCII.GetBytes("WAVE"));
        bw.Write(Encoding.ASCII.GetBytes("fmt "));
        bw.Write(16);
        bw.Write((short)1); // PCM
        bw.Write((short)1); // mono
        bw.Write(sampleRate);
        bw.Write(sampleRate * 2);
        bw.Write((short)2);
        bw.Write((short)16);
        bw.Write(Encoding.ASCII.GetBytes("data"));
        bw.Write(dataBytes);
        foreach (var s in samples)
            bw.Write(s);
    }

    private sealed class FakeAccountSessionSource : IAccountSessionSource
    {
        public bool IsSignedIn { get; set; }
        public string? UserId { get; set; }
        public string? Email { get; set; }
        public string? AccessToken { get; set; }
        public CreditBalance? Balance { get; set; }
        public string? BalanceError { get; set; }
        public int RefreshCalls { get; private set; }
#pragma warning disable CS0067
        public event EventHandler? Changed;
#pragma warning restore CS0067

        public Task RefreshBalanceAsync(CancellationToken cancellationToken = default)
        {
            RefreshCalls++;
            return Task.CompletedTask;
        }
    }

    private sealed class ScriptedConsent(bool allow) : IAgentToolConsent
    {
        public bool Allow { get; set; } = allow;
        public List<AgentToolConsentRequest> Requests { get; } = [];

        public Task<AgentToolApproval?> AskAsync(AgentToolConsentRequest request, CancellationToken cancellationToken)
        {
            lock (Requests)
                Requests.Add(request);
            return Task.FromResult(Allow ? new AgentToolApproval(request.Id) : null);
        }
    }

    private sealed class McpHost : IAsyncDisposable
    {
        private readonly McpServer _server;
        private readonly HttpClient _client = new();
        private readonly string _origin;
        private int _id;

        private McpHost(McpServer server, string origin)
        {
            _server = server;
            _origin = origin;
            _client.DefaultRequestHeaders.Add(McpDefaults.AuthHeaderName, server.AuthToken);
        }

        public static Task<McpHost> StartAsync(McpExternalAccess mode, IAgentToolConsent? consent = null)
        {
            var probe = new TcpListener(IPAddress.Loopback, 0);
            probe.Start();
            var port = ((IPEndPoint)probe.LocalEndpoint).Port;
            probe.Stop();

            var server = new McpServer("127.0.0.1", port)
            {
                AccessMode = () => mode,
                ExternalConsent = consent,
            };
            server.Start();
            return Task.FromResult(new McpHost(server, $"http://127.0.0.1:{port}"));
        }

        public async Task<JsonNode> Rpc(string method, JsonObject? parameters)
        {
            var payload = new JsonObject { ["jsonrpc"] = "2.0", ["id"] = Interlocked.Increment(ref _id), ["method"] = method };
            if (parameters is not null)
                payload["params"] = parameters;
            using var response = await _client.PostAsync(
                _origin + "/mcp", new StringContent(payload.ToJsonString(), Encoding.UTF8, "application/json"));
            return JsonNode.Parse(await response.Content.ReadAsStringAsync())!;
        }

        public async Task<(bool IsError, string Text)> Tool(string name, JsonObject arguments)
        {
            var node = await Rpc("tools/call", new JsonObject { ["name"] = name, ["arguments"] = arguments });
            var result = node["result"] ?? throw new InvalidOperationException(node.ToJsonString());
            return (result["isError"]?.GetValue<bool>() == true, result["content"]?[0]?["text"]?.GetValue<string>() ?? "");
        }

        public ValueTask DisposeAsync()
        {
            _client.Dispose();
            _server.Stop();
            return ValueTask.CompletedTask;
        }
    }
}
