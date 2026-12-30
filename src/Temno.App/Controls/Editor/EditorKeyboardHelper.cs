using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Temno.App.Controls.Shared;
using Temno.App.Views.Editor;
using Temno.Core.Editing;
using Temno.Core.Ui;
using Windows.System;
using Windows.UI.Core;

namespace Temno.App.Controls.Editor;

/// <summary>
/// Pure visual-tree, key-surface, and shortcut-mapping helpers shared by the editor shell.
/// </summary>
public static class EditorKeyboardHelper
{
    public static EditorKeySurface ClassifyKeySurface(
        object? source, Func<object?, bool> isZoomSliderSource, out bool dropDownOpen)
    {
        dropDownOpen = FindAncestor<ComboBoxItem>(source) is not null;
        if (FindAncestor<ContentDialog>(source) is not null) return EditorKeySurface.FreeText;
        if (FindAncestor<UnitNumberField>(source) is { } field)
            return field.HasPendingText ? EditorKeySurface.PendingField : EditorKeySurface.CommittedField;
        if (FindAncestor<ComboBox>(source) is { } combo)
        {
            dropDownOpen |= combo.IsDropDownOpen;
            return combo.IsEditable ? EditorKeySurface.FreeText : EditorKeySurface.NoTextUndo;
        }
        if (dropDownOpen || FindAncestor<Slider>(source) is not null) return EditorKeySurface.NoTextUndo;
        return IsTypingSurface(source, isZoomSliderSource) ? EditorKeySurface.FreeText : EditorKeySurface.None;
    }

    public static bool IsTypingSurface(object? source, Func<object?, bool> isZoomSliderSource)
    {
        for (var d = source as DependencyObject; d is not null; d = VisualTreeHelper.GetParent(d))
        {
            if (isZoomSliderSource(d)) return false;
            if (d is TextBox or PasswordBox or RichEditBox or AutoSuggestBox or NumberBox or ComboBox or Slider or ContentDialog)
                return true;
        }
        return false;
    }

    public static bool BlocksFrameJog(object? source, Func<object?, bool> isZoomSliderSource)
    {
        if (FindAncestor<ContentDialog>(source) is not null || isZoomSliderSource(source)) return true;
        if (FindAncestor<NumberBox>(source) is not null || FindAncestor<Slider>(source) is not null) return false;
        if (FindAncestor<ComboBox>(source) is { } combo) return combo.IsDropDownOpen;
        return FindAncestor<TextBox>(source) is not null || FindAncestor<PasswordBox>(source) is not null
            || FindAncestor<RichEditBox>(source) is not null || FindAncestor<AutoSuggestBox>(source) is not null;
    }

    public static bool TryMapZoomCommand(VirtualKey key, bool ctrl, out EditorCommand command)
    {
        if (!ctrl) { command = default; return false; }
        switch (key)
        {
            case (VirtualKey)187 or VirtualKey.Add: command = EditorCommand.ZoomIn; return true;
            case (VirtualKey)189 or VirtualKey.Subtract: command = EditorCommand.ZoomOut; return true;
            case VirtualKey.Number0 or VirtualKey.NumberPad0: command = EditorCommand.FitTimeline; return true;
            default: command = default; return false;
        }
    }

    public static bool TryMapProjectAccelerator(VirtualKey key, bool shift, out EditorCommand command)
    {
        switch (key)
        {
            case VirtualKey.E when shift: command = EditorCommand.ExportFrame; return true;
            case VirtualKey.S when !shift: command = EditorCommand.Save; return true;
            case VirtualKey.N when !shift: command = EditorCommand.NewProject; return true;
            case VirtualKey.O when !shift: command = EditorCommand.OpenProject; return true;
            case VirtualKey.I when !shift: command = EditorCommand.ImportMedia; return true;
            case VirtualKey.M when !shift: command = EditorCommand.Export; return true;
            default: command = default; return false;
        }
    }

    public static bool TryMapProjectAccelerator(VirtualKey key, out EditorCommand command)
        => TryMapProjectAccelerator(key, shift: false, out command);

    public static bool TryMapGlobalEditorKey(
        VirtualKey key, bool ctrl, bool shift, bool timelineFocus, out EditorCommand command,
        bool programMonitorFocus = false)
    {
        var markFocus = timelineFocus || programMonitorFocus;
        switch (key)
        {
            case VirtualKey.E when ctrl && shift: command = EditorCommand.ExportFrame; return true;
            case VirtualKey.L when ctrl && shift && timelineFocus: command = EditorCommand.UnlinkSelection; return true;
            case VirtualKey.L when ctrl && timelineFocus: command = EditorCommand.LinkSelection; return true;
            case VirtualKey.I when !ctrl && !shift && markFocus: command = EditorCommand.MarkIn; return true;
            case VirtualKey.O when !ctrl && !shift && markFocus: command = EditorCommand.MarkOut; return true;
            case VirtualKey.I when !ctrl && shift && markFocus: command = EditorCommand.GoToInMark; return true;
            case VirtualKey.O when !ctrl && shift && markFocus: command = EditorCommand.GoToOutMark; return true;
            case VirtualKey.X when !ctrl && !shift && markFocus: command = EditorCommand.MarkClip; return true;
            case VirtualKey.X when !ctrl && shift && markFocus: command = EditorCommand.ClearMarks; return true;
            case VirtualKey.B when timelineFocus: command = EditorCommand.SplitAtPlayhead; return true;
            case VirtualKey.E when shift && !ctrl && timelineFocus: command = EditorCommand.ToggleClipEnabled; return true;
            case VirtualKey.M when !ctrl && !shift && timelineFocus: command = EditorCommand.AddMarker; return true;
            case VirtualKey.M when !ctrl && shift: command = EditorCommand.NextMarker; return true;
            case VirtualKey.M when ctrl && shift: command = EditorCommand.PreviousMarker; return true;
            case VirtualKey.C when !ctrl: command = EditorCommand.ToolBlade; return true;
            case VirtualKey.Q when timelineFocus: command = EditorCommand.TrimStartToPlayhead; return true;
            case VirtualKey.W when timelineFocus: command = EditorCommand.TrimEndToPlayhead; return true;
            case VirtualKey.A when shift && !ctrl && timelineFocus: command = EditorCommand.SelectForwardAll; return true;
            case VirtualKey.A when !ctrl && timelineFocus: command = EditorCommand.SelectForwardTrack; return true;
            case VirtualKey.Delete or VirtualKey.Back when timelineFocus: command = EditorCommand.DeleteSelection; return true;
            case VirtualKey.D when ctrl && timelineFocus: command = EditorCommand.AddDefaultTransition; return true;
            case VirtualKey.V when !ctrl:
            case VirtualKey.Number1 when !ctrl: command = EditorCommand.ToolSelect; return true;
            case VirtualKey.Number2 when !ctrl: command = EditorCommand.ToolTrim; return true;
            case VirtualKey.Number3 when !ctrl: command = EditorCommand.ToolBlade; return true;
            case VirtualKey.S or VirtualKey.N or VirtualKey.O or VirtualKey.I or VirtualKey.M when ctrl:
                return TryMapProjectAccelerator(key, shift, out command);
            default:
                command = default;
                return false;
        }
    }

    public static bool TryMapTimelineContextAction(string action, out EditorCommand command)
    {
        switch (action)
        {
            case "split": command = EditorCommand.SplitAtPlayhead; return true;
            case "add-transition": command = EditorCommand.AddDefaultTransition; return true;
            case "trim-start": command = EditorCommand.TrimStartToPlayhead; return true;
            case "trim-end": command = EditorCommand.TrimEndToPlayhead; return true;
            case "delete": command = EditorCommand.DeleteSelection; return true;
            case "ripple-delete": command = EditorCommand.RippleDeleteSelection; return true;
            case "toggle-enabled": command = EditorCommand.ToggleClipEnabled; return true;
            case "mark-in": command = EditorCommand.MarkIn; return true;
            case "mark-out": command = EditorCommand.MarkOut; return true;
            case "mark-clip": command = EditorCommand.MarkClip; return true;
            case "clear-in": command = EditorCommand.ClearInMark; return true;
            case "clear-out": command = EditorCommand.ClearOutMark; return true;
            case "clear-marks": command = EditorCommand.ClearMarks; return true;
            case "go-to-in": command = EditorCommand.GoToInMark; return true;
            case "go-to-out": command = EditorCommand.GoToOutMark; return true;
            case "export-range": command = EditorCommand.Export; return true;
            case "link": command = EditorCommand.LinkSelection; return true;
            case "unlink": command = EditorCommand.UnlinkSelection; return true;
            case "restore-audio": command = EditorCommand.RestoreLinkedAudio; return true;
            default: command = default; return false;
        }
    }

    public static bool IsInside(object? source, DependencyObject ancestor)
    {
        for (var d = source as DependencyObject; d is not null; d = VisualTreeHelper.GetParent(d))
            if (ReferenceEquals(d, ancestor)) return true;
        return false;
    }

    public static T? FindAncestor<T>(object? source) where T : DependencyObject
    {
        for (var d = source as DependencyObject; d is not null; d = VisualTreeHelper.GetParent(d))
            if (d is T match) return match;
        return null;
    }

    public static void ReadModifiers(out bool ctrl, out bool shift)
    {
        ctrl = KeyIsDown(VirtualKey.Control) || KeyIsDown(VirtualKey.LeftControl) || KeyIsDown(VirtualKey.RightControl);
        shift = KeyIsDown(VirtualKey.Shift) || KeyIsDown(VirtualKey.LeftShift) || KeyIsDown(VirtualKey.RightShift);
    }

    public static bool KeyIsDown(VirtualKey key)
        => InputKeyboardSource.GetKeyStateForCurrentThread(key).HasFlag(CoreVirtualKeyStates.Down);
}
