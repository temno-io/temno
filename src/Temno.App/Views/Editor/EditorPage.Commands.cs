using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Temno.App.Controls;
using Temno.App.Controls.Dialogs;
using Temno.App.Controls.Editor;
using Temno.App.Services;
using Temno.Core.Editing;
using Temno.Core.Models;
using Temno.Core.Project;
using Temno.Core.Session;
using Temno.Core.Updates;
using Windows.System;

namespace Temno.App.Views.Editor;

public sealed partial class EditorPage
{
    private void TitleBar_CommandRequested(object? sender, EditorCommand command) => ExecuteEditorCommand(command);
    private void TimelineHeaderBar_CommandRequested(object? sender, EditorCommand command) => ExecuteEditorCommand(command);
    private void TimelineHeaderBar_EditModesChanged(object? sender, EventArgs e) => Timeline.SyncEditModeUi();

    /// <summary>Flushes any active Inspector, Preview transform, or surface edits before a mutation.</summary>
    private void FlushAllPendingEdits()
    {
        Inspector.EndPendingEdit();
        Preview.EndPendingTransformDrag(commit: true);
        foreach (var surface in _surfaces) surface.FlushPendingEdits();
    }

    /// <summary>
    /// Single unified command router shared by menus, toolbar buttons, timeline context menus,
    /// and keyboard shortcuts. Always flushes pending edits before mutating the session.
    /// </summary>
    private void ExecuteEditorCommand(EditorCommand command)
    {
        switch (command)
        {
            case EditorCommand.Home or EditorCommand.CloseProject: _ = CloseProjectAsync(); break;
            case EditorCommand.NewProject: _ = NewProjectAsync(); break;
            case EditorCommand.NewFolder: FlushAllPendingEdits(); MediaRail.CreateNewFolder(); break;
            case EditorCommand.OpenProject: _ = OpenProjectAsync(); break;
            case EditorCommand.Save: FlushAllPendingEdits(); SaveProject(); break;
            case EditorCommand.SaveAs: FlushAllPendingEdits(); _ = SaveAsAsync(); break;
            case EditorCommand.ImportMedia: FlushAllPendingEdits(); _ = MediaRail.ImportMediaAsync(); break;
            case EditorCommand.Export: FlushAllPendingEdits(); _ = ShowExportDialogAsync(initialStillFrame: false); break;
            case EditorCommand.ExportFrame: FlushAllPendingEdits(); _ = ShowExportDialogAsync(initialStillFrame: true); break;
            case EditorCommand.Share: _ = EditorDialogs.ShowShareUnavailableAsync(XamlRoot); break;
            case EditorCommand.RevealProject: if (AppSession.Current.Session?.PackagePath is { Length: > 0 } p) AppSession.RevealInExplorer(p); break;
            case EditorCommand.Settings: _ = OpenSettingsAsync(); break;
            case EditorCommand.Quit: App.MainAppWindow?.Close(); break;
            case EditorCommand.Account: _ = AccountDialog.ShowAsync(XamlRoot); break;
            case EditorCommand.InstallUpdate: _ = AppUpdateService.Current.PromptInstallAsync(XamlRoot); break;

            case EditorCommand.Undo: RunHistoryCommand(undo: true); break;
            case EditorCommand.Redo: RunHistoryCommand(undo: false); break;
            case EditorCommand.SelectForwardTrack:
                StatusText.Text = Timeline.TrySelectForwardFromCurrentSelection(TimelineControl.SelectForwardScope.Track) ? "Select forward · track" : "Select a clip first";
                break;
            case EditorCommand.SelectForwardAll:
                StatusText.Text = Timeline.TrySelectForwardFromCurrentSelection(TimelineControl.SelectForwardScope.AllTracks) ? "Select forward · all tracks" : "Select a clip first";
                break;
            case EditorCommand.SplitAtPlayhead: FlushAllPendingEdits(); if (Timeline.TrySplitAtPlayhead()) RefreshAfterEdit(); break;
            case EditorCommand.NextMarker: JumpAdjacentMarker(forward: true); break;
            case EditorCommand.PreviousMarker: JumpAdjacentMarker(forward: false); break;
            case EditorCommand.MarkClip: FlushAllPendingEdits(); MarkClipSelection(); break;
            case EditorCommand.AddMarker or EditorCommand.SplitAtShotCuts or EditorCommand.MarkIn or EditorCommand.MarkOut
                or EditorCommand.ClearInMark or EditorCommand.ClearOutMark or EditorCommand.ClearMarks
                or EditorCommand.GoToInMark or EditorCommand.GoToOutMark:
                RunMarkerOrMarkCommand(command); break;
            case EditorCommand.TrimStartToPlayhead:
                FlushAllPendingEdits();
                if (Timeline.TryTrimStartToPlayhead()) RefreshAfterEdit();
                else StatusText.Text = "Trim Start: select a clip and place the playhead inside it";
                break;
            case EditorCommand.TrimEndToPlayhead:
                FlushAllPendingEdits();
                if (Timeline.TryTrimEndToPlayhead()) RefreshAfterEdit();
                else StatusText.Text = "Trim End: select a clip and place the playhead inside it";
                break;
            case EditorCommand.DeleteSelection: FlushAllPendingEdits(); if (Timeline.TryDeleteSelection()) RefreshAfterEdit(); break;
            case EditorCommand.RippleDeleteSelection: FlushAllPendingEdits(); RunRippleDeleteSelection(); break;
            case EditorCommand.ToggleClipEnabled:
                FlushAllPendingEdits();
                StatusText.Text = Timeline.TryToggleSelectionEnabled(out var enabled) ? (enabled ? "Clip enabled" : "Clip disabled") : "Enable / Disable Clip: select a clip first";
                break;
            case EditorCommand.LinkSelection: FlushAllPendingEdits(); if (Timeline.TryLinkSelection()) RefreshAfterEdit(); break;
            case EditorCommand.UnlinkSelection: FlushAllPendingEdits(); if (Timeline.TryUnlinkSelection()) RefreshAfterEdit(); break;
            case EditorCommand.RestoreLinkedAudio: FlushAllPendingEdits(); if (Timeline.TryRestoreLinkedAudioSelection()) RefreshAfterEdit(); break;
            case EditorCommand.AddVideoTrack: FlushAllPendingEdits(); Timeline.TryAddTrack(ClipType.video); break;
            case EditorCommand.AddAudioTrack: FlushAllPendingEdits(); Timeline.TryAddTrack(ClipType.audio); break;
            case EditorCommand.AddTextAtPlayhead: FlushAllPendingEdits(); AddTextAtPlayhead(); break;
            case EditorCommand.AddAdjustmentLayer: FlushAllPendingEdits(); Timeline.AddAdjustmentLayerAtPlayhead(); break;
            case EditorCommand.AddDefaultTransition: FlushAllPendingEdits(); Timeline.TryAddDefaultTransition(out var added); StatusText.Text = added; break;

            case EditorCommand.ToolSelect: SetToolMode(EditorToolMode.Select); break;
            case EditorCommand.ToolTrim: SetToolMode(EditorToolMode.Trim); break;
            case EditorCommand.ToolBlade: SetToolMode(EditorToolMode.Blade); break;

            case EditorCommand.ToggleMediaPanel: ToggleShellPanel(EditorShellPanel.Media); break;
            case EditorCommand.ToggleInspectorPanel: ToggleShellPanel(EditorShellPanel.Inspector); break;
            case EditorCommand.ToggleAgentPanel: ToggleShellPanel(EditorShellPanel.Agent); break;
            case EditorCommand.ShowHiddenPanels:
                if (_layout.IsMaximized) _layout.RestoreLayoutFromMaximize();
                _layout.ShowPanel(EditorShellPanel.Media, true);
                _layout.ShowPanel(EditorShellPanel.Inspector, true);
                _layout.ShowPanel(EditorShellPanel.Agent, true);
                StatusText.Text = "Media, Inspector, and Tools shown";
                break;
            case EditorCommand.MaximizeFocusedPanel: _layout.ToggleMaximizeFocused(); break;
            case EditorCommand.RestoreLayout: _layout.RestoreDefaultLayout(); break;
            case EditorCommand.LayoutDefault: _layout.ApplyLayoutPreset(EditorLayoutPreset.Default); break;
            case EditorCommand.LayoutMedia: _layout.ApplyLayoutPreset(EditorLayoutPreset.Media); break;
            case EditorCommand.LayoutVertical: _layout.ApplyLayoutPreset(EditorLayoutPreset.Vertical); break;
            case EditorCommand.LayoutPreview: _layout.ApplyLayoutPreset(EditorLayoutPreset.Preview); break;
            case EditorCommand.ZoomIn: Timeline.ZoomIn(); break;
            case EditorCommand.ZoomOut: Timeline.ZoomOut(); break;
            case EditorCommand.FitTimeline: Timeline.FitToWindow(); SyncZoomSliderFromTimeline(); break;
            case EditorCommand.ToggleFullScreen: ToggleFullScreen(); break;

            case EditorCommand.Tutorial: _ = EditorDialogs.ShowTutorialAsync(XamlRoot); break;
            case EditorCommand.Shortcuts: _ = EditorDialogs.ShowShortcutsAsync(XamlRoot); break;
            case EditorCommand.McpInstructions: _ = EditorDialogs.ShowMcpInstructionsAsync(XamlRoot); break;
            case EditorCommand.CheckUpdates: _ = EditorDialogs.CheckForUpdatesAsync(XamlRoot); break;
            case EditorCommand.About: _ = EditorDialogs.ShowAboutAsync(XamlRoot); break;
            case EditorCommand.Feedback: _ = EditorDialogs.ShowFeedbackAsync(XamlRoot); break;
            default: _ = Controls.MediaPanel.MomentDetectionUi.TryExecuteTimelineCommandAsync(command, XamlRoot, DispatcherQueue, AppSession.Current.Session, Timeline.PlayheadFrame, FlushAllPendingEdits, TitleBar.SetMomentDetectionProgress, msg => StatusText.Text = msg, RefreshAfterEdit, (t, m) => EditorDialogs.ShowSimpleAsync(XamlRoot, t, m), Preview.TryGetActiveReferenceFrame(out var previewRef) ? previewRef : null); break;
        }
    }

    private void ToggleShellPanel(EditorShellPanel panel)
    {
        if (_layout.IsMaximized) _layout.RestoreLayoutFromMaximize();
        _layout.ShowPanel(panel, forceVisible: false);
    }

    private void RunHistoryCommand(bool undo)
    {
        var session = AppSession.Current.Session;
        if (session is null) return;
        FlushAllPendingEdits();
        if (undo) session.Undo(); else session.Redo();
        RefreshAfterEdit();
    }

    private void RunRippleDeleteSelection()
    {
        var prev = EditorEditContext.Current.RippleDelete;
        EditorEditContext.Current.RippleDelete = true;
        try
        {
            if (Timeline.TryDeleteSelection()) { RefreshAfterEdit(); StatusText.Text = "Ripple delete"; }
            else StatusText.Text = "Nothing selected to ripple-delete";
        }
        finally { EditorEditContext.Current.RippleDelete = prev; }
    }

    private void RunMarkerOrMarkCommand(EditorCommand command)
    {
        if (AppSession.Current.Session is not { } session) return;
        if (command is not (EditorCommand.GoToInMark or EditorCommand.GoToOutMark)) FlushAllPendingEdits();
        if (!EditorTimelineOperations.TryExecuteMarkerOrMarkCommand(command, session, Timeline.PlayheadFrame, out var mutated, out var seek, out var status)) return;
        if (mutated) RefreshAfterEdit();
        if (seek is int frame) { SeekPlayhead(frame); Timeline.EnsurePlayheadVisible(); }
        StatusText.Text = status;
    }

    private void JumpAdjacentMarker(bool forward)
    {
        if (AppSession.Current.Session is not { } session) return;
        if (MediaRail.TryJumpAdjacentMarker(forward, out var marker)) Timeline.EnsurePlayheadVisible();
        StatusText.Text = EditorTimelineOperations.FormatMarkerJumpStatus(session.ActiveTimeline, marker, forward);
    }

    private void SplitAllClipsAtFrame(int frame)
    {
        if (AppSession.Current.Session is not { } session) return;
        FlushAllPendingEdits();
        var (ok, status) = EditorTimelineOperations.SplitClipsAtMarkerFrame(session, frame);
        if (ok) { RefreshAfterEdit(); SeekPlayhead(frame); Timeline.EnsurePlayheadVisible(); }
        StatusText.Text = status;
    }

    private void MarkClipSelection()
    {
        if (AppSession.Current.Session is not { } session) return;
        if (!Timeline.TryMarkClipSelection()) { StatusText.Text = "Mark Clip: select a clip or place the playhead over one"; return; }
        RefreshAfterEdit();
        if (EditorTimelineOperations.FormatMarkedRangeStatus(session.ActiveTimeline) is { } msg) StatusText.Text = msg;
    }

    private void AddTextAtPlayhead()
    {
        if (AppSession.Current.Session is not { } session) return;
        var (ok, clipId, status) = EditorTimelineOperations.AddTextAtPlayhead(session, Timeline.PlayheadFrame);
        if (ok)
        {
            RefreshAfterEdit();
            if (clipId is not null) { Timeline.SetSelectedClip(clipId); Inspector.ShowSelection(Timeline.SelectedClipIds, clipId); }
        }
        StatusText.Text = status;
    }

    private void SetToolMode(EditorToolMode mode) { EditorEditContext.Current.ToolMode = mode; Timeline.Rebuild(); SyncTimelineToolbar(); }

    private void SyncTimelineToolbar()
    {
        TimelineHeaderBar.SyncToolAndModeState();
        TitleBar.SetToolMode(EditorEditContext.Current.ToolMode);
        Timeline.SyncEditModeUi();
    }

    private void ToggleFullScreen()
    {
        if (App.MainAppWindow?.AppWindow is not { } appWindow) return;
        var isFull = appWindow.Presenter is FullScreenPresenter;
        appWindow.SetPresenter(isFull ? AppWindowPresenterKind.Overlapped : AppWindowPresenterKind.FullScreen);
        StatusText.Text = isFull ? "Window restored" : "Full screen (Esc to exit)";
        _layout.ScheduleTimelineLayoutRefresh();
    }

    private async Task CloseProjectAsync()
    {
        if (!await ConfirmLeaveProjectAsync()) return;
        Controls.MediaPanel.MomentDetectionUi.CancelTimelineRun(); await Preview.EnsureProjectThumbnailAsync();
        AppSession.Current.Close(save: false);
        Frame?.Navigate(typeof(HomePage));
    }

    private async Task NewProjectAsync()
    {
        var request = await NewProjectDialog.ShowAsync(XamlRoot);
        if (request is null || !await ConfirmLeaveProjectAsync()) return;
        ReplaceProject(() => AppSession.Current.CreateNew(request.Name, request.Fps, request.Width, request.Height),
            "Created " + request.Name, "Could not create project");
    }

    private async Task OpenProjectAsync()
    {
        try
        {
            var folder = await EditorDialogs.PickOpenProjectFolderAsync();
            if (folder is null || !await ConfirmLeaveProjectAsync()) return;
            ReplaceProject(() => AppSession.Current.Open(folder.Path), "Opened " + folder.Name, "Open failed");
        }
        catch (Exception ex) { StatusText.Text = "Open failed: " + ex.Message; }
    }

    private async Task SaveAsAsync()
    {
        if (AppSession.Current.Session is not { } session) return;
        try
        {
            var choice = await EditorDialogs.PromptSaveAsAsync(RootGrid.XamlRoot, _vm.ProjectName);
            if (choice is null) return;
            var newDir = AppSession.AllocateUniquePackagePath(choice.Value.FolderPath, choice.Value.Name);
            session.Save(newDir);
            ProjectRegistry.Register(newDir);
            BindSession();
            StatusText.Text = "Saved as " + Path.GetFileName(newDir);
        }
        catch (Exception ex) { StatusText.Text = "Save As failed: " + ex.Message; }
    }

    private Task ShowExportDialogAsync(bool initialStillFrame) => _exports.ShowExportDialogAsync(
        XamlRoot, DispatcherQueue, AppSession.Current.Session, _vm.ProjectName, Timeline.PlayheadFrame,
        MediaRail.ReviewExternalMediaAsync, MediaRail.RelinkMediaAsync, initialStillFrame);

    private void Timeline_ContextActionRequested(object? sender, string action)
    {
        if (AppSession.Current.Session is not { } session) return;
        if (EditorKeyboardHelper.TryMapTimelineContextAction(action, out var command)) { ExecuteEditorCommand(command); return; }
        if (action == "properties") { _layout.OpenInspectorPanel(); return; }
        if (action == "reveal-source")
        {
            var clip = session.ActiveTimeline.Tracks.SelectMany(t => t.Clips).FirstOrDefault(c => c.Id == Timeline.SelectedClipId);
            var item = clip is null ? null : MediaRail.WorkspaceMediaItems.FirstOrDefault(i => i.Id == clip.MediaRef);
            if (item?.SourcePath is { Length: > 0 } path && File.Exists(path)) AppSession.RevealInExplorer(path);
            else StatusText.Text = "This clip has no source file on disk to reveal.";
        }
    }

    private async void TimelineTab_ActionRequested(object? sender, TimelineTabActionEventArgs e)
    {
        if (AppSession.Current.Session is not { } session) return;
        FlushAllPendingEdits();
        var (bindNeeded, refreshNeeded, status) = await EditorTimelineOperations.ApplyTimelineTabActionAsync(
            session, e, name => EditorDialogs.PromptRenameTimelineAsync(XamlRoot, name), name => EditorDialogs.ConfirmDeleteTimelineAsync(XamlRoot, name));
        if (bindNeeded) BindSession();
        else if (refreshNeeded) RefreshAfterEdit();
        if (status is not null) StatusText.Text = status;
    }

    private void RootGrid_CharacterReceived(UIElement sender, CharacterReceivedRoutedEventArgs e)
    {
        if (EditorKeyboardHelper.IsTypingSurface(e.OriginalSource, TimelineHeaderBar.IsZoomSliderSource)) return;
        if (e.Character is '`' or '~')
        {
            ExecuteEditorCommand(EditorCommand.MaximizeFocusedPanel);
            e.Handled = true;
            RootGrid.Focus(FocusState.Programmatic);
        }
    }

    private void RootGrid_PreviewKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (Preview.IsTransformDragActive)
        {
            if (e.Key == VirtualKey.Escape && Preview.TryHandleEscape()) { e.Handled = true; return; }
            if (e.Key is VirtualKey.Menu or VirtualKey.LeftMenu or VirtualKey.RightMenu) { e.Handled = true; return; }
        }
        if (TitleBar.HandleMenuKey(e)) return;
        if (TryRouteHistoryKey(e) || TryHandleZoomShortcut(e) || (e.Key == VirtualKey.Space && TryHandleTransportSpace(e)))
        {
            e.Handled = true;
            return;
        }
        if (e.Key is not (VirtualKey.Left or VirtualKey.Right or VirtualKey.Home)
            || EditorKeyboardHelper.BlocksFrameJog(e.OriginalSource, TimelineHeaderBar.IsZoomSliderSource)) return;
        if (TryHandleFrameJog(e.Key)) e.Handled = true;
    }

    private void RootGrid_KeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (AppSession.Current.Session is null) return;
        EditorKeyboardHelper.ReadModifiers(out var ctrl, out var shift);
        if (EditorKeyboardHelper.IsTypingSurface(e.OriginalSource, TimelineHeaderBar.IsZoomSliderSource))
        {
            if (ctrl && EditorKeyboardHelper.TryMapProjectAccelerator(e.Key, shift, out var acc)) { ExecuteEditorCommand(acc); e.Handled = true; }
            return;
        }
        if (e.Handled) return;

        var transportFocus = _layout.FocusedPanel is EditorShellPanel.Timeline or EditorShellPanel.Preview;
        var timelineFocus = _layout.FocusedPanel == EditorShellPanel.Timeline;
        var programMonitorFocus = _layout.FocusedPanel == EditorShellPanel.Preview && Preview.IsTimelineMonitor;
        var mediaFocus = _layout.FocusedPanel == EditorShellPanel.Media && MediaRail.IsMediaTabActive;
        var alt = EditorKeyboardHelper.KeyIsDown(VirtualKey.Menu);
        if (timelineFocus && !Preview.IsTimelineMonitor) Preview.ActivateTimelineTab();

        if (mediaFocus && TryHandleMediaKey(e.Key, ctrl, shift, alt)) { e.Handled = true; return; }
        if (EditorKeyboardHelper.TryMapGlobalEditorKey(e.Key, ctrl, shift, timelineFocus, out var cmd, programMonitorFocus))
        {
            ExecuteEditorCommand(cmd);
            e.Handled = true;
            return;
        }

        switch (e.Key)
        {
            case VirtualKey.J when !ctrl && transportFocus: Preview.Step(-1); e.Handled = true; break;
            case VirtualKey.L when !ctrl && transportFocus: Preview.Step(1); e.Handled = true; break;
            case VirtualKey.K when !ctrl && transportFocus: if (Preview.IsPlaying) Preview.TogglePlay(); e.Handled = true; break;
            case VirtualKey.Application when timelineFocus: if (Timeline.TryShowSelectedTransitionMenu()) e.Handled = true; break;
            case VirtualKey.Escape: e.Handled = TryHandleEscape(timelineFocus); break;
            case VirtualKey.Z or VirtualKey.Y when ctrl:
                RunHistory(EditorUndoRouting.Route(EditorKeySurface.None, false, (char)e.Key, ctrl, shift));
                e.Handled = true; break;
        }
    }

    private bool TryHandleMediaKey(VirtualKey key, bool ctrl, bool shift, bool alt) => key switch
    {
        VirtualKey.F2 => MediaRail.TryStartMediaInlineRename(),
        VirtualKey.A when ctrl && !shift => SelectAllMedia(),
        VirtualKey.Back when !ctrl => MediaRail.TryNavigateMediaUp(),
        VirtualKey.Up when alt && !ctrl => MediaRail.TryNavigateMediaUp(),
        VirtualKey.Delete when !ctrl => MediaRail.TryDeleteSelectedMediaOrFolder(),
        _ => false,
    };

    private bool SelectAllMedia() { MediaRail.SelectAllVisibleMedia(); return true; }

    private bool TryHandleEscape(bool timelineFocus)
    {
        if (Preview.TryHandleEscape()) return true;
        if (_layout.IsMaximized) { _layout.RestoreLayoutFromMaximize(); return true; }
        if (App.MainAppWindow?.AppWindow?.Presenter is FullScreenPresenter)
        {
            App.MainAppWindow.AppWindow.SetPresenter(AppWindowPresenterKind.Overlapped);
            _layout.ScheduleTimelineLayoutRefresh();
            return true;
        }
        return timelineFocus && Timeline.TryClearTransitionSelection();
    }

    private bool TryHandleTransportSpace(KeyRoutedEventArgs e)
    {
        if (AppSession.Current.Session is null
            || EditorKeyboardHelper.IsTypingSurface(e.OriginalSource, TimelineHeaderBar.IsZoomSliderSource)
            || EditorKeyboardHelper.FindAncestor<MenuFlyoutItem>(e.OriginalSource) is not null) return false;
        if (_layout.FocusedPanel is not (EditorShellPanel.Timeline or EditorShellPanel.Preview)
            && !EditorKeyboardHelper.IsInside(e.OriginalSource, PreviewPanel)
            && !EditorKeyboardHelper.IsInside(e.OriginalSource, TimelinePanel)) return false;

        var now = System.Diagnostics.Stopwatch.GetTimestamp();
        if ((e.KeyStatus.WasKeyDown || e.KeyStatus.RepeatCount > 1) && now - _transportSpaceStamp < System.Diagnostics.Stopwatch.Frequency / 3) return true;
        _transportSpaceStamp = now;

        var switched = _layout.FocusedPanel == EditorShellPanel.Timeline && !Preview.IsTimelineMonitor;
        if (switched) Preview.ActivateTimelineTab();
        if (switched) Preview.PlayIfStopped(); else Preview.TogglePlay();
        return true;
    }

    private void TransportPanel_PointerReleased(object sender, PointerRoutedEventArgs e)
    {
        if (sender is not FrameworkElement { Tag: string tag } || !Enum.TryParse<EditorShellPanel>(tag, out var panel)) return;
        if (panel is not (EditorShellPanel.Preview or EditorShellPanel.Timeline)) return;
        if (EditorKeyboardHelper.IsTypingSurface(e.OriginalSource, TimelineHeaderBar.IsZoomSliderSource) && !TimelineHeaderBar.IsZoomSliderSource(e.OriginalSource)) return;
        if (XamlRoot is not null && VisualTreeHelper.GetOpenPopupsForXamlRoot(XamlRoot).Count > 0) return;
        _layout.SetFocusedPanel(panel);
        RestoreEditorKeyboardFocus();
    }

    private bool TryHandleZoomShortcut(KeyRoutedEventArgs e)
    {
        if (AppSession.Current.Session is null || EditorKeyboardHelper.IsTypingSurface(e.OriginalSource, TimelineHeaderBar.IsZoomSliderSource)) return false;
        EditorKeyboardHelper.ReadModifiers(out var ctrl, out _);
        if (!EditorKeyboardHelper.TryMapZoomCommand(e.Key, ctrl, out var command)) return false;
        ExecuteEditorCommand(command);
        return true;
    }

    private bool TryRouteHistoryKey(KeyRoutedEventArgs e)
    {
        if (e.Key is not (VirtualKey.Z or VirtualKey.Y) || AppSession.Current.Session is null) return false;
        var surface = EditorKeyboardHelper.ClassifyKeySurface(e.OriginalSource, TimelineHeaderBar.IsZoomSliderSource, out var dropDownOpen);
        EditorKeyboardHelper.ReadModifiers(out var ctrl, out var shift);
        return RunHistory(EditorUndoRouting.Route(surface, dropDownOpen, (char)e.Key, ctrl, shift));
    }

    private bool RunHistory(EditorHistoryCommand command)
    {
        if (AppSession.Current.Session is null || command == EditorHistoryCommand.None) return false;
        ExecuteEditorCommand(command == EditorHistoryCommand.Undo ? EditorCommand.Undo : EditorCommand.Redo);
        return true;
    }

    private bool TryHandleFrameJog(VirtualKey key)
    {
        if (AppSession.Current.Session is not { } session) return false;
        EditorKeyboardHelper.ReadModifiers(out var ctrl, out _);
        switch (key)
        {
            case VirtualKey.Left: Preview.Step(ctrl ? -session.ActiveTimeline.Fps : -1); return true;
            case VirtualKey.Right: Preview.Step(ctrl ? session.ActiveTimeline.Fps : 1); return true;
            case VirtualKey.Home: Preview.GoToStart(); return true;
            default: return false;
        }
    }

    private void RestoreEditorKeyboardFocus()
    {
        RootGrid.Focus(FocusState.Programmatic);
        DispatcherQueue.TryEnqueue(() =>
        {
            if (_layout.FocusedPanel is EditorShellPanel.Timeline or EditorShellPanel.Preview)
                RootGrid.Focus(FocusState.Programmatic);
        });
    }
}
