using System.Text.Json.Nodes;
using Temno.Core.Models;
using Temno.Core.Session;
using Temno.Core.Transcription;
using Temno.Mcp;
using Xunit;

namespace Temno.Core.Tests;

// remove_words.matches is described to agents as "literal word or phrase strings". A single word matches wherever it
// is spoken. A phrase matches where its words are spoken one after another: in one clip, or across clips that touch
// on the same track.
[Collection("EnvRegistry")]
public sealed class PhrasesInRemoveWordsTests : IDisposable
{
    private readonly string _temp = Path.Combine(Path.GetTempPath(), "temno-phrases-" + Guid.NewGuid().ToString("N"));
    private readonly Dictionary<string, string[]> _spoken = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, (string Text, double Start, double End)[]> _timed = new(StringComparer.OrdinalIgnoreCase);

    public PhrasesInRemoveWordsTests()
    {
        Directory.CreateDirectory(_temp);
        TranscriptDiskCache.SetRootForTests(Path.Combine(_temp, "cache"));
        ToolExecutor.TranscriptionProviderOverride = new Spoken(_spoken, _timed);
    }

    public void Dispose()
    {
        ProjectHub.ActiveSession = null;
        ToolExecutor.TranscriptionProviderOverride = null;
        TranscriptDiskCache.SetRootForTests(null);
        try { Directory.Delete(_temp, recursive: true); } catch { /* best effort */ }
    }

    // Words half a second apart: at 30 fps, word n starts at frame 15 n and lasts 12 frames.
    private sealed class Spoken(
        Dictionary<string, string[]> byFile, Dictionary<string, (string Text, double Start, double End)[]> timed) : ITranscriptionProvider
    {
        public TranscriptionProvider Provider => TranscriptionProvider.local;

        public Task<TranscriptionResult> TranscribeAsync(
            string mediaPath, string? language = null, CancellationToken cancellationToken = default)
        {
            var name = Path.GetFileName(mediaPath);
            if (!timed.TryGetValue(name, out var words))
                return Task.FromResult(FakeTranscriptionProvider.MakeTranscript(byFile[name]));
            var transcript = FakeTranscriptionProvider.MakeTranscript(words.Select(w => w.Text).ToArray());
            for (var i = 0; i < words.Length; i++)
            {
                transcript.Words[i].Start = words[i].Start;
                transcript.Words[i].End = words[i].End;
            }
            return Task.FromResult(transcript);
        }
    }

    private static ProjectSession Project()
    {
        var session = ProjectSession.CreateNew(fps: 30, width: 1920, height: 1080);
        session.ActiveTimeline.Tracks.RemoveAll(t => t.Type != ClipType.video);
        session.ActiveTimeline.Tracks.RemoveRange(1, session.ActiveTimeline.Tracks.Count - 1);
        ProjectHub.ActiveSession = session;
        return session;
    }

    /// <summary>A recording of <paramref name="words"/> and one clip that plays all of it from frame 0.</summary>
    private Clip Says(ProjectSession session, params string[] words)
    {
        const string name = "talk.mp4";
        var file = Path.Combine(_temp, name);
        File.WriteAllText(file, "audio");
        _spoken[name] = words;
        session.Manifest.Entries.Add(new MediaManifestEntry
        {
            Id = "M-talk", Name = name, Type = ClipType.video, HasAudio = true, Source = MediaSource.External(file), Duration = words.Length * 0.5,
        });
        var clip = new Clip { Id = "talk", MediaRef = "M-talk", MediaType = ClipType.video, StartFrame = 0, DurationFrames = words.Length * 15 };
        session.ActiveTimeline.Tracks[0].Clips.Add(clip);
        return clip;
    }

    /// <summary>A recording whose words have the times given, in seconds, and one clip that plays all of it.</summary>
    private Clip SaysAt(ProjectSession session, string name, int startFrame, int frames, double speed, params (string, double, double)[] words)
    {
        var file = Path.Combine(_temp, name);
        File.WriteAllText(file, "audio");
        _timed[name] = words;
        session.Manifest.Entries.Add(new MediaManifestEntry
        {
            Id = "M-" + name, Name = name, Type = ClipType.video, HasAudio = true, Source = MediaSource.External(file), Duration = frames * speed / 30.0,
        });
        var clip = new Clip { Id = name, MediaRef = "M-" + name, MediaType = ClipType.video, StartFrame = startFrame, DurationFrames = frames, Speed = speed };
        session.ActiveTimeline.Tracks[0].Clips.Add(clip);
        return clip;
    }

    /// <summary>The rest of the recording from word <paramref name="fromWord"/> on, as a second clip.</summary>
    private static Clip RestFrom(Clip whole, int fromWord, int startFrame)
    {
        var rest = new Clip
        {
            Id = "talk-rest", MediaRef = whole.MediaRef, MediaType = ClipType.video,
            StartFrame = startFrame, TrimStartFrame = fromWord * 15, DurationFrames = whole.DurationFrames - fromWord * 15,
        };
        whole.DurationFrames = fromWord * 15;
        return rest;
    }

    private static ToolCallResult Matches(params string[] entries) =>
        ToolExecutor.Execute("remove_words", new JsonObject { ["matches"] = new JsonArray(entries.Select(e => (JsonNode)e).ToArray()) });

    private static JsonNode Cut(ToolCallResult result)
    {
        Assert.False(result.IsError, result.Content[0].Text);
        return JsonNode.Parse(result.Content[0].Text!)!;
    }

    private static string[] StillSpoken()
    {
        var result = ToolExecutor.Execute("get_transcript", new JsonObject { ["granularity"] = "words" });
        if (result.IsError) return [];
        return JsonNode.Parse(result.Content[0].Text!)!["clips"]!.AsArray()
            .SelectMany(clip => clip!["words"]!.AsArray())
            .Select(word => word![1]!.GetValue<string>())
            .ToArray();
    }

    private static void NothingMatched(ToolCallResult result, ProjectSession session, int frames, string named)
    {
        Assert.True(result.IsError, "something was cut: " + result.Content[0].Text);
        Assert.Contains("No transcript words matched", result.Content[0].Text);
        Assert.Contains(named, result.Content[0].Text);
        Assert.Equal(frames, session.ActiveTimeline.Tracks.SelectMany(t => t.Clips).Sum(c => c.DurationFrames));
        Assert.False(session.CanUndo());
    }

    [Fact]
    public void A_phrase_is_removed_where_its_words_are_spoken_together()
    {
        var session = Project();
        Says(session, "I", "you", "know", "think", "you", "agree");

        var cut = Cut(Matches("you know"));

        Assert.Equal("you know", cut["removedText"]!.GetValue<string>());
        Assert.Equal(2, cut["removedWords"]!.GetValue<int>());
        Assert.Equal(["I", "think", "you", "agree"], StillSpoken());
    }

    [Fact]
    public void Case_and_the_punctuation_around_each_word_do_not_matter()
    {
        var session = Project();
        Says(session, "Well,", "You", "know,", "fine.");

        var cut = Cut(Matches("  you -  KNOW! "));

        Assert.Equal("You know,", cut["removedText"]!.GetValue<string>());
        Assert.Equal(["Well,", "fine."], StillSpoken());
    }

    [Fact]
    public void Every_place_the_phrase_is_spoken_is_removed()
    {
        var session = Project();
        Says(session, "you", "know", "first", "you", "know", "second");

        var cut = Cut(Matches("you know"));

        Assert.Equal(4, cut["removedWords"]!.GetValue<int>());
        Assert.Equal(["first", "second"], StillSpoken());
    }

    [Fact]
    public void A_longer_phrase_is_found_too()
    {
        var session = Project();
        Says(session, "it", "was", "sort", "of", "like", "this");

        Assert.Equal(3, Cut(Matches("sort of like"))["removedWords"]!.GetValue<int>());
        Assert.Equal(["it", "was", "this"], StillSpoken());
    }

    [Fact]
    public void Words_that_are_not_next_to_each_other_are_not_the_phrase()
    {
        var session = Project();
        Says(session, "you", "really", "know");

        NothingMatched(Matches("you know"), session, 45, "you know");
    }

    // The way a find-and-replace reads "very very" in "very very very": the first two, and one is left.
    [Fact]
    public void A_repeated_word_is_taken_from_the_left_without_overlap()
    {
        var session = Project();
        Says(session, "very", "very", "very", "good");

        Assert.Equal(2, Cut(Matches("very very"))["removedWords"]!.GetValue<int>());
        Assert.Equal(["very", "good"], StillSpoken());
        // The first two went: nothing that is left plays the start of the recording.
        Assert.All(session.ActiveTimeline.Tracks[0].Clips, clip => Assert.True(clip.TrimStartFrame >= 27, $"a clip still starts at source frame {clip.TrimStartFrame}"));
    }

    // A cut or a split in the middle of a phrase leaves two clips that touch. It is still spoken in one go.
    [Fact]
    public void A_phrase_is_found_across_two_clips_that_touch()
    {
        var session = Project();
        var whole = Says(session, "I", "you", "know", "it");
        session.ActiveTimeline.Tracks[0].Clips.Add(RestFrom(whole, fromWord: 2, startFrame: 30));

        var cut = Cut(Matches("you know"));

        Assert.Equal("you know", cut["removedText"]!.GetValue<string>());
        Assert.Equal(["I", "it"], StillSpoken());
    }

    // The split falls inside "you" (frames 15 to 27). Each clip owns the words whose middle it holds, so "you" is
    // the first clip's and its last frames are the second clip's. The phrase goes as one stretch all the same.
    [Fact]
    public void A_phrase_split_inside_one_of_its_words_is_removed_whole()
    {
        var session = Project();
        var whole = Says(session, "I", "you", "know", "it");
        whole.DurationFrames = 24;
        session.ActiveTimeline.Tracks[0].Clips.Add(new Clip
        {
            Id = "talk-rest", MediaRef = whole.MediaRef, MediaType = ClipType.video, StartFrame = 24, TrimStartFrame = 24, DurationFrames = 36,
        });

        Cut(Matches("you know"));

        Assert.DoesNotContain(session.ActiveTimeline.Tracks[0].Clips, clip =>
            clip.TrimStartFrame < 42 && clip.TrimStartFrame + clip.DurationFrames > 15);
    }

    // "you" and "know" are next to each other in the transcript and a minute apart in the recording.
    [Fact]
    public void Words_with_a_long_pause_between_them_are_not_the_phrase()
    {
        var session = Project();
        SaysAt(session, "pause.mp4", 0, 1830, 1, ("I", 0.0, 0.4), ("you", 0.5, 0.9), ("know", 60.0, 60.4), ("agree", 60.5, 60.9));

        NothingMatched(Matches("you know"), session, 1830, "you know");
    }

    // At eight times the speed "you" is shorter than a frame: it is in the transcript and cannot be cut. A phrase is
    // not found by cutting part of it.
    [Fact]
    public void A_word_too_short_to_have_a_frame_does_not_complete_a_phrase()
    {
        var session = Project();
        SaysAt(session, "fast.mp4", 0, 30, 8, ("you", 7.88, 7.99));
        SaysAt(session, "next.mp4", 30, 30, 1, ("know", 0.0, 0.4), ("fine", 0.5, 0.9));

        NothingMatched(Matches("you know"), session, 60, "you know");
    }

    // U+10100 is punctuation outside the range one char can hold.
    [Fact]
    public void Punctuation_beyond_the_basic_plane_is_ignored_like_any_other()
    {
        var session = Project();
        Says(session, "so", "you\U00010100", "know", "fine");

        Assert.Equal(2, Cut(Matches("you know"))["removedWords"]!.GetValue<int>());
        Assert.Equal(["so", "fine"], StillSpoken());
    }

    [Fact]
    public void A_phrase_is_not_found_across_a_gap_between_clips()
    {
        var session = Project();
        var whole = Says(session, "I", "you", "know", "it");
        session.ActiveTimeline.Tracks[0].Clips.Add(RestFrom(whole, fromWord: 2, startFrame: 90));

        NothingMatched(Matches("you know"), session, 60, "you know");
    }

    [Fact]
    public void A_phrase_is_not_found_across_two_tracks()
    {
        var session = Project();
        var whole = Says(session, "I", "you", "know", "it");
        session.ActiveTimeline.Tracks.Add(new Track { Type = ClipType.video });
        session.ActiveTimeline.Tracks[1].Clips.Add(RestFrom(whole, fromWord: 2, startFrame: 30));

        NothingMatched(Matches("you know"), session, 60, "you know");
    }

    // Some transcripts give a dash or an ellipsis a word of its own. It is not spoken, so it does not break the
    // phrase, and it is cut with it.
    [Fact]
    public void A_transcript_word_that_is_only_punctuation_does_not_break_a_phrase()
    {
        var session = Project();
        Says(session, "so", "you", "...", "know", "fine");

        Assert.Equal(3, Cut(Matches("you know"))["removedWords"]!.GetValue<int>());
        Assert.Equal(["so", "fine"], StillSpoken());
    }

    [Fact]
    public void A_single_word_still_matches_every_place_it_is_spoken()
    {
        var session = Project();
        Says(session, "um", "so", "Um,", "yes");

        Assert.Equal(2, Cut(Matches("um"))["removedWords"]!.GetValue<int>());
        Assert.Equal(["so", "yes"], StillSpoken());
    }

    [Fact]
    public void A_word_and_a_phrase_can_be_asked_for_together()
    {
        var session = Project();
        Says(session, "um", "you", "know", "yes", "you");

        Assert.Equal(3, Cut(Matches("um", "you know"))["removedWords"]!.GetValue<int>());
        Assert.Equal(["yes", "you"], StillSpoken());
    }

    // A transcript can give two written words as one spoken word. Asking for it by its text matched before phrases
    // did, and still does.
    [Fact]
    public void A_transcript_word_with_a_space_in_it_still_matches_as_one_word()
    {
        var session = Project();
        Says(session, "to", "New York", "now");

        Assert.Equal(1, Cut(Matches("new york"))["removedWords"]!.GetValue<int>());
        Assert.Equal(["to", "now"], StillSpoken());
    }

    // Written two ways, it is one entry to the caller. One way found it, so it is not named as missing.
    [Fact]
    public void An_entry_that_was_found_is_not_named_as_missing_because_of_how_another_was_written()
    {
        var session = Project();
        Says(session, "to", "New York", "now");

        var cut = Cut(Matches("new york", "new, york"));

        Assert.Equal(1, cut["removedWords"]!.GetValue<int>());
        Assert.DoesNotContain("No transcript words matched", cut["notes"]!.ToJsonString());
    }

    [Fact]
    public void A_phrase_that_is_not_spoken_is_named_beside_what_was_found()
    {
        var session = Project();
        Says(session, "um", "so", "yes");

        var cut = Cut(Matches("um", "you know"));

        Assert.Equal(1, cut["removedWords"]!.GetValue<int>());
        Assert.Contains("you know", cut["notes"]!.ToJsonString());
    }
}
