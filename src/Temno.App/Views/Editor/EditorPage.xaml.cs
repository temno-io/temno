using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Navigation;
using Temno.App.Controls;
using Temno.App.Controls.Dialogs;
using Temno.App.Controls.Editor;
using Temno.App.Controls.Export;
using Temno.App.Controls.MediaPanel;
using Temno.App.Controls.TimelineChrome;
using Temno.App.Services;
using Temno.App.ViewModels;
using Temno.Core.Captions;
using Temno.Core.Editing;
using Temno.Core.Models;
using Temno.Core.Session;
using Temno.Core.Ui;
using Windows.System;

namespace Temno.App.Views.Editor;

/// <summary>
/// Thin editor shell coordinator mediating between encapsulated left/top/bottom controls
/// (<see cref="IEditorPanelSurface"/>) and right-hand panels (Preview, Inspector, Timeline, Agent).
/// </summary>
public sealed partial class EditorPage : Page
{
    private readonly EditorShellViewModel _vm = new();
    private readonly ExportCoordinator _exports = new();
    private readonly EditorSearchIndexingCoordinator _searchIndexer;
    private readonly TimelineAudioLevelSampler _audioSampler;
    private readonly EditorShellLayoutController _layout;
    private readonly EditorSessionTimers _timers;
    private readonly IEditorPanelSurface[] _surfaces;
    private readonly KeyEventHandler _rootKeyDownHandler;
    private readonly KeyEventHandler _rootPreviewKeyDownHandler;
    private readonly PointerEventHandler _panelPointerPressedHandler;
    private readonly PointerEventHandler _transportPointerReleasedHandler;

    private ProjectSession? _boundSession;
    private ProjectSession? _signalSession;
    private int _renderedRevision = -1;
    private long _transportSpaceStamp;
    private bool _syncingPlayhead;
    private bool _suppressTimelineFocusOnSelectionChange;

    public EditorPage()
    {
        _rootKeyDownHandler = RootGrid_KeyDown;
        _rootPreviewKeyDownHandler = RootGrid_PreviewKeyDown;
        _panelPointerPressedHandler = Panel_PointerPressed;
        _transportPointerReleasedHandler = TransportPanel_PointerReleased;

        try { InitializeComponent(); }
        catch (Exception ex) { CrashLog.Write("EditorPage.InitializeComponent", ex); throw; }
        Inspector.MattePreviewChanged += (_, color) => Preview.PreviewMatte(color);

        _surfaces = [TitleBar, MediaRail, TimelineHeaderBar, AudioMeter];
        _layout = CreateLayoutController();
        _timers = new EditorSessionTimers(
            DispatcherQueue,
            () => Inspector.IsLiveEditActive || Preview.IsTransformDragActive || _surfaces.Any(s => s.IsLiveGestureActive),
            RunSessionRefresh,
            RunAutosave);
        _audioSampler = new TimelineAudioLevelSampler(
            () => AppSession.Current.Session is not null,
            frame => Preview.GetTimelineAudioLevels(frame));
        _searchIndexer = new EditorSearchIndexingCoordinator(
            () => AppSession.Current.Session,
            snapshot => MediaRail.SetBackgroundIndexingStatus(snapshot));

        MediaRail.ConfigureExternalMediaReview(
            EditorDialogs.ChooseExternalMediaAsync,
            EditorDialogs.ConfirmRedirectedExternalMediaAsync);

        _exports.StatusReported += Child_StatusReported;
        _exports.QueueStateChanged += (_, _) => TitleBar.RefreshExportQueueChrome();

        var menuKey = new KeyboardAccelerator { Key = VirtualKey.F10 };
        menuKey.Invoked += (_, args) => { TitleBar.OpenMenusForKeyboard(); args.Handled = true; };
        RootGrid.KeyboardAccelerators.Add(menuKey);

        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        _timers.ActivateRefresh();
        _layout.AttachSplitters();
        WireRightHandEvents(attach: true);
        if (App.MainAppWindow?.AppWindow is { } appWindow) appWindow.Changed += AppWindow_Changed;

        _exports.Attach(DispatcherQueue);
        _searchIndexer.Attach(DispatcherQueue);
        _layout.EnsureLoadedOnFirstLoad();
        RootGrid.Focus(FocusState.Programmatic);
        TimelineHeaderBar.ConfigureZoomSliderRange(Timeline.PixelsPerFrame, Timeline.MinPixelsPerFrame);
        SyncZoomSliderFromTimeline();
        SyncTimelineToolbar();
        _timers.StartAutosave();
        _layout.ScheduleLayoutPersist();
        _ = AppUpdateService.Current.CheckIfStaleAsync();
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        _exports.Detach();
        _searchIndexer.Detach();
        _layout.DetachSplitters();
        WireRightHandEvents(attach: false);
        if (App.MainAppWindow?.AppWindow is { } appWindow) appWindow.Changed -= AppWindow_Changed;

        _layout.PersistLayoutNow();
        _layout.DisposeTimers();
        _timers.StopRefresh();
        _timers.StopAutosave();
        AudioMeter.UpdateLevels(0, 0);
    }

    private void WireRightHandEvents(bool attach)
    {
        var panels = new[] { AgentPanel, MediaPanel, PreviewPanel, InspectorPanel, TimelinePanel };
        if (attach)
        {
            Timeline.TransitionPreviewing += Timeline_TransitionPreviewing;
            Timeline.TransitionPreviewEnded += Timeline_TransitionPreviewEnded;
            Timeline.ViewportWidthChanged += Timeline_ViewportWidthChanged;
            Preview.PlaybackStateChanged += Preview_PlaybackStateChanged;
            Preview.FindSimilarFramesRequested += Preview_FindSimilarFramesRequested;
            Preview.CaptionOverlayPositionChanged += Preview_CaptionOverlayPositionChanged;
            Preview.FrameCaptured += Preview_FrameCaptured;
            Preview.ClipTransformActivated += Preview_ClipTransformActivated;
            Preview.ClipTransformDragStarting += Preview_ClipTransformDragStarting;
            Preview.ClipTransformPreviewing += Preview_ClipTransformPreviewing;
            Preview.ClipTransformCommitted += Preview_ClipTransformCommitted;
            Preview.ClipTransformCanceled += Preview_ClipTransformCanceled;
            MediaRail.OpenSourceAtSecondsRequested += MediaRail_OpenSourceAtSecondsRequested;
            MediaRail.InsertSegmentAtPlayheadRequested += MediaRail_InsertSegmentAtPlayheadRequested;
            MediaRail.OpenSearchSettingsRequested += MediaRail_OpenSearchSettingsRequested;
            MediaRail.EditorCommandRequested += TitleBar_CommandRequested;
            MediaRail.SplitAtFrameRequested += MediaRail_SplitAtFrameRequested;
            Inspector.RelinkRequested += Inspector_RelinkRequested;
            Inspector.ShowOfflineInMediaRequested += Inspector_ShowOfflineInMediaRequested;
            Inspector.RevealClipInTimelineRequested += Panel_RevealClipInTimelineRequested;
            RootGrid.AddHandler(UIElement.PreviewKeyDownEvent, _rootPreviewKeyDownHandler, handledEventsToo: true);
            RootGrid.AddHandler(UIElement.KeyDownEvent, _rootKeyDownHandler, handledEventsToo: true);
            RootGrid.CharacterReceived += RootGrid_CharacterReceived;
            foreach (var p in panels) p.AddHandler(UIElement.PointerPressedEvent, _panelPointerPressedHandler, handledEventsToo: true);
            TimelinePanel.AddHandler(UIElement.PointerReleasedEvent, _transportPointerReleasedHandler, handledEventsToo: true);
            PreviewPanel.AddHandler(UIElement.PointerReleasedEvent, _transportPointerReleasedHandler, handledEventsToo: true);
            return;
        }
        Timeline.TransitionPreviewing -= Timeline_TransitionPreviewing;
        Timeline.TransitionPreviewEnded -= Timeline_TransitionPreviewEnded;
        Timeline.ViewportWidthChanged -= Timeline_ViewportWidthChanged;
        Preview.PlaybackStateChanged -= Preview_PlaybackStateChanged;
        Preview.FindSimilarFramesRequested -= Preview_FindSimilarFramesRequested;
        Preview.CaptionOverlayPositionChanged -= Preview_CaptionOverlayPositionChanged;
        Preview.FrameCaptured -= Preview_FrameCaptured;
        Preview.ClipTransformActivated -= Preview_ClipTransformActivated;
        Preview.ClipTransformDragStarting -= Preview_ClipTransformDragStarting;
        Preview.ClipTransformPreviewing -= Preview_ClipTransformPreviewing;
        Preview.ClipTransformCommitted -= Preview_ClipTransformCommitted;
        Preview.ClipTransformCanceled -= Preview_ClipTransformCanceled;
        MediaRail.OpenSourceAtSecondsRequested -= MediaRail_OpenSourceAtSecondsRequested;
        MediaRail.InsertSegmentAtPlayheadRequested -= MediaRail_InsertSegmentAtPlayheadRequested;
        MediaRail.OpenSearchSettingsRequested -= MediaRail_OpenSearchSettingsRequested;
        MediaRail.EditorCommandRequested -= TitleBar_CommandRequested;
        MediaRail.SplitAtFrameRequested -= MediaRail_SplitAtFrameRequested;
        Inspector.RelinkRequested -= Inspector_RelinkRequested;
        Inspector.ShowOfflineInMediaRequested -= Inspector_ShowOfflineInMediaRequested;
        Inspector.RevealClipInTimelineRequested -= Panel_RevealClipInTimelineRequested;
        RootGrid.RemoveHandler(UIElement.PreviewKeyDownEvent, _rootPreviewKeyDownHandler);
        RootGrid.RemoveHandler(UIElement.KeyDownEvent, _rootKeyDownHandler);
        RootGrid.CharacterReceived -= RootGrid_CharacterReceived;
        foreach (var p in panels) p.RemoveHandler(UIElement.PointerPressedEvent, _panelPointerPressedHandler);
        TimelinePanel.RemoveHandler(UIElement.PointerReleasedEvent, _transportPointerReleasedHandler);
        PreviewPanel.RemoveHandler(UIElement.PointerReleasedEvent, _transportPointerReleasedHandler);
    }

    protected override void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);
        if (AppSession.Current.Session is null) { Frame?.Navigate(typeof(HomePage)); return; }
        (App.MainAppWindow as MainWindow)?.ApplyWindowSizing(editor: true);
        AppSession.Current.SessionChanged += OnAppSessionChanged;
        BindSession();
        InstallEditorTitleBar();
    }

    protected override void OnNavigatedFrom(NavigationEventArgs e)
    {
        base.OnNavigatedFrom(e);
        _searchIndexer.Dispose();
        Preview.DisposeResources();
        AppSession.Current.SessionChanged -= OnAppSessionChanged;
        AttachSessionSignal(null);
        _timers.StopRefresh();
        _timers.ResetPendingSince();
        if (App.MainAppWindow is MainWindow main) main.UseHomeTitleBar();
    }

    private void OnAppSessionChanged(object? sender, EventArgs e) => DispatcherQueue.TryEnqueue(ApplyHubSession);

    private void ApplyHubSession()
    {
        var session = AppSession.Current.Session;
        MediaRail.SyncGenerationProject(session);
        if (session is null) { _boundSession = null; AttachSessionSignal(null); Frame?.Navigate(typeof(HomePage)); return; }
        if (!ReferenceEquals(_boundSession, session)) BindSession(resetPreview: true);
    }

    private void InstallEditorTitleBar()
    {
        if (App.MainAppWindow is not MainWindow main) return;
        main.UseEditorTitleBar(TitleBar.DragRegion, string.IsNullOrWhiteSpace(TitleBar.ProjectTitle) ? "Temno" : TitleBar.ProjectTitle);
    }

    private void SyncShellChromeMetadata(bool installTitleBar)
    {
        _vm.RefreshFromSession();
        TitleBar.UpdateProjectTitle(_vm.TitleBarLabel);
        StatusText.Text = _vm.StatusText;
        RefreshStatusPath();
        if (installTitleBar) InstallEditorTitleBar();
        else if (App.MainAppWindow is MainWindow main) main.SetEditorWindowTitle(_vm.TitleBarLabel);
        MediaRail.UpdateMediaItems(_vm.MediaItems);
    }

    private void BindSession(bool resetPreview = false)
    {
        var session = AppSession.Current.Session;
        if (session is null)
        {
            foreach (var surface in _surfaces) surface.BindSession(null);
            _boundSession = null;
            AttachSessionSignal(null);
            Frame?.Navigate(typeof(HomePage));
            return;
        }

        _boundSession = session;
        AttachSessionSignal(session);
        _renderedRevision = session.Revision;
        SyncShellChromeMetadata(installTitleBar: true);

        foreach (var surface in _surfaces) surface.BindSession(session);
        TimelineHeaderBar.SyncTimelineTabs(_vm.TimelineTabs, session.ProjectFile.Timelines.Count, force: true);

        _syncingPlayhead = true;
        try
        {
            Timeline.Bind(session);
            _layout.OnTimelineBoundFitHeight();
            Preview.Bind(session, resetMonitor: resetPreview);
            _searchIndexer.IsPlaying = Preview.IsPlaying;
            Timeline.IsPlaying = Preview.IsPlaying;
            Inspector.Bind(session);
            BroadcastPlayhead(Timeline.PlayheadFrame);
        }
        finally { _syncingPlayhead = false; }

        FinishSessionSync(applyVisibility: true, scrollActiveTab: true, focusTimeline: true);
        _searchIndexer.Schedule(session, resetFirst: true);
    }

    private void RefreshAfterEdit()
    {
        var session = AppSession.Current.Session;
        _renderedRevision = session?.Revision ?? -1;
        EditorSessionTimers.TraceRefresh();
        SyncShellChromeMetadata(installTitleBar: false);

        foreach (var surface in _surfaces) surface.RefreshFromSession();
        var tabsChanged = TimelineHeaderBar.SyncTimelineTabs(_vm.TimelineTabs, session?.ProjectFile.Timelines.Count ?? _vm.TimelineTabs.Count);

        _syncingPlayhead = true;
        try
        {
            Timeline.Rebuild();
            Preview.Bind(session, resetMonitor: false);
            Preview.SyncMediaSourceTabs();
            Inspector.Bind(session);
            BroadcastPlayhead(Timeline.PlayheadFrame);
        }
        finally { _syncingPlayhead = false; }

        FinishSessionSync(applyVisibility: false, scrollActiveTab: tabsChanged, focusTimeline: false);
        _searchIndexer.Schedule(session, resetFirst: false);
    }

    private void FinishSessionSync(bool applyVisibility, bool scrollActiveTab, bool focusTimeline)
    {
        ShowInspectorForTimelineSelection();
        SyncInspectorForMediaSelection();
        if (applyVisibility) _layout.ApplyPanelVisibility();
        SyncZoomSliderFromTimeline();
        SyncTimelineToolbar();
        TimelineHeaderBar.UpdateToolbarLayout();
        if (scrollActiveTab) TimelineHeaderBar.ScrollActiveTimelineTabIntoView();
        if (focusTimeline) _layout.SetFocusedPanel(EditorShellPanel.Timeline);
        RefreshAudioMeter(force: false);
    }

    // session mutation signal (signatures checked by SessionMutationSignalTests) ----

    private void AttachSessionSignal(ProjectSession? next)
    {
        if (ReferenceEquals(_signalSession, next)) return;
        if (_signalSession is not null) _signalSession.Changed -= Session_Changed;
        _signalSession = next;
        if (_signalSession is not null) { _timers.ActivateRefresh(); _signalSession.Changed += Session_Changed; }
    }

    private void RequestSessionRefresh()
    {
        try { DispatcherQueue?.TryEnqueue(_timers.ScheduleRefresh); }
        catch { /* page may be mid-unload */ }
    }

    private void Session_Changed(object? sender, EventArgs e)
    {
        RequestSessionRefresh();
    }

    private void RunSessionRefresh()
    {
        var session = AppSession.Current.Session;
        if (session is null || session.Revision == _renderedRevision) return;
        RefreshAfterEdit();
    }

    // ---- Cross-panel mediation ----

    private void Child_StatusReported(object? sender, string message) => StatusText.Text = message;
    private void TitleBar_AccountSessionChanged(object? sender, EventArgs e) => Agent.RefreshChatCapability();
    private void Panel_SessionMutated(object? sender, EventArgs e) => RefreshAfterEdit();
    private void Panel_OpenInspectorRequested(object? sender, EventArgs e) => _layout.OpenInspectorPanel();
    private void Panel_RevealClipInTimelineRequested(object? sender, MediaClipUsage usage) => RevealClipInTimeline(usage);
    private void Panel_SeekPlayheadRequested(object? sender, int frame) => SeekPlayhead(frame);
    private void MediaRail_MediaSelectionChanged(object? sender, EventArgs e) => SyncInspectorForMediaSelection();
    private void MediaRail_MediaFocusRequested(object? sender, EventArgs e) => _layout.SetFocusedPanel(EditorShellPanel.Media);
    private void MediaRail_ShowMediaPanelRequested(object? sender, EventArgs e) => _layout.ShowPanel(EditorShellPanel.Media, true);
    private async void Inspector_RelinkRequested(object? sender, string? focusMediaId) => await MediaRail.OpenRelinkOfflineMediaDialogAsync(focusMediaId);
    private void Timeline_EmptyImportRequested(object? sender, EventArgs e) => _ = MediaRail.ImportMediaAsync();
    private void Timeline_ScrubStarted(object? sender, EventArgs e) { Preview.ActivateTimelineTab(); Preview.BeginScrub(); }
    private void Timeline_ScrubEnded(object? sender, EventArgs e) => Preview.EndScrub();
    private void Timeline_TimelineEdited(object? sender, EventArgs e) { Preview.ActivateTimelineTab(); RefreshAfterEdit(); }
    private void Timeline_ViewportWidthChanged(object? sender, double _) => SyncZoomSliderFromTimeline();
    private void Preview_ClipTransformDragStarting(object? sender, EventArgs e) => Inspector.EndPendingEdit();
    private void Preview_ClipTransformPreviewing(object? sender, string clipId) { _timers.MarkLivePreview(); Inspector.RefreshLiveTransformReadout(clipId); }
    private void Preview_ClipTransformCommitted(object? sender, string clipId) { _timers.ClearLivePreview(); RefreshAfterEdit(); }
    private void Preview_ClipTransformCanceled(object? sender, string clipId) { _timers.ClearLivePreview(); RefreshAfterEdit(); }
    private void Preview_MaskEditorChanged(object? sender, MaskEditTarget? target) => Inspector.SetArmedMask(target);
    private void Inspector_MaskEditRequested(object? sender, MaskEditTarget? target) => Preview.ArmMaskEditor(target);
    private void Preview_CaptionOverlayPositionChanged(object? sender, CaptionOverlayPositionEventArgs e) => MediaRail.SetCaptionOverlayPosition(e.CenterX, e.CenterY);
    private void Agent_ToolsMutated(object? sender, EventArgs e) => RequestSessionRefresh();
    private void Agent_OpenSettingsRequested(object? sender, EventArgs e) => _ = OpenSettingsAsync("agent");
    private void Agent_OpenAccountRequested(object? sender, EventArgs e) => _ = AccountDialog.ShowAsync(XamlRoot);
    private void Agent_CloseRequested(object? sender, EventArgs e) => _layout.SetAgentVisible(false);
    private void Preview_PlaybackStateChanged(object? sender, EventArgs e) { _searchIndexer.IsPlaying = Preview.IsPlaying; Timeline.IsPlaying = Preview.IsPlaying; RefreshAudioMeter(force: true); }
    private void Preview_FindSimilarFramesRequested(object? sender, EventArgs e) => ExecuteEditorCommand(EditorCommand.FindSimilarFrames);
    private void MediaRail_OpenSearchSettingsRequested(object? sender, EventArgs e) => _ = OpenSettingsAsync("search");
    private void MediaRail_SplitAtFrameRequested(object? sender, int frame) => SplitAllClipsAtFrame(frame);
    private async void Preview_FrameCaptured(object? sender, string path) { if (!string.IsNullOrWhiteSpace(path) && File.Exists(path)) await MediaRail.ImportPathsAsync([path]); }
    private void Timeline_TransitionPreviewing(object? sender, int frame) { _timers.MarkLivePreview(); if (Preview.IsTimelineMonitor && !Preview.IsPlaying) Preview.ShowFrameWithoutSeeking(frame); }
    private void Timeline_TransitionPreviewEnded(object? sender, EventArgs e) { if (Preview.IsTimelineMonitor) Preview.InvalidateCurrentFrame(); }
    private void Inspector_ShowOfflineInMediaRequested(object? sender, EventArgs e) { _layout.ShowPanel(EditorShellPanel.Media, true); MediaRail.ShowOfflineMedia(); _layout.SetFocusedPanel(EditorShellPanel.Media); }

    private void MediaRail_CaptionPreviewChanged(object? sender, CaptionOverlayPreviewArgs? args)
    {
        if (args is null) Preview.HideCaptionOverlay();
        else Preview.ShowCaptionOverlay(args.Text, args.Style, args.Transform, args.Animation, args.CanvasWidth, args.CanvasHeight);
    }

    private void MediaRail_CaptionAgentRecipeRequested(object? sender, string prompt)
    {
        _layout.ShowPanel(EditorShellPanel.Agent, true);
        Agent.ShowChatTab();
        if (!Agent.IsChatConfigured) { Agent.FocusUnconfiguredChatCta(); StatusText.Text = "Chat needs an API key"; return; }
        Agent.PrefillChat(prompt);
        StatusText.Text = "Caption recipe staged in chat — review before sending";
    }

    private void MediaRail_ClearTimelineSelectionRequested(object? sender, EventArgs e)
    {
        if (Timeline.SelectedClipIds.Count == 0 && Timeline.SelectedTransition is null) return;
        _suppressTimelineFocusOnSelectionChange = true;
        try { Timeline.ClearSelection(); } finally { _suppressTimelineFocusOnSelectionChange = false; }
    }

    private void MediaRail_RestoreKeyboardFocusIfTypingRequested(object? sender, EventArgs e)
    {
        if (XamlRoot is not null && FocusManager.GetFocusedElement(XamlRoot) is DependencyObject focused
            && EditorKeyboardHelper.IsTypingSurface(focused, TimelineHeaderBar.IsZoomSliderSource))
            RestoreEditorKeyboardFocus();
    }

    private void MediaRail_OpenSourceTabRequested(object? sender, MediaEntryItem item) => OpenMediaInSource(item, seconds: null);
    private void MediaRail_OpenSourceAtSecondsRequested(object? sender, MediaSourceSeekRequest req) => OpenMediaInSource(req.Item, req.SourceSeconds);

    private void OpenMediaInSource(MediaEntryItem item, double? seconds)
    {
        var type = Enum.TryParse(item.Kind, ignoreCase: true, out ClipType parsed) ? parsed : (item.IsVisual ? ClipType.video : ClipType.audio);
        var frame = seconds is double s && type is not (ClipType.image or ClipType.text) ? Math.Max(0, CaptionImporter.FrameFromSeconds(Math.Max(0, s), CurrentFrameRate().FramesPerSecond)) : 0;
        Preview.OpenSourceTab(item.Id, item.Name, type, item.DurationSeconds, frame);
        _layout.SetFocusedPanel(EditorShellPanel.Preview);
        StatusText.Text = item.IsOffline ? $"Source \u00b7 {item.Name} (offline)"
            : seconds.HasValue ? $"Source \u00b7 {item.Name} @ {TimelineGeometry.FormatTimecodeFull(frame, CurrentFrameRate().Nominal, AppSession.Current.Session?.ActiveTimeline.UsesDropFrame == true)}"
            : $"Source \u00b7 {item.Name}";
    }

    private void MediaRail_InsertAtPlayheadRequested(object? sender, MediaEntryItem item) => InsertMediaAtPlayhead(item, null, null);
    private void MediaRail_InsertSegmentAtPlayheadRequested(object? sender, MediaSegmentInsertRequest req) => InsertMediaAtPlayhead(req.Item, req.StartSeconds, req.EndSeconds);

    private void InsertMediaAtPlayhead(MediaEntryItem item, double? startSec, double? endSec)
    {
        _vm.AgentVisible = false; _vm.InspectorVisible = true; _layout.ApplyPanelVisibility();
        var ok = startSec.HasValue && endSec.HasValue
            ? Timeline.InsertLibraryMediaSegmentAtPlayhead(item.Id, startSec.Value, endSec.Value)
            : Timeline.InsertLibraryMediaAtPlayhead(item.Id);
        if (!ok) { StatusText.Text = "Could not add this media to the timeline."; return; }
        Preview.ActivateTimelineTab(); _layout.SetFocusedPanel(EditorShellPanel.Timeline); RootGrid.Focus(FocusState.Programmatic);
        StatusText.Text = startSec.HasValue ? $"Added {item.Name} segment at playhead" : "Added " + item.Name + " at playhead";
    }

    private void MediaRail_OrganizeWithAgentRequested(object? sender, string prompt)
    {
        _layout.SetAgentVisible(true);
        Agent.StartNewChatWithDraft(prompt);
        _layout.SetFocusedPanel(EditorShellPanel.Agent);
        StatusText.Text = "Drafted organization prompt in Agent";
    }

    private void MediaRail_MediaCachesInvalidated(object? sender, IReadOnlyCollection<string> ids)
    {
        var set = ids as HashSet<string> ?? new HashSet<string>(ids, StringComparer.Ordinal);
        Timeline.InvalidateMediaCaches(set);
        Preview.InvalidateRelinkedMedia(set);
    }

    private void Inspector_ClipPreviewing(object? sender, EventArgs e)
    {
        _timers.MarkLivePreview();
        if (Timeline.SelectedTransition is not null) Timeline.RedrawTransitionBlocks();
        if (Preview.IsTimelineMonitor) Preview.InvalidateCurrentFrame();
    }

    private void BroadcastPlayhead(int frame)
    {
        Inspector.PlayheadFrame = frame;
        foreach (var surface in _surfaces) surface.SetPlayheadFrame(frame);
    }

    private void Timeline_PlayheadChanged(object? sender, int frame)
    {
        if (_syncingPlayhead) return;
        _syncingPlayhead = true;
        Preview.ActivateTimelineTab(frame);
        BroadcastPlayhead(frame);
        _syncingPlayhead = false;
        if (Preview.IsPlaying && Preview.IsTimelineMonitor) RefreshAudioMeter();
    }

    private void Preview_PlayheadChanged(object? sender, int frame)
    {
        if (_syncingPlayhead || !Preview.IsTimelineMonitor) return;
        _syncingPlayhead = true;
        Timeline.PlayheadFrame = frame;
        BroadcastPlayhead(frame);
        if (Preview.IsPlaying) Timeline.EnsurePlayheadVisible();
        _syncingPlayhead = false;
        if (Preview.IsPlaying) RefreshAudioMeter();
    }

    private void SeekPlayhead(int frame)
    {
        _syncingPlayhead = true;
        try { Timeline.PlayheadFrame = frame; Preview.ActivateTimelineTab(frame); BroadcastPlayhead(frame); }
        finally { _syncingPlayhead = false; }
    }

    private void Timeline_SelectionChanged(object? sender, string? clipId)
    {
        if (clipId is not null || Timeline.SelectedTransition is not null) { MediaRail.ClearMediaSelectionForTimeline(); Preview.ActivateTimelineTab(); }
        ShowInspectorForTimelineSelection();
        if (Preview.ArmedTransformClipId is { } armedId && (Timeline.SelectedTransition is not null || !Timeline.SelectedClipIds.Contains(armedId)))
            Preview.DisarmTransformOverlay();
        if (!_suppressTimelineFocusOnSelectionChange) { _layout.SetFocusedPanel(EditorShellPanel.Timeline); RestoreEditorKeyboardFocus(); }
    }

    private void Preview_ClipTransformActivated(object? sender, string clipId)
    {
        if (AppSession.Current.Session is not { } session || string.IsNullOrWhiteSpace(clipId)) return;
        Inspector.EndPendingEdit();
        var expanded = LinkGroup.Expand(session.ActiveTimeline, [clipId]);
        var alreadySelected = Timeline.SelectedTransition is null && Timeline.SelectedClipIds.SetEquals(expanded)
            && string.Equals(Timeline.SelectedClipId, clipId, StringComparison.Ordinal);

        _suppressTimelineFocusOnSelectionChange = true;
        try { Timeline.SetSelectedClips(expanded, focusedClipId: clipId); if (alreadySelected) ShowInspectorForTimelineSelection(); }
        finally { _suppressTimelineFocusOnSelectionChange = false; }
        _layout.SetFocusedPanel(EditorShellPanel.Preview);
    }

    private void Timeline_ZoomChanged(object? sender, double ppf)
    {
        if (TimelineHeaderBar.IsApplyingSliderZoom) TimelineHeaderBar.RefreshZoomReadout(Timeline.ViewportWidth, ppf, CurrentFrameRate());
        else SyncZoomSliderFromTimeline();
    }

    private void TimelineHeaderBar_ZoomPixelsPerFrameRequested(object? sender, double targetPpf)
    {
        Timeline.PixelsPerFrame = targetPpf;
        TimelineHeaderBar.RefreshZoomReadout(Timeline.ViewportWidth, Timeline.PixelsPerFrame, CurrentFrameRate());
    }

    private void TimelineHeaderBar_ZoomSliderInteractionEnded(object? sender, EventArgs e)
    {
        if (XamlRoot is not null && VisualTreeHelper.GetOpenPopupsForXamlRoot(XamlRoot).Count > 0) return;
        _layout.SetFocusedPanel(EditorShellPanel.Timeline);
        RestoreEditorKeyboardFocus();
    }

    private void SyncZoomSliderFromTimeline()
        => TimelineHeaderBar.SyncZoomFromTimeline(Timeline.PixelsPerFrame, Timeline.MinPixelsPerFrame, Timeline.ViewportWidth, CurrentFrameRate());

    private static FrameRate CurrentFrameRate() => AppSession.Current.Session?.ActiveTimeline.Rate ?? new FrameRate(30);
    private void RefreshAudioMeter(bool force = false) => AudioMeter.Sample(_audioSampler, Timeline.PlayheadFrame, Preview.IsPlaying, force);

    private void ShowInspectorForTimelineSelection()
    {
        if (Timeline.SelectedTransition is { } block) Inspector.ShowTransition(block, Timeline.SelectedTransitionExpandLinks);
        else Inspector.ShowSelection(Timeline.SelectedClipIds, Timeline.SelectedClipId);
        SyncAgentInspectorBanner();
    }

    private void SyncInspectorForMediaSelection()
    {
        if (Timeline.SelectedTransition is not null || Timeline.SelectedClipIds.Count > 0) { SyncAgentInspectorBanner(); return; }
        var item = MediaRail.SelectedMediaIds.Count == 1 ? _vm.MediaItems.FirstOrDefault(m => m.Id == MediaRail.SelectedMediaIds.First()) : null;
        Inspector.ShowMediaAsset(item);
        SyncAgentInspectorBanner();
    }

    private void SyncAgentInspectorBanner()
    {
        if (Agent is null) return;
        var (title, subtitle, isWarning) = EditorAgentBannerResolver.Resolve(
            AppSession.Current.Session, _vm.AgentVisible, Timeline.SelectedTransition,
            Timeline.SelectedClipIds, Timeline.SelectedClipId, MediaRail.SelectedMediaIds, _vm.MediaItems);
        Agent.SetInspectorContext(title, subtitle, isWarning: isWarning);
    }

    private void RevealClipInTimeline(MediaClipUsage usage)
    {
        if (AppSession.Current.Session is not { } session) return;
        if (!string.Equals(session.ProjectFile.ActiveTimelineId, usage.TimelineId, StringComparison.Ordinal))
        {
            TimelineCommands.SetActiveTimeline(session, usage.TimelineId);
            RefreshAfterEdit();
        }
        Timeline.SetSelectedClip(usage.ClipId);
        SeekPlayhead(usage.StartFrame);
        ShowInspectorForTimelineSelection();
        _layout.SetFocusedPanel(EditorShellPanel.Timeline);
        StatusText.Text = $"Revealed clip at frame {usage.StartFrame}";
    }

    // ---- Save, Autosave & Project Lifecycle ----

    private void RefreshStatusPath()
    {
        if (PathText is null) return;
        PathText.Text = string.IsNullOrEmpty(_vm.ProjectName) ? "" : $"{_vm.ProjectName} · {(_vm.IsDirty ? "Unsaved changes" : "Saved")}";
        ToolTipService.SetToolTip(PathText, string.IsNullOrEmpty(_vm.ProjectPath) ? null : _vm.ProjectPath);
    }

    public async Task<bool> ConfirmLeaveProjectAsync()
    {
        if (AppSession.Current.Session is not { } session) return true;
        var action = await UnsavedChangesPrompt.AskAsync(XamlRoot, _vm.ProjectName, session.IsDirty);
        if (action == UnsavedChangesAction.Cancel) return false;
        return action != UnsavedChangesAction.Save || TrySaveSession(session, "Saved", showErrorDialog: true);
    }

    public void ReportSaveFailure(string message)
    {
        StatusText.Text = "Save failed: " + message;
        _ = EditorDialogs.ShowSimpleAsync(XamlRoot, "Save failed", message);
    }

    private void SaveProject() { if (AppSession.Current.Session is { } s) TrySaveSession(s, "Saved", showErrorDialog: true); }

    private void RunAutosave()
    {
        var session = AppSession.Current.Session;
        if (session is null || !session.IsDirty || session.PackagePath is null) return;
        TrySaveSession(session, "Autosaved", showErrorDialog: false);
    }

    private bool TrySaveSession(ProjectSession session, string okStatus, bool showErrorDialog)
    {
        try
        {
            session.Save();
            _vm.RefreshFromSession();
            TitleBar.UpdateProjectTitle(_vm.TitleBarLabel);
            RefreshStatusPath();
            if (App.MainAppWindow is MainWindow main) main.SetEditorWindowTitle(_vm.TitleBarLabel);
            StatusText.Text = okStatus;
            return true;
        }
        catch (Exception ex)
        {
            if (showErrorDialog) ReportSaveFailure(ex.Message);
            else StatusText.Text = "Autosave failed: " + ex.Message;
            return false;
        }
    }

    private void ReplaceProject(Func<ProjectSession> open, string okStatus, string failPrefix)
    {
        AppSession.Current.Close(save: false);
        try { open(); BindSession(resetPreview: true); InstallEditorTitleBar(); StatusText.Text = okStatus; }
        catch (Exception ex) { StatusText.Text = failPrefix + ": " + ex.Message; Frame?.Navigate(typeof(HomePage)); }
    }

    private async Task OpenSettingsAsync(string? tab = null)
    {
        var saved = await SettingsDialog.ShowAsync(XamlRoot, tab);
        _searchIndexer.Schedule(AppSession.Current.Session, resetFirst: true);
        if (!saved) return;
        Agent.RefreshChatCapability();
        _ = AppUpdateService.Current.CheckAsync(force: true);
    }
}
