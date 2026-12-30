using Temno.Core.Editing;
using Temno.Core.Models;
using Temno.Core.Ui;

namespace Temno.Core.Session;

/// <summary>What a ripple cut does with a sync-locked track that cannot shift with it.</summary>
public enum RippleFollowerPolicy
{
    /// <summary>Refuse the cut and name the track, as the Mac does. The agent tools use this.</summary>
    Refuse,

    /// <summary>
    /// Leave that track where it is and cut the rest. The editor's own commands use this: they have no per-call
    /// exemption to offer, and the track header has no sync-lock switch yet.
    /// </summary>
    LeaveInPlace,
}

public enum RippleCutRefusalKind
{
    None,
    Invalid,
    TrackLocked,
    /// <summary>A clip linked to the cut would run into a clip that is not, on the same track.</summary>
    UnrelatedClipInCut,
    /// <summary>A sync-locked track cannot shift: one of its clips would run into another that runs across the cut.</summary>
    FollowerCannotShift,
    /// <summary>Linked clips outside the cut would move by different amounts.</summary>
    LinkedClipsWouldSeparate,
}

public readonly record struct RippleTrackLeftInPlace(int TrackIndex, string Reason);

/// <summary>
/// One ripple cut, planned before anything changes (<see cref="EditCommands.PlanRippleCut"/>).
/// <para>
/// The seed tracks lose the ranges outright. Every clip linked to a clip the cut trims, removes or moves there, by
/// link group or multicam group and transitively, takes the same cut wherever it sits (the family). Every other
/// clip on a sync-locked track shifts left by the frames removed before it and is never cut, as the Mac's
/// <c>ripple_delete_ranges</c> describes its sync-locked tracks.
/// </para>
/// </summary>
public sealed class RippleCutPlan
{
    internal RippleCutPlan() { }

    /// <summary>The ranges removed, merged and in order.</summary>
    public IReadOnlyList<FrameRange> Ranges { get; internal init; } = [];

    public IReadOnlyList<int> SeedTracks { get; internal init; } = [];

    /// <summary>The clips that take the cut.</summary>
    public IReadOnlySet<string> FamilyClipIds { get; internal init; } = new HashSet<string>(StringComparer.Ordinal);

    /// <summary>The tracks that hold a clip the cut trims, removes or moves as family, in track order.</summary>
    public IReadOnlyList<int> CutTracks { get; internal init; } = [];

    /// <summary>The other tracks whose clips shift with the cut, in track order.</summary>
    public IReadOnlyList<int> FollowerTracks { get; internal init; } = [];

    /// <summary>Sync-locked tracks left where they were (<see cref="RippleFollowerPolicy.LeaveInPlace"/> only).</summary>
    public IReadOnlyList<RippleTrackLeftInPlace> LeftInPlace { get; internal init; } = [];

    public RippleCutRefusalKind RefusalKind { get; internal init; }

    /// <summary>For <see cref="RippleCutRefusalKind.FollowerCannotShift"/>, the track that cannot shift.</summary>
    public int? RefusalTrackIndex { get; internal init; }

    public string? Refusal { get; internal init; }

    public bool Ok => Refusal is null;

    public int RemovedFrames => Ranges.Sum(r => r.Length);

    /// <summary>How far each clip outside the family shifts left, by clip id; clips that stay are absent.</summary>
    internal IReadOnlyDictionary<string, int> FollowerShifts { get; init; } = new Dictionary<string, int>(StringComparer.Ordinal);
}

public static partial class EditCommands
{
    /// <summary>
    /// The clips a ripple cut of <paramref name="ranges"/> on <paramref name="seedTracks"/> trims, removes or moves
    /// together: every clip on a seed track that ends after the first range starts, and every clip that shares a
    /// link group or a multicam group with one of those, transitively. A moved clip counts: a J-cut's sound starts
    /// before its picture, so cutting the picture track's lead-in must cut that sound too.
    /// </summary>
    public static HashSet<string> RippleCutFamily(
        Timeline timeline,
        IReadOnlyCollection<int> seedTracks,
        IReadOnlyList<FrameRange> ranges)
    {
        ArgumentNullException.ThrowIfNull(timeline);
        var family = new HashSet<string>(StringComparer.Ordinal);
        var merged = RippleEngine.MergeRanges(ranges.Where(r => r.Length > 0).ToList());
        if (merged.Count == 0)
            return family;

        var members = GroupMembers(timeline);
        var firstStart = merged[0].Start;
        var pending = new Queue<Clip>(seedTracks
            .Where(t => t >= 0 && t < timeline.Tracks.Count)
            .Distinct()
            .SelectMany(t => timeline.Tracks[t].Clips)
            .Where(c => c.EndFrame > firstStart));
        while (pending.TryDequeue(out var clip))
        {
            if (!family.Add(clip.Id)) continue;
            foreach (var group in RippleGroupsOf(clip))
            {
                foreach (var partner in members[group])
                    pending.Enqueue(partner);
            }
        }
        return family;
    }

    /// <summary>
    /// Plans a ripple cut without changing anything. See <see cref="RippleCutPlan"/> for the rule.
    /// <para>
    /// A track follows the cut when its sync lock is on and it is not locked or listed in
    /// <paramref name="ignoreSyncLockedTracks"/>. A track that holds a family clip the cut changes always follows,
    /// and so does a track whose clip is linked to a clip that shifts: links are stronger than a sync lock that is
    /// off. The cut is refused when a family clip would run into a clip outside the family, when a following track
    /// cannot absorb the shift, or when linked clips would move by different amounts; with
    /// <see cref="RippleFollowerPolicy.LeaveInPlace"/> the last two leave the tracks concerned where they are.
    /// </para>
    /// </summary>
    /// <param name="clipIdForMessage">How a refusal names a clip id (the MCP layer passes its short ids).</param>
    public static RippleCutPlan PlanRippleCut(
        ProjectSession session,
        IReadOnlyCollection<int> seedTracks,
        IReadOnlyList<FrameRange> ranges,
        IReadOnlyCollection<int>? ignoreSyncLockedTracks = null,
        RippleFollowerPolicy policy = RippleFollowerPolicy.Refuse,
        Func<string, string>? clipIdForMessage = null)
    {
        ArgumentNullException.ThrowIfNull(session);
        var timeline = session.ActiveTimeline;
        var seeds = seedTracks.Distinct().OrderBy(t => t).ToList();
        if (seeds.Count == 0)
            return RefusedPlan(RippleCutRefusalKind.Invalid, "No tracks specified.");
        foreach (var seed in seeds)
        {
            if (seed < 0 || seed >= timeline.Tracks.Count)
                return RefusedPlan(RippleCutRefusalKind.Invalid, $"trackIndex {seed} out of range");
        }

        var merged = RippleEngine.MergeRanges(ranges.Where(r => r.Length > 0).ToList());
        if (merged.Count == 0)
            return new RippleCutPlan { SeedTracks = seeds };

        var trackCount = timeline.Tracks.Count;
        var seedSet = seeds.ToHashSet();
        var ignored = (ignoreSyncLockedTracks ?? []).ToHashSet();
        var firstStart = merged[0].Start;
        var family = RippleCutFamily(timeline, seeds, merged);
        var trackTypes = timeline.Tracks.Select(t => t.Type).ToList();

        string TrackName(int index) => $"track {index} ({TrackLabels.LabelFor(trackTypes, index)})";
        string ClipName(Clip clip)
        {
            var id = clipIdForMessage?.Invoke(clip.Id) ?? clip.Id;
            var name = session.Manifest.Entries.FirstOrDefault(e => e.Id == clip.MediaRef)?.Name;
            return string.IsNullOrWhiteSpace(name) ? id : $"{id} (\"{name}\")";
        }

        // The tracks the family changes. They cannot be left out, so a locked one stops the cut.
        var required = new HashSet<int>(seedSet);
        for (var t = 0; t < trackCount; t++)
        {
            if (timeline.Tracks[t].Clips.Any(c => family.Contains(c.Id) && c.EndFrame > firstStart))
                required.Add(t);
        }
        if (required.Any(t => timeline.Tracks[t].Locked))
            return RefusedPlan(RippleCutRefusalKind.TrackLocked, TrackLockedError);

        var following = new HashSet<int>(required);
        for (var t = 0; t < trackCount; t++)
        {
            var track = timeline.Tracks[t];
            if (track.SyncLocked && !track.Locked && !ignored.Contains(t))
                following.Add(t);
        }

        // Link and multicam groups with no member in the family. Each must move as one.
        var trackOf = new Dictionary<string, int>(StringComparer.Ordinal);
        for (var t = 0; t < trackCount; t++)
        {
            foreach (var clip in timeline.Tracks[t].Clips)
                trackOf[clip.Id] = t;
        }
        var looseGroups = GroupMembers(timeline).Values
            .Where(group => group.Count > 1 && !group.Any(c => family.Contains(c.Id)))
            .ToList();

        var pinned = new HashSet<int>();
        var leftInPlace = new List<RippleTrackLeftInPlace>();
        int Shift(Clip clip, int track) => following.Contains(track) ? RippleEngine.ClosedBefore(merged, clip.StartFrame) : 0;

        // Each pass either settles or moves a track in or out of the following set for good, so it ends.
        for (var pass = 0; pass <= trackCount * 2 + 2; pass++)
        {
            var changed = false;

            foreach (var group in looseGroups)
            {
                var shifts = group.Select(c => Shift(c, trackOf[c.Id])).ToList();
                if (shifts.Distinct().Count() == 1)
                    continue;

                var wanted = group.Select(c => RippleEngine.ClosedBefore(merged, c.StartFrame)).Distinct().Count();
                var memberTracks = group.Select(c => trackOf[c.Id]).Distinct().ToList();
                var idle = memberTracks.Where(t => !following.Contains(t)).ToList();
                if (wanted == 1 && idle.All(t => !timeline.Tracks[t].Locked && !ignored.Contains(t) && !pinned.Contains(t)))
                {
                    // The link carries the partner's track along.
                    following.UnionWith(idle);
                    changed = true;
                    break;
                }

                var moving = memberTracks.Where(following.Contains).ToList();
                if (policy == RippleFollowerPolicy.LeaveInPlace && moving.All(t => !required.Contains(t)))
                {
                    foreach (var t in moving)
                    {
                        following.Remove(t);
                        pinned.Add(t);
                        leftInPlace.Add(new RippleTrackLeftInPlace(t, "its linked clips could not shift together"));
                    }
                    changed = true;
                    break;
                }

                var ordered = group.Zip(shifts).OrderBy(pair => pair.Second).ToList();
                var (stays, least) = ordered[0];
                var (moves, most) = ordered[^1];
                return RefusedPlan(
                    RippleCutRefusalKind.LinkedClipsWouldSeparate,
                    $"Nothing was cut: clip {ClipName(moves)} on {TrackName(trackOf[moves.Id])} and clip {ClipName(stays)} on {TrackName(trackOf[stays.Id])} "
                    + $"are linked, and the cut would move them {most} and {least} frames, out of sync. "
                    + "Move them out of the cut or unlink them, or turn sync lock off on their tracks to leave both in place, then cut again.");
            }
            if (changed)
                continue;

            for (var t = 0; t < trackCount && !changed; t++)
            {
                if (seedSet.Contains(t))
                    continue;
                var collision = FirstCollision(timeline.Tracks[t], t);
                if (collision is not { } hit)
                    continue;

                var (earlier, later) = hit;
                var earlierIsFamily = family.Contains(earlier.Id);
                var laterIsFamily = family.Contains(later.Id);
                if (earlierIsFamily || laterIsFamily)
                {
                    var stray = earlierIsFamily ? later : earlier;
                    var linked = earlierIsFamily ? earlier : later;
                    var inside = merged.Any(r => stray.StartFrame < r.End && stray.EndFrame > r.Start);
                    return RefusedPlan(
                        RippleCutRefusalKind.UnrelatedClipInCut,
                        inside
                            ? $"Nothing was cut: {TrackName(t)} holds clip {ClipName(stray)} inside the cut, and it is not linked to the clips being cut. "
                              + $"Clip {ClipName(linked)} on that track is, and would run into it. Move the clip to another track or out of the cut, then cut again."
                            : $"Nothing was cut: {TrackName(t)} holds clip {ClipName(stray)}, which stays where it is, and clip {ClipName(linked)} is linked to the clips being cut and would run into it. "
                              + "Move one of them to another track, then cut again.");
                }

                if (policy == RippleFollowerPolicy.LeaveInPlace && !required.Contains(t))
                {
                    following.Remove(t);
                    pinned.Add(t);
                    leftInPlace.Add(new RippleTrackLeftInPlace(t, "one of its clips runs across the cut and the next would run into it"));
                    changed = true;
                    break;
                }

                return new RippleCutPlan
                {
                    RefusalKind = required.Contains(t) ? RippleCutRefusalKind.UnrelatedClipInCut : RippleCutRefusalKind.FollowerCannotShift,
                    RefusalTrackIndex = t,
                    Refusal = required.Contains(t)
                        ? $"Nothing was cut: {TrackName(t)} holds clips linked to the cut and has to move with it, but clip {ClipName(later)} would run into clip {ClipName(earlier)}, which runs across the cut. "
                          + "Move one of them to another track, then cut again."
                        : $"Nothing was cut: sync-locked {TrackName(t)} cannot shift with the cut, because clip {ClipName(later)} would run into clip {ClipName(earlier)}, which runs across the cut.",
                };
            }
            if (!changed)
                break;
        }

        var followerShifts = new Dictionary<string, int>(StringComparer.Ordinal);
        var followers = new List<int>();
        for (var t = 0; t < trackCount; t++)
        {
            if (!following.Contains(t) || seedSet.Contains(t))
                continue;
            var moved = false;
            foreach (var clip in timeline.Tracks[t].Clips)
            {
                if (family.Contains(clip.Id)) continue;
                var shift = RippleEngine.ClosedBefore(merged, clip.StartFrame);
                if (shift <= 0) continue;
                followerShifts[clip.Id] = shift;
                moved = true;
            }
            if (moved && !required.Contains(t))
                followers.Add(t);
        }

        return new RippleCutPlan
        {
            Ranges = merged,
            SeedTracks = seeds,
            FamilyClipIds = family,
            CutTracks = required.OrderBy(t => t).ToList(),
            FollowerTracks = followers,
            LeftInPlace = leftInPlace.OrderBy(l => l.TrackIndex).ToList(),
            FollowerShifts = followerShifts,
        };

        // Where every clip on a track ends up, and the first pair that would overlap. Family clips lose the ranges
        // and close up; the others move as a block or stay.
        (Clip Earlier, Clip Later)? FirstCollision(Track track, int trackIndex)
        {
            var spans = new List<(int Start, int End, Clip Clip)>();
            foreach (var clip in track.Clips)
            {
                if (family.Contains(clip.Id))
                {
                    foreach (var piece in SubtractMerged(clip.StartFrame, clip.EndFrame, merged))
                    {
                        var closed = RippleEngine.ClosedBefore(merged, piece.Start);
                        spans.Add((piece.Start - closed, piece.End - closed, clip));
                    }
                }
                else
                {
                    var shift = Shift(clip, trackIndex);
                    spans.Add((clip.StartFrame - shift, clip.EndFrame - shift, clip));
                }
            }

            spans.Sort((a, b) => a.Start != b.Start ? a.Start.CompareTo(b.Start) : a.End.CompareTo(b.End));
            (int End, Clip Clip)? reach = null;
            foreach (var span in spans)
            {
                // A pair that already overlapped is not this cut's doing.
                if (reach is { } r && span.Start < r.End && !ReferenceEquals(r.Clip, span.Clip)
                    && !(r.Clip.StartFrame < span.Clip.EndFrame && span.Clip.StartFrame < r.Clip.EndFrame))
                    return (r.Clip, span.Clip);
                if (reach is not { } current || span.End > current.End)
                    reach = (span.End, span.Clip);
            }
            return null;
        }
    }

    /// <summary>
    /// Applies a planned ripple cut in one undo step: the family's clips lose the ranges and close up, the
    /// followers shift, timeline markers follow (Mac <c>RippleEngine.rippleMarkers</c>), a transition that lost a
    /// clip goes with it, and the pieces a cut leaves on each side of a hole are regrouped so a later move of one
    /// side does not drag the other.
    /// </summary>
    public static EditResult ApplyRippleCut(ProjectSession session, RippleCutPlan plan)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(plan);
        if (!plan.Ok)
            return EditResult.Fail(plan.Refusal!);
        if (plan.Ranges.Count == 0)
            return EditResult.Success();

        return ExecuteWithUndo(session, () =>
        {
            var timeline = session.ActiveTimeline;
            var merged = plan.Ranges;
            var family = new HashSet<string>(plan.FamilyClipIds, StringComparer.Ordinal);
            foreach (var track in timeline.Tracks)
            {
                if (track.Locked && track.Clips.Any(c => family.Contains(c.Id) && c.EndFrame > merged[0].Start))
                    return EditResult.Fail(TrackLockedError);
            }

            // Split and remove at the original frames; nothing moves until every piece is known.
            var removed = new HashSet<string>(StringComparer.Ordinal);
            var cutGroups = new HashSet<string>(StringComparer.Ordinal);
            foreach (var track in timeline.Tracks)
            {
                if (!track.Clips.Any(c => family.Contains(c.Id)))
                    continue;
                foreach (var range in merged)
                {
                    SplitFamilyClipAt(timeline, track, range.Start, family, cutGroups);
                    SplitFamilyClipAt(timeline, track, range.End, family, cutGroups);
                    foreach (var clip in track.Clips
                        .Where(c => family.Contains(c.Id) && c.StartFrame >= range.Start && c.EndFrame <= range.End)
                        .ToList())
                    {
                        track.Clips.Remove(clip);
                        removed.Add(clip.Id);
                        if (!string.IsNullOrEmpty(clip.LinkGroupId))
                            cutGroups.Add(clip.LinkGroupId);
                    }
                }
            }
            PruneTransitionsForClips(timeline, removed);

            // A hole leaves a link group's clips on both of its sides. The side that holds the group's earliest
            // clip keeps the group; each later side gets its own, so one side moves without the other.
            var sides = new Dictionary<string, SortedDictionary<int, List<Clip>>>(StringComparer.Ordinal);
            foreach (var clip in timeline.Tracks.SelectMany(t => t.Clips))
            {
                if (!family.Contains(clip.Id) || string.IsNullOrEmpty(clip.LinkGroupId) || !cutGroups.Contains(clip.LinkGroupId))
                    continue;
                if (!sides.TryGetValue(clip.LinkGroupId, out var bySide))
                    sides[clip.LinkGroupId] = bySide = [];
                var side = merged.Count(r => r.End <= clip.StartFrame);
                if (!bySide.TryGetValue(side, out var list))
                    bySide[side] = list = [];
                list.Add(clip);
            }
            foreach (var bySide in sides.Values)
            {
                foreach (var clips in bySide.Values.Skip(1))
                {
                    var group = clips.Count > 1 ? Timeline.NewId() : null;
                    foreach (var clip in clips)
                        clip.LinkGroupId = group;
                }
            }

            foreach (var track in timeline.Tracks)
            {
                var moved = false;
                foreach (var clip in track.Clips)
                {
                    var shift = family.Contains(clip.Id)
                        ? RippleEngine.ClosedBefore(merged, clip.StartFrame)
                        : plan.FollowerShifts.GetValueOrDefault(clip.Id);
                    if (shift <= 0) continue;
                    clip.StartFrame -= shift;
                    moved = true;
                }
                if (moved)
                    track.Clips.Sort((a, b) => a.StartFrame.CompareTo(b.StartFrame));
            }

            RippleMarkersClosing(timeline, [merged]);
            session.MarkDirty();
            return EditResult.Success();
        });
    }

    /// <summary>Moves the timeline's markers for spans that closed, one range list per track that shifted.</summary>
    private static void RippleMarkersClosing(Timeline timeline, IReadOnlyList<IReadOnlyList<FrameRange>> trackRanges)
    {
        if (timeline.Markers.Count == 0)
            return;
        for (var i = timeline.Markers.Count - 1; i >= 0; i--)
        {
            var marker = timeline.Markers[i];
            if (RippleEngine.RippleMarkerClosing(marker.Frame, marker.EndFrame, trackRanges) is not { } next)
            {
                timeline.Markers.RemoveAt(i);
                continue;
            }
            marker.Frame = next.Frame;
            marker.EndFrame = next.EndFrame;
        }
    }

    /// <summary>Moves the timeline's markers for a gap opened at <paramref name="insertFrame"/>.</summary>
    private static void RippleMarkersOpening(Timeline timeline, int insertFrame, int pushAmount)
    {
        foreach (var marker in timeline.Markers)
        {
            var next = RippleEngine.RippleMarkerOpening(marker.Frame, marker.EndFrame, insertFrame, pushAmount);
            marker.Frame = next.Frame;
            marker.EndFrame = next.EndFrame;
        }
    }

    private static void SplitFamilyClipAt(
        Timeline timeline,
        Track track,
        int atFrame,
        HashSet<string> family,
        HashSet<string> cutGroups)
    {
        for (var i = 0; i < track.Clips.Count; i++)
        {
            var clip = track.Clips[i];
            if (!family.Contains(clip.Id) || atFrame <= clip.StartFrame || atFrame >= clip.EndFrame)
                continue;

            // Every clip across the frame, not the first: a track loaded with two clips over one another would
            // otherwise keep one whole, and the clips after the cut would slide under it.
            var right = SplitOffRightHalf(timeline, clip, atFrame);
            track.Clips.Insert(i + 1, right);
            family.Add(right.Id);
            if (!string.IsNullOrEmpty(clip.LinkGroupId))
                cutGroups.Add(clip.LinkGroupId);
            i++;
        }
    }

    /// <summary>
    /// Shortens <paramref name="clip"/> to end at <paramref name="atFrame"/> and returns the rest as a new clip.
    /// The fade-in stays on the left half and the fade-out on the right, and the transition at the clip's tail
    /// leaves from the right half, as in <see cref="SplitClipsAtFrame"/>.
    /// </summary>
    private static Clip SplitOffRightHalf(Timeline timeline, Clip clip, int atFrame)
    {
        var leftDuration = atFrame - clip.StartFrame;
        var rightDuration = clip.EndFrame - atFrame;
        var trimDelta = (int)Math.Round(leftDuration * clip.Speed);

        var right = CloneClipShallow(clip);
        right.Id = Timeline.NewId();
        right.StartFrame = atFrame;
        right.DurationFrames = rightDuration;
        right.TrimStartFrame = clip.TrimStartFrame + trimDelta;
        ClipSplitPreservation.ShiftRelativeTimings(right, -leftDuration);

        clip.DurationFrames = leftDuration;
        clip.FadeOutFrames = 0;
        right.FadeInFrames = 0;
        clip.ClampFadesToDuration();
        right.ClampFadesToDuration();

        foreach (var transition in timeline.Transitions)
        {
            if (string.Equals(transition.ClipIdA, clip.Id, StringComparison.Ordinal))
                transition.ClipIdA = right.Id;
        }
        return right;
    }

    /// <summary>The parts of <c>[start, end)</c> that <paramref name="merged"/> leaves, in order.</summary>
    private static IEnumerable<FrameRange> SubtractMerged(int start, int end, IReadOnlyList<FrameRange> merged)
    {
        var cursor = start;
        foreach (var range in merged)
        {
            if (range.End <= cursor) continue;
            if (range.Start >= end) break;
            if (range.Start > cursor)
                yield return new FrameRange(cursor, range.Start);
            cursor = Math.Max(cursor, range.End);
        }
        if (cursor < end)
            yield return new FrameRange(cursor, end);
    }

    private static Dictionary<string, List<Clip>> GroupMembers(Timeline timeline)
    {
        var members = new Dictionary<string, List<Clip>>(StringComparer.Ordinal);
        foreach (var clip in timeline.Tracks.SelectMany(t => t.Clips))
        {
            foreach (var group in RippleGroupsOf(clip))
            {
                if (!members.TryGetValue(group, out var list))
                    members[group] = list = [];
                list.Add(clip);
            }
        }
        return members;
    }

    // Multicam clips carry a group and no link, so both bind clips for a ripple.
    private static IEnumerable<string> RippleGroupsOf(Clip clip)
    {
        if (!string.IsNullOrEmpty(clip.LinkGroupId))
            yield return "link:" + clip.LinkGroupId;
        if (!string.IsNullOrEmpty(clip.MulticamGroupId))
            yield return "multicam:" + clip.MulticamGroupId;
    }

    private static RippleCutPlan RefusedPlan(RippleCutRefusalKind kind, string message)
        => new() { RefusalKind = kind, Refusal = message };
}
