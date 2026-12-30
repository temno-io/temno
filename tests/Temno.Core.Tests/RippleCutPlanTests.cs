using Temno.Core.Editing;
using Temno.Core.Models;
using Temno.Core.Session;
using Temno.Core.Transcription;
using Xunit;

namespace Temno.Core.Tests;

// The cut planner behind ripple_delete_ranges, remove_words, remove_silence and the transcript panel's Cut, and
// insert_clips' push. Default layout: tracks 0 and 1 are video, 2 and 3 audio; every track is sync-locked.
public sealed class RippleCutPlanTests
{
    private static Clip Picture(string id, int start, int duration) =>
        new() { Id = id, MediaRef = "M-" + id, MediaType = ClipType.video, StartFrame = start, DurationFrames = duration };

    private static Clip Sound(string id, int start, int duration) =>
        new() { Id = id, MediaRef = "M-" + id, MediaType = ClipType.audio, StartFrame = start, DurationFrames = duration };

    private static ProjectSession Layout(params (int Track, Clip Clip)[] clips)
    {
        var session = ProjectSession.CreateNew(fps: 30);
        Assert.True(EditCommands.AddClips(session, clips).Ok);
        return session;
    }

    private static void Link(ProjectSession session, params string[] ids) =>
        Assert.True(EditCommands.LinkClips(session, ids).Ok);

    private static List<(int Start, int Duration, int Trim)> On(ProjectSession session, int track) =>
        session.ActiveTimeline.Tracks[track].Clips.OrderBy(c => c.StartFrame)
            .Select(c => (c.StartFrame, c.DurationFrames, c.TrimStartFrame)).ToList();

    private static int UndoSteps(ProjectSession session)
    {
        var steps = 0;
        for (; session.CanUndo(); steps++) session.Undo();
        return steps;
    }

    private static Clip Find(ProjectSession session, string id) =>
        session.ActiveTimeline.Tracks.SelectMany(t => t.Clips).Single(c => c.Id == id);

    private static RippleCutPlan Plan(
        ProjectSession session, int seed, int start, int end,
        IReadOnlyCollection<int>? ignore = null, RippleFollowerPolicy policy = RippleFollowerPolicy.Refuse) =>
        EditCommands.PlanRippleCut(session, [seed], [new FrameRange(start, end)], ignore, policy);

    // --- every link group's members shift alike ---

    // A J-cut pair on tracks the cut does not touch: its sound starts before its picture, and the cut ends between
    // the two starts. Shifting each by the frames removed before it would move the picture and leave the sound.
    private static ProjectSession JCutPairBesideTheCut()
    {
        var session = Layout(
            (0, Picture("X", 0, 600)),
            (1, Picture("P", 300, 300)), (3, Sound("PA", 280, 320)));
        Link(session, "P", "PA");
        return session;
    }

    [Fact]
    public void Linked_clips_that_would_shift_by_different_amounts_refuse_the_cut()
    {
        var session = JCutPairBesideTheCut();
        var plan = Plan(session, seed: 0, 270, 290);
        Assert.False(plan.Ok);
        Assert.Equal(RippleCutRefusalKind.LinkedClipsWouldSeparate, plan.RefusalKind);
        Assert.Contains("clip P on track 1 (V1) and clip PA on track 3 (A2) are linked, and the cut would move them 20 and 0 frames, out of sync.", plan.Refusal);
        Assert.False(EditCommands.ApplyRippleCut(session, plan).Ok);
        Assert.Equal([(300, 300, 0)], On(session, 1));
        // Nothing but the two steps that built the fixture.
        Assert.Equal(2, UndoSteps(session));
    }

    [Fact]
    public void The_editors_own_cut_leaves_those_tracks_in_place_instead()
    {
        var session = JCutPairBesideTheCut();
        var plan = Plan(session, seed: 0, 270, 290, policy: RippleFollowerPolicy.LeaveInPlace);
        Assert.True(plan.Ok, plan.Refusal);
        Assert.Equal([1, 3], plan.LeftInPlace.Select(l => l.TrackIndex).ToList());
        Assert.True(EditCommands.ApplyRippleCut(session, plan).Ok);
        Assert.Equal([(0, 270, 0), (270, 310, 290)], On(session, 0));
        Assert.Equal([(300, 300, 0)], On(session, 1));
        Assert.Equal([(280, 320, 0)], On(session, 3));
    }

    [Fact]
    public void Exempting_both_tracks_lets_the_agents_cut_through()
    {
        var session = JCutPairBesideTheCut();
        var plan = Plan(session, seed: 0, 270, 290, ignore: [1, 3]);
        Assert.True(plan.Ok, plan.Refusal);
        Assert.True(EditCommands.ApplyRippleCut(session, plan).Ok);
        Assert.Equal([(300, 300, 0)], On(session, 1));
        Assert.Equal([(280, 320, 0)], On(session, 3));
    }

    // Links are stronger than a sync lock that is off: the partner's track is carried along.
    [Fact]
    public void A_link_carries_a_track_whose_sync_lock_is_off()
    {
        var session = Layout(
            (0, Picture("X", 0, 300)),
            (1, Picture("Y", 400, 100)), (3, Sound("YA", 400, 100)), (3, Sound("Later", 600, 50)));
        Link(session, "Y", "YA");
        session.ActiveTimeline.Tracks[3].SyncLocked = false;

        var plan = Plan(session, seed: 0, 100, 150);
        Assert.True(plan.Ok, plan.Refusal);
        Assert.True(EditCommands.ApplyRippleCut(session, plan).Ok);
        Assert.Equal([(350, 100, 0)], On(session, 1));
        Assert.Equal([(350, 100, 0), (550, 50, 0)], On(session, 3));
    }

    // An explicit exemption is not overridden: the pair would separate, so the cut is refused.
    [Fact]
    public void An_exempted_track_that_holds_a_linked_partner_refuses()
    {
        var session = Layout((0, Picture("X", 0, 300)), (1, Picture("Y", 400, 100)), (3, Sound("YA", 400, 100)));
        Link(session, "Y", "YA");
        var plan = Plan(session, seed: 0, 100, 150, ignore: [3]);
        Assert.Equal(RippleCutRefusalKind.LinkedClipsWouldSeparate, plan.RefusalKind);
    }

    [Fact]
    public void A_locked_track_does_not_follow_and_a_locked_partner_stops_the_cut()
    {
        var session = Layout((0, Picture("X", 0, 300)), (1, Picture("Title", 200, 60)));
        session.ActiveTimeline.Tracks[1].Locked = true;
        var plan = Plan(session, seed: 0, 100, 150);
        Assert.True(plan.Ok, plan.Refusal);
        Assert.True(EditCommands.ApplyRippleCut(session, plan).Ok);
        Assert.Equal([(200, 60, 0)], On(session, 1));

        var linked = Layout((0, Picture("X", 0, 300)), (2, Sound("XA", 0, 300)));
        Link(linked, "X", "XA");
        linked.ActiveTimeline.Tracks[2].Locked = true;
        Assert.Equal(RippleCutRefusalKind.TrackLocked, Plan(linked, seed: 0, 100, 150).RefusalKind);
    }

    // --- what a hole leaves behind ---

    [Fact]
    public void The_two_sides_of_a_hole_become_separate_link_groups()
    {
        var session = Layout((0, Picture("V", 0, 300)), (2, Sound("A", 0, 300)));
        Link(session, "V", "A");
        var group = Find(session, "V").LinkGroupId;

        Assert.True(EditCommands.ApplyRippleCut(session, Plan(session, seed: 0, 100, 150)).Ok);

        var left = session.ActiveTimeline.Tracks.SelectMany(t => t.Clips).Where(c => c.StartFrame == 0).ToList();
        var right = session.ActiveTimeline.Tracks.SelectMany(t => t.Clips).Where(c => c.StartFrame == 100).ToList();
        Assert.Equal(2, left.Count);
        Assert.Equal(2, right.Count);
        Assert.All(left, c => Assert.Equal(group, c.LinkGroupId));
        Assert.NotNull(right[0].LinkGroupId);
        Assert.NotEqual(group, right[0].LinkGroupId);
        Assert.Equal(right[0].LinkGroupId, right[1].LinkGroupId);
    }

    // Each piece faded in and out at its new edges before, so twenty silence cuts pumped twenty times.
    [Fact]
    public void A_hole_makes_no_new_fades()
    {
        var session = Layout((2, Sound("A", 0, 300)));
        var clip = Find(session, "A");
        clip.FadeInFrames = 10;
        clip.FadeOutFrames = 12;

        Assert.True(EditCommands.ApplyRippleCut(session, Plan(session, seed: 2, 100, 150)).Ok);

        var pieces = session.ActiveTimeline.Tracks[2].Clips.OrderBy(c => c.StartFrame).ToList();
        Assert.Equal((10, 0), (pieces[0].FadeInFrames, pieces[0].FadeOutFrames));
        Assert.Equal((0, 12), (pieces[1].FadeInFrames, pieces[1].FadeOutFrames));
    }

    // A project file can hold two clips over one another on a track. The cut goes through both, so the clip after
    // them closes up to both tails instead of sliding under the one that was left whole.
    [Fact]
    public void A_cut_through_two_clips_that_overlap_on_a_track_cuts_both()
    {
        var session = ProjectSession.CreateNew(fps: 30);
        var track = session.ActiveTimeline.Tracks[0];
        track.Clips.Add(Picture("X", 0, 50));
        track.Clips.Add(Picture("Y", 20, 70));
        track.Clips.Add(Picture("Z", 90, 20));

        Assert.True(EditCommands.ApplyRippleCut(session, Plan(session, seed: 0, 30, 40)).Ok);

        // X [0,30) [30,40), Y [20,30) [30,80), Z [80,100): what overlapped still does, and nothing new.
        Assert.Equal([(0, 30, 0), (20, 10, 0), (30, 10, 40), (30, 50, 20), (80, 20, 0)], On(session, 0).OrderBy(c => c.Start).ThenBy(c => c.Duration).ToList());
        Assert.Equal(1, UndoSteps(session));
        Assert.Equal([(0, 50, 0), (20, 70, 0), (90, 20, 0)], On(session, 0));
    }

    [Fact]
    public void A_transition_follows_the_clips_tail_and_goes_when_its_clip_does()
    {
        var session = Layout((0, Picture("A", 0, 100)), (0, Picture("B", 100, 100)), (0, Picture("C", 200, 100)));
        Assert.True(EditCommands.AddTransition(session, "A", "B", null, 10).Ok);
        Assert.True(EditCommands.AddTransition(session, "B", "C", null, 10).Ok);

        // A hole inside A: the cut into B now leaves from A's right piece.
        Assert.True(EditCommands.ApplyRippleCut(session, Plan(session, seed: 0, 40, 60)).Ok);
        Assert.Equal(2, session.ActiveTimeline.ResolvedTransitions.Count);

        // B is removed whole: both of its transitions go with it, and none is left naming a missing clip.
        var b = Find(session, "B");
        Assert.True(EditCommands.ApplyRippleCut(session, Plan(session, seed: 0, b.StartFrame, b.EndFrame)).Ok);
        Assert.Empty(session.ActiveTimeline.Transitions);
    }

    // --- the transcript panel's Cut ---

    [Fact]
    public void The_transcript_cut_shifts_other_tracks_and_leaves_a_blocked_one_in_place()
    {
        var session = Layout(
            (0, Picture("X", 0, 300)), (2, Sound("XA", 0, 300)),
            (1, Picture("Title", 200, 60)),
            (3, Sound("Bed", 0, 400)), (3, Sound("Sting", 400, 50)));
        Link(session, "X", "XA");

        var result = new WordCutPlan(2, [new FrameRange(100, 150)], []).ApplyTo(session);
        Assert.True(result.Ok, result.Error);
        Assert.Equal([(0, 100, 0), (100, 150, 150)], On(session, 0));
        Assert.Equal(On(session, 0), On(session, 2));
        Assert.Equal([(150, 60, 0)], On(session, 1));
        Assert.Equal([(0, 400, 0), (400, 50, 0)], On(session, 3));

        session.Undo();
        Assert.Equal([(0, 300, 0)], On(session, 0));
        Assert.Equal([(200, 60, 0)], On(session, 1));
    }

    // --- markers (Mac RippleEngine.rippleMarkers and its tests) ---

    [Fact]
    public void A_ripple_delete_of_clips_on_two_tracks_does_not_over_shift_markers()
    {
        var session = Layout(
            (0, Picture("v1", 0, 50)), (0, Picture("v2", 200, 100)),
            (2, Sound("a1", 200, 50)), (2, Sound("a2", 300, 50)));
        Assert.True(EditCommands.AddMarker(session, 220, "onPicture").Ok);
        Assert.True(EditCommands.AddMarker(session, 300, "after").Ok);

        Assert.True(EditCommands.RemoveClips(session, ["v1", "a1"], ripple: true).Ok);

        Assert.Equal(
            [("onPicture", 170), ("after", 250)],
            session.ActiveTimeline.Markers.OrderBy(m => m.Frame).Select(m => (m.Name!, m.Frame)).ToList());
    }

    [Fact]
    public void A_marker_inside_a_hole_on_one_track_follows_the_track_that_kept_it()
    {
        var session = Layout(
            (0, Picture("v1", 0, 50)), (0, Picture("v2", 200, 100)),
            (2, Sound("a1", 100, 150)), (2, Sound("a2", 300, 50)));
        Assert.True(EditCommands.AddMarker(session, 220, "onPicture").Ok);

        Assert.True(EditCommands.RemoveClips(session, ["v1", "a1"], ripple: true).Ok);

        Assert.Equal(170, Assert.Single(session.ActiveTimeline.Markers).Frame);
    }

    [Theory]
    [InlineData(10, null, 10, null)]     // before the hole
    [InlineData(45, null, -1, null)]     // inside it: removed
    [InlineData(40, null, -1, null)]     // on its first frame: removed
    [InlineData(50, null, 40, null)]     // on the first frame after it
    [InlineData(80, null, 70, null)]
    [InlineData(30, 60, 30, 50)]         // a range across the hole keeps what is left
    [InlineData(42, 48, -1, null)]       // a range inside it: removed
    [InlineData(45, 70, 40, 60)]         // a range that starts inside keeps its tail
    public void A_marker_closes_up_with_one_hole(int frame, int? end, int expectedFrame, int? expectedEnd)
    {
        var next = RippleEngine.RippleMarkerClosing(frame, end, [[new FrameRange(40, 50)]]);
        if (expectedFrame < 0)
        {
            Assert.Null(next);
            return;
        }
        Assert.Equal((expectedFrame, expectedEnd), next);
    }

    [Theory]
    [InlineData(10, null, 10, null)]
    [InlineData(40, null, 65, null)]
    [InlineData(90, null, 115, null)]
    [InlineData(30, 60, 30, 85)]
    [InlineData(50, 60, 75, 85)]
    [InlineData(10, 40, 10, 40)]
    public void A_marker_moves_with_a_gap_opened_at_frame_40(int frame, int? end, int expectedFrame, int? expectedEnd)
    {
        Assert.Equal((expectedFrame, expectedEnd), RippleEngine.RippleMarkerOpening(frame, end, insertFrame: 40, pushAmount: 25));
    }

    // --- insert_clips (Mac rippleInsertClips) ---

    [Fact]
    public void An_insert_splits_the_clip_it_lands_in_and_its_linked_partner()
    {
        var session = Layout(
            (0, Picture("X", 0, 100)), (2, Sound("XA", 0, 100)),
            (1, Picture("Title", 50, 30)), (3, Sound("Bed", 0, 300)));
        Link(session, "X", "XA");
        var group = Find(session, "X").LinkGroupId;
        Assert.True(EditCommands.AddMarker(session, 20, "before").Ok);
        Assert.True(EditCommands.AddMarker(session, 60, "after").Ok);

        Assert.True(EditCommands.InsertClips(session, 0, 40, [Picture("New", 0, 25)]).Ok);

        // Before, X stayed whole and the new clip sat on top of it.
        Assert.Equal([(0, 40, 0), (40, 25, 0), (65, 60, 40)], On(session, 0));
        Assert.Equal([(0, 40, 0), (65, 60, 40)], On(session, 2));
        // A sync-locked track is pushed; a clip running across the point on one is left whole.
        Assert.Equal([(75, 30, 0)], On(session, 1));
        Assert.Equal([(0, 300, 0)], On(session, 3));
        Assert.Equal([20, 85], session.ActiveTimeline.Markers.Select(m => m.Frame).OrderBy(f => f).ToList());

        // The right halves leave the group together, as after a blade cut.
        var rights = session.ActiveTimeline.Tracks.SelectMany(t => t.Clips).Where(c => c.StartFrame == 65).ToList();
        Assert.Equal(2, rights.Count);
        Assert.NotEqual(group, rights[0].LinkGroupId);
        Assert.Equal(rights[0].LinkGroupId, rights[1].LinkGroupId);
        Assert.Equal(group, Find(session, "X").LinkGroupId);

        session.Undo();
        Assert.Equal([(0, 100, 0)], On(session, 0));
        Assert.Equal([(0, 100, 0)], On(session, 2));
        Assert.Equal([(50, 30, 0)], On(session, 1));
        Assert.Equal([20, 60], session.ActiveTimeline.Markers.Select(m => m.Frame).OrderBy(f => f).ToList());
        // The insert was one step: the four that built the fixture are what is left.
        Assert.Equal(4, UndoSteps(session));
    }

    [Fact]
    public void An_insert_carries_a_linked_clip_on_a_track_whose_sync_lock_is_off()
    {
        var session = Layout((0, Picture("Y", 100, 50)), (3, Sound("YA", 100, 50)));
        Link(session, "Y", "YA");
        session.ActiveTimeline.Tracks[3].SyncLocked = false;

        Assert.True(EditCommands.InsertClips(session, 0, 0, [Picture("New", 0, 25)]).Ok);

        Assert.Equal([(0, 25, 0), (125, 50, 0)], On(session, 0));
        Assert.Equal([(125, 50, 0)], On(session, 3));
    }

    [Fact]
    public void An_insert_at_a_cut_drops_the_transition_across_it()
    {
        var session = Layout((0, Picture("A", 0, 100)), (0, Picture("B", 100, 100)));
        Assert.True(EditCommands.AddTransition(session, "A", "B", null, 10).Ok);

        Assert.True(EditCommands.InsertClips(session, 0, 100, [Picture("New", 0, 25)]).Ok);

        Assert.Empty(session.ActiveTimeline.Transitions);
        Assert.Equal([(0, 100, 0), (100, 25, 0), (125, 100, 0)], On(session, 0));
    }

    [Fact]
    public void An_insert_through_a_multicam_clip_is_refused()
    {
        var session = Layout((0, Picture("Cam", 0, 200)), (2, Sound("Mic", 0, 200)));
        Find(session, "Cam").MulticamGroupId = "G";
        Find(session, "Mic").MulticamGroupId = "G";

        var result = EditCommands.InsertClips(session, 1, 80, [Picture("New", 0, 25)]);

        Assert.False(result.Ok);
        Assert.Contains("Can't insert through multicam group", result.Error);
        Assert.Equal([(0, 200, 0)], On(session, 0));
        Assert.Empty(session.ActiveTimeline.Tracks[1].Clips);
        Assert.Equal(1, UndoSteps(session));
    }
}
