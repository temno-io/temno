namespace Temno.Core.Editing;

public readonly record struct ClipShift(string ClipId, int NewStartFrame);

public readonly record struct FrameRange(int Start, int End)
{
    public int Length => End - Start;
}

/// <summary>Mac: Editor/RippleEngine.swift — pure functions.</summary>
public static class RippleEngine
{
    public static IReadOnlyList<ClipShift> ComputeRippleShifts(
        IReadOnlyList<(string Id, int StartFrame, int EndFrame)> clips,
        IReadOnlySet<string> removedIds)
    {
        var removedRanges = clips
            .Where(c => removedIds.Contains(c.Id))
            .Select(c => new FrameRange(c.StartFrame, c.EndFrame))
            .ToList();

        var remaining = clips.Where(c => !removedIds.Contains(c.Id)).ToList();
        return ComputeRippleShiftsForRanges(remaining, removedRanges);
    }

    public static IReadOnlyList<ClipShift> ComputeRippleShiftsForRanges(
        IReadOnlyList<(string Id, int StartFrame, int EndFrame)> clips,
        IReadOnlyList<FrameRange> removedRanges)
    {
        var merged = MergeRanges(removedRanges);
        if (merged.Count == 0)
            return [];

        var shifts = new List<ClipShift>();
        foreach (var clip in clips.OrderBy(c => c.StartFrame))
        {
            var shift = merged
                .Where(r => r.End <= clip.StartFrame)
                .Sum(r => r.Length);
            if (shift > 0)
                shifts.Add(new ClipShift(clip.Id, clip.StartFrame - shift));
        }
        return shifts;
    }

    public static IReadOnlyList<ClipShift> ComputeRipplePush(
        IReadOnlyList<(string Id, int StartFrame)> clips,
        int insertFrame,
        int pushAmount,
        IReadOnlySet<string>? excludeIds = null)
    {
        excludeIds ??= new HashSet<string>();
        return clips
            .Where(c => !excludeIds.Contains(c.Id) && c.StartFrame >= insertFrame)
            .Select(c => new ClipShift(c.Id, c.StartFrame + pushAmount))
            .ToList();
    }

    /// <summary>The frames of <paramref name="ranges"/> (merged) that end at or before <paramref name="frame"/>.</summary>
    public static int ClosedBefore(IReadOnlyList<FrameRange> mergedRanges, int frame)
    {
        var total = 0;
        foreach (var range in mergedRanges)
        {
            if (range.End <= frame)
                total += range.Length;
        }
        return total;
    }

    /// <summary>
    /// Mac <c>RippleEngine.rippleMarkers(_:closing:)</c>. Where a timeline marker lands once the removed spans close,
    /// with one range list per track that shifts. A point marker inside a removed span goes with it; a range marker
    /// keeps what is left of it. The marker survives when it survives on any shifting track, at the earliest frame.
    /// Returns null when the marker is removed.
    /// </summary>
    public static (int Frame, int? EndFrame)? RippleMarkerClosing(
        int frame,
        int? endFrame,
        IReadOnlyList<IReadOnlyList<FrameRange>> trackRanges)
    {
        var mergedTracks = trackRanges
            .Select(ranges => MergeRanges(ranges.Where(r => r.Length > 0).ToList()))
            .Where(ranges => ranges.Count > 0)
            .ToList();
        if (mergedTracks.Count == 0)
            return (frame, endFrame);

        var isRange = endFrame is { } rawEnd && rawEnd > frame;
        var surviving = new List<(int Start, int End)>();
        foreach (var ranges in mergedTracks)
        {
            var start = MapFrameClosing(frame, ranges);
            if (!isRange)
            {
                if (!ranges.Any(r => r.Start <= frame && frame < r.End))
                    surviving.Add((start, start));
                continue;
            }
            var end = MapFrameClosing(endFrame!.Value, ranges);
            if (end > start)
                surviving.Add((start, end));
        }
        if (surviving.Count == 0)
            return null;

        var newStart = surviving.Min(s => s.Start);
        if (!isRange)
            return (newStart, endFrame is null ? null : newStart);
        var newEnd = surviving.Min(s => s.End);
        return newEnd > newStart ? (newStart, newEnd) : null;
    }

    /// <summary>
    /// Mac <c>RippleEngine.rippleMarkers(_:openingAt:by:)</c>: a gap of <paramref name="pushAmount"/> frames opens at
    /// <paramref name="insertFrame"/>. A marker at or after it moves right; a range marker across it grows.
    /// </summary>
    public static (int Frame, int? EndFrame) RippleMarkerOpening(int frame, int? endFrame, int insertFrame, int pushAmount)
    {
        if (pushAmount <= 0)
            return (frame, endFrame);
        if (frame >= insertFrame)
            return (frame + pushAmount, endFrame is { } end ? end + pushAmount : null);
        if (endFrame is { } rangeEnd && rangeEnd > frame && rangeEnd > insertFrame)
            return (frame, rangeEnd + pushAmount);
        return (frame, endFrame);
    }

    private static int MapFrameClosing(int frame, IReadOnlyList<FrameRange> mergedRanges)
    {
        var mapped = frame;
        foreach (var range in mergedRanges)
        {
            if (range.End <= frame)
                mapped -= range.Length;
            else if (range.Start < frame)
                mapped -= frame - range.Start;
        }
        return Math.Max(0, mapped);
    }

    public static List<FrameRange> MergeRanges(IReadOnlyList<FrameRange> ranges)
    {
        var sorted = ranges.OrderBy(r => r.Start).ToList();
        var merged = new List<FrameRange>();
        foreach (var range in sorted)
        {
            if (merged.Count > 0 && range.Start <= merged[^1].End)
            {
                var last = merged[^1];
                merged[^1] = new FrameRange(last.Start, Math.Max(last.End, range.End));
            }
            else
            {
                merged.Add(range);
            }
        }
        return merged;
    }
}
