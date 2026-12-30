using System.Text.Json.Nodes;
using Temno.Core.Models;
using Temno.Core.Session;
using Temno.Core.Transcription;
using Temno.Mcp;
using Xunit;

namespace Temno.Core.Tests;

// remove_words takes word numbers that an agent read from get_transcript. The numbers count the words in timeline
// order, so a cut, or an edit by the user, can leave a number pointing at another word. A number is accepted only
// while it still names the word it named when the transcript was last read.
[Collection("EnvRegistry")]
public sealed class WordNumbersFromATranscriptTests : IDisposable
{
    private static readonly string[] Talk = ["one", "two", "three", "four", "five", "six", "seven", "eight"];
    private static readonly string[] Other = ["alpha", "bravo", "charlie", "delta"];

    private readonly string _temp = Path.Combine(Path.GetTempPath(), "temno-word-numbers-" + Guid.NewGuid().ToString("N"));

    public WordNumbersFromATranscriptTests()
    {
        Directory.CreateDirectory(_temp);
        TranscriptDiskCache.SetRootForTests(Path.Combine(_temp, "cache"));
        ToolExecutor.TranscriptionProviderOverride = new WordsByFile();
    }

    public void Dispose()
    {
        ProjectHub.ActiveSession = null;
        ToolExecutor.TranscriptionProviderOverride = null;
        TranscriptDiskCache.SetRootForTests(null);
        try { Directory.Delete(_temp, recursive: true); } catch { /* best effort */ }
    }

    // Words half a second apart: at 30 fps, word n starts at frame 15 n and lasts 12 frames.
    private sealed class WordsByFile : ITranscriptionProvider
    {
        public TranscriptionProvider Provider => TranscriptionProvider.local;

        public Task<TranscriptionResult> TranscribeAsync(
            string mediaPath, string? language = null, CancellationToken cancellationToken = default) =>
            Task.FromResult(FakeTranscriptionProvider.MakeTranscript(
                mediaPath.EndsWith("other.mp4", StringComparison.OrdinalIgnoreCase) ? Other : Talk));
    }

    private ProjectSession Project()
    {
        var session = ProjectSession.CreateNew(fps: 30, width: 1920, height: 1080);
        session.ActiveTimeline.Tracks.RemoveAll(t => t.Type != ClipType.video);
        session.ActiveTimeline.Tracks.RemoveRange(1, session.ActiveTimeline.Tracks.Count - 1);
        Media(session, "M-talk", "talk.mp4");
        Media(session, "M-other", "other.mp4");
        // Another file whose transcript has the same words at the same times as talk.mp4.
        Media(session, "M-third", "third.mp4");
        session.ActiveTimeline.Tracks[0].Clips.Add(TalkClip());
        ProjectHub.ActiveSession = session;
        return session;
    }

    private void Media(ProjectSession session, string id, string name)
    {
        var file = Path.Combine(_temp, name);
        File.WriteAllText(file, "audio");
        session.Manifest.Entries.Add(new MediaManifestEntry
        {
            Id = id, Name = name, Type = ClipType.video, HasAudio = true, Source = MediaSource.External(file), Duration = 5,
        });
    }

    private static Clip TalkClip(int start = 0) =>
        new() { Id = "talk", MediaRef = "M-talk", MediaType = ClipType.video, StartFrame = start, DurationFrames = 150 };

    private static Clip ThirdClip(int start) =>
        new() { Id = "third", MediaRef = "M-third", MediaType = ClipType.video, StartFrame = start, DurationFrames = 150 };

    private static Clip OtherClip(int start) =>
        new() { Id = "other", MediaRef = "M-other", MediaType = ClipType.video, StartFrame = start, DurationFrames = 150 };

    private static void Read(JsonObject? args = null)
    {
        var result = ToolExecutor.Execute("get_transcript", args ?? new JsonObject { ["granularity"] = "words" });
        Assert.False(result.IsError, result.Content[0].Text);
    }

    private static ToolCallResult Cut(params int[] numbers) =>
        ToolExecutor.Execute("remove_words", new JsonObject { ["words"] = new JsonArray(numbers.Select(n => (JsonNode)n).ToArray()) });

    private static string Removed(ToolCallResult result)
    {
        Assert.False(result.IsError, result.Content[0].Text);
        return JsonNode.Parse(result.Content[0].Text!)!["removedText"]!.GetValue<string>();
    }

    private static int Frames(ProjectSession session) =>
        session.ActiveTimeline.Tracks.SelectMany(t => t.Clips).Sum(c => c.DurationFrames);

    private static void RefusedWithNothingCut(ToolCallResult result, ProjectSession session, int framesBefore)
    {
        Assert.True(result.IsError, "the number was accepted: " + result.Content[0].Text);
        Assert.Contains("get_transcript", result.Content[0].Text);
        Assert.Contains("no words were removed", result.Content[0].Text);
        Assert.Equal(framesBefore, Frames(session));
    }

    // The case an agent meets most: two cuts from one read. After "two" is gone, 5 is "seven", not "six".
    [Fact]
    public void A_later_number_from_the_same_read_is_refused_after_a_cut_and_works_after_a_new_read()
    {
        var session = Project();
        Read();
        Assert.Equal("two", Removed(Cut(1)));
        var frames = Frames(session);

        var second = Cut(5);

        RefusedWithNothingCut(second, session, frames);
        Assert.Contains("\"six\"", second.Content[0].Text);
        Assert.Contains("\"seven\"", second.Content[0].Text);

        Read();
        Assert.Equal("seven", Removed(Cut(5)));
    }

    // A number below the cut still names the same word, so it is not refused.
    [Fact]
    public void An_earlier_number_from_the_same_read_still_works_after_a_cut()
    {
        Project();
        Read();
        Assert.Equal("six", Removed(Cut(5)));

        // Its neighbour first: the cut ends right beside it.
        Assert.Equal("five", Removed(Cut(4)));
        Assert.Equal("two", Removed(Cut(1)));
    }

    [Fact]
    public void A_number_is_refused_when_no_transcript_was_read_since_the_project_was_opened()
    {
        var session = Project();

        var result = Cut(1);

        RefusedWithNothingCut(result, session, 150);
        Assert.False(session.CanUndo());
    }

    // The same file opened again is another project to the app, even though its timeline has the same id.
    [Fact]
    public void Numbers_read_in_one_project_are_not_good_in_another()
    {
        var first = Project();
        Read();
        var reopened = Project();
        reopened.ActiveTimeline.Id = first.ActiveTimeline.Id;
        reopened.ProjectFile.ActiveTimelineId = first.ActiveTimeline.Id;

        var result = Cut(1);

        RefusedWithNothingCut(result, reopened, 150);
        Assert.Contains("no transcript has been read since the project was opened", result.Content[0].Text);
    }

    [Fact]
    public void Numbers_from_before_the_clips_were_reordered_are_refused()
    {
        var session = Project();
        var talk = session.ActiveTimeline.Tracks[0].Clips[0];
        session.ActiveTimeline.Tracks[0].Clips.Add(OtherClip(150));
        Read();
        talk.StartFrame = 400;

        var result = Cut(0);

        RefusedWithNothingCut(result, session, 300);
        Assert.Contains("\"one\"", result.Content[0].Text);
        Assert.Contains("\"alpha\"", result.Content[0].Text);
    }

    [Fact]
    public void Numbers_still_work_after_a_move_that_keeps_the_words_in_order()
    {
        var session = Project();
        Read();
        session.ActiveTimeline.Tracks[0].Clips[0].StartFrame = 90;

        Assert.Equal("two", Removed(Cut(1)));
    }

    // A split leaves the left part as the clip it was and makes the right part a new clip. A number is tied to its
    // clip, so the right part's numbers need a new read: that is the safe side of not knowing a copy from a split.
    [Fact]
    public void After_a_split_numbers_left_of_it_still_work_and_numbers_right_of_it_need_a_new_read()
    {
        var session = Project();
        Read();
        var clip = session.ActiveTimeline.Tracks[0].Clips[0];
        clip.DurationFrames = 59;
        session.ActiveTimeline.Tracks[0].Clips.Add(
            new Clip { Id = "talk-right", MediaRef = "M-talk", MediaType = ClipType.video, StartFrame = 59, TrimStartFrame = 59, DurationFrames = 91 });

        RefusedWithNothingCut(Cut(5), session, 150);
        Assert.Equal("two", Removed(Cut(1)));

        Read();
        Assert.Equal("six", Removed(Cut(4)));
    }

    // The clip the agent read is gone and a copy of it stands where it stood: the same words at the same numbers,
    // in a clip the agent has never been shown.
    [Fact]
    public void A_number_is_refused_when_its_clip_was_replaced_by_a_copy()
    {
        var session = Project();
        Read();
        session.ActiveTimeline.Tracks[0].Clips.Clear();
        session.ActiveTimeline.Tracks[0].Clips.Add(
            new Clip { Id = "talk-copy", MediaRef = "M-talk", MediaType = ClipType.video, StartFrame = 300, DurationFrames = 150 });

        RefusedWithNothingCut(Cut(1), session, 150);
    }

    // A relink keeps the clip and its media id and changes the file. Here the new file even has the same word at
    // the same time; it is still another recording.
    [Fact]
    public void A_number_is_refused_when_the_clips_media_was_relinked_to_another_file()
    {
        var session = Project();
        Read();
        session.Manifest.Entries.First(e => e.Id == "M-talk").Source = MediaSource.External(Path.Combine(_temp, "third.mp4"));

        RefusedWithNothingCut(Cut(1), session, 150);
    }

    // A read of one clip shows that clip's numbers and no others. It must not vouch for a number it did not show.
    [Fact]
    public void A_read_of_one_clip_does_not_vouch_for_numbers_it_did_not_show()
    {
        var session = Project();
        var talk = session.ActiveTimeline.Tracks[0].Clips[0];
        session.ActiveTimeline.Tracks[0].Clips.Add(OtherClip(150));
        session.ActiveTimeline.Tracks[0].Clips.Add(ThirdClip(300));
        Read();
        // The user deletes the first clip: 0 is "alpha" now. The agent then reads only the last clip.
        session.ActiveTimeline.Tracks[0].Clips.Remove(talk);
        Read(new JsonObject { ["granularity"] = "words", ["clipId"] = "third" });

        var result = Cut(0);

        RefusedWithNothingCut(result, session, 300);
        Assert.Contains("\"one\"", result.Content[0].Text);
        Assert.Contains("\"alpha\"", result.Content[0].Text);
        // What that read did show is good.
        Assert.Equal("one", Removed(Cut(4)));
    }

    [Fact]
    public void A_number_is_refused_with_its_reason_when_the_speech_it_named_is_gone()
    {
        var session = Project();
        Read();
        session.ActiveTimeline.Tracks[0].Clips.Clear();

        var result = Cut(1);

        RefusedWithNothingCut(result, session, 0);
        Assert.Contains("\"two\"", result.Content[0].Text);
    }

    // With the same recording on the timeline twice, "two" is spoken twice. If the first copy goes, word 1 is still a
    // "two" from the same moment of the same file, but it is the other copy's.
    [Fact]
    public void A_number_is_refused_when_another_copy_of_the_same_recording_took_its_place()
    {
        var session = Project();
        var first = session.ActiveTimeline.Tracks[0].Clips[0];
        session.ActiveTimeline.Tracks[0].Clips.Add(
            new Clip { Id = "talk-again", MediaRef = "M-talk", MediaType = ClipType.video, StartFrame = 150, DurationFrames = 150 });
        Read();
        session.ActiveTimeline.Tracks[0].Clips.Remove(first);

        var result = Cut(1);

        RefusedWithNothingCut(result, session, 150);
        Assert.Contains("another one took its place", result.Content[0].Text);
    }

    [Fact]
    public void Numbers_still_work_when_more_speech_was_added_after_them()
    {
        var session = Project();
        Read();
        session.ActiveTimeline.Tracks[0].Clips.Add(OtherClip(150));
        var frames = Frames(session);

        // 8 is "alpha" now, and was not on the timeline when the transcript was read.
        RefusedWithNothingCut(Cut(8), session, frames);
        Assert.Equal("two", Removed(Cut(1)));
    }

    [Fact]
    public void Numbers_work_again_once_the_cut_is_undone()
    {
        Project();
        Read();
        Assert.Equal("two", Removed(Cut(1)));
        Assert.True(Cut(5).IsError);

        Assert.False(ToolExecutor.Execute("undo", []).IsError);

        Assert.Equal("six", Removed(Cut(5)));
    }

    // Every tool works on the timeline that is open. The transcript read last is the only one the agent can be
    // going by, so numbers are good for that timeline alone, also when another one was read earlier.
    [Fact]
    public void Numbers_are_good_only_for_the_timeline_whose_transcript_was_read_last()
    {
        var session = Project();
        var firstId = session.ActiveTimeline.Id;
        var second = new Timeline { Name = "Second", Fps = 30, Tracks = [new Track { Type = ClipType.video }] };
        second.Tracks[0].Clips.Add(OtherClip(0));
        session.ProjectFile.Timelines.Add(second);
        Read();
        session.ProjectFile.ActiveTimelineId = second.Id;

        var onSecond = Cut(0);
        RefusedWithNothingCut(onSecond, session, 150);
        Assert.Contains("another timeline's", onSecond.Content[0].Text);

        Read();
        // The user goes back to the first timeline, which was read before the second.
        session.ProjectFile.ActiveTimelineId = firstId;
        var backOnFirst = Cut(0);
        RefusedWithNothingCut(backOnFirst, session, 150);
        Assert.Contains("another timeline's", backOnFirst.Content[0].Text);

        session.ProjectFile.ActiveTimelineId = second.Id;
        Read();
        Assert.Equal("alpha", Removed(Cut(0)));
    }

    [Fact]
    public void A_read_in_segments_covers_the_words_in_them()
    {
        Project();
        Read(new JsonObject { ["granularity"] = "segments" });

        Assert.Equal("six", Removed(Cut(5)));
    }

    // Words 0 and 1 are in the first 20 frames. The read shows those two, and vouches for those two.
    [Fact]
    public void A_read_of_part_of_the_timeline_covers_the_numbers_it_showed_and_no_others()
    {
        var session = Project();
        Read(new JsonObject { ["granularity"] = "words", ["startFrame"] = 0, ["endFrame"] = 20 });

        var notShown = Cut(5);
        RefusedWithNothingCut(notShown, session, 150);
        Assert.Contains("\"six\"", notShown.Content[0].Text);
        Assert.Equal("two", Removed(Cut(1)));
    }

    // A long transcript is read a page at a time. Each page adds its numbers to what has been shown.
    [Fact]
    public void Reads_of_two_parts_of_the_timeline_cover_both()
    {
        Project();
        Read(new JsonObject { ["granularity"] = "words", ["startFrame"] = 0, ["endFrame"] = 20 });
        Read(new JsonObject { ["granularity"] = "words", ["startFrame"] = 70, ["endFrame"] = 150 });

        Assert.Equal("six", Removed(Cut(5)));
        Assert.Equal("two", Removed(Cut(1)));
    }

    [Fact]
    public void Exact_words_need_no_read_and_are_found_where_they_are()
    {
        var session = Project();
        session.ActiveTimeline.Tracks[0].Clips[0].StartFrame = 60;

        var result = ToolExecutor.Execute("remove_words", new JsonObject { ["matches"] = new JsonArray("two") });

        Assert.Equal("two", Removed(result));
    }
}
