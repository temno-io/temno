using Temno.Core.Models;

namespace Temno.Core.Session;

public static partial class EditCommands
{
    public static EditResult AddMarker(ProjectSession session, int frame, string? name = null, string? color = null, string? comment = null)
    {
        return ExecuteWithUndo(session, () =>
        {
            session.ActiveTimeline.Markers.Add(new Marker
            {
                Frame = frame,
                Name = name ?? "Marker",
                Color = color ?? "blue",
                Note = comment
            });
            session.MarkDirty();
            return EditResult.Success();
        });
    }

    /// <summary>
    /// Replaces every marker with <paramref name="name"/> in one undo step.
    /// Pass an empty frame list to clear them (Mark Silence off).
    /// </summary>
    public static EditResult ReplaceMarkersNamed(
        ProjectSession session,
        string name,
        IReadOnlyList<int> frames,
        string color = "gray",
        string? comment = null)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentNullException.ThrowIfNull(frames);

        return ExecuteWithUndo(session, () =>
        {
            var markers = session.ActiveTimeline.Markers;
            markers.RemoveAll(m => string.Equals(m.Name, name, StringComparison.Ordinal));
            foreach (var frame in frames.Distinct().OrderBy(f => f))
            {
                markers.Add(new Marker
                {
                    Frame = Math.Max(0, frame),
                    Name = name,
                    Color = color,
                    Note = comment,
                });
            }

            session.MarkDirty();
            return EditResult.Success();
        });
    }

    public static EditResult UpdateMarker(
        ProjectSession session,
        string markerId,
        int? frame,
        string? name,
        string? color,
        string? comment)
    {
        return ExecuteWithUndo(session, () =>
        {
            var timeline = session.ActiveTimeline;
            var marker = timeline.Markers.FirstOrDefault(m => m.Id == markerId);
            if (marker == null)
                return EditResult.Fail($"Marker not found: {markerId}");

            if (frame != null) marker.Frame = frame.Value;
            if (name != null) marker.Name = name;
            if (color != null) marker.Color = color;
            if (comment != null) marker.Note = comment;

            session.MarkDirty();
            return EditResult.Success();
        });
    }

    public static EditResult RemoveMarker(ProjectSession session, string markerId)
    {
        return ExecuteWithUndo(session, () =>
        {
            var timeline = session.ActiveTimeline;
            var marker = timeline.Markers.FirstOrDefault(m => m.Id == markerId);
            if (marker == null)
                return EditResult.Fail($"Marker not found: {markerId}");

            timeline.Markers.Remove(marker);
            session.MarkDirty();
            return EditResult.Success();
        });
    }

    public static EditResult SetInMark(ProjectSession session, int frame, string? timelineId = null)
    {
        ArgumentNullException.ThrowIfNull(session);
        if (frame < 0)
            return EditResult.Fail("In mark cannot be negative.");
        var timeline = ResolveMarkTimeline(session, timelineId);
        if (timeline is null)
            return EditResult.Fail($"Timeline not found: {timelineId}");

        var nextOut = timeline.OutFrame is int existingOut && existingOut > frame
            ? existingOut
            : (int?)null;
        return SetMarks(session, frame, nextOut, timelineId);
    }

    public static EditResult SetOutMark(ProjectSession session, int frame, string? timelineId = null)
    {
        ArgumentNullException.ThrowIfNull(session);
        if (frame <= 0)
            return EditResult.Fail("Out mark must be greater than 0.");
        var timeline = ResolveMarkTimeline(session, timelineId);
        if (timeline is null)
            return EditResult.Fail($"Timeline not found: {timelineId}");

        var nextIn = timeline.InFrame is int existingIn && existingIn < frame
            ? existingIn
            : (int?)null;
        return SetMarks(session, nextIn, frame, timelineId);
    }

    public static EditResult ClearInMark(ProjectSession session, string? timelineId = null)
    {
        ArgumentNullException.ThrowIfNull(session);
        var timeline = ResolveMarkTimeline(session, timelineId);
        if (timeline is null)
            return EditResult.Fail($"Timeline not found: {timelineId}");
        return SetMarks(session, null, timeline.OutFrame, timelineId);
    }

    public static EditResult ClearOutMark(ProjectSession session, string? timelineId = null)
    {
        ArgumentNullException.ThrowIfNull(session);
        var timeline = ResolveMarkTimeline(session, timelineId);
        if (timeline is null)
            return EditResult.Fail($"Timeline not found: {timelineId}");
        return SetMarks(session, timeline.InFrame, null, timelineId);
    }

    public static EditResult ClearMarks(ProjectSession session, string? timelineId = null)
        => SetMarks(session, null, null, timelineId);

    public static EditResult MarkClips(ProjectSession session, IReadOnlyCollection<string> clipIds, string? timelineId = null)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(clipIds);
        if (clipIds.Count == 0)
            return EditResult.Fail("Select a clip to mark.");

        var timeline = ResolveMarkTimeline(session, timelineId);
        if (timeline is null)
            return EditResult.Fail($"Timeline not found: {timelineId}");

        var wanted = clipIds as HashSet<string> ?? new HashSet<string>(clipIds, StringComparer.Ordinal);
        var minStart = int.MaxValue;
        var maxEnd = int.MinValue;
        var found = false;

        foreach (var track in timeline.Tracks)
        {
            foreach (var clip in track.Clips)
            {
                if (!wanted.Contains(clip.Id) || clip.DurationFrames <= 0)
                    continue;
                found = true;
                minStart = Math.Min(minStart, clip.StartFrame);
                maxEnd = Math.Max(maxEnd, clip.EndFrame);
            }
        }

        if (!found || maxEnd <= minStart)
            return EditResult.Fail("No clips found to mark.");

        return SetMarks(session, Math.Max(0, minStart), maxEnd, timelineId);
    }

    public static EditResult SetMarks(ProjectSession session, int? inFrame, int? outFrame, string? timelineId = null)
    {
        ArgumentNullException.ThrowIfNull(session);
        if (inFrame is int i && i < 0)
            return EditResult.Fail("In mark cannot be negative.");
        if (outFrame is int o && o <= 0)
            return EditResult.Fail("Out mark must be greater than 0.");
        if (inFrame is int start && outFrame is int end && end <= start)
            return EditResult.Fail($"Out mark ({end}) must be greater than In mark ({start}).");

        var existing = ResolveMarkTimeline(session, timelineId);
        if (existing is null)
            return EditResult.Fail($"Timeline not found: {timelineId}");

        if (existing.InFrame == inFrame && existing.OutFrame == outFrame)
            return EditResult.Success();

        return ExecuteWithUndo(session, () =>
        {
            var timeline = ResolveMarkTimeline(session, timelineId);
            if (timeline is null)
                return EditResult.Fail($"Timeline not found: {timelineId}");

            timeline.InFrame = inFrame;
            timeline.OutFrame = outFrame;
            session.MarkDirty();
            return EditResult.Success();
        });
    }

    private static Timeline? ResolveMarkTimeline(ProjectSession session, string? timelineId)
        => string.IsNullOrWhiteSpace(timelineId)
            ? session.ActiveTimeline
            : session.ProjectFile.Timelines.FirstOrDefault(t => string.Equals(t.Id, timelineId, StringComparison.Ordinal));
}
