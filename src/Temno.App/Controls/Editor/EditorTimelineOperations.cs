using Temno.App.Views.Editor;
using Temno.Core.Editing;
using Temno.Core.Models;
using Temno.Core.Session;
using Temno.Core.Ui;

namespace Temno.App.Controls.Editor;

/// <summary>
/// Pure session-level timeline and marker operations invoked by the editor command router.
/// </summary>
public static class EditorTimelineOperations
{
    public static (bool Ok, string Status) AddMarkerAtPlayhead(ProjectSession session, int playheadFrame)
    {
        var max = 0;
        foreach (var m in session.ActiveTimeline.Markers)
            if (m.Name is not null && m.Name.StartsWith("Marker ", StringComparison.Ordinal)
                && int.TryParse(m.Name["Marker ".Length..], out var n))
                max = Math.Max(max, n);
        var result = EditCommands.AddMarker(session, playheadFrame, "Marker " + (max + 1), MarkerPalette.DefaultHex);
        return result.Ok
            ? (true, $"Marker added at {playheadFrame}")
            : (false, "Add Marker failed: " + (result.Error ?? "unknown error"));
    }

    public static (bool Ok, string? ClipId, string Status) AddTextAtPlayhead(ProjectSession session, int playheadFrame)
    {
        var end = playheadFrame + (int)Math.Round(session.ActiveTimeline.Rate.FramesForSeconds(3));
        var style = new TextStyle();
        new TextStylePatch { FontSize = 64, IsBold = true }.ApplyTo(style);
        var result = TextClipCommands.AddTexts(session, [new TextClipSpec(null, playheadFrame, end, "Title", style, null, null)], out var ids);
        return result.Ok
            ? (true, ids.Count > 0 ? ids[0] : null, "Text clip added — edit it in the Inspector")
            : (false, null, result.Error ?? "Add Text failed");
    }

    public static (bool Ok, string Status) SetMarkAtPlayhead(ProjectSession session, int playheadFrame, bool isIn)
    {
        var result = isIn ? EditCommands.SetInMark(session, playheadFrame) : EditCommands.SetOutMark(session, playheadFrame);
        if (!result.Ok) return (false, result.Error ?? $"Could not set {(isIn ? "In" : "Out")} mark");
        var tc = TimelineGeometry.FormatTimecodeFull(playheadFrame, session.ActiveTimeline.Fps, session.ActiveTimeline.UsesDropFrame);
        return (true, $"{(isIn ? "In" : "Out")} mark set at {tc}");
    }

    public static (bool Ok, string Status) ClearTimelineMarks(ProjectSession session, bool clearIn, bool clearOut)
    {
        var tl = session.ActiveTimeline;
        if (!((clearIn && tl.InFrame.HasValue) || (clearOut && tl.OutFrame.HasValue)))
        {
            return (false, clearIn && clearOut ? "No In or Out marks to clear"
                : clearIn ? "No In mark to clear" : "No Out mark to clear");
        }
        var result = clearIn && clearOut ? EditCommands.ClearMarks(session)
            : clearIn ? EditCommands.ClearInMark(session)
            : EditCommands.ClearOutMark(session);
        if (!result.Ok) return (false, result.Error ?? "Could not clear marks");
        return (true, clearIn && clearOut ? "Cleared In and Out marks"
            : clearIn ? "Cleared In mark" : "Cleared Out mark");
    }

    public static string? FormatMarkedRangeStatus(Timeline timeline)
    {
        if (timeline.InFrame is not int i || timeline.OutFrame is not int o) return null;
        var inTc = TimelineGeometry.FormatTimecodeFull(i, timeline.Fps, timeline.UsesDropFrame);
        var outTc = TimelineGeometry.FormatTimecodeFull(o, timeline.Fps, timeline.UsesDropFrame);
        return $"Marked clip · {inTc} – {outTc}";
    }

    public static (bool Ok, string Status) SplitClipsAtShotCuts(ProjectSession session)
    {
        var result = EditCommands.SplitClipsAtShotCutMarkers(session, out var splitCount);
        if (!result.Ok)
            return (false, result.Error ?? "Could not split clips at shot cuts.");
        return (true, splitCount == 1
            ? "Split 1 clip at shot cuts (Ctrl+Z to undo)"
            : $"Split {splitCount} clips at shot cuts (Ctrl+Z to undo)");
    }

    public static (bool Ok, string Status) SplitClipsAtMarkerFrame(ProjectSession session, int frame)
    {
        var result = EditCommands.SplitClipsAtFrames(session, [frame], out var splitCount);
        if (!result.Ok)
            return (false, result.Error ?? "No unlocked clips span that marker.");
        return (true, splitCount == 1
            ? "Split 1 clip at marker (Ctrl+Z to undo)"
            : $"Split {splitCount} clips at marker (Ctrl+Z to undo)");
    }

    public static string FormatMarkerJumpStatus(Timeline timeline, Marker? marker, bool forward)
    {
        if (marker is null)
            return forward ? "No next marker" : "No previous marker";
        var tc = TimelineGeometry.FormatTimecodeFull(marker.Frame, timeline.Fps, timeline.UsesDropFrame);
        var label = string.IsNullOrWhiteSpace(marker.Name) ? "Marker" : marker.Name.Trim();
        return $"{label} \u00b7 {tc}";
    }

    public static bool TryExecuteMarkerOrMarkCommand(
        EditorCommand command,
        ProjectSession session,
        int playheadFrame,
        out bool mutated,
        out int? seekFrame,
        out string status)
    {
        mutated = false;
        seekFrame = null;
        status = "";
        switch (command)
        {
            case EditorCommand.AddMarker:
                (mutated, status) = AddMarkerAtPlayhead(session, playheadFrame);
                return true;
            case EditorCommand.SplitAtShotCuts:
                (mutated, status) = SplitClipsAtShotCuts(session);
                return true;
            case EditorCommand.MarkIn:
                (mutated, status) = SetMarkAtPlayhead(session, playheadFrame, isIn: true);
                return true;
            case EditorCommand.MarkOut:
                (mutated, status) = SetMarkAtPlayhead(session, playheadFrame, isIn: false);
                return true;
            case EditorCommand.ClearInMark:
                (mutated, status) = ClearTimelineMarks(session, clearIn: true, clearOut: false);
                return true;
            case EditorCommand.ClearOutMark:
                (mutated, status) = ClearTimelineMarks(session, clearIn: false, clearOut: true);
                return true;
            case EditorCommand.ClearMarks:
                (mutated, status) = ClearTimelineMarks(session, clearIn: true, clearOut: true);
                return true;
            case EditorCommand.GoToInMark:
                (seekFrame, status) = ResolveGoToMark(session.ActiveTimeline, isIn: true);
                return true;
            case EditorCommand.GoToOutMark:
                (seekFrame, status) = ResolveGoToMark(session.ActiveTimeline, isIn: false);
                return true;
            default:
                return false;
        }
    }

    public static (int? Frame, string Status) ResolveGoToMark(Timeline timeline, bool isIn)
    {
        var target = isIn ? timeline.InFrame : timeline.OutFrame;
        if (target is not int frame)
            return (null, isIn ? "No In mark set" : "No Out mark set");
        var tc = TimelineGeometry.FormatTimecodeFull(frame, timeline.Fps, timeline.UsesDropFrame);
        return (frame, $"{(isIn ? "In" : "Out")} · {tc}");
    }

    public static (bool Handled, bool BindNeeded, string? Status) TryApplySyncTimelineTabAction(
        ProjectSession session, TimelineTabAction action, string? timelineId)
    {
        switch (action)
        {
            case TimelineTabAction.Add:
                var added = TimelineCommands.AddTimeline(session, null, null, out _);
                return added.Ok
                    ? (true, true, "Added timeline · " + session.ActiveTimeline.Name)
                    : (true, false, added.Error ?? "Add timeline failed");
            case TimelineTabAction.Activate when timelineId is { } id:
                if (string.Equals(session.ProjectFile.ActiveTimelineId, id, StringComparison.Ordinal))
                    return (true, false, null);
                return TimelineCommands.SetActiveTimeline(session, id).Ok
                    ? (true, true, "Timeline · " + session.ActiveTimeline.Name)
                    : (true, false, null);
            case TimelineTabAction.Duplicate when timelineId is { } id:
                var dup = TimelineCommands.DuplicateTimeline(session, id, out _);
                return dup.Ok
                    ? (true, true, "Duplicated · " + session.ActiveTimeline.Name)
                    : (true, false, dup.Error ?? "Duplicate failed");
            case TimelineTabAction.CloseTab when timelineId is { } id:
                var closed = TimelineCommands.CloseTimelineTab(session, id);
                return closed.Ok
                    ? (true, true, "Closed timeline tab")
                    : (true, false, closed.Error ?? "Close tab failed");
            case TimelineTabAction.CloseOtherTabs when timelineId is { } id:
                var others = TimelineCommands.CloseOtherTimelineTabs(session, id);
                return others.Ok
                    ? (true, true, "Closed other tabs")
                    : (true, false, others.Error ?? "Close others failed");
            default:
                return (false, false, null);
        }
    }

    public static async Task<(bool BindNeeded, bool RefreshNeeded, string? Status)> ApplyTimelineTabActionAsync(
        ProjectSession session,
        TimelineTabActionEventArgs e,
        Func<string, Task<string?>> promptRenameAsync,
        Func<string, Task<bool>> confirmDeleteAsync)
    {
        var (handled, bindNeeded, status) = TryApplySyncTimelineTabAction(session, e.Action, e.TimelineId);
        if (handled) return (bindNeeded, false, status);
        if (e.TimelineId is not { } id || session.ProjectFile.Timelines.FirstOrDefault(t => t.Id == id) is not { } target)
            return (false, false, null);
        if (e.Action == TimelineTabAction.Rename)
        {
            if (await promptRenameAsync(target.Name) is not { } nextName) return (false, false, null);
            var renamed = TimelineCommands.RenameTimeline(session, id, nextName);
            return renamed.Ok ? (false, true, null) : (false, false, renamed.Error ?? "Rename failed");
        }
        if (e.Action == TimelineTabAction.Delete)
        {
            if (session.ProjectFile.Timelines.Count <= 1) return (false, false, "Cannot delete the only timeline");
            if (!await confirmDeleteAsync(target.Name)) return (false, false, null);
            var deleted = TimelineCommands.DeleteTimeline(session, id);
            return deleted.Ok ? (true, false, "Deleted timeline · " + target.Name) : (false, false, deleted.Error ?? "Delete failed");
        }
        return (false, false, null);
    }
}
