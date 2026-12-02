using System.Text.Json.Nodes;
using Temno.Core.Models;
using Temno.Core.Session;
using Temno.Mcp;
using Xunit;

namespace Temno.Core.Tests;

/// <summary>
/// WP-460: the agent's clip, undo and placement tools no longer damage a timeline silently. Each case is the Mac
/// executor's behaviour (<c>ToolExecutor+Clips.swift</c>, <c>ToolExecutor.swift</c> undo) driven through
/// <see cref="ToolExecutor.Execute"/>, the path every MCP client, the in-app chat and the Tools console use.
/// </summary>
[Collection("EnvRegistry")]
public sealed class AgentEditSafetyTests : IDisposable
{
    private const string Vod = "VOD-ASSET";
    private const string Music = "MUSIC-ASSET";

    public void Dispose()
    {
        ProjectHub.ConfigureDispatcher(null);
        ProjectHub.ActiveSession = null;
    }

    private static ProjectSession NewSession()
    {
        var session = ProjectSession.CreateNew(); // V, V, A, A
        session.Manifest.Entries.Add(new MediaManifestEntry
        {
            Id = Vod, Name = "vod", Type = ClipType.video, Duration = 600, HasAudio = true,
            SourceWidth = 1920, SourceHeight = 1080,
        });
        session.Manifest.Entries.Add(new MediaManifestEntry
        {
            Id = Music, Name = "music", Type = ClipType.audio, Duration = 600, HasAudio = true,
        });
        ProjectHub.ActiveSession = session;
        return session;
    }

    private static JsonNode Ok(string tool, JsonObject args)
    {
        var result = ToolExecutor.Execute(tool, args);
        Assert.False(result.IsError, result.Content[0].Text);
        return JsonNode.Parse(result.Content[0].Text!)!;
    }

    private static string Fails(string tool, JsonObject args)
    {
        var result = ToolExecutor.Execute(tool, args);
        Assert.True(result.IsError, $"{tool} should have failed: {result.Content[0].Text}");
        return result.Content[0].Text!;
    }

    private static IEnumerable<Clip> AllClips(ProjectSession session)
        => session.ActiveTimeline.Tracks.SelectMany(t => t.Clips);

    private static Clip ClipById(ProjectSession session, string id) => AllClips(session).Single(c => c.Id == id);

    /// <summary>A linked video/audio pair placed by the agent on track 0, 0..100 at speed 1.</summary>
    private static (Clip Video, Clip Audio) PlaceLinkedPair(ProjectSession session, int start = 0, int duration = 100)
    {
        Ok("add_clips", new JsonObject
        {
            ["entries"] = new JsonArray(new JsonObject
            {
                ["mediaRef"] = Vod, ["trackIndex"] = 0, ["startFrame"] = start, ["endFrame"] = start + duration,
            }),
        });
        var video = session.ActiveTimeline.Tracks[0].Clips.Single(c => c.StartFrame == start);
        var audio = AllClips(session).Single(c => c.MediaType == ClipType.audio && c.LinkGroupId == video.LinkGroupId);
        return (video, audio);
    }

    private static JsonObject Props(string clipId, JsonObject fields)
    {
        fields["clipIds"] = new JsonArray(clipId);
        return fields;
    }

    // --- set_clip_properties ---

    [Fact]
    public void Transform_MergesFieldByField_AndKeepsRotationAndFlips()
    {
        var session = NewSession();
        var (video, _) = PlaceLinkedPair(session);
        video.Transform = new Transform
        {
            CenterX = 0.3, CenterY = 0.4, Width = 0.5, Height = 0.6, Rotation = 15, FlipHorizontal = true,
        };

        Ok("set_clip_properties", Props(video.Id, new JsonObject { ["transform"] = new JsonObject { ["centerX"] = 0.7 } }));

        var t = ClipById(session, video.Id).Transform;
        Assert.Equal(0.7, t.CenterX);
        Assert.Equal(0.4, t.CenterY);
        Assert.Equal(0.5, t.Width);
        Assert.Equal(0.6, t.Height);
        Assert.Equal(15, t.Rotation);
        Assert.True(t.FlipHorizontal);
        Assert.False(t.FlipVertical);
    }

    [Fact]
    public void Transform_AllowsRotation_AndRefusesUnknownKeysOrEmptyObject()
    {
        var session = NewSession();
        var (video, _) = PlaceLinkedPair(session);
        video.Transform = new Transform { CenterX = 0.3, CenterY = 0.4, Width = 0.5, Height = 0.6, Rotation = 10 };

        // WP-461: static transform.rotation is now supported while keeping omitted fields.
        Ok("set_clip_properties", Props(video.Id, new JsonObject { ["transform"] = new JsonObject { ["rotation"] = 30 } }));
        Assert.Equal(30, ClipById(session, video.Id).Transform.Rotation);
        Assert.Equal(0.3, ClipById(session, video.Id).Transform.CenterX);

        Fails("set_clip_properties", Props(video.Id, new JsonObject { ["transform"] = new JsonObject { ["skewX"] = 12 } }));
        Assert.Contains("needs at least one",
            Fails("set_clip_properties", Props(video.Id, new JsonObject { ["transform"] = new JsonObject() })));
    }

    [Fact]
    public void Timing_CarriesToTheLinkedPartner_ButPerClipFieldsDoNot()
    {
        var session = NewSession();
        var (video, audio) = PlaceLinkedPair(session);

        var answer = Ok("set_clip_properties", Props(video.Id, new JsonObject
        {
            ["durationFrames"] = 40, ["trimStartFrame"] = 12, ["opacity"] = 0.5,
        }));

        Assert.Equal(40, ClipById(session, video.Id).DurationFrames);
        Assert.Equal(40, ClipById(session, audio.Id).DurationFrames);
        Assert.Equal(12, ClipById(session, audio.Id).TrimStartFrame);
        Assert.Equal(0.5, ClipById(session, video.Id).Opacity);
        Assert.Equal(1.0, ClipById(session, audio.Id).Opacity);
        Assert.Equal("success", answer["status"]?.GetValue<string>() ?? "success");
    }

    [Fact]
    public void Speed_RescalesDurationToKeepTheSourceContent_OnBothHalves()
    {
        var session = NewSession();
        var (video, audio) = PlaceLinkedPair(session);

        Ok("set_clip_properties", Props(video.Id, new JsonObject { ["speed"] = 2.0 }));

        Assert.Equal(50, ClipById(session, video.Id).DurationFrames);
        Assert.Equal(2.0, ClipById(session, video.Id).Speed);
        Assert.Equal(50, ClipById(session, audio.Id).DurationFrames);
        Assert.Equal(2.0, ClipById(session, audio.Id).Speed);
    }

    [Fact]
    public void Speed_WithAnExplicitDuration_KeepsThatDuration()
    {
        var session = NewSession();
        var (video, _) = PlaceLinkedPair(session);

        Ok("set_clip_properties", Props(video.Id, new JsonObject { ["speed"] = 2.0, ["durationFrames"] = 80 }));

        Assert.Equal(80, ClipById(session, video.Id).DurationFrames);
        Assert.Equal(2.0, ClipById(session, video.Id).Speed);
    }

    [Fact]
    public void Speed_IsRefusedOutsideTheRenderedRange_AndVolumeOutside0To1()
    {
        var session = NewSession();
        var (video, _) = PlaceLinkedPair(session);
        Assert.Contains("speed must be between", Fails("set_clip_properties", Props(video.Id, new JsonObject { ["speed"] = 20.0 })));
        Assert.Contains("volume must be between 0 and 1", Fails("set_clip_properties", Props(video.Id, new JsonObject { ["volume"] = 1.5 })));
        Assert.Equal(1.0, ClipById(session, video.Id).Speed);
    }

    [Fact]
    public void StaticVolumeAndOpacity_ClearTheirKeyframeTracks_WithANote()
    {
        var session = NewSession();
        var (video, audio) = PlaceLinkedPair(session);
        video.OpacityTrack = new KeyframeTrack<double> { Keyframes = [new() { Frame = 0, Value = 0 }, new() { Frame = 30, Value = 1 }] };
        audio.VolumeTrack = new KeyframeTrack<double> { Keyframes = [new() { Frame = 0, Value = -20 }] };

        var opacity = Ok("set_clip_properties", Props(video.Id, new JsonObject { ["opacity"] = 0.4 }));
        var volume = Ok("set_clip_properties", Props(audio.Id, new JsonObject { ["volume"] = 0.3 }));

        Assert.Null(ClipById(session, video.Id).OpacityTrack);
        Assert.Equal(0.4, ClipById(session, video.Id).OpacityAt(15));
        Assert.Null(ClipById(session, audio.Id).VolumeTrack);
        Assert.Equal(0.3, ClipById(session, audio.Id).Volume);
        Assert.Contains("cleared existing keyframes", opacity.ToJsonString());
        Assert.Contains("cleared existing keyframes", volume.ToJsonString());
    }

    [Fact]
    public void Multicam_RefusesTiming_ButAllowsProperties()
    {
        var session = NewSession();
        var (video, _) = PlaceLinkedPair(session);
        video.MulticamGroupId = "CAM-GROUP";

        Assert.Contains("multicam", Fails("set_clip_properties", Props(video.Id, new JsonObject { ["durationFrames"] = 10 })));
        Assert.Equal(100, ClipById(session, video.Id).DurationFrames);
        Ok("set_clip_properties", Props(video.Id, new JsonObject { ["opacity"] = 0.2 }));
        Assert.Equal(0.2, ClipById(session, video.Id).Opacity);
    }

    [Fact]
    public void AnUnknownClip_RefusesTheWholeCall_AndRecordsNoUndo()
    {
        var session = NewSession();
        var (video, _) = PlaceLinkedPair(session);
        var undoDepthBefore = session.PeekUndo();

        Assert.Contains("Clip not found: NOPE", Fails("set_clip_properties", new JsonObject
        {
            ["clipIds"] = new JsonArray(video.Id, "NOPE"), ["opacity"] = 0.1,
        }));
        Assert.Equal(1.0, ClipById(session, video.Id).Opacity);
        Assert.Equal(undoDepthBefore, session.PeekUndo());
    }

    [Fact]
    public void TextPartners_TakeDurationButNotTrimOrSpeed()
    {
        var session = NewSession();
        var (video, _) = PlaceLinkedPair(session);
        var text = new Clip
        {
            MediaType = ClipType.text, SourceClipType = ClipType.text, StartFrame = 0, DurationFrames = 100,
            TextContent = "hi", LinkGroupId = video.LinkGroupId,
        };
        session.ActiveTimeline.Tracks[1].Clips.Add(text);

        Ok("set_clip_properties", Props(video.Id, new JsonObject { ["speed"] = 2.0, ["trimStartFrame"] = 6 }));

        var t = ClipById(session, text.Id);
        Assert.Equal(1.0, t.Speed);
        Assert.Equal(0, t.TrimStartFrame);
    }

    [Fact]
    public void ANestedTimelineClip_SkipsSpeedWithANote()
    {
        var session = NewSession();
        var child = AddChildTimeline(session, "Child", fps: 30, frames: 90, withAudio: false);
        var placed = Ok("add_clips", new JsonObject
        {
            ["entries"] = new JsonArray(new JsonObject { ["mediaRef"] = child.Id, ["trackIndex"] = 0, ["startFrame"] = 0 }),
        });
        var nested = session.ActiveTimeline.Tracks[0].Clips.Single();

        var answer = Ok("set_clip_properties", Props(nested.Id, new JsonObject { ["speed"] = 2.0 }));

        Assert.Equal(1.0, ClipById(session, nested.Id).Speed);
        Assert.Contains("speed skipped", answer.ToJsonString());
        Assert.NotNull(placed);
    }

    // --- undo / redo ---

    [Fact]
    public void Undo_RefusesTheUsersOwnEdit_AndChangesNothing()
    {
        var session = NewSession();
        Assert.True(EditCommands.AddMarker(session, 5, "user", null, null).Ok); // the editor, no agent scope

        Assert.Contains("made in the editor", Fails("undo", []));
        Assert.Single(session.ActiveTimeline.Markers);
        Assert.Equal(EditOrigin.Editor, session.PeekUndo()!.Value.Origin);
    }

    [Fact]
    public void Undo_RevertsTheAgentsEdit_ThenStopsAtTheUsers()
    {
        var session = NewSession();
        Assert.True(EditCommands.AddMarker(session, 5, "user", null, null).Ok);
        Ok("add_marker", new JsonObject { ["frame"] = 9, ["name"] = "agent" });

        var undone = Ok("undo", []);

        Assert.Equal("add_marker", undone["undoneAction"]!.GetValue<string>());
        Assert.Equal("user", session.ActiveTimeline.Markers.Single().Name);
        Assert.Contains("made in the editor", Fails("undo", []));
        Assert.Single(session.ActiveTimeline.Markers);
    }

    [Fact]
    public void Undo_RevertsEveryRecordOfOneToolCall()
    {
        var session = NewSession();
        var (first, _) = PlaceLinkedPair(session, start: 0, duration: 30);
        var (second, _) = PlaceLinkedPair(session, start: 200, duration: 30);
        Ok("move_clips", new JsonObject
        {
            ["moves"] = new JsonArray(
                new JsonObject { ["clipId"] = first.Id, ["toFrame"] = 50 },
                new JsonObject { ["clipId"] = second.Id, ["toFrame"] = 300 }),
        });
        Assert.Equal(50, ClipById(session, first.Id).StartFrame);

        var undone = Ok("undo", []);

        Assert.Equal("move_clips", undone["undoneAction"]!.GetValue<string>());
        Assert.Equal(0, ClipById(session, first.Id).StartFrame);
        Assert.Equal(200, ClipById(session, second.Id).StartFrame);

        Ok("redo", []);
        Assert.Equal(50, ClipById(session, first.Id).StartFrame);
        Assert.Equal(300, ClipById(session, second.Id).StartFrame);
    }

    [Fact]
    public void Redo_RefusesToRedoAnEditTheUserUndid()
    {
        var session = NewSession();
        Assert.True(EditCommands.AddMarker(session, 5, "user", null, null).Ok);
        session.Undo(); // Ctrl+Z in the editor
        Assert.Empty(session.ActiveTimeline.Markers);

        Assert.Contains("made in the editor", Fails("redo", []));
        Assert.Empty(session.ActiveTimeline.Markers);
    }

    [Fact]
    public async Task TheAgentTag_CrossesTheUiDispatcher()
    {
        var session = NewSession();
        using var dispatcher = new DedicatedThreadDispatcher();
        ProjectHub.ConfigureDispatcher(dispatcher);

        // Off the dispatcher thread, as import_media's commit runs: the record is made on the dispatcher's thread.
        var info = await Task.Run(() =>
        {
            using var scope = ProjectSession.AgentEditScope("import_media");
            ProjectHub.RunSerialized(() => EditCommands.AddMarker(session, 3, "landed", null, null));
            return session.PeekUndo();
        });

        Assert.Equal(EditOrigin.Agent, info!.Value.Origin);
        Assert.Equal("import_media", info.Value.Action);
    }

    [Fact]
    public void NestedAgentScopes_StayOneCall()
    {
        var session = NewSession();
        using (ProjectSession.AgentEditScope("outer"))
        {
            Assert.True(EditCommands.AddMarker(session, 1, "a", null, null).Ok);
            using (ProjectSession.AgentEditScope("inner"))
                Assert.True(EditCommands.AddMarker(session, 2, "b", null, null).Ok);
        }
        Assert.True(EditCommands.AddMarker(session, 3, "user", null, null).Ok);

        Assert.Equal(EditOrigin.Editor, session.PeekUndo()!.Value.Origin);
        session.Undo();
        var top = session.UndoAgentEdit();
        Assert.Equal("outer", top!.Value.Action);
        Assert.Empty(session.ActiveTimeline.Markers);
    }

    [Fact]
    public void AnOpenEditorGesture_HoldsOffAgentEditsAndTheAgentsUndo()
    {
        // WP-460 T1: an agent edit made mid-gesture would land inside the user's undo step.
        var session = NewSession();
        Ok("add_marker", new JsonObject { ["frame"] = 1 });
        var gesture = new ClipLiveEdit();
        gesture.Begin(session);
        try
        {
            Assert.Contains("editor action is in progress", Fails("add_marker", new JsonObject { ["frame"] = 2 }));
            Assert.Contains("editor action is in progress", Fails("undo", []));
            Assert.Single(session.ActiveTimeline.Markers);
        }
        finally
        {
            gesture.End(keep: false);
        }
        Assert.False(session.EditorGestureOpen);
        Ok("add_marker", new JsonObject { ["frame"] = 2 });
        Assert.Equal(2, session.ActiveTimeline.Markers.Count);
    }

    [Fact]
    public void Undo_RefusesACallLargerThanTheUndoHistory_InsteadOfUndoingPartOfIt()
    {
        // WP-460 T1: a call with more records than the depth lost its oldest ones; a partial undo is not honest.
        var session = NewSession();
        session.MaxStackDepth = 5;
        using (ProjectSession.AgentEditScope("move_clips"))
        {
            for (var i = 0; i < 7; i++)
                Assert.True(EditCommands.AddMarker(session, i, $"m{i}", null, null).Ok);
        }

        Assert.Contains("cannot be undone as a whole", Fails("undo", []));
        Assert.Equal(7, session.ActiveTimeline.Markers.Count);
    }

    [Fact]
    public void InsertClips_PutsTheNestedAudioWhereNoClipRunsAcrossTheInsertPoint()
    {
        // WP-460 T1: the ripple leaves a clip that starts before the point where it is; a partner on that track
        // would overlap it and the decoder would drop the nest's sound.
        var session = NewSession();
        var child = AddChildTimeline(session, "Child", fps: 30, frames: 30, withAudio: true);
        var music = new Clip { MediaRef = Music, MediaType = ClipType.audio, SourceClipType = ClipType.audio, StartFrame = 0, DurationFrames = 100 };
        var a1 = session.ActiveTimeline.Tracks.FindIndex(t => t.Type == ClipType.audio);
        Assert.True(EditCommands.AddClip(session, a1, music).Ok);

        Ok("insert_clips", new JsonObject
        {
            ["trackIndex"] = 0, ["atFrame"] = 50,
            ["entries"] = new JsonArray(new JsonObject { ["mediaRef"] = child.Id }),
        });

        var carrier = AllClips(session).Single(c => c.MediaType == ClipType.audio && c.SourceClipType == ClipType.sequence);
        var carrierTrack = session.ActiveTimeline.Tracks.Single(t => t.Clips.Contains(carrier));
        Assert.DoesNotContain(carrierTrack.Clips, c => c != carrier && c.StartFrame < carrier.EndFrame && c.EndFrame > carrier.StartFrame);
        Assert.Equal(0, ClipById(session, music.Id).StartFrame);
    }

    [Fact]
    public void TheNestGuard_FollowsAClipThatIsASequenceOnlyByMediaType()
    {
        // WP-460 T1: a package written without sourceClipType still renders such a clip as a nest.
        var session = NewSession();
        var host = session.ActiveTimeline;
        var child = AddChildTimeline(session, "Child", fps: 30, frames: 30, withAudio: false);
        child.Tracks[0].Clips.Add(new Clip
        {
            MediaRef = host.Id, MediaType = ClipType.sequence, SourceClipType = ClipType.video, StartFrame = 40, DurationFrames = 10,
        });
        var users = new Clip { MediaRef = Vod, MediaType = ClipType.video, SourceClipType = ClipType.video, StartFrame = 500, DurationFrames = 10 };
        Assert.True(EditCommands.AddClip(session, 1, users).Ok);

        Assert.Contains("would contain itself", Fails("add_clips", new JsonObject
        {
            ["entries"] = new JsonArray(new JsonObject { ["mediaRef"] = child.Id, ["trackIndex"] = 0, ["startFrame"] = 0 }),
        }));
    }

    // --- add_clips / insert_clips ---

    [Fact]
    public void AddClips_WithoutTrackIndex_PlacesOnNewTracks_InsteadOfOverwritingTheUsersClip()
    {
        var session = NewSession();
        var users = new Clip { MediaRef = Vod, MediaType = ClipType.video, SourceClipType = ClipType.video, StartFrame = 0, DurationFrames = 100 };
        Assert.True(EditCommands.AddClip(session, 0, users).Ok);
        var tracksBefore = session.ActiveTimeline.Tracks.Count;

        var answer = Ok("add_clips", new JsonObject
        {
            ["entries"] = new JsonArray(
                new JsonObject { ["mediaRef"] = Vod, ["startFrame"] = 20, ["endFrame"] = 60 },
                new JsonObject { ["mediaRef"] = Music, ["startFrame"] = 0, ["endFrame"] = 90 }),
        });

        Assert.Equal(100, ClipById(session, users.Id).DurationFrames);
        Assert.Equal(0, ClipById(session, users.Id).StartFrame);
        Assert.Equal(tracksBefore + 2, session.ActiveTimeline.Tracks.Count);
        Assert.Equal(ClipType.video, session.ActiveTimeline.Tracks[0].Type);
        Assert.Equal(Vod, session.ActiveTimeline.Tracks[0].Clips.Single().MediaRef);
        var created = answer["createdTracks"]!.AsArray();
        Assert.Equal(2, created.Count);

        // One undo removes the clips and the tracks they made.
        Ok("undo", []);
        Assert.Equal(tracksBefore, session.ActiveTimeline.Tracks.Count);
        Assert.Equal(users.Id, AllClips(session).Single().Id);
    }

    [Fact]
    public void AddClips_RefusesMixedTrackIndex()
    {
        var session = NewSession();
        var error = Fails("add_clips", new JsonObject
        {
            ["entries"] = new JsonArray(
                new JsonObject { ["mediaRef"] = Vod, ["trackIndex"] = 0, ["startFrame"] = 0 },
                new JsonObject { ["mediaRef"] = Vod, ["startFrame"] = 200 }),
        });
        Assert.Contains("Mixed trackIndex: 1 of 2", error);
        Assert.Empty(AllClips(session));
    }

    [Fact]
    public void AddClips_RefusesAnUnknownMediaRef_InsteadOfInventingAClip()
    {
        var session = NewSession();
        var error = Fails("add_clips", new JsonObject
        {
            ["entries"] = new JsonArray(new JsonObject { ["mediaRef"] = "NOT-AN-ASSET", ["trackIndex"] = 0, ["startFrame"] = 0 }),
        });
        Assert.Contains("media asset or timeline not found: NOT-AN-ASSET", error);
        Assert.Empty(AllClips(session));
        Assert.Contains("not found", Fails("insert_clips", new JsonObject
        {
            ["trackIndex"] = 0, ["atFrame"] = 0,
            ["entries"] = new JsonArray(new JsonObject { ["mediaRef"] = "NOT-AN-ASSET" }),
        }));
    }

    [Fact]
    public void AddClips_ATimelineId_NestsItWithItsLengthAndALinkedAudioCarrier()
    {
        var session = NewSession();
        var child = AddChildTimeline(session, "Child 60", fps: 60, frames: 120, withAudio: true); // 2 s

        Ok("add_clips", new JsonObject
        {
            ["entries"] = new JsonArray(new JsonObject { ["mediaRef"] = child.Id, ["trackIndex"] = 0, ["startFrame"] = 10 }),
        });

        var nested = session.ActiveTimeline.Tracks[0].Clips.Single();
        Assert.Equal(ClipType.sequence, nested.MediaType);
        Assert.Equal(ClipType.sequence, nested.SourceClipType);
        Assert.Equal(child.Id, nested.MediaRef);
        Assert.Equal(60, nested.DurationFrames); // 2 s at the parent's 30 fps
        var carrier = AllClips(session).Single(c => c.MediaType == ClipType.audio);
        Assert.Equal(ClipType.sequence, carrier.SourceClipType);
        Assert.Equal(child.Id, carrier.MediaRef);
        Assert.Equal(nested.LinkGroupId, carrier.LinkGroupId);
        Assert.False(string.IsNullOrEmpty(nested.LinkGroupId));
    }

    [Fact]
    public void AddClips_RefusesANestThatWouldContainItself_AndAnEmptyTimeline()
    {
        var session = NewSession();
        var host = session.ActiveTimeline;
        var child = AddChildTimeline(session, "Child", fps: 30, frames: 30, withAudio: false);
        child.Tracks[0].Clips.Add(new Clip
        {
            MediaRef = host.Id, MediaType = ClipType.sequence, SourceClipType = ClipType.sequence, DurationFrames = 10,
        });
        var empty = new Timeline { Name = "Empty", Tracks = [new Track { Type = ClipType.video }] };
        session.ProjectFile.Timelines.Add(empty);
        var users = new Clip { MediaRef = Vod, MediaType = ClipType.video, SourceClipType = ClipType.video, StartFrame = 500, DurationFrames = 10 };
        Assert.True(EditCommands.AddClip(session, 1, users).Ok); // so the host is not empty itself

        Assert.Contains("would contain itself", Fails("add_clips", Entry(child.Id)));
        Assert.Contains("would contain itself", Fails("add_clips", Entry(host.Id)));
        Assert.Contains("is empty", Fails("add_clips", Entry(empty.Id)));
        Assert.Equal(users.Id, host.Tracks.SelectMany(t => t.Clips).Single().Id);

        static JsonObject Entry(string id) => new()
        {
            ["entries"] = new JsonArray(new JsonObject { ["mediaRef"] = id, ["trackIndex"] = 0, ["startFrame"] = 0 }),
        };
    }

    [Fact]
    public void InsertClips_ATimelineId_RipplesInANestedClip()
    {
        var session = NewSession();
        var child = AddChildTimeline(session, "Child", fps: 30, frames: 45, withAudio: false);
        var (video, _) = PlaceLinkedPair(session, start: 0, duration: 30);

        Ok("insert_clips", new JsonObject
        {
            ["trackIndex"] = 0, ["atFrame"] = 0,
            ["entries"] = new JsonArray(new JsonObject { ["mediaRef"] = child.Id }),
        });

        var nested = session.ActiveTimeline.Tracks[0].Clips.Single(c => c.MediaType == ClipType.sequence);
        Assert.Equal(45, nested.DurationFrames);
        Assert.Equal(45, ClipById(session, video.Id).StartFrame);
    }

    // --- validate_timeline ---

    [Fact]
    public void ValidateTimeline_AcceptsAValidNestedClip_AndNamesAMissingOne()
    {
        var session = NewSession();
        var child = AddChildTimeline(session, "Child", fps: 30, frames: 30, withAudio: true);
        Ok("add_clips", new JsonObject
        {
            ["entries"] = new JsonArray(new JsonObject { ["mediaRef"] = child.Id, ["trackIndex"] = 0, ["startFrame"] = 0 }),
        });

        var valid = Ok("validate_timeline", []);
        Assert.DoesNotContain("Media asset not found", valid.ToJsonString());
        Assert.Equal("ok", valid["status"]!.GetValue<string>());

        session.ProjectFile.Timelines.Remove(child);
        var broken = Ok("validate_timeline", []);
        Assert.Equal("failed", broken["status"]!.GetValue<string>());
        Assert.Contains("Nested timeline not found", broken.ToJsonString());
    }

    // --- helpers ---

    private static Timeline AddChildTimeline(ProjectSession session, string name, int fps, int frames, bool withAudio)
    {
        var child = new Timeline
        {
            Name = name, Fps = fps,
            Tracks =
            [
                new Track
                {
                    Type = ClipType.video,
                    Clips = [new Clip { MediaRef = Vod, MediaType = ClipType.video, SourceClipType = ClipType.video, DurationFrames = frames }],
                },
                new Track
                {
                    Type = ClipType.audio,
                    Clips = withAudio
                        ? [new Clip { MediaRef = Music, MediaType = ClipType.audio, SourceClipType = ClipType.audio, DurationFrames = frames }]
                        : [],
                },
            ],
        };
        session.ProjectFile.Timelines.Add(child);
        return child;
    }

    /// <summary>Runs work on its own thread without the caller's async context, like the WinUI dispatcher.</summary>
    private sealed class DedicatedThreadDispatcher : IProjectSessionDispatcher, IDisposable
    {
        private readonly System.Collections.Concurrent.BlockingCollection<Action> _queue = [];
        private readonly Thread _thread;

        public DedicatedThreadDispatcher()
        {
            // Started with flow suppressed so the thread itself inherits no context from the test.
            using (ExecutionContext.SuppressFlow())
            {
                _thread = new Thread(() =>
                {
                    foreach (var work in _queue.GetConsumingEnumerable())
                        work();
                })
                { IsBackground = true };
                _thread.Start();
            }
        }

        public bool HasThreadAccess => Environment.CurrentManagedThreadId == _thread.ManagedThreadId;

        public T Invoke<T>(Func<T> operation)
        {
            if (HasThreadAccess) return operation();
            var completion = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
            _queue.Add(() =>
            {
                try { completion.TrySetResult(operation()); }
                catch (Exception ex) { completion.TrySetException(ex); }
            });
            return completion.Task.GetAwaiter().GetResult();
        }

        public void Dispose()
        {
            _queue.CompleteAdding();
            _thread.Join(TimeSpan.FromSeconds(5));
            _queue.Dispose();
        }
    }
}
