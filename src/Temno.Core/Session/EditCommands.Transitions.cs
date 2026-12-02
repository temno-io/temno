using Temno.Core.Editing;
using Temno.Core.Models;

namespace Temno.Core.Session;

public static partial class EditCommands
{
    public static EditResult AddTransition(
        ProjectSession session,
        string clipIdA,
        string clipIdB,
        string? type,
        int durationFrames)
    {
        return ExecuteWithUndo(session, () =>
        {
            if (durationFrames <= 0)
                return EditResult.Fail("add_transition: durationFrames must be > 0");

            var timeline = session.ActiveTimeline;
            var pair = timeline.AdjacentVideoClipPair(clipIdA, clipIdB);
            if (pair == null)
            {
                return EditResult.Fail($"add_transition: clipIdA and clipIdB must be video/image clips on the same video track, with clipIdB starting exactly at clipIdA's end frame (clipIdA={clipIdA}, clipIdB={clipIdB}).");
            }
            if (IsClipOnLockedTrack(timeline, clipIdA) || IsClipOnLockedTrack(timeline, clipIdB))
                return EditResult.Fail(TrackLockedError);

            var tType = ParseTransitionType(type);
            if (tType is null)
            {
                var allowed = string.Join(", ", Enum.GetNames<TransitionType>()
                    .Select(n => char.ToLowerInvariant(n[0]) + n[1..]));
                return EditResult.Fail($"add_transition: unknown type '{type}'. Use one of: {allowed}");
            }

            timeline.Transitions.RemoveAll(t => t.ClipIdA == clipIdA && t.ClipIdB == clipIdB);

            var transition = new Transition
            {
                Id = Timeline.NewId(),
                ClipIdA = clipIdA,
                ClipIdB = clipIdB,
                Type = tType.Value,
                DurationFrames = durationFrames
            };

            timeline.Transitions.Add(transition);
            session.MarkDirty();
            return EditResult.Success();
        });
    }

    /// <summary>
    /// WP-461: updates an existing cut transition's type and/or duration atomically in a single undo
    /// step. Duration clamps to <see cref="TransitionBlocks.MaxCut"/>; locked tracks and unknown
    /// transition IDs or types are refused cleanly, and a no-op leaves no undo record.
    /// </summary>
    public static EditResult UpdateTransition(
        ProjectSession session,
        string transitionId,
        string? type,
        int? durationFrames)
    {
        ArgumentNullException.ThrowIfNull(session);
        if (string.IsNullOrWhiteSpace(transitionId))
            return EditResult.Fail("update_transition: transitionId is required");
        if (type is null && durationFrames is null)
            return EditResult.Fail("update_transition: provide at least one of type or durationFrames");

        TransitionType? nextType = null;
        if (type is not null)
        {
            if (!TryParseTransitionTypeName(type, out var parsed))
            {
                var allowed = string.Join(", ", Enum.GetNames<TransitionType>()
                    .Select(n => char.ToLowerInvariant(n[0]) + n[1..]));
                return EditResult.Fail($"update_transition: unknown type '{type}'. Use one of: {allowed}");
            }
            nextType = parsed;
        }

        if (durationFrames is { } reqDuration && reqDuration <= 0)
            return EditResult.Fail("update_transition: durationFrames must be > 0");

        var timeline = session.ActiveTimeline;
        var transition = timeline.Transitions.FirstOrDefault(t => string.Equals(t.Id, transitionId, StringComparison.Ordinal));
        if (transition is null)
            return EditResult.Fail($"update_transition: transition not found: {transitionId}");
        if (IsClipOnLockedTrack(timeline, transition.ClipIdA) || IsClipOnLockedTrack(timeline, transition.ClipIdB))
            return EditResult.Fail(TrackLockedError);

        int? clampedDuration = null;
        if (durationFrames is { } requested)
        {
            var index = new TransitionIndex(timeline);
            if (TransitionBlocks.Find(index, TransitionBlockRef.Cut(transitionId)) is not { ClipB: { } clipB } block)
                return EditResult.Fail("update_transition: transition clips are no longer adjacent on the timeline.");
            var maxCut = TransitionBlocks.MaxCut(index, block.Clip, clipB);
            var clamped = TransitionBlocks.Clamp(requested, TransitionBlocks.MinCutFrames, maxCut);
            if (clamped < TransitionBlocks.MinCutFrames)
                return EditResult.Fail("update_transition: there is no room for a transition at that cut.");
            clampedDuration = clamped;
        }

        var typeChanged = nextType is { } tVal && transition.Type != tVal;
        var durationChanged = clampedDuration is { } dVal && transition.DurationFrames != dVal;
        if (!typeChanged && !durationChanged)
            return EditResult.Success();

        return ExecuteWithUndo(session, () =>
        {
            var target = session.ActiveTimeline.Transitions
                .FirstOrDefault(t => string.Equals(t.Id, transitionId, StringComparison.Ordinal));
            if (target is null)
                return EditResult.Fail($"update_transition: transition not found: {transitionId}");
            if (nextType is { } resolvedType) target.Type = resolvedType;
            if (clampedDuration is { } resolvedDuration) target.DurationFrames = resolvedDuration;
            session.MarkDirty();
            return EditResult.Success();
        });
    }

    public static EditResult RemoveTransition(ProjectSession session, string transitionId)
    {
        return ExecuteWithUndo(session, () =>
        {
            var timeline = session.ActiveTimeline;
            var idx = timeline.Transitions.FindIndex(t => t.Id == transitionId);
            if (idx < 0)
            {
                return EditResult.Fail($"remove_transition: transition not found: {transitionId}");
            }
            var transition = timeline.Transitions[idx];
            if (IsClipOnLockedTrack(timeline, transition.ClipIdA) || IsClipOnLockedTrack(timeline, transition.ClipIdB))
                return EditResult.Fail(TrackLockedError);

            timeline.Transitions.RemoveAt(idx);
            session.MarkDirty();
            return EditResult.Success();
        });
    }

    public static IReadOnlyList<Transition> ListTransitions(ProjectSession session)
    {
        return session.ActiveTimeline.Transitions;
    }

    /// <summary>
    /// Parses a camelCase or PascalCase transition type string. Null/empty defaults to crossDissolve.
    /// </summary>
    private static TransitionType? ParseTransitionType(string? type)
    {
        if (string.IsNullOrWhiteSpace(type))
            return TransitionType.CrossDissolve;

        return TryParseTransitionTypeName(type, out var parsed)
            ? parsed
            : null;
    }

    private static bool TryParseTransitionTypeName(string type, out TransitionType parsed)
    {
        var trimmed = type.Trim();
        if (trimmed.Length > 0
            && char.IsLetter(trimmed[0])
            && Enum.TryParse(trimmed, ignoreCase: true, out parsed)
            && Enum.IsDefined(parsed))
        {
            return true;
        }
        parsed = default;
        return false;
    }
}
