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
}
