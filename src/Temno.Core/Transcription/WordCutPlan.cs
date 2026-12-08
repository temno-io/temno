using Temno.Core.Editing;
using Temno.Core.Models;
using Temno.Core.Session;
using Temno.Core.Ui;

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
    /// Applies mid-clip holes as one undo step. Expands to linked A/V and multicam partner tracks
    /// so video and audio stay in sync, refusing if a partner track holds an unlinked clip inside
    /// the cut ranges.
    /// </summary>
    public EditResult ApplyTo(ProjectSession session)
    {
        if (IsEmpty)
            return EditResult.Success();

        var timeline = session.ActiveTimeline;
        if (TrackIndex < 0 || TrackIndex >= timeline.Tracks.Count)
            return EditResult.Fail($"trackIndex {TrackIndex} out of range");

        var (tracks, refusal) = ResolveLinkedCutTracks(session, TrackIndex, Ranges);
        if (refusal is not null)
            return EditResult.Fail(refusal);

        var preClipIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (var t in tracks)
        {
            foreach (var clip in timeline.Tracks[t].Clips)
                preClipIds.Add(clip.Id);
        }

        var result = EditCommands.RippleDeleteRanges(
            session, tracks, Ranges.Select(r => (r.Start, r.End)).ToList());
        if (!result.Ok)
            return result;

        // Interior cuts split linked A/V pairs into separate surviving segments; assign each newly
        // created post-cut slice its own shared LinkGroupId across partner tracks so moving one
        // surviving pair never drags an unrelated segment across the cut.
        var splitGroups = new Dictionary<(string OldGroup, int StartFrame), string>();
        foreach (var t in tracks)
        {
            foreach (var clip in timeline.Tracks[t].Clips)
            {
                if (preClipIds.Contains(clip.Id) || string.IsNullOrEmpty(clip.LinkGroupId))
                    continue;
                var key = (clip.LinkGroupId, clip.StartFrame);
                if (!splitGroups.TryGetValue(key, out var freshGroup))
                    splitGroups[key] = freshGroup = Timeline.NewId();
                clip.LinkGroupId = freshGroup;
            }
        }

        return result;
    }

    private static (List<int> Tracks, string? Refusal) ResolveLinkedCutTracks(
        ProjectSession session,
        int seedTrack,
        IReadOnlyList<FrameRange> ranges)
    {
        var timeline = session.ActiveTimeline;
        var cut = new List<int> { seedTrack };
        if (ranges.Count == 0)
            return (cut, null);

        var trackOf = new Dictionary<string, int>(StringComparer.Ordinal);
        var members = new Dictionary<string, List<Clip>>(StringComparer.Ordinal);
        for (var t = 0; t < timeline.Tracks.Count; t++)
        {
            foreach (var clip in timeline.Tracks[t].Clips)
            {
                trackOf[clip.Id] = t;
                foreach (var group in GroupsOf(clip))
                {
                    if (!members.TryGetValue(group, out var list))
                        members[group] = list = [];
                    list.Add(clip);
                }
            }
        }

        IEnumerable<Clip> Partners(Clip clip) => GroupsOf(clip).SelectMany(g => members[g]);

        var firstStart = ranges.Min(r => r.Start);
        var family = new HashSet<string>(StringComparer.Ordinal);
        var pending = new Queue<Clip>(timeline.Tracks[seedTrack].Clips.Where(c => c.EndFrame > firstStart));
        while (pending.TryDequeue(out var clip))
        {
            if (!family.Add(clip.Id))
                continue;
            foreach (var partner in Partners(clip))
                pending.Enqueue(partner);
        }

        var included = new HashSet<int> { seedTrack };
        for (var next = 0; next < cut.Count; next++)
        {
            foreach (var clip in timeline.Tracks[cut[next]].Clips.Where(c => c.EndFrame > firstStart))
            {
                foreach (var partner in Partners(clip))
                {
                    if (included.Add(trackOf[partner.Id]))
                        cut.Add(trackOf[partner.Id]);
                }
            }
        }

        foreach (var trackIndex in cut.Where(t => t != seedTrack).OrderBy(t => t))
        {
            var stray = timeline.Tracks[trackIndex].Clips
                .Where(c => ranges.Any(r => c.StartFrame < r.End && c.EndFrame > r.Start) && !family.Contains(c.Id))
                .OrderBy(c => c.StartFrame)
                .FirstOrDefault();
            if (stray is not null)
            {
                var label = TrackLabels.LabelFor(timeline.Tracks.Select(t => t.Type).ToList(), trackIndex);
                var name = session.Manifest.Entries.FirstOrDefault(e => e.Id == stray.MediaRef)?.Name;
                var clipText = string.IsNullOrWhiteSpace(name) ? "" : $" (\"{name}\")";
                return (cut,
                    $"Nothing was cut: {label} holds an unlinked clip{clipText} inside the cut. "
                    + "Move it to another track or out of the cut to keep linked clips in sync.");
            }
        }

        return (cut, null);
    }

    private static IEnumerable<string> GroupsOf(Clip clip)
    {
        if (!string.IsNullOrEmpty(clip.LinkGroupId))
            yield return "link:" + clip.LinkGroupId;
        if (!string.IsNullOrEmpty(clip.MulticamGroupId))
            yield return "mc:" + clip.MulticamGroupId;
    }
}
