using Temno.Core.Editing;
using Temno.Core.Session;

namespace Temno.Core.Transcription;

/// <summary>
/// Executable word-cut edit plan for one track: split clips at SplitFrames, then ripple-delete
/// Ranges. All values are absolute timeline frames; ranges are merged and half-open [start,end).
/// Mac equivalent applies via EditorViewModel.rippleDeleteRangesOnTrack (ToolExecutor+Words.swift).
/// </summary>
public sealed class WordCutPlan
{
    public WordCutPlan(int trackIndex, IReadOnlyList<FrameRange> ranges, IReadOnlyList<int> splitFrames)
    {
        TrackIndex = trackIndex;
        Ranges = ranges;
        SplitFrames = splitFrames;
    }

    public int TrackIndex { get; }

    public IReadOnlyList<FrameRange> Ranges { get; }

    /// <summary>Range boundaries strictly inside the source clip; split here before deleting.</summary>
    public IReadOnlyList<int> SplitFrames { get; }

    public bool IsEmpty => Ranges.Count == 0;

    public int RemovedFrames => Ranges.Sum(r => r.Length);

    /// <summary>
    /// Applies the cut as one undo step with the planner the agent's cut tools use
    /// (<see cref="EditCommands.PlanRippleCut"/>): linked A/V and multicam partners take the same cut, and other
    /// sync-locked tracks shift along. A track that cannot shift stays where it is, because the transcript panel
    /// has no per-call exemption to offer. Refuses when a clip linked to the cut would run into an unrelated clip.
    /// </summary>
    public EditResult ApplyTo(ProjectSession session)
    {
        if (IsEmpty)
            return EditResult.Success();

        var timeline = session.ActiveTimeline;
        if (TrackIndex < 0 || TrackIndex >= timeline.Tracks.Count)
            return EditResult.Fail($"trackIndex {TrackIndex} out of range");

        var plan = EditCommands.PlanRippleCut(session, [TrackIndex], Ranges, policy: RippleFollowerPolicy.LeaveInPlace);
        return plan.Ok ? EditCommands.ApplyRippleCut(session, plan) : EditResult.Fail(plan.Refusal!);
    }
}
