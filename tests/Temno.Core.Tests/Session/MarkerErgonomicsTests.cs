using Temno.Core.Models;
using Temno.Core.Session;
using Xunit;

namespace Temno.Core.Tests.Session;

/// <summary>
/// Filtered marker navigation and explicit single-undo shot-cut splitting.
/// </summary>
public sealed class MarkerErgonomicsTests
{
    [Fact]
    public void FindAdjacentMarker_NavigatesForwardAndBackward_WithOptionalFilter()
    {
        var session = ProjectSession.CreateNew();
        Assert.True(EditCommands.AddMarker(session, 30, "Intro").Ok);
        Assert.True(EditCommands.AddMarker(session, 90, "Cut A", kind: MarkerKinds.ShotCut, score: 0.92).Ok);
        Assert.True(EditCommands.AddMarker(session, 150, "Loud peak", kind: MarkerKinds.AudioMoment, score: 0.85, endFrame: 180).Ok);
        Assert.True(EditCommands.AddMarker(session, 240, "Cut B", kind: MarkerKinds.ShotCut, score: 0.96).Ok);

        var timeline = session.ActiveTimeline;

        // Unfiltered forward walk.
        Assert.Equal(30, EditCommands.FindAdjacentMarker(timeline, 0, forward: true)?.Frame);
        Assert.Equal(90, EditCommands.FindAdjacentMarker(timeline, 30, forward: true)?.Frame);
        Assert.Equal(240, EditCommands.FindAdjacentMarker(timeline, 150, forward: true)?.Frame);
        Assert.Null(EditCommands.FindAdjacentMarker(timeline, 240, forward: true));

        // Unfiltered backward walk.
        Assert.Equal(150, EditCommands.FindAdjacentMarker(timeline, 240, forward: false)?.Frame);
        Assert.Equal(30, EditCommands.FindAdjacentMarker(timeline, 90, forward: false)?.Frame);
        Assert.Null(EditCommands.FindAdjacentMarker(timeline, 30, forward: false));

        // Filtered walk honors predicate (e.g. active kind filter or text filter).
        bool ShotCutsOnly(Marker m) => string.Equals(m.Kind, MarkerKinds.ShotCut, StringComparison.Ordinal);
        Assert.Equal(90, EditCommands.FindAdjacentMarker(timeline, 0, forward: true, ShotCutsOnly)?.Frame);
        Assert.Equal(240, EditCommands.FindAdjacentMarker(timeline, 90, forward: true, ShotCutsOnly)?.Frame);
        Assert.Null(EditCommands.FindAdjacentMarker(timeline, 240, forward: true, ShotCutsOnly));
        Assert.Equal(90, EditCommands.FindAdjacentMarker(timeline, 240, forward: false, ShotCutsOnly)?.Frame);
        Assert.Null(EditCommands.FindAdjacentMarker(timeline, 90, forward: false, ShotCutsOnly));
    }

    [Fact]
    public void SplitClipsAtFrames_SplitsLinkedAudioVideo_SkipsLockedTrack_AndUndoesInOneStep()
    {
        var session = ProjectSession.CreateNew();
        var timeline = session.ActiveTimeline;
        timeline.Tracks.Clear();

        var v1 = new Track { Type = ClipType.video };
        var a1 = new Track { Type = ClipType.audio };
        var lockedV = new Track { Type = ClipType.video, Locked = true };
        timeline.Tracks.Add(v1);
        timeline.Tracks.Add(a1);
        timeline.Tracks.Add(lockedV);

        var linkGroup = Timeline.NewId();
        v1.Clips.Add(new Clip
        {
            MediaRef = "m1",
            MediaType = ClipType.video,
            StartFrame = 0,
            DurationFrames = 300,
            FadeInFrames = 10,
            FadeOutFrames = 15,
            LinkGroupId = linkGroup,
        });
        a1.Clips.Add(new Clip
        {
            MediaRef = "m1",
            MediaType = ClipType.audio,
            StartFrame = 0,
            DurationFrames = 300,
            LinkGroupId = linkGroup,
        });
        lockedV.Clips.Add(new Clip
        {
            MediaRef = "m2",
            MediaType = ClipType.video,
            StartFrame = 0,
            DurationFrames = 300,
        });

        var result = EditCommands.SplitClipsAtFrames(session, [200, 100, 100], out var splitCount);
        Assert.True(result.Ok, result.Error);
        Assert.Equal(4, splitCount); // 2 cuts across V1 + A1; lockedV skipped

        Assert.Equal(3, v1.Clips.Count);
        Assert.Equal(3, a1.Clips.Count);
        Assert.Single(lockedV.Clips);

        Assert.Equal([0, 100, 200], v1.Clips.Select(c => c.StartFrame).ToArray());
        Assert.Equal([100, 100, 100], v1.Clips.Select(c => c.DurationFrames).ToArray());
        Assert.Equal([0, 100, 200], v1.Clips.Select(c => c.TrimStartFrame).ToArray());

        // Outer fades remain; interior cut fades are zeroed.
        Assert.Equal(10, v1.Clips[0].FadeInFrames);
        Assert.Equal(0, v1.Clips[0].FadeOutFrames);
        Assert.Equal(0, v1.Clips[1].FadeInFrames);
        Assert.Equal(0, v1.Clips[1].FadeOutFrames);
        Assert.Equal(0, v1.Clips[2].FadeInFrames);
        Assert.Equal(15, v1.Clips[2].FadeOutFrames);

        // Each split segment forms its own distinct linked A/V pair.
        for (var i = 0; i < 3; i++)
        {
            Assert.False(string.IsNullOrEmpty(v1.Clips[i].LinkGroupId));
            Assert.Equal(v1.Clips[i].LinkGroupId, a1.Clips[i].LinkGroupId);
        }
        Assert.Equal(3, v1.Clips.Select(c => c.LinkGroupId).Distinct(StringComparer.Ordinal).Count());

        // Single undo restores the original unsplit timeline cleanly.
        session.Undo();
        Assert.Single(session.ActiveTimeline.Tracks[0].Clips);
        Assert.Single(session.ActiveTimeline.Tracks[1].Clips);
        Assert.Equal(300, session.ActiveTimeline.Tracks[0].Clips[0].DurationFrames);
    }

    [Fact]
    public void SplitClipsAtShotCutMarkers_SplitsOnlyAtShotCuts_AndFailsCleanlyWhenNoneExist()
    {
        var session = ProjectSession.CreateNew();
        var v1 = session.ActiveTimeline.Tracks.First(t => t.Type == ClipType.video);
        v1.Clips.Add(new Clip
        {
            MediaRef = "m1",
            MediaType = ClipType.video,
            StartFrame = 0,
            DurationFrames = 300,
        });

        Assert.True(EditCommands.AddMarker(session, 50, "Manual note").Ok);
        Assert.True(EditCommands.AddMarker(session, 150, "Peak", kind: MarkerKinds.AudioMoment, score: 0.9).Ok);

        var noneRes = EditCommands.SplitClipsAtShotCutMarkers(session, out var noneCount);
        Assert.False(noneRes.Ok);
        Assert.Equal(0, noneCount);
        Assert.Single(v1.Clips);

        Assert.True(EditCommands.AddMarker(session, 120, "Shot cut", kind: MarkerKinds.ShotCut, score: 0.95).Ok);
        var okRes = EditCommands.SplitClipsAtShotCutMarkers(session, out var okCount);
        Assert.True(okRes.Ok, okRes.Error);
        Assert.Equal(1, okCount);
        Assert.Equal(2, v1.Clips.Count);
        Assert.Equal([0, 120], v1.Clips.Select(c => c.StartFrame).ToArray());
    }

    [Fact]
    public void SplitClipsAtFrames_RetimedClipRepeatedCuts_DoNotAccumulateRoundingDrift()
    {
        var session = ProjectSession.CreateNew();
        var v1 = session.ActiveTimeline.Tracks.First(t => t.Type == ClipType.video);
        v1.Clips.Add(new Clip
        {
            MediaRef = "m1",
            MediaType = ClipType.video,
            StartFrame = 0,
            DurationFrames = 500,
            TrimStartFrame = 0,
            Speed = 0.5,
        });

        var res = EditCommands.SplitClipsAtFrames(session, [101, 202, 303, 404], out var splitCount);
        Assert.True(res.Ok, res.Error);
        Assert.Equal(4, splitCount);
        Assert.Equal(5, v1.Clips.Count);
        Assert.Equal([0, 101, 202, 303, 404], v1.Clips.Select(c => c.StartFrame).ToArray());
        // Rounded against original clip origin rather than cumulatively per fragment.
        Assert.Equal([0, 50, 101, 152, 202], v1.Clips.Select(c => c.TrimStartFrame).ToArray());
    }

    [Fact]
    public void SplitClipsAtFrames_CutAtLinkedPartnerStart_KeepsOverlappingRightFragmentsLinked()
    {
        var session = ProjectSession.CreateNew();
        var timeline = session.ActiveTimeline;
        timeline.Tracks.Clear();
        var v1 = new Track { Type = ClipType.video };
        var a1 = new Track { Type = ClipType.audio };
        timeline.Tracks.Add(v1);
        timeline.Tracks.Add(a1);

        var linkGroup = Timeline.NewId();
        v1.Clips.Add(new Clip
        {
            MediaRef = "m1",
            MediaType = ClipType.video,
            StartFrame = 0,
            DurationFrames = 200,
            LinkGroupId = linkGroup,
        });
        a1.Clips.Add(new Clip
        {
            MediaRef = "m1",
            MediaType = ClipType.audio,
            StartFrame = 100,
            DurationFrames = 100,
            LinkGroupId = linkGroup,
        });

        var res = EditCommands.SplitClipsAtFrames(session, [100], out var splitCount);
        Assert.True(res.Ok, res.Error);
        Assert.Equal(1, splitCount);
        Assert.Equal(2, v1.Clips.Count);
        Assert.Single(a1.Clips);

        var leftVideo = v1.Clips[0];
        var rightVideo = v1.Clips[1];
        var rightAudio = a1.Clips[0];

        Assert.Null(leftVideo.LinkGroupId);
        Assert.False(string.IsNullOrEmpty(rightVideo.LinkGroupId));
        Assert.Equal(rightVideo.LinkGroupId, rightAudio.LinkGroupId);
    }

    [Fact]
    public void ComputeTrimmedSegmentFrames_PreservesShortEndOfFileInterval()
    {
        var (trimStart, duration, trimEnd) = EditCommands.ComputeTrimmedSegmentFrames(9.94, 10.00, 10.00, 30.0);
        Assert.Equal(298, trimStart);
        Assert.Equal(2, duration);
        Assert.Equal(0, trimEnd);

        var (midStart, midDur, midEnd) = EditCommands.ComputeTrimmedSegmentFrames(9.0, 12.0, 12.0, 30.0);
        Assert.Equal(270, midStart);
        Assert.Equal(90, midDur);
        Assert.Equal(0, midEnd);
    }
}
