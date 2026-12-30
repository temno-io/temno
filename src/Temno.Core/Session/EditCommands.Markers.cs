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

    /// <summary>
    /// Returns the next (when <paramref name="forward"/> is true) or previous marker strictly after/before
    /// <paramref name="currentFrame"/>, optionally filtered by <paramref name="predicate"/>.
    /// </summary>
    public static Marker? FindAdjacentMarker(
        Timeline timeline,
        int currentFrame,
        bool forward,
        Func<Marker, bool>? predicate = null)
    {
        ArgumentNullException.ThrowIfNull(timeline);
        IEnumerable<Marker> candidates = timeline.Markers;
        if (predicate is not null)
            candidates = candidates.Where(predicate);

        if (forward)
        {
            return candidates
                .Where(m => m.Frame > currentFrame)
                .OrderBy(m => m.Frame)
                .ThenBy(m => m.Id, StringComparer.Ordinal)
                .FirstOrDefault();
        }

        return candidates
            .Where(m => m.Frame < currentFrame)
            .OrderByDescending(m => m.Frame)
            .ThenByDescending(m => m.Id, StringComparer.Ordinal)
            .FirstOrDefault();
    }

    /// <summary>
    /// Splits every unlocked clip spanning any distinct frame in <paramref name="frames"/> in a single undo step.
    /// Preserves link groups per split boundary, fades, transitions, and relative clip timings.
    /// </summary>
    public static EditResult SplitClipsAtFrames(
        ProjectSession session,
        IReadOnlyList<int> frames,
        out int splitCount,
        string? timelineId = null)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(frames);
        splitCount = 0;

        var cutFrames = frames
            .Where(f => f > 0)
            .Distinct()
            .OrderBy(f => f)
            .ToList();
        if (cutFrames.Count == 0)
            return EditResult.Fail("No cut frames specified.");

        var splitsPerformed = 0;
        var result = ExecuteWithUndo(session, () =>
        {
            var timeline = ResolveMarkTimeline(session, timelineId);
            if (timeline is null)
                return EditResult.Fail($"Timeline not found: {timelineId}");

            var blockedByLock = false;
            var totalSplits = 0;

            // Anchor each split chain to its original clip start and trim offset so repeated cuts
            // on retimed clips never accumulate per-cut rounding drift.
            var clipOrigins = new Dictionary<Clip, (int OrigStart, int OrigTrimStart)>(ReferenceEqualityComparer.Instance);
            foreach (var track in timeline.Tracks)
            {
                foreach (var c in track.Clips)
                    clipOrigins[c] = (c.StartFrame, c.TrimStartFrame);
            }

            foreach (var cutFrame in cutFrames)
            {
                var rightsByGroup = new Dictionary<string, List<Clip>>(StringComparer.Ordinal);
                foreach (var track in timeline.Tracks)
                {
                    if (track.Locked)
                    {
                        if (track.Clips.Any(c => cutFrame > c.StartFrame && cutFrame < c.EndFrame))
                            blockedByLock = true;
                        continue;
                    }

                    for (var i = 0; i < track.Clips.Count; i++)
                    {
                        var clip = track.Clips[i];
                        if (cutFrame <= clip.StartFrame || cutFrame >= clip.EndFrame)
                            continue;

                        var leftDuration = cutFrame - clip.StartFrame;
                        var rightDuration = clip.EndFrame - cutFrame;
                        var (origStart, origTrimStart) = clipOrigins.TryGetValue(clip, out var o) ? o : (clip.StartFrame, clip.TrimStartFrame);

                        var right = CloneClipShallow(clip);
                        right.Id = Timeline.NewId();
                        right.StartFrame = cutFrame;
                        right.DurationFrames = rightDuration;
                        right.TrimStartFrame = origTrimStart + (int)Math.Round((cutFrame - origStart) * clip.Speed);
                        ClipSplitPreservation.ShiftRelativeTimings(right, -leftDuration);
                        clipOrigins[right] = (origStart, origTrimStart);

                        clip.DurationFrames = leftDuration;
                        clip.FadeOutFrames = 0;
                        right.FadeInFrames = 0;
                        clip.ClampFadesToDuration();
                        right.ClampFadesToDuration();
                        track.Clips.Insert(i + 1, right);
                        i++;
                        totalSplits++;

                        foreach (var transition in timeline.Transitions)
                        {
                            if (string.Equals(transition.ClipIdA, clip.Id, StringComparison.Ordinal))
                                transition.ClipIdA = right.Id;
                        }

                        if (!string.IsNullOrEmpty(clip.LinkGroupId))
                        {
                            if (!rightsByGroup.TryGetValue(clip.LinkGroupId, out var list))
                            {
                                list = [];
                                rightsByGroup[clip.LinkGroupId] = list;
                            }
                            list.Add(right);
                        }
                    }
                }

                foreach (var (oldGroupId, rights) in rightsByGroup)
                {
                    if (rights.Count == 0) continue;

                    // Include any unsplit linked partners on unlocked tracks that lie entirely
                    // to the right of the cut so overlapping right-side fragments stay linked.
                    var rightSet = new HashSet<Clip>(rights, ReferenceEqualityComparer.Instance);
                    var leftRemaining = new List<Clip>();
                    foreach (var track in timeline.Tracks)
                    {
                        foreach (var c in track.Clips)
                        {
                            if (!string.Equals(c.LinkGroupId, oldGroupId, StringComparison.Ordinal))
                                continue;
                            if (rightSet.Contains(c))
                                continue;
                            if (!track.Locked && c.StartFrame >= cutFrame)
                            {
                                rights.Add(c);
                                rightSet.Add(c);
                            }
                            else
                            {
                                leftRemaining.Add(c);
                            }
                        }
                    }

                    var newGroup = rights.Count > 1 ? Timeline.NewId() : null;
                    foreach (var right in rights)
                        right.LinkGroupId = newGroup;

                    if (leftRemaining.Count == 1)
                        leftRemaining[0].LinkGroupId = null;
                }
            }

            if (totalSplits == 0)
                return EditResult.Fail(blockedByLock ? TrackLockedError : "No unlocked clips span those frames.");

            splitsPerformed = totalSplits;
            session.MarkDirty();
            return EditResult.Success();
        });

        if (result.Ok)
            splitCount = splitsPerformed;
        return result;
    }

    /// <summary>
    /// Explicitly splits unlocked clips on the timeline at every detected <see cref="MarkerKinds.ShotCut"/>
    /// marker frame in one undo step. Always user-triggered (shot-cut detection itself never auto-cuts).
    /// </summary>
    public static EditResult SplitClipsAtShotCutMarkers(
        ProjectSession session,
        out int splitCount,
        string? timelineId = null)
    {
        ArgumentNullException.ThrowIfNull(session);
        splitCount = 0;

        var timeline = ResolveMarkTimeline(session, timelineId);
        if (timeline is null)
            return EditResult.Fail($"Timeline not found: {timelineId}");

        var frames = timeline.Markers
            .Where(m => string.Equals(m.Kind, MarkerKinds.ShotCut, StringComparison.Ordinal))
            .Select(m => m.Frame)
            .Distinct()
            .OrderBy(f => f)
            .ToList();
        if (frames.Count == 0)
            return EditResult.Fail("No shot-cut markers on this timeline.");

        return SplitClipsAtFrames(session, frames, out splitCount, timelineId);
    }

    /// <summary>
    /// Computes frame-accurate source trim and timeline duration bounds for inserting a
    /// subclip range [<paramref name="startSeconds"/>, <paramref name="endSeconds"/>] of a
    /// media asset without inflating short end-of-file hits.
    /// </summary>
    public static (int TrimStartFrame, int DurationFrames, int TrimEndFrame) ComputeTrimmedSegmentFrames(
        double startSeconds,
        double endSeconds,
        double mediaDurationSeconds,
        double fps)
    {
        var safeFps = fps > 0 && double.IsFinite(fps) ? fps : 30.0;
        var safeStart = double.IsFinite(startSeconds) ? Math.Max(0, startSeconds) : 0;
        var safeEnd = double.IsFinite(endSeconds) ? Math.Max(safeStart, endSeconds) : safeStart;

        if (mediaDurationSeconds > 0 && double.IsFinite(mediaDurationSeconds))
        {
            var fullFrames = Math.Max(1, (int)Math.Round(mediaDurationSeconds * safeFps));
            var trimStart = Math.Clamp((int)Math.Round(safeStart * safeFps), 0, fullFrames - 1);
            var endFrame = Math.Clamp((int)Math.Round(safeEnd * safeFps), trimStart + 1, fullFrames);
            var duration = Math.Max(1, endFrame - trimStart);
            var trimEnd = Math.Max(0, fullFrames - trimStart - duration);
            return (trimStart, duration, trimEnd);
        }

        var unframedStart = Math.Max(0, (int)Math.Round(safeStart * safeFps));
        var unframedEnd = Math.Max(unframedStart + 1, (int)Math.Round(safeEnd * safeFps));
        return (unframedStart, unframedEnd - unframedStart, 0);
    }

    private static Timeline? ResolveMarkTimeline(ProjectSession session, string? timelineId)
        => string.IsNullOrWhiteSpace(timelineId)
            ? session.ActiveTimeline
            : session.ProjectFile.Timelines.FirstOrDefault(t => string.Equals(t.Id, timelineId, StringComparison.Ordinal));
}
