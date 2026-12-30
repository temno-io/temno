using System.Collections.Concurrent;
using System.Text.Json.Nodes;
using Temno.Core.Captions;
using Temno.Core.Models;
using Temno.Core.Session;
using Temno.Core.Transcription;
using Temno.Mcp;
using Xunit;

namespace Temno.Core.Tests;

// Captions wait on Whisper or a cloud transcription, which can take minutes. While they wait, the thread that owns
// the session (the window's UI thread in the app) must be free and so must the project gate, and what they place
// must come from the timeline as it is when the wait ends. Each probe below is made from the thread a transcription
// is running on, the way the app's window would be asked something while an agent captions.
[Collection("EnvRegistry")]
public sealed class CaptionsOffTheUiThreadTests : IDisposable
{
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(5);

    private readonly string _temp = Path.Combine(Path.GetTempPath(), "temno-captions-off-ui-" + Guid.NewGuid().ToString("N"));

    public CaptionsOffTheUiThreadTests()
    {
        Directory.CreateDirectory(_temp);
        TranscriptDiskCache.SetRootForTests(Path.Combine(_temp, "cache"));
    }

    public void Dispose()
    {
        ProjectHub.ConfigureDispatcher(null);
        ProjectHub.ActiveSession = null;
        ToolExecutor.TranscriptionProviderOverride = null;
        TranscriptDiskCache.SetRootForTests(null);
        try { Directory.Delete(_temp, recursive: true); } catch { /* best effort */ }
    }

    // A media file with sound and a clip of it on the first track, five seconds long from `start`.
    private Clip AddSpeech(ProjectSession session, string name, int start)
    {
        var file = Path.Combine(_temp, name + ".mp4");
        File.WriteAllText(file, "audio");
        session.Manifest.Entries.Add(new MediaManifestEntry
        {
            Id = "M-" + name, Name = name, Type = ClipType.video, HasAudio = true, Source = MediaSource.External(file), Duration = 5,
        });
        var clip = new Clip { Id = name, MediaRef = "M-" + name, MediaType = ClipType.video, StartFrame = start, DurationFrames = 150 };
        session.ActiveTimeline.Tracks[^1].Clips.Add(clip);
        return clip;
    }

    private static ProjectSession NewSession()
    {
        var session = ProjectSession.CreateNew(fps: 30, width: 1920, height: 1080);
        // One video track, so the captions' own track is the only other one.
        session.ActiveTimeline.Tracks.RemoveAll(t => t.Type != ClipType.video);
        session.ActiveTimeline.Tracks.RemoveRange(1, session.ActiveTimeline.Tracks.Count - 1);
        ProjectHub.ActiveSession = session;
        return session;
    }

    private static List<Clip> Captions(ProjectSession session) =>
        session.ActiveTimeline.Tracks.SelectMany(t => t.Clips).Where(c => !string.IsNullOrEmpty(c.TextContent)).OrderBy(c => c.StartFrame).ToList();

    // A call that never returns keeps the gate, and every later test that edits a session would wait behind it.
    private static ToolCallResult Returns(string tool, JsonObject args) =>
        Finishes(Task.Run(() => ToolExecutor.Execute(tool, args)), tool);

    private static T Finishes<T>(Task<T> work, string what)
    {
        if (!work.Wait(TimeSpan.FromSeconds(60)))
            Environment.FailFast($"CaptionsOffTheUiThreadTests: {what} never finished.");
        return work.Result;
    }

    [Fact]
    public void Add_captions_holds_neither_the_ui_thread_nor_the_gate_while_it_transcribes()
    {
        using var ui = new UiThread();
        ProjectHub.ConfigureDispatcher(ui);
        var session = NewSession();
        AddSpeech(session, "talk", 0);
        var uiAnswered = false;
        var gateFree = false;
        ToolExecutor.TranscriptionProviderOverride = new SlowProvider(_ =>
        {
            uiAnswered = Task.Run(() => ui.Invoke(() => true)).Wait(Patience);
            gateFree = Task.Run(() => ProjectHub.RunUnderGate(() => true)).Wait(Patience);
        });
        var editThreads = new ConcurrentBag<int>();
        session.Changed += (_, _) => editThreads.Add(Environment.CurrentManagedThreadId);

        var result = Returns("add_captions", new JsonObject { ["maxWords"] = 2 });

        Assert.False(result.IsError, result.Content[0].Text);
        Assert.True(uiAnswered, "the UI thread did not answer while the audio was being transcribed");
        Assert.True(gateFree, "the project gate was held while the audio was being transcribed");
        Assert.NotEmpty(Captions(session));
        Assert.NotEmpty(editThreads);
        Assert.All(editThreads, thread => Assert.Equal(ui.ThreadId, thread));
        Assert.Contains("add_captions", ToolExecutor.ToolsThatRunOffDispatcher);
        // The edit is made on the UI thread, which does not share the tool's thread. It is still the agent's edit,
        // so the agent's undo takes the captions back, and the answer still names what was made.
        Assert.Equal(new EditRecordInfo(EditOrigin.Agent, "add_captions", session.PeekUndo()!.Value.Call), session.PeekUndo());
        Assert.Contains("\"captionsCreated\":", result.Content[0].Text);
        Assert.False(Returns("undo", []).IsError);
        Assert.Empty(Captions(session));
    }

    [Fact]
    public void A_clip_removed_while_its_audio_was_transcribed_gets_no_captions()
    {
        var session = NewSession();
        AddSpeech(session, "kept", 0);
        AddSpeech(session, "removed", 150);
        var removed = false;
        ToolExecutor.TranscriptionProviderOverride = new SlowProvider(path =>
        {
            if (!path.EndsWith("kept.mp4", StringComparison.OrdinalIgnoreCase)) return;
            removed = Task.Run(() => ProjectHub.RunSerialized(() => EditCommands.RemoveClips(session, ["removed"], ripple: false).Ok)).Wait(Patience);
        });

        var result = Returns("add_captions", new JsonObject { ["maxWords"] = 2 });

        Assert.False(result.IsError, result.Content[0].Text);
        Assert.True(removed, "the clip could not be removed while the audio was being transcribed");
        var captions = Captions(session);
        Assert.NotEmpty(captions);
        Assert.All(captions, caption => Assert.True(caption.StartFrame < 150, $"a caption at frame {caption.StartFrame} sits over the removed clip"));
    }

    [Fact]
    public void Media_added_while_another_file_was_transcribed_is_transcribed_and_captioned_too()
    {
        var session = NewSession();
        AddSpeech(session, "first", 0);
        var added = false;
        var provider = new SlowProvider(path =>
        {
            if (!path.EndsWith("first.mp4", StringComparison.OrdinalIgnoreCase)) return;
            added = Task.Run(() => ProjectHub.RunSerialized(() => { AddSpeech(session, "late", 150); return true; })).Wait(Patience);
        });
        ToolExecutor.TranscriptionProviderOverride = provider;

        var result = Returns("add_captions", new JsonObject { ["maxWords"] = 2 });

        Assert.False(result.IsError, result.Content[0].Text);
        Assert.True(added, "the clip could not be added while the audio was being transcribed");
        Assert.Equal(2, provider.Asked.Count);
        Assert.Contains(Captions(session), caption => caption.StartFrame >= 150);
        Assert.DoesNotContain("skipped", result.Content[0].Text);
    }

    // An undo puts other timeline objects in the project. Captions added to the one read before the wait would be
    // lost with it; they belong in the project as it is when the wait ends.
    [Fact]
    public void An_undo_made_while_the_audio_was_transcribed_does_not_lose_the_captions()
    {
        var session = NewSession();
        AddSpeech(session, "talk", 0);
        session.RecordBeforeEdit();
        AddSpeech(session, "second", 150);
        session.MarkDirty();
        var undone = false;
        var provider = new SlowProvider(path =>
        {
            if (!path.EndsWith("talk.mp4", StringComparison.OrdinalIgnoreCase)) return;
            undone = Task.Run(() => ProjectHub.RunSerialized(() => { session.Undo(); return true; })).Wait(Patience);
        });

        var generated = Finishes(
            Task.Run(() => CaptionGenerator.GenerateAsync(session, provider, new CaptionRequest { MaxWords = 2 })),
            "caption generation");

        Assert.True(undone, "the edit could not be undone while the audio was being transcribed");
        Assert.DoesNotContain(session.ActiveTimeline.Tracks.SelectMany(t => t.Clips), c => c.Id == "second");
        var captions = Captions(session);
        Assert.Equal(generated.CreatedClipIds.Order(), captions.Select(c => c.Id).Order());
        Assert.NotEmpty(captions);
        Assert.All(captions, caption => Assert.True(caption.StartFrame < 150, $"a caption at frame {caption.StartFrame} sits over the clip the undo removed"));
    }

    // trackIndex names a track by where it is when the call is made. A track added above it during the wait moves
    // it down one; the captions still come from the track that was chosen.
    [Fact]
    public void The_chosen_track_is_still_the_one_captioned_after_a_track_is_added_above_it()
    {
        var session = NewSession();
        AddSpeech(session, "talk", 0);
        var chosen = session.ActiveTimeline.Tracks[0].Id;
        var inserted = false;
        ToolExecutor.TranscriptionProviderOverride = new SlowProvider(_ =>
        {
            inserted = Task.Run(() => ProjectHub.RunSerialized(() =>
            {
                session.ActiveTimeline.Tracks.Insert(0, new Track { Type = ClipType.video });
                return true;
            })).Wait(Patience);
        });

        var result = Returns("add_captions", new JsonObject { ["maxWords"] = 2, ["trackIndex"] = 0 });

        Assert.False(result.IsError, result.Content[0].Text);
        Assert.True(inserted, "the track could not be added while the audio was being transcribed");
        Assert.NotEmpty(Captions(session));
        Assert.Equal(chosen, session.ActiveTimeline.Tracks[2].Id);
    }

    [Fact]
    public void Captions_for_a_chosen_track_say_so_when_that_track_was_removed_meanwhile()
    {
        var session = NewSession();
        AddSpeech(session, "talk", 0);
        ToolExecutor.TranscriptionProviderOverride = new SlowProvider(_ =>
            Task.Run(() => ProjectHub.RunSerialized(() => { session.ActiveTimeline.Tracks.RemoveAt(0); return true; })).Wait(Patience));

        var result = Returns("add_captions", new JsonObject { ["maxWords"] = 2, ["trackIndex"] = 0 });

        Assert.True(result.IsError);
        Assert.Contains("The track chosen for captions was removed", result.Content[0].Text);
        Assert.Empty(session.ActiveTimeline.Tracks);
    }

    // The user may be mid-drag when the transcript is ready. An agent's edit never lands inside an open gesture;
    // add_captions waits for the gesture to end, then adds its captions as its own undo step above the user's.
    [Fact]
    public void Add_captions_waits_for_a_drag_the_user_began_while_it_transcribed()
    {
        var session = NewSession();
        var talk = AddSpeech(session, "talk", 0);
        var drag = new ClipLiveEdit();
        var openWhenTranscribed = false;
        ToolExecutor.TranscriptionProviderOverride = new SlowProvider(path =>
        {
            Task.Run(() => ProjectHub.RunSerialized(() =>
            {
                drag.Begin(session);
                drag.Mutate(() => talk.Opacity = 0.5);
                return true;
            })).Wait(Patience);
            openWhenTranscribed = session.EditorGestureOpen;
            // The drag ends a little after the transcript is ready.
            _ = Task.Run(async () =>
            {
                await Task.Delay(400);
                ProjectHub.RunSerialized(() => { drag.End(); return true; });
            });
        });

        var result = Returns("add_captions", new JsonObject { ["maxWords"] = 2 });

        Assert.True(openWhenTranscribed, "the drag was not open when the transcript was ready");
        Assert.False(result.IsError, result.Content[0].Text);
        Assert.NotEmpty(Captions(session));
        Assert.Equal(0.5, talk.Opacity);
        Assert.Equal(EditOrigin.Agent, session.PeekUndo()!.Value.Origin);
    }

    [Fact]
    public void Add_captions_is_refused_in_the_usual_words_when_the_drag_outlasts_its_patience()
    {
        var session = NewSession();
        var talk = AddSpeech(session, "talk", 0);
        var drag = new ClipLiveEdit();
        ToolExecutor.TranscriptionProviderOverride = new SlowProvider(_ =>
            Task.Run(() => ProjectHub.RunSerialized(() => { drag.Begin(session); return true; })).Wait(Patience));
        var usual = ToolExecutor.EditorGesturePatience;
        ToolExecutor.EditorGesturePatience = TimeSpan.FromMilliseconds(200);
        try
        {
            var result = Returns("add_captions", new JsonObject { ["maxWords"] = 2 });

            Assert.True(result.IsError);
            Assert.Contains("An editor action is in progress in Temno", result.Content[0].Text);
            Assert.Empty(Captions(session));
            Assert.True(session.EditorGestureOpen);
        }
        finally
        {
            ToolExecutor.EditorGesturePatience = usual;
            drag.End(keep: false);
        }
    }

    // Called on the UI thread itself, the tool holds that thread for the whole wait, as every tool did before. It
    // must still finish: each read of the timeline is asked for by the calling thread, not by the thread where a
    // transcription ended, which would wait for the very thread that is waiting for it.
    [Fact]
    public void Add_captions_run_on_the_ui_thread_itself_still_adds_its_captions()
    {
        using var ui = new UiThread();
        ProjectHub.ConfigureDispatcher(ui);
        var session = NewSession();
        AddSpeech(session, "talk", 0);
        ToolExecutor.TranscriptionProviderOverride = new SlowProvider(_ => { });

        var result = Finishes(
            Task.Run(() => ui.Invoke(() => ToolExecutor.Execute("add_captions", new JsonObject { ["maxWords"] = 2 }))),
            "add_captions on the UI thread");

        Assert.False(result.IsError, result.Content[0].Text);
        Assert.NotEmpty(Captions(session));
    }

    // What add_captions answers with describes the active timeline. If the user opened another one during the wait,
    // the captions are added to neither: not to the one the agent no longer sees, nor to one it never asked about.
    [Fact]
    public void Add_captions_adds_nothing_when_another_timeline_was_opened_while_it_transcribed()
    {
        var session = NewSession();
        AddSpeech(session, "talk", 0);
        var first = session.ActiveTimeline;
        var other = new Timeline { Name = "Other", Fps = 30, Tracks = [new Track { Type = ClipType.video }] };
        session.ProjectFile.Timelines.Add(other);
        var switched = false;
        ToolExecutor.TranscriptionProviderOverride = new SlowProvider(_ =>
        {
            switched = Task.Run(() => ProjectHub.RunSerialized(() => { session.ProjectFile.ActiveTimelineId = other.Id; return true; })).Wait(Patience);
        });

        var result = Returns("add_captions", new JsonObject { ["maxWords"] = 2 });

        Assert.True(switched, "the other timeline could not be opened while the audio was being transcribed");
        Assert.True(result.IsError);
        Assert.Contains("another timeline was opened", result.Content[0].Text);
        Assert.Single(first.Tracks);
        Assert.Single(other.Tracks);
        Assert.Empty(other.Tracks[0].Clips);
        Assert.False(session.CanUndo());
    }

    // The Captions tab starts generation from the UI thread and awaits it. The track is added on that thread, not
    // on the one where the transcription ended, where it would race the window drawing the timeline.
    [Fact]
    public void Generation_started_on_the_ui_thread_places_its_captions_there()
    {
        using var ui = new UiThread();
        ProjectHub.ConfigureDispatcher(ui);
        var session = NewSession();
        AddSpeech(session, "talk", 0);
        var editThreads = new ConcurrentBag<int>();
        session.Changed += (_, _) => editThreads.Add(Environment.CurrentManagedThreadId);

        var generated = Finishes(
            ui.Invoke(() => CaptionGenerator.GenerateAsync(session, new SlowProvider(_ => { }), new CaptionRequest { MaxWords = 2 })),
            "caption generation");

        Assert.NotEmpty(generated.CreatedClipIds);
        Assert.NotEmpty(editThreads);
        Assert.All(editThreads, thread => Assert.Equal(ui.ThreadId, thread));
    }

    // Started by a thread that holds the gate and blocks until it is done, generation could never take the gate
    // again from the thread where transcription ends. It says so at once instead.
    [Fact]
    public void Generation_refuses_a_caller_that_holds_the_gate()
    {
        var session = NewSession();
        AddSpeech(session, "talk", 0);

        var refused = ProjectHub.RunUnderGate(() => Assert.Throws<InvalidOperationException>(() =>
            CaptionGenerator.GenerateAsync(session, new FakeTranscriptionProvider(), new CaptionRequest()).GetAwaiter().GetResult()));

        Assert.Contains("project gate free", refused.Message);
        Assert.Empty(Captions(session));
        Assert.False(ProjectHub.HoldsGate);
    }

    /// <summary>
    /// Answers after a real wait, on a thread-pool thread, and runs <paramref name="during"/> there first: what
    /// the rest of the app could or could not do while this file was being transcribed.
    /// </summary>
    private sealed class SlowProvider(Action<string> during) : ITranscriptionProvider
    {
        public TranscriptionProvider Provider => TranscriptionProvider.local;

        public ConcurrentQueue<string> Asked { get; } = new();

        public async Task<TranscriptionResult> TranscribeAsync(
            string mediaPath, string? language = null, CancellationToken cancellationToken = default)
        {
            Asked.Enqueue(mediaPath);
            await Task.Delay(40, cancellationToken).ConfigureAwait(false);
            during(mediaPath);
            return FakeTranscriptionProvider.MakeTranscript(["captions", "arrive", "late", "today"]);
        }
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

        public int ThreadId => _thread.ManagedThreadId;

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
