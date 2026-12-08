using Temno.Core.Models;

namespace Temno.Core.Session;

/// <summary>One detected moment marker to write onto a timeline.</summary>
public sealed record MomentMarkerInput(
    int Frame,
    string? Name = null,
    string? Color = null,
    string? Note = null,
    double? Score = null,
    int? EndFrame = null);

public static partial class EditCommands
{
    public static EditResult AddMarker(
        ProjectSession session,
        int frame,
        string? name = null,
        string? color = null,
        string? comment = null,
        string? kind = null,
        double? score = null,
        int? endFrame = null)
    {
        ArgumentNullException.ThrowIfNull(session);
        if (!TryValidateOptionalKind(kind, out var normalizedKind, out var kindError))
            return EditResult.Fail(kindError!);
        if (score is double s && (!double.IsFinite(s) || s < 0.0 || s > 1.0))
            return EditResult.Fail("Marker score must be a finite number between 0 and 1.");
        if (endFrame is int ef && ef <= frame)
            return EditResult.Fail($"Marker endFrame ({ef}) must be greater than frame ({frame}).");

        return ExecuteWithUndo(session, () =>
        {
            session.ActiveTimeline.Markers.Add(new Marker
            {
                Frame = frame,
                Name = name ?? MarkerKinds.DefaultNameFor(normalizedKind),
                Color = color ?? MarkerKinds.DefaultColorFor(normalizedKind),
                Note = comment,
                Kind = normalizedKind,
                Score = score,
                EndFrame = endFrame,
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

    /// <summary>
    /// Atomically writes detected moment markers of <paramref name="kind"/> onto the target timeline
    /// in one undo step. When <paramref name="replaceExisting"/> is true (default), removes only prior
    /// markers of that exact <paramref name="kind"/>, leaving manual markers (<c>Kind == null</c>) and
    /// all other kinds untouched.
    /// </summary>
    public static EditResult ReplaceMomentMarkers(
        ProjectSession session,
        string kind,
        IReadOnlyList<MomentMarkerInput> markers,
        bool replaceExisting = true,
        string? timelineId = null)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(markers);
        if (!MarkerKinds.TryNormalize(kind, out var normalizedKind) || normalizedKind is null)
            return EditResult.Fail(InvalidKindMessage(kind));

        var existingTimeline = ResolveMarkTimeline(session, timelineId);
        if (existingTimeline is null)
            return EditResult.Fail($"Timeline not found: {timelineId}");

        for (var i = 0; i < markers.Count; i++)
        {
            var item = markers[i];
            if (item is null)
                return EditResult.Fail($"Moment marker at index {i} cannot be null.");
            if (item.Frame < 0)
                return EditResult.Fail($"Moment marker at index {i} frame ({item.Frame}) cannot be negative.");
            if (item.Score is double s && (!double.IsFinite(s) || s < 0.0 || s > 1.0))
                return EditResult.Fail($"Moment marker at index {i} score ({s}) must be between 0 and 1.");
            if (item.EndFrame is int ef && ef <= item.Frame)
                return EditResult.Fail($"Moment marker at index {i} endFrame ({ef}) must be greater than frame ({item.Frame}).");
        }

        var hadExistingOfKind = replaceExisting && existingTimeline.Markers.Any(
            m => string.Equals(m.Kind, normalizedKind, StringComparison.Ordinal));
        if (!hadExistingOfKind && markers.Count == 0)
            return EditResult.Success();

        return ExecuteWithUndo(session, () =>
        {
            var timeline = ResolveMarkTimeline(session, timelineId);
            if (timeline is null)
                return EditResult.Fail($"Timeline not found: {timelineId}");

            if (replaceExisting)
                timeline.Markers.RemoveAll(m => string.Equals(m.Kind, normalizedKind, StringComparison.Ordinal));

            foreach (var item in markers.OrderBy(m => m.Frame).ThenBy(m => m.EndFrame ?? m.Frame))
            {
                timeline.Markers.Add(new Marker
                {
                    Frame = item.Frame,
                    Name = string.IsNullOrWhiteSpace(item.Name)
                        ? MarkerKinds.DefaultNameFor(normalizedKind)
                        : item.Name,
                    Color = string.IsNullOrWhiteSpace(item.Color)
                        ? MarkerKinds.DefaultColorFor(normalizedKind)
                        : item.Color,
                    Note = item.Note,
                    Kind = normalizedKind,
                    Score = item.Score,
                    EndFrame = item.EndFrame,
                });
            }

            session.MarkDirty();
            return EditResult.Success();
        });
    }

    /// <summary>
    /// Removes every marker of <paramref name="kind"/> (or manual markers when <paramref name="kind"/> is
    /// <c>null</c> or <c>"manual"</c>) on the target timeline in one undo step.
    /// </summary>
    public static EditResult ClearMarkersByKind(
        ProjectSession session,
        string? kind,
        string? timelineId = null)
        => ClearMarkersByKind(session, kind, out _, timelineId);

    /// <inheritdoc cref="ClearMarkersByKind(ProjectSession, string?, string?)"/>
    public static EditResult ClearMarkersByKind(
        ProjectSession session,
        string? kind,
        out int removedCount,
        string? timelineId = null)
    {
        ArgumentNullException.ThrowIfNull(session);
        removedCount = 0;

        bool matchManual;
        string? normalizedKind = null;
        if (kind is null || string.Equals(kind.Trim(), MarkerKinds.ManualFilter, StringComparison.OrdinalIgnoreCase))
        {
            matchManual = true;
        }
        else if (MarkerKinds.TryNormalize(kind, out normalizedKind))
        {
            matchManual = false;
        }
        else
        {
            return EditResult.Fail(InvalidKindOrManualMessage(kind));
        }

        var existingTimeline = ResolveMarkTimeline(session, timelineId);
        if (existingTimeline is null)
            return EditResult.Fail($"Timeline not found: {timelineId}");

        bool Matches(Marker m) => matchManual
            ? string.IsNullOrEmpty(m.Kind)
            : string.Equals(m.Kind, normalizedKind, StringComparison.Ordinal);

        var count = existingTimeline.Markers.Count(Matches);
        if (count == 0)
            return EditResult.Success();

        var removed = 0;
        var result = ExecuteWithUndo(session, () =>
        {
            var timeline = ResolveMarkTimeline(session, timelineId);
            if (timeline is null)
                return EditResult.Fail($"Timeline not found: {timelineId}");

            removed = timeline.Markers.RemoveAll(Matches);
            session.MarkDirty();
            return EditResult.Success();
        });
        if (result.Ok)
            removedCount = removed;
        return result;
    }

    public static EditResult UpdateMarker(
        ProjectSession session,
        string markerId,
        int? frame,
        string? name,
        string? color,
        string? comment,
        string? kind = null,
        double? score = null,
        int? endFrame = null,
        bool clearKind = false,
        bool clearScore = false,
        bool clearEndFrame = false)
    {
        ArgumentNullException.ThrowIfNull(session);
        if (clearKind && kind is not null)
            return EditResult.Fail("Cannot both set and clear marker kind.");
        if (clearScore && score is not null)
            return EditResult.Fail("Cannot both set and clear marker score.");
        if (clearEndFrame && endFrame is not null)
            return EditResult.Fail("Cannot both set and clear marker endFrame.");
        if (!TryValidateOptionalKind(kind, out var normalizedKind, out var kindError))
            return EditResult.Fail(kindError!);
        if (score is double s && (!double.IsFinite(s) || s < 0.0 || s > 1.0))
            return EditResult.Fail("Marker score must be a finite number between 0 and 1.");

        return ExecuteWithUndo(session, () =>
        {
            var timeline = session.ActiveTimeline;
            var marker = timeline.Markers.FirstOrDefault(m => m.Id == markerId);
            if (marker == null)
                return EditResult.Fail($"Marker not found: {markerId}");

            var nextFrame = frame ?? marker.Frame;
            var nextEndFrame = clearEndFrame ? null : (endFrame ?? marker.EndFrame);
            if (nextEndFrame is int ef && ef <= nextFrame)
                return EditResult.Fail($"Marker endFrame ({ef}) must be greater than frame ({nextFrame}).");

            if (frame != null) marker.Frame = frame.Value;
            if (name != null) marker.Name = name;
            if (color != null) marker.Color = color;
            if (comment != null) marker.Note = comment;
            if (clearKind) marker.Kind = null;
            else if (kind != null) marker.Kind = normalizedKind;
            if (clearScore) marker.Score = null;
            else if (score != null) marker.Score = score.Value;
            if (clearEndFrame) marker.EndFrame = null;
            else if (endFrame != null) marker.EndFrame = endFrame.Value;

            session.MarkDirty();
            return EditResult.Success();
        });
    }

    private static bool TryValidateOptionalKind(string? kind, out string? normalizedKind, out string? error)
    {
        if (kind is null)
        {
            normalizedKind = null;
            error = null;
            return true;
        }
        if (MarkerKinds.TryNormalize(kind, out normalizedKind))
        {
            error = null;
            return true;
        }
        error = InvalidKindMessage(kind);
        return false;
    }

    private static string InvalidKindMessage(string? kind)
        => $"Invalid marker kind '{kind}'. Expected '{MarkerKinds.ShotCut}', '{MarkerKinds.AudioMoment}', or '{MarkerKinds.VisualMatch}'.";

    private static string InvalidKindOrManualMessage(string? kind)
        => $"Invalid marker kind '{kind}'. Expected '{MarkerKinds.ManualFilter}', '{MarkerKinds.ShotCut}', '{MarkerKinds.AudioMoment}', or '{MarkerKinds.VisualMatch}'.";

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
