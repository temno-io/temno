using Temno.Core.Editing;
using Temno.Core.Models;
using Temno.Core.Session;
using Temno.Core.Transcription;
using Xunit;

namespace Temno.Core.Tests;

// Two tests here set the static TranscriptDiskCache seam; the collection keeps them serial with
// every other seam user so a parallel Dispose cannot reset the root under a running test.
[Collection("EnvRegistry")]
public sealed class TranscriptIndexViewModelTests
{
    [Fact]
    public void SeekAndActiveWord_UseAbsoluteWordTiming()
    {
        var vm = ViewModel(
            Word(0, "twelve", 372, 381),
            Word(1, "forty", 390, 399));

        Assert.Equal(372, vm.SeekFrameForWord(0)); // 12.40 s at 30 fps
        Assert.Equal(0, vm.ActiveWordAtFrame(372)?.Index);
        Assert.Equal(0, vm.ActiveWordAtFrame(380)?.Index);
        Assert.Null(vm.ActiveWordAtFrame(381));
        Assert.Null(vm.ActiveWordAtFrame(389));
        Assert.Equal(1, vm.ActiveWordAtFrame(390)?.Index);
    }

    [Fact]
    public void Search_FiltersSentenceRows_AndNextWraps()
    {
        var vm = ViewModel(
            Word(0, "Opening", 0, 6),
            Word(1, "line.", 7, 12),
            Word(2, "Budget", 30, 36),
            Word(3, "review.", 37, 45),
            Word(4, "Another", 60, 66),
            Word(5, "budget.", 67, 75));

        Assert.Equal(3, vm.Rows.Count);
        vm.SetSearchQuery("budget");

        Assert.Equal(2, vm.VisibleRows.Count);
        Assert.Equal(30, vm.MoveToNextSearchResult()?.StartFrame);
        Assert.Equal(60, vm.MoveToNextSearchResult()?.StartFrame);
        Assert.Equal(30, vm.MoveToNextSearchResult()?.StartFrame);

        vm.SetSearchQuery("missing");
        Assert.Empty(vm.VisibleRows);
        Assert.Null(vm.MoveToNextSearchResult());
    }

    [Fact]
    public void CutPlan_EqualsRemoveWordsPlanner_AndAppliesAsOneUndo()
    {
        var words = new[]
        {
            Word(0, "keep", 10, 20, clipEnd: 100),
            Word(1, "um", 30, 40, clipEnd: 100),
            Word(2, "keep", 50, 60, clipEnd: 100),
        };
        var vm = ViewModel(words);

        var plan = vm.CreateCutPlan(1, 1);
        var expected = WordCutPlanner.CutRanges(
            words.Select(w => new WordCutPlanner.Word(w.StartFrame, w.EndFrame, w.Index == 1)).ToList(),
            clipStart: 0,
            clipEnd: 100,
            WordCutPlanner.KeepGapFrames(CutAggressiveness.balanced, 30));

        Assert.Equal(expected, plan.Ranges);
        var range = Assert.Single(plan.Ranges);
        Assert.Equal(new FrameRange(22, 48), range);

        var session = ProjectSession.CreateNew(fps: 30);
        session.ActiveTimeline.Tracks[0].Clips.Add(new Clip
        {
            Id = "clip",
            MediaRef = "media",
            MediaType = ClipType.video,
            StartFrame = 0,
            DurationFrames = 100,
        });

        Assert.True(plan.ApplyTo(session).Ok);
        Assert.True(session.CanUndo());
        session.Undo();
        Assert.False(session.CanUndo());
        var restored = Assert.Single(session.ActiveTimeline.Tracks[0].Clips);
        Assert.Equal(0, restored.StartFrame);
        Assert.Equal(100, restored.DurationFrames);
    }

    [Fact]
    public async Task LoadAsync_UsesTranscriptDiskCacheWithoutRetranscribing()
    {
        var root = Path.Combine(Path.GetTempPath(), "temno-index-vm-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var mediaPath = Path.Combine(root, "speech.mp4");
        File.WriteAllText(mediaPath, "cached transcript fixture");
        TranscriptDiskCache.SetRootForTests(Path.Combine(root, "cache"));
        try
        {
            TranscriptDiskCache.Store(mediaPath, new TranscriptionResult
            {
                Text = "cached",
                Words =
                [
                    new TranscriptionWord { Text = "cached", Start = 0.25, End = 0.5 },
                ],
            });

            var session = ProjectSession.CreateNew(fps: 30);
            session.Manifest.Entries.Add(new MediaManifestEntry
            {
                Id = "media",
                Name = "speech",
                Type = ClipType.video,
                HasAudio = true,
                Source = MediaSource.External(mediaPath),
                Duration = 2,
            });
            session.ActiveTimeline.Tracks[0].Clips.Add(new Clip
            {
                Id = "clip",
                MediaRef = "media",
                MediaType = ClipType.video,
                StartFrame = 0,
                DurationFrames = 60,
            });
            var provider = new CountingThrowingProvider();

            var vm = await TranscriptIndexViewModel.LoadAsync(session, provider);

            Assert.Equal(0, provider.CallCount);
            Assert.Equal("cached", Assert.Single(vm.Words).Text);
            Assert.Equal(TranscriptIndexAvailability.Cached, TranscriptIndexViewModel.Classify(session));
        }
        finally
        {
            TranscriptDiskCache.SetRootForTests(null);
            try { Directory.Delete(root, recursive: true); } catch { }
        }
    }

    [Fact]
    public void Classify_NoSpeechMedia_WhenTimelineHasNoAudio()
    {
        var session = ProjectSession.CreateNew(fps: 30);
        Assert.Equal(TranscriptIndexAvailability.NoSpeechMedia, TranscriptIndexViewModel.Classify(session));
    }

    [Fact]
    public async Task LoadCachedAsync_DoesNotTranscribeUncachedSpeech()
    {
        var root = Path.Combine(Path.GetTempPath(), "temno-index-uncached-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var mediaPath = Path.Combine(root, "speech.mp4");
        File.WriteAllText(mediaPath, "uncached speech fixture");
        TranscriptDiskCache.SetRootForTests(Path.Combine(root, "cache"));
        try
        {
            var session = SpeechSession(mediaPath);
            Assert.Equal(
                TranscriptIndexAvailability.UncachedSpeech,
                TranscriptIndexViewModel.Classify(session));

            var vm = await TranscriptIndexViewModel.LoadCachedAsync(session);

            Assert.Empty(vm.Words);
            Assert.True(vm.IsEmpty);
        }
        finally
        {
            TranscriptDiskCache.SetRootForTests(null);
            try { Directory.Delete(root, recursive: true); } catch { }
        }
    }

    [Fact]
    public void CutPlan_LinkedAvPair_RipplesBothTracksInOneUndoStep()
    {
        var words = new[]
        {
            Word(0, "keep", 10, 20, clipEnd: 100, clipId: "a1", trackIndex: 2),
            Word(1, "um", 30, 40, clipEnd: 100, clipId: "a1", trackIndex: 2),
            Word(2, "keep", 50, 60, clipEnd: 100, clipId: "a1", trackIndex: 2),
        };
        var vm = ViewModel(words);
        var plan = vm.CreateCutPlan(1, 1);

        var session = ProjectSession.CreateNew(fps: 30);
        session.ActiveTimeline.Tracks[0].Clips.Add(new Clip
        {
            Id = "v1", MediaRef = "media", MediaType = ClipType.video,
            StartFrame = 0, DurationFrames = 100, LinkGroupId = "L1",
        });
        session.ActiveTimeline.Tracks[2].Clips.Add(new Clip
        {
            Id = "a1", MediaRef = "media", MediaType = ClipType.audio,
            StartFrame = 0, DurationFrames = 100, LinkGroupId = "L1",
        });

        var result = plan.ApplyTo(session);
        Assert.True(result.Ok, result.Error);

        var videoClips = session.ActiveTimeline.Tracks[0].Clips.OrderBy(c => c.StartFrame).ToList();
        var audioClips = session.ActiveTimeline.Tracks[2].Clips.OrderBy(c => c.StartFrame).ToList();
        Assert.Equal(
            videoClips.Select(c => (c.StartFrame, c.DurationFrames, c.TrimStartFrame)),
            audioClips.Select(c => (c.StartFrame, c.DurationFrames, c.TrimStartFrame)));
        Assert.Equal(100 - plan.RemovedFrames, videoClips.Sum(c => c.DurationFrames));

        // Left and right surviving A/V pairs must hold distinct LinkGroupIds so moving one pair
        // never drags the surviving pair across the cut.
        Assert.Equal(2, videoClips.Count);
        Assert.Equal("L1", videoClips[0].LinkGroupId);
        Assert.Equal("L1", audioClips[0].LinkGroupId);
        Assert.False(string.IsNullOrEmpty(videoClips[1].LinkGroupId));
        Assert.Equal(videoClips[1].LinkGroupId, audioClips[1].LinkGroupId);
        Assert.NotEqual(videoClips[0].LinkGroupId, videoClips[1].LinkGroupId);

        // Moving the right pair moves both right V+A fragments together while leaving left [0, 30) untouched.
        var rightStartBefore = videoClips[1].StartFrame;
        var move = EditCommands.MoveLinkedClips(session, [new LinkedClipMove(videoClips[1].Id, TrackIndex: 0, NewStartFrame: rightStartBefore + 20)]);
        Assert.True(move.Ok, move.Error);
        Assert.Equal(0, videoClips[0].StartFrame);
        Assert.Equal(0, audioClips[0].StartFrame);
        Assert.Equal(rightStartBefore + 20, videoClips[1].StartFrame);
        Assert.Equal(rightStartBefore + 20, audioClips[1].StartFrame);

        // Undo move, then one undo restores the entire linked cut.
        session.Undo();
        Assert.True(session.CanUndo());
        session.Undo();
        Assert.False(session.CanUndo());
        var restoredV = Assert.Single(session.ActiveTimeline.Tracks[0].Clips);
        var restoredA = Assert.Single(session.ActiveTimeline.Tracks[2].Clips);
        Assert.Equal(100, restoredV.DurationFrames);
        Assert.Equal(100, restoredA.DurationFrames);
        Assert.Equal("L1", restoredV.LinkGroupId);
        Assert.Equal("L1", restoredA.LinkGroupId);
    }

    // The linked picture sits on a track with an unrelated clip. When the linked picture comes first nothing linked
    // has to move, so the cut goes ahead and the unrelated clip stays whole; when it comes last it would have to move
    // left into that clip, and the cut is refused.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void CutPlan_LinkedAvPartnerTrackWithStrayClip_NeverCutsTheStray(bool linkedPictureLast)
    {
        var words = new[]
        {
            Word(0, "keep", 10, 20, clipEnd: 100, clipId: "a1", trackIndex: 2),
            Word(1, "um", 30, 40, clipEnd: 100, clipId: "a1", trackIndex: 2),
            Word(2, "keep", 50, 60, clipEnd: 100, clipId: "a1", trackIndex: 2),
        };
        var vm = ViewModel(words);
        var plan = vm.CreateCutPlan(1, 1);

        var session = ProjectSession.CreateNew(fps: 30);
        session.Manifest.Entries.Add(new MediaManifestEntry
        {
            Id = "otherMedia", Name = "broll", Type = ClipType.video,
            Source = MediaSource.External("broll.mp4"), Duration = 10,
        });
        session.ActiveTimeline.Tracks[0].Clips.Add(new Clip
        {
            Id = "v1", MediaRef = "media", MediaType = ClipType.video,
            StartFrame = linkedPictureLast ? 90 : 0, DurationFrames = 10, LinkGroupId = "L1",
        });
        session.ActiveTimeline.Tracks[0].Clips.Add(new Clip
        {
            Id = "stray", MediaRef = "otherMedia", MediaType = ClipType.video,
            StartFrame = linkedPictureLast ? 0 : 10, DurationFrames = 90,
        });
        session.ActiveTimeline.Tracks[2].Clips.Add(new Clip
        {
            Id = "a1", MediaRef = "media", MediaType = ClipType.audio,
            StartFrame = 0, DurationFrames = 100, LinkGroupId = "L1",
        });

        var result = plan.ApplyTo(session);
        var stray = session.ActiveTimeline.Tracks[0].Clips.Single(c => c.Id == "stray");
        Assert.Equal((linkedPictureLast ? 0 : 10, 90), (stray.StartFrame, stray.DurationFrames));
        Assert.Equal(2, session.ActiveTimeline.Tracks[0].Clips.Count);
        if (linkedPictureLast)
        {
            Assert.False(result.Ok);
            Assert.Contains("Nothing was cut: track 0 (V2) holds clip stray (\"broll\") inside the cut", result.Error, StringComparison.Ordinal);
            Assert.Equal(100, Assert.Single(session.ActiveTimeline.Tracks[2].Clips).DurationFrames);
            return;
        }
        Assert.True(result.Ok, result.Error);
        Assert.Equal(100 - plan.RemovedFrames, session.ActiveTimeline.Tracks[2].Clips.Sum(c => c.DurationFrames));
    }

    [Fact]
    public async Task ClearCachedForTimeline_RemovesOnlyTimelineCache_AndFlipsToUncached()
    {
        var root = Path.Combine(Path.GetTempPath(), "temno-index-clear-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var timelineMedia = Path.Combine(root, "timeline.mp4");
        var unrelatedMedia = Path.Combine(root, "other.mp4");
        File.WriteAllText(timelineMedia, "timeline speech");
        File.WriteAllText(unrelatedMedia, "other speech");
        TranscriptDiskCache.SetRootForTests(Path.Combine(root, "cache"));
        try
        {
            TranscriptDiskCache.Store(timelineMedia, FakeTranscriptionProvider.MakeTranscript(["hello", "world"]));
            TranscriptDiskCache.Store(unrelatedMedia, FakeTranscriptionProvider.MakeTranscript(["stay"]));

            var session = SpeechSession(timelineMedia);
            // Add a linked audio partner to match real timelines.
            session.ActiveTimeline.Tracks[0].Clips[0].LinkGroupId = "L1";
            session.ActiveTimeline.Tracks[2].Clips.Add(new Clip
            {
                Id = "a1", MediaRef = "media", MediaType = ClipType.audio,
                StartFrame = 0, DurationFrames = 60, LinkGroupId = "L1",
            });

            Assert.Equal(TranscriptIndexAvailability.Cached, TranscriptIndexViewModel.Classify(session));

            var removed = TranscriptIndexViewModel.ClearCachedForTimeline(session);

            Assert.Equal(1, removed);
            Assert.False(TranscriptDiskCache.HasCached(timelineMedia));
            Assert.True(TranscriptDiskCache.HasCached(unrelatedMedia));
            Assert.Equal(TranscriptIndexAvailability.UncachedSpeech, TranscriptIndexViewModel.Classify(session));
            Assert.True((await TranscriptIndexViewModel.LoadCachedAsync(session)).IsEmpty);
        }
        finally
        {
            TranscriptDiskCache.SetRootForTests(null);
            try { Directory.Delete(root, recursive: true); } catch { }
        }
    }

    [Fact]
    public void SelectableRangeForTrack_ReturnsContiguousSingleTrackRun()
    {
        var vm = ViewModel(
            Word(0, "a", 0, 10, clipId: "c1", trackIndex: 0),
            Word(1, "b", 12, 22, clipId: "c1", trackIndex: 0),
            Word(2, "c", 30, 40, clipId: "c2", trackIndex: 1),
            Word(3, "d", 42, 52, clipId: "c2", trackIndex: 1),
            Word(4, "e", 60, 70, clipId: "c3", trackIndex: 0),
            Word(5, "f", 72, 82, clipId: "c3", trackIndex: 0));

        Assert.Equal((0, 1), vm.SelectableRangeForTrack());
        Assert.Equal((2, 3), vm.SelectableRangeForTrack(2));
        Assert.Equal((4, 5), vm.SelectableRangeForTrack(5));
    }

    private static ProjectSession SpeechSession(string mediaPath)
    {
        var session = ProjectSession.CreateNew(fps: 30);
        session.Manifest.Entries.Add(new MediaManifestEntry
        {
            Id = "media",
            Name = "speech",
            Type = ClipType.video,
            HasAudio = true,
            Source = MediaSource.External(mediaPath),
            Duration = 2,
        });
        session.ActiveTimeline.Tracks[0].Clips.Add(new Clip
        {
            Id = "clip",
            MediaRef = "media",
            MediaType = ClipType.video,
            StartFrame = 0,
            DurationFrames = 60,
        });
        return session;
    }

    private static TranscriptIndexViewModel ViewModel(params TimelineWord[] words)
        => new(new TimelineTranscript(words, [], "test"), fps: 30);

    private static TimelineWord Word(
        int index,
        string text,
        int start,
        int end,
        int clipEnd = 600,
        string clipId = "clip",
        int trackIndex = 0)
        => new(
            Index: index,
            ClipId: clipId,
            TrackIndex: trackIndex,
            ClipStartFrame: 0,
            ClipEndFrame: clipEnd,
            Text: text,
            StartFrame: start,
            EndFrame: end,
            SourceStart: start / 30.0,
            SourceEnd: end / 30.0,
            Speaker: null);

    private sealed class CountingThrowingProvider : ITranscriptionProvider
    {
        public int CallCount { get; private set; }

        public TranscriptionProvider Provider => TranscriptionProvider.local;

        public Task<TranscriptionResult> TranscribeAsync(
            string mediaPath,
            string? language = null,
            CancellationToken cancellationToken = default)
        {
            CallCount++;
            throw new InvalidOperationException("cache miss");
        }
    }
}
