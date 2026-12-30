using System.Collections.Concurrent;
using System.Text.Json.Nodes;
using Temno.Core.Models;
using Temno.Core.Session;
using Temno.Core.Transcription;
using Temno.Generation;
using Temno.Mcp;
using Temno.Media.Audio;
using Xunit;

namespace Temno.Core.Tests;

// remove_words, sync_clips, manage_multicam create and the generation tools each wait on something slow: a
// transcription, audio being decoded and compared, a model catalog. While they wait, the thread that owns the
// session (the window's UI thread in the app) must be free and so must the project gate, and what they then change
// must fit the project as it is by then. Each probe below is made from the thread the slow work is running on, the
// way the window would be asked something while an agent's call is waiting.
[Collection("EnvRegistry")]
public sealed class AgentToolsOffTheUiThreadTests : IDisposable
{
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(5);

    private readonly string _temp = Path.Combine(Path.GetTempPath(), "temno-tools-off-ui-" + Guid.NewGuid().ToString("N"));
    private readonly GenerationService? _generationBefore = ToolExecutor.GenerationServiceOverride;

    public AgentToolsOffTheUiThreadTests()
    {
        Directory.CreateDirectory(_temp);
        TranscriptDiskCache.SetRootForTests(Path.Combine(_temp, "cache"));
    }

    public void Dispose()
    {
        ProjectHub.ConfigureDispatcher(null);
        ProjectHub.ActiveSession = null;
        ToolExecutor.TranscriptionProviderOverride = null;
        ToolExecutor.AudioSourceOverride = null;
        ToolExecutor.GenerationServiceOverride = _generationBefore;
        ToolExecutor.ResetGenerationService();
        TranscriptDiskCache.SetRootForTests(null);
        try { Directory.Delete(_temp, recursive: true); } catch { /* best effort */ }
    }

    // ---- what the rest of the app could do while a tool waited -----------------------------------------------------

    private sealed class Meanwhile
    {
        public bool UiAnswered;
        public bool GateFree;
        public int Probes;

        public void Probe(UiThread ui)
        {
            if (Interlocked.Increment(ref Probes) != 1) return;
            UiAnswered = Task.Run(() => ui.Invoke(() => true)).Wait(Patience);
            GateFree = Task.Run(() => ProjectHub.RunUnderGate(() => true)).Wait(Patience);
        }

        public void AssertLive()
        {
            Assert.True(Probes > 0, "the slow work was never reached, so this proved nothing");
            Assert.True(UiAnswered, "the UI thread did not answer while the tool was waiting");
            Assert.True(GateFree, "the project gate was held while the tool was waiting");
        }
    }

    private static bool OnUiThread(Func<bool> change) => Task.Run(() => ProjectHub.RunSerialized(change)).Wait(Patience);

    // A call that never returns keeps the gate, and every later test that edits a session would wait behind it.
    private static ToolCallResult Returns(string tool, JsonObject args) =>
        Finishes(Task.Run(() => ToolExecutor.Execute(tool, args)), tool);

    private static T Finishes<T>(Task<T> work, string what)
    {
        if (!work.Wait(TimeSpan.FromSeconds(60)))
            Environment.FailFast($"AgentToolsOffTheUiThreadTests: {what} never finished.");
        return work.Result;
    }

    private static List<int> EditThreads(ProjectSession session)
    {
        var threads = new List<int>();
        session.Changed += (_, _) => { lock (threads) threads.Add(Environment.CurrentManagedThreadId); };
        return threads;
    }

    // ---- remove_words ----------------------------------------------------------------------------------------------

    // A five-second clip of one media file on the first track, from `start`. The fake transcript says
    // "captions arrive late today", one word every half second from the start of the file.
    private (ProjectSession Session, Clip Clip) SpeechProject(int start = 0)
    {
        var session = ProjectSession.CreateNew(fps: 30, width: 1920, height: 1080);
        session.ActiveTimeline.Tracks.RemoveAll(t => t.Type != ClipType.video);
        session.ActiveTimeline.Tracks.RemoveRange(1, session.ActiveTimeline.Tracks.Count - 1);
        var file = Path.Combine(_temp, "talk.mp4");
        File.WriteAllText(file, "audio");
        session.Manifest.Entries.Add(new MediaManifestEntry
        {
            Id = "M-talk", Name = "talk", Type = ClipType.video, HasAudio = true, Source = MediaSource.External(file), Duration = 5,
        });
        var clip = new Clip { Id = "talk", MediaRef = "M-talk", MediaType = ClipType.video, StartFrame = start, DurationFrames = 150 };
        session.ActiveTimeline.Tracks[0].Clips.Add(clip);
        ProjectHub.ActiveSession = session;
        return (session, clip);
    }

    [Fact]
    public void Remove_words_holds_neither_the_ui_thread_nor_the_gate_while_it_transcribes()
    {
        using var ui = new UiThread();
        ProjectHub.ConfigureDispatcher(ui);
        var (session, _) = SpeechProject();
        var meanwhile = new Meanwhile();
        ToolExecutor.TranscriptionProviderOverride = new SlowProvider(() => meanwhile.Probe(ui));
        var edits = EditThreads(session);

        var result = Returns("remove_words", new JsonObject { ["matches"] = new JsonArray("late") });

        Assert.False(result.IsError, result.Content[0].Text);
        meanwhile.AssertLive();
        Assert.Contains("\"removedWords\":1", result.Content[0].Text);
        Assert.True(session.ActiveTimeline.Tracks[0].Clips.Sum(c => c.DurationFrames) < 150);
        Assert.NotEmpty(edits);
        Assert.All(edits, thread => Assert.Equal(ui.ThreadId, thread));
        Assert.Contains("remove_words", ToolExecutor.ToolsThatRunOffDispatcher);
        // Made on the UI thread, and still the agent's edit: the agent's undo puts the word back.
        Assert.Equal(EditOrigin.Agent, session.PeekUndo()!.Value.Origin);
        Assert.False(Returns("undo", []).IsError);
        Assert.Equal(150, session.ActiveTimeline.Tracks[0].Clips.Sum(c => c.DurationFrames));
    }

    [Fact]
    public void Remove_words_cuts_where_the_word_is_after_the_clip_was_moved_meanwhile()
    {
        var (session, clip) = SpeechProject();
        var moved = false;
        ToolExecutor.TranscriptionProviderOverride = new SlowProvider(() => moved = OnUiThread(() => { clip.StartFrame = 300; return true; }));

        var result = Returns("remove_words", new JsonObject { ["matches"] = new JsonArray("late") });

        Assert.False(result.IsError, result.Content[0].Text);
        Assert.True(moved, "the clip could not be moved while the audio was being transcribed");
        var pieces = session.ActiveTimeline.Tracks[0].Clips.OrderBy(c => c.StartFrame).ToList();
        Assert.Equal(2, pieces.Count);
        // "late" is spoken one second into the clip, wherever the clip now sits.
        Assert.Equal(300, pieces[0].StartFrame);
        Assert.InRange(pieces[0].EndFrame, 320, 335);
        Assert.Equal(pieces[0].EndFrame, pieces[1].StartFrame);
    }

    [Fact]
    public void Remove_words_changes_nothing_when_another_timeline_was_opened_meanwhile()
    {
        var (session, _) = SpeechProject();
        var other = new Timeline { Name = "Other", Fps = 30, Tracks = [new Track { Type = ClipType.video }] };
        session.ProjectFile.Timelines.Add(other);
        var switched = false;
        ToolExecutor.TranscriptionProviderOverride = new SlowProvider(() =>
            switched = OnUiThread(() => { session.ProjectFile.ActiveTimelineId = other.Id; return true; }));

        var result = Returns("remove_words", new JsonObject { ["matches"] = new JsonArray("late") });

        Assert.True(switched, "the other timeline could not be opened while the audio was being transcribed");
        Assert.True(result.IsError);
        Assert.Contains("another timeline was opened", result.Content[0].Text);
        Assert.Equal(150, session.ProjectFile.Timelines[0].Tracks[0].Clips.Single().DurationFrames);
        Assert.False(session.CanUndo());
    }

    // The frames in a transcript and the rate they are counted in come from the same timeline object, also when an
    // undo put another one in the project while the audio was being transcribed.
    [Fact]
    public void Get_transcript_reports_the_rate_its_frames_are_counted_in_after_an_undo_meanwhile()
    {
        var (session, _) = SpeechProject();
        session.RecordBeforeEdit();
        session.ActiveTimeline.Fps = 60;
        session.MarkDirty();
        var undone = false;
        ToolExecutor.TranscriptionProviderOverride = new SlowProvider(() => undone = OnUiThread(() => { session.Undo(); return true; }));

        var result = Returns("get_transcript", []);

        Assert.False(result.IsError, result.Content[0].Text);
        Assert.True(undone, "the rate change could not be undone while the audio was being transcribed");
        Assert.Equal(30, session.ActiveTimeline.Fps);
        var answer = JsonNode.Parse(result.Content[0].Text!)!;
        Assert.Equal(30, answer["fps"]!.GetValue<int>());
    }

    // ---- sync_clips ------------------------------------------------------------------------------------------------

    // The same recording twice. The target's file starts one second in, so its clip belongs 30 frames after the
    // reference's start.
    private (ProjectSession Session, Clip Reference, Clip Target, SlowAudio Audio) SyncProject(Action during)
    {
        var session = ProjectSession.CreateNew(fps: 30);
        var whole = Bursts();
        var referenceFile = Path.Combine(_temp, "reference.wav");
        var targetFile = Path.Combine(_temp, "target.wav");
        File.WriteAllText(referenceFile, "audio");
        File.WriteAllText(targetFile, "audio");
        session.Manifest.Entries.Add(new MediaManifestEntry
        {
            Id = "Rmedia", Name = "reference", Type = ClipType.audio, HasAudio = true, Source = MediaSource.External(referenceFile), Duration = 8,
        });
        session.Manifest.Entries.Add(new MediaManifestEntry
        {
            Id = "Tmedia", Name = "target", Type = ClipType.audio, HasAudio = true, Source = MediaSource.External(targetFile), Duration = 7,
        });
        var audioTracks = session.ActiveTimeline.Tracks.Where(t => t.Type == ClipType.audio).ToList();
        var reference = new Clip { Id = "Ref", MediaRef = "Rmedia", MediaType = ClipType.audio, StartFrame = 0, DurationFrames = 240 };
        var target = new Clip { Id = "Tgt", MediaRef = "Tmedia", MediaType = ClipType.audio, StartFrame = 0, DurationFrames = 210 };
        audioTracks[0].Clips.Add(reference);
        audioTracks[1].Clips.Add(target);
        ProjectHub.ActiveSession = session;
        var audio = new SlowAudio(during, new Dictionary<string, float[]>(StringComparer.OrdinalIgnoreCase)
        {
            [referenceFile] = whole,
            [targetFile] = whole[16_000..],
        });
        ToolExecutor.AudioSourceOverride = audio;
        return (session, reference, target, audio);
    }

    private static JsonObject SyncArgs() => new()
    {
        ["referenceClipId"] = "Ref", ["targetClipId"] = "Tgt", ["mode"] = "audio", ["searchWindowSeconds"] = 5.0,
    };

    [Fact]
    public void Sync_clips_holds_neither_the_ui_thread_nor_the_gate_while_it_compares_the_audio()
    {
        using var ui = new UiThread();
        ProjectHub.ConfigureDispatcher(ui);
        var meanwhile = new Meanwhile();
        var (session, reference, target, _) = SyncProject(() => meanwhile.Probe(ui));
        var edits = EditThreads(session);

        var result = Returns("sync_clips", SyncArgs());

        Assert.False(result.IsError, result.Content[0].Text);
        meanwhile.AssertLive();
        Assert.InRange(target.StartFrame, 29, 31);
        Assert.Equal(0, reference.StartFrame);
        Assert.NotEmpty(edits);
        Assert.All(edits, thread => Assert.Equal(ui.ThreadId, thread));
        Assert.Contains("sync_clips", ToolExecutor.ToolsThatRunOffDispatcher);
        Assert.Equal(EditOrigin.Agent, session.PeekUndo()!.Value.Origin);
        Assert.False(Returns("undo", []).IsError);
        Assert.Equal(0, session.ActiveTimeline.Tracks.SelectMany(t => t.Clips).Single(c => c.Id == "Tgt").StartFrame);
    }

    [Fact]
    public void Sync_clips_places_the_target_against_where_the_reference_is_now()
    {
        var moved = false;
        Clip? reference = null;
        var project = SyncProject(() => moved |= OnUiThread(() => { reference!.StartFrame = 90; return true; }));
        reference = project.Reference;

        var result = Returns("sync_clips", SyncArgs());

        Assert.False(result.IsError, result.Content[0].Text);
        Assert.True(moved, "the reference could not be moved while the audio was being compared");
        Assert.Equal(90, project.Reference.StartFrame);
        Assert.InRange(project.Target.StartFrame, 119, 121);
    }

    [Fact]
    public void Sync_clips_does_not_move_a_clip_that_was_trimmed_meanwhile()
    {
        var trimmed = false;
        Clip? target = null;
        var project = SyncProject(() => trimmed |= OnUiThread(() => { target!.TrimStartFrame = 15; target.DurationFrames = 195; return true; }));
        target = project.Target;

        var result = Returns("sync_clips", SyncArgs());

        Assert.True(trimmed, "the target could not be trimmed while the audio was being compared");
        Assert.True(result.IsError);
        Assert.Contains("was changed or removed while the clips were being compared", result.Content[0].Text);
        Assert.Equal(0, project.Target.StartFrame);
        Assert.False(project.Session.CanUndo());
    }

    // A relink keeps the media id and changes the file. What was measured belongs to the old file.
    [Fact]
    public void Sync_clips_does_not_move_a_clip_whose_media_was_relinked_meanwhile()
    {
        var relinked = false;
        ProjectSession? session = null;
        var other = Path.Combine(_temp, "another-take.wav");
        File.WriteAllText(other, "audio");
        var project = SyncProject(() => relinked |= OnUiThread(() =>
        {
            session!.Manifest.Entries.First(e => e.Id == "Tmedia").Source = MediaSource.External(other);
            return true;
        }));
        session = project.Session;

        var result = Returns("sync_clips", SyncArgs());

        Assert.True(relinked, "the media could not be relinked while the audio was being compared");
        Assert.True(result.IsError, result.Content[0].Text);
        Assert.Contains("was changed or removed while the clips were being compared", result.Content[0].Text);
        Assert.Equal(0, project.Target.StartFrame);
    }

    // The target asked for is a video clip; its linked audio clip is what gets compared and moved with it. Once the
    // two are unlinked, moving the audio alone would not sync the clip that was asked for.
    [Fact]
    public void Sync_clips_does_not_move_the_sound_of_a_target_that_was_unlinked_meanwhile()
    {
        var unlinked = false;
        Clip? picture = null;
        var project = SyncProject(() => unlinked |= OnUiThread(() => { picture!.LinkGroupId = null; return true; }));
        picture = new Clip { Id = "Pic", MediaRef = "Tmedia", MediaType = ClipType.video, StartFrame = 0, DurationFrames = 210, LinkGroupId = "L" };
        project.Target.LinkGroupId = "L";
        project.Session.ActiveTimeline.Tracks.First(t => t.Type == ClipType.video).Clips.Add(picture);
        var args = SyncArgs();
        args["targetClipId"] = "Pic";

        var result = Returns("sync_clips", args);

        Assert.True(unlinked, "the clips could not be unlinked while the audio was being compared");
        Assert.True(result.IsError, result.Content[0].Text);
        Assert.Contains("was changed or removed while the clips were being compared", result.Content[0].Text);
        Assert.Equal(0, project.Target.StartFrame);
        Assert.Equal(0, picture.StartFrame);
    }

    [Fact]
    public void Sync_clips_does_not_move_a_clip_that_was_linked_to_the_reference_meanwhile()
    {
        var linked = false;
        Clip? reference = null, target = null;
        var project = SyncProject(() => linked |= OnUiThread(() => { reference!.LinkGroupId = "L"; target!.LinkGroupId = "L"; return true; }));
        (reference, target) = (project.Reference, project.Target);

        var result = Returns("sync_clips", SyncArgs());

        Assert.True(linked, "the clips could not be linked while the audio was being compared");
        Assert.True(result.IsError, result.Content[0].Text);
        Assert.Contains("linked to the reference", result.Content[0].Text);
        Assert.Equal(0, project.Target.StartFrame);
        Assert.Equal(0, project.Reference.StartFrame);
    }

    // The lag was measured in frames of the rate the timeline had. At another rate those frames are another time.
    [Fact]
    public void Sync_clips_moves_nothing_when_the_frame_rate_changed_meanwhile()
    {
        var changed = false;
        ProjectSession? session = null;
        var project = SyncProject(() => changed |= OnUiThread(() => { session!.ActiveTimeline.Fps = 60; return true; }));
        session = project.Session;

        var result = Returns("sync_clips", SyncArgs());

        Assert.True(changed, "the frame rate could not be changed while the audio was being compared");
        Assert.True(result.IsError, result.Content[0].Text);
        Assert.Contains("frame rate changed", result.Content[0].Text);
        Assert.Equal(0, project.Target.StartFrame);
    }

    // ---- manage_multicam create ------------------------------------------------------------------------------------

    private (ProjectSession Session, JsonObject Args) MulticamProject(Action during)
    {
        var session = ProjectSession.CreateNew(fps: 30);
        var whole = Bursts();
        var camFile = Path.Combine(_temp, "cam.mp4");
        var micFile = Path.Combine(_temp, "mic.wav");
        File.WriteAllText(camFile, "video");
        File.WriteAllText(micFile, "audio");
        session.Manifest.Entries.Add(new MediaManifestEntry
        {
            Id = "cam", Name = "cam", Type = ClipType.video, HasAudio = true, Source = MediaSource.External(camFile), Duration = 8,
        });
        session.Manifest.Entries.Add(new MediaManifestEntry
        {
            Id = "mic", Name = "mic", Type = ClipType.audio, HasAudio = true, Source = MediaSource.External(micFile), Duration = 7,
        });
        ProjectHub.ActiveSession = session;
        ToolExecutor.AudioSourceOverride = new SlowAudio(during, new Dictionary<string, float[]>(StringComparer.OrdinalIgnoreCase)
        {
            [camFile] = whole,
            [micFile] = whole[16_000..],
        });
        var args = new JsonObject
        {
            ["create"] = new JsonObject
            {
                ["members"] = new JsonArray(
                    new JsonObject { ["mediaRef"] = "cam", ["kind"] = "both" },
                    new JsonObject { ["mediaRef"] = "mic", ["kind"] = "mic" }),
                ["searchWindowSeconds"] = 5.0,
            },
        };
        return (session, args);
    }

    [Fact]
    public void Multicam_create_holds_neither_the_ui_thread_nor_the_gate_while_it_syncs_its_members()
    {
        using var ui = new UiThread();
        ProjectHub.ConfigureDispatcher(ui);
        var meanwhile = new Meanwhile();
        var (session, args) = MulticamProject(() => meanwhile.Probe(ui));
        var edits = EditThreads(session);

        var result = Returns("manage_multicam", args);

        Assert.False(result.IsError, result.Content[0].Text);
        meanwhile.AssertLive();
        Assert.Contains("\"groupId\":", result.Content[0].Text);
        Assert.Contains(session.ActiveTimeline.Tracks.SelectMany(t => t.Clips), c => c.MulticamGroupId is not null);
        Assert.NotEmpty(edits);
        Assert.All(edits, thread => Assert.Equal(ui.ThreadId, thread));
        Assert.Contains("manage_multicam", ToolExecutor.ToolsThatRunOffDispatcher);
        Assert.Equal(EditOrigin.Agent, session.PeekUndo()!.Value.Origin);
    }

    [Fact]
    public void Multicam_create_makes_nothing_when_a_member_left_the_library_meanwhile()
    {
        var removed = false;
        ProjectSession? session = null;
        var project = MulticamProject(() => removed |= OnUiThread(() => session!.Manifest.Entries.RemoveAll(e => e.Id == "mic") > 0));
        session = project.Session;

        var result = Returns("manage_multicam", project.Args);

        Assert.True(removed, "the member could not be removed while the audio was being compared");
        Assert.True(result.IsError);
        Assert.Contains("create.members[1]: media not found: mic", result.Content[0].Text);
        Assert.DoesNotContain(session.ActiveTimeline.Tracks.SelectMany(t => t.Clips), c => c.MulticamGroupId is not null);
        Assert.False(session.CanUndo());
    }

    [Fact]
    public void Multicam_create_makes_nothing_when_a_member_was_relinked_meanwhile()
    {
        var relinked = false;
        ProjectSession? session = null;
        var other = Path.Combine(_temp, "another-mic.wav");
        File.WriteAllText(other, "audio");
        var project = MulticamProject(() => relinked |= OnUiThread(() =>
        {
            session!.Manifest.Entries.First(e => e.Id == "mic").Source = MediaSource.External(other);
            return true;
        }));
        session = project.Session;

        var result = Returns("manage_multicam", project.Args);

        Assert.True(relinked, "the member could not be relinked while the audio was being compared");
        Assert.True(result.IsError, result.Content[0].Text);
        Assert.Contains("create.members[1]", result.Content[0].Text);
        Assert.Contains("relinked", result.Content[0].Text);
        Assert.DoesNotContain(session.ActiveTimeline.Tracks.SelectMany(t => t.Clips), c => c.MulticamGroupId is not null);
    }

    // With every offset given there is nothing to compare, and no file is decoded.
    [Fact]
    public void Multicam_create_with_every_offset_given_compares_nothing()
    {
        var decoded = 0;
        var (session, args) = MulticamProject(() => Interlocked.Increment(ref decoded));
        foreach (var member in args["create"]!["members"]!.AsArray())
            member!["offsetSeconds"] = 0.0;

        var result = Returns("manage_multicam", args);

        Assert.False(result.IsError, result.Content[0].Text);
        Assert.Equal(0, decoded);
        Assert.Contains(session.ActiveTimeline.Tracks.SelectMany(t => t.Clips), c => c.MulticamGroupId is not null);
    }

    [Fact]
    public void Multicam_ungroup_still_works_now_that_the_tool_runs_off_the_ui_thread()
    {
        using var ui = new UiThread();
        ProjectHub.ConfigureDispatcher(ui);
        var (session, args) = MulticamProject(() => { });
        var created = Returns("manage_multicam", args);
        Assert.False(created.IsError, created.Content[0].Text);
        var groupId = session.ActiveTimeline.Tracks.SelectMany(t => t.Clips).First(c => c.MulticamGroupId is not null).MulticamGroupId!;
        var edits = EditThreads(session);

        var result = Returns("manage_multicam", new JsonObject { ["ungroup"] = new JsonObject { ["groupId"] = groupId } });

        Assert.False(result.IsError, result.Content[0].Text);
        Assert.DoesNotContain(session.ActiveTimeline.Tracks.SelectMany(t => t.Clips), c => c.MulticamGroupId == groupId);
        Assert.NotEmpty(edits);
        Assert.All(edits, thread => Assert.Equal(ui.ThreadId, thread));
    }

    // ---- the generation tools --------------------------------------------------------------------------------------

    private (ProjectSession Session, SlowCatalog Client) GenerationProject(Action during)
    {
        var package = Path.Combine(_temp, "project");
        Directory.CreateDirectory(Path.Combine(package, "media"));
        var session = ProjectSession.CreateNew();
        session.Save(package);
        ProjectHub.ActiveSession = session;
        var client = new SlowCatalog(during);
        ToolExecutor.ResetGenerationService();
        ToolExecutor.GenerationServiceOverride = new GenerationService(client);
        return (session, client);
    }

    [Fact]
    public void A_generation_call_with_no_model_looks_it_up_off_the_ui_thread_and_submits_once()
    {
        using var ui = new UiThread();
        ProjectHub.ConfigureDispatcher(ui);
        var meanwhile = new Meanwhile();
        var (session, client) = GenerationProject(() => meanwhile.Probe(ui));
        var edits = EditThreads(session);

        var result = Returns("generate_image", new JsonObject { ["prompt"] = "a lighthouse at dusk" });

        Assert.False(result.IsError, result.Content[0].Text);
        meanwhile.AssertLive();
        Assert.Equal(1, client.CatalogReads);
        // The handler runs twice up to the point where it needs the model. Only the second run makes anything.
        var placeholder = Assert.Single(session.Manifest.Entries);
        Assert.Equal(SlowCatalog.ImageModel, placeholder.GenerationInput!.Model);
        var answered = JsonNode.Parse(result.Content[0].Text!)!["mediaRef"]!.GetValue<string>();
        Assert.StartsWith(answered, placeholder.Id, StringComparison.OrdinalIgnoreCase);
        Assert.True(SpinWait.SpinUntil(() => client.Submits >= 1, Patience), "the job was never submitted");
        Thread.Sleep(200);
        Assert.Equal(1, client.Submits);
        Assert.NotEmpty(edits);
        Assert.Equal(ui.ThreadId, edits[0]);
        Assert.Contains("generate_image", ToolExecutor.ToolsThatRunOffDispatcher);
    }

    // The job is paid for. It must not land in a project the agent never named because the user opened another one
    // during the lookup.
    [Fact]
    public void A_generation_call_makes_nothing_when_another_project_was_opened_during_the_lookup()
    {
        var otherPackage = Path.Combine(_temp, "other-project");
        Directory.CreateDirectory(Path.Combine(otherPackage, "media"));
        var other = ProjectSession.CreateNew();
        other.Save(otherPackage);
        var opened = false;
        var (session, client) = GenerationProject(() => opened |= OnUiThread(() => { ProjectHub.ActiveSession = other; return true; }));

        var result = Returns("generate_image", new JsonObject { ["prompt"] = "a lighthouse at dusk" });

        Assert.True(opened, "the other project could not be opened during the lookup");
        Assert.True(result.IsError, result.Content[0].Text);
        Assert.Contains("project was closed or changed", result.Content[0].Text);
        Assert.Empty(session.Manifest.Entries);
        Assert.Empty(other.Manifest.Entries);
        Thread.Sleep(300);
        Assert.Equal(0, client.Submits);
    }

    [Fact]
    public void A_generation_call_that_names_its_model_never_asks_the_catalog()
    {
        var (session, client) = GenerationProject(() => { });

        var result = Returns("generate_image", new JsonObject { ["prompt"] = "a lighthouse at dusk", ["model"] = "my-image-model" });

        Assert.False(result.IsError, result.Content[0].Text);
        Assert.Equal(0, client.CatalogReads);
        Assert.Equal("my-image-model", Assert.Single(session.Manifest.Entries).GenerationInput!.Model);
    }

    [Fact]
    public void A_generation_call_that_is_refused_before_its_model_is_refused_without_a_lookup()
    {
        var (session, client) = GenerationProject(() => { });

        var result = Returns("generate_image", new JsonObject());

        Assert.True(result.IsError);
        Assert.Contains("prompt is required", result.Content[0].Text);
        Assert.Equal(0, client.CatalogReads);
        Assert.Empty(session.Manifest.Entries);
    }

    // ---- the ids a tool's answer shortens --------------------------------------------------------------------------

    // The walk over every clip's ids is made on the UI thread even for a tool that runs off it, so it never reads
    // the timeline while that thread may be changing it. A call refused by its own handler has no answer to shorten:
    // its one visit is the read made before the handler runs. The read made for an answer is pinned by the counts in
    // ProjectHubDispatcherTests (search_media: its own one visit, and these two).
    [Fact]
    public void A_tool_off_the_ui_thread_that_is_refused_reads_ids_on_the_ui_thread_once()
    {
        using var ui = new UiThread();
        ProjectHub.ConfigureDispatcher(ui);
        GenerationProject(() => { });

        var result = Returns("detect_beats", []);

        Assert.True(result.IsError);
        Assert.Contains("mediaRef is required", result.Content[0].Text);
        Assert.Equal(1, ui.Visits);
    }

    // ---- the entry points that await ------------------------------------------------------------------------------

    // Started by a thread that holds the gate and blocks until they are done, these could never take the gate
    // again from the thread where the slow work ends. On a worker thread with a dispatcher set, even their first
    // read would wait for good. They say so before they read anything.
    [Fact]
    public void The_awaiting_entry_points_refuse_a_worker_that_holds_the_gate_before_they_visit_the_ui_thread()
    {
        using var ui = new UiThread();
        ProjectHub.ConfigureDispatcher(ui);
        var (session, _) = SpeechProject();
        var provider = new SlowProvider(() => { });
        var engine = new ClipSyncEngine(_ => null, new SlowAudio(() => { }, []));

        var refusals = Finishes(Task.Run(() => ProjectHub.RunUnderGate(() => new[]
        {
            Assert.Throws<InvalidOperationException>(() => TimelineTranscriptBuilder.BuildAsync(session, provider).GetAwaiter().GetResult()).Message,
            Assert.Throws<InvalidOperationException>(() => Temno.Core.Captions.CaptionGenerator
                .GenerateAsync(session, provider, new Temno.Core.Captions.CaptionRequest()).GetAwaiter().GetResult()).Message,
            Assert.Throws<InvalidOperationException>(() => engine.SyncAsync(session, "a", ["b"]).GetAwaiter().GetResult()).Message,
        })), "the refusals");

        Assert.All(refusals, message => Assert.Contains("project gate free", message));
        Assert.Equal(0, ui.Visits);
    }

    // ---- stand-ins -------------------------------------------------------------------------------------------------

    /// <summary>Answers after a real wait, on a thread-pool thread, and runs <paramref name="during"/> there first.</summary>
    private sealed class SlowProvider(Action during, Func<string, string[]>? words = null) : ITranscriptionProvider
    {
        public TranscriptionProvider Provider => TranscriptionProvider.local;

        public async Task<TranscriptionResult> TranscribeAsync(
            string mediaPath, string? language = null, CancellationToken cancellationToken = default)
        {
            await Task.Delay(40, cancellationToken).ConfigureAwait(false);
            during();
            return FakeTranscriptionProvider.MakeTranscript(words?.Invoke(mediaPath) ?? ["captions", "arrive", "late", "today"]);
        }
    }

    /// <summary>Audio by file name, handed over after a real wait on a thread-pool thread.</summary>
    private sealed class SlowAudio(Action during, Dictionary<string, float[]> files) : IAudioSource
    {
        public async Task<AudioBuffer> ReadAudioAsync(
            string path,
            int sampleRate,
            int channelCount,
            double startSeconds = 0,
            double? durationSeconds = null,
            CancellationToken cancellationToken = default)
        {
            await Task.Delay(40, cancellationToken).ConfigureAwait(false);
            during();
            if (!files.TryGetValue(path, out var full))
                throw new FileNotFoundException(path);
            var start = Math.Clamp((int)Math.Round(startSeconds * sampleRate), 0, full.Length);
            var count = durationSeconds is { } d ? (int)Math.Round(d * sampleRate) : full.Length - start;
            count = Math.Clamp(count, 0, full.Length - start);
            return new AudioBuffer(full.AsSpan(start, count).ToArray(), sampleRate, 1);
        }
    }

    /// <summary>A provider whose model catalog takes a moment, and which counts what it is asked.</summary>
    private sealed class SlowCatalog(Action during) : IGenerationClient
    {
        public const string ImageModel = "catalog-image-model";
        private readonly FakeGenerationClient _inner = new();
        private int _catalogReads;
        private int _submits;

        public int CatalogReads => Volatile.Read(ref _catalogReads);
        public int Submits => Volatile.Read(ref _submits);

        public async Task<List<CatalogEntry>> ListModelsAsync(CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _catalogReads);
            await Task.Delay(40, cancellationToken).ConfigureAwait(false);
            during();
            return [new CatalogEntry { Id = ImageModel, Kind = GenerationKind.Image, DisplayName = "Catalog image" }];
        }

        public Task<string> SubmitGenerationAsync(
            string model, BackendGenerationParams parameters, string? projectId = null, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _submits);
            return _inner.SubmitGenerationAsync(model, parameters, projectId, cancellationToken);
        }

        public Task<BackendGenerationJob?> GetJobStatusAsync(string jobId, CancellationToken cancellationToken = default) =>
            _inner.GetJobStatusAsync(jobId, cancellationToken);

        public Task<string> UploadReferenceAsync(string filePath, string contentType, CancellationToken cancellationToken = default) =>
            _inner.UploadReferenceAsync(filePath, contentType, cancellationToken);
    }

    // Eight seconds of tone bursts whose lengths do not repeat, mono at 16 kHz.
    private static float[] Bursts()
    {
        const int rate = 16_000;
        var whole = new float[rate * 8];
        uint state = 12345;
        var at = 0;
        var loud = true;
        while (at < whole.Length)
        {
            state = state * 1664525 + 1013904223;
            var length = (int)(rate * (0.08 + (state >> 24) / 255.0 * 0.4));
            for (var i = at; i < Math.Min(whole.Length, at + length) && loud; i++)
                whole[i] = (float)(0.43 * Math.Sin(2 * Math.PI * 330 * i / rate));
            at += length;
            loud = !loud;
        }
        return whole;
    }

    /// <summary>One thread that owns the session and runs what it is handed in turn, like the WinUI dispatcher.</summary>
    private sealed class UiThread : IProjectSessionDispatcher, IDisposable
    {
        private readonly BlockingCollection<Action> _queue = [];
        private readonly Thread _thread;

        public UiThread()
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

        private int _visits;

        public int ThreadId => _thread.ManagedThreadId;

        /// <summary>How many times another thread handed this one something to run.</summary>
        public int Visits => Volatile.Read(ref _visits);

        public bool HasThreadAccess => Environment.CurrentManagedThreadId == _thread.ManagedThreadId;

        public T Invoke<T>(Func<T> operation)
        {
            if (HasThreadAccess) return operation();
            Interlocked.Increment(ref _visits);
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
