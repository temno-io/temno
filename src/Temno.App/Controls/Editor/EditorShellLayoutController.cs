using Microsoft.UI.Dispatching;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Temno.App.Services;
using Temno.App.Theme;
using Temno.App.ViewModels;
using Temno.Core.Session;
using Temno.Core.Ui;

namespace Temno.App.Controls.Editor;

public enum EditorShellPanel
{
    Agent,
    Media,
    Preview,
    Inspector,
    Timeline,
}

public sealed record EditorLayoutHost(
    DispatcherQueue DispatcherQueue,
    EditorShellViewModel Vm,
    Grid RootGrid,
    Grid WorkspaceGrid,
    Grid MainStack,
    Grid UpperGrid,
    ColumnDefinition MainStackCol,
    ColumnDefinition SidePreviewSplitterCol,
    ColumnDefinition SidePreviewCol,
    ColumnDefinition MediaCol,
    ColumnDefinition MediaSplitterCol,
    ColumnDefinition PreviewCol,
    ColumnDefinition InspectorSplitterCol,
    ColumnDefinition InspectorCol,
    RowDefinition UpperRow,
    RowDefinition TimelineSplitterRow,
    RowDefinition TimelineRow,
    Border AgentPanel,
    Border MediaPanel,
    Border PreviewPanel,
    Border InspectorPanel,
    Border TimelinePanel,
    GridResizeThumb AgentSplitter,
    GridResizeThumb MediaSplitter,
    GridResizeThumb InspectorSplitter,
    GridResizeThumb TimelineSplitter,
    GridResizeThumb SidePreviewSplitter,
    Func<double> GetPreviewActualWidth,
    Func<double> GetTimelineLanesHeight,
    Action RebuildTimeline,
    Action SyncZoom,
    Action<bool, bool, bool> SetTitleBarPanelVisibility,
    Action SyncAgentInspectorBanner,
    Action<string> ReportStatus);

/// <summary>
/// Owns editor panel layout, splitter tracking, responsive sizing, Vertical preview reparenting,
/// panel focus rings, maximize/restore snapshots, and layout preference persistence.
/// </summary>
public sealed class EditorShellLayoutController
{
    private sealed record SavedMaximizeSnapshot(
        bool AgentVisible, bool MediaVisible, bool InspectorVisible,
        double AgentWidth, double MediaWidth, double InspectorWidth,
        double TimelineHeight, bool VerticalTopology);

    private const double MinMediaColumnWidth = 300;
    private const double MinInspectorColumnWidth = 280;
    private const double TimelineChromeHeight = 40 + 14;

    private readonly EditorLayoutHost _h;
    private DispatcherQueueTimer? _saveTimer;
    private DispatcherQueueTimer? _refreshTimer;
    private double _agentWidth = EditorLayoutPreferences.DefaultAgentWidth;
    private double _mediaWidth = EditorLayoutPreferences.DefaultMediaWidth;
    private double _inspectorWidth = 300;
    private double _timelineHeight = EditorLayoutPreferences.DefaultTimelineHeight;
    private bool _layoutLoaded;
    private bool _responsiveFitActive;
    private bool _rightDockShowsAgent;
    private bool _timelineHeightAuto = true;
    private bool _timelineFitPending;
    private bool _verticalTopology;
    private bool _previewOnSide;
    private EditorLayoutPreset _activePreset = EditorLayoutPreset.Default;
    private SavedMaximizeSnapshot? _savedMaximize;

    public EditorShellLayoutController(EditorLayoutHost host) => _h = host;

    public EditorShellPanel FocusedPanel { get; private set; } = EditorShellPanel.Timeline;
    public bool IsMaximized => _savedMaximize is not null;

    public void AttachSplitters()
    {
        _h.AgentSplitter.TargetColumn = _h.InspectorCol;
        _h.MediaSplitter.TargetColumn = _h.MediaCol;
        _h.InspectorSplitter.TargetColumn = _h.InspectorCol;
        _h.TimelineSplitter.TargetRow = _h.TimelineRow;
        _h.SidePreviewSplitter.TargetColumn = _h.SidePreviewCol;
        _h.AgentSplitter.ResizeCompleted += Splitter_ResizeCompleted;
        _h.MediaSplitter.ResizeCompleted += Splitter_ResizeCompleted;
        _h.InspectorSplitter.ResizeCompleted += Splitter_ResizeCompleted;
        _h.TimelineSplitter.ResizeCompleted += Splitter_ResizeCompleted;
        _h.SidePreviewSplitter.ResizeCompleted += Splitter_ResizeCompleted;
    }

    public void DetachSplitters()
    {
        _h.AgentSplitter.ResizeCompleted -= Splitter_ResizeCompleted;
        _h.MediaSplitter.ResizeCompleted -= Splitter_ResizeCompleted;
        _h.InspectorSplitter.ResizeCompleted -= Splitter_ResizeCompleted;
        _h.TimelineSplitter.ResizeCompleted -= Splitter_ResizeCompleted;
        _h.SidePreviewSplitter.ResizeCompleted -= Splitter_ResizeCompleted;
    }

    public void DisposeTimers()
    {
        if (_saveTimer is not null)
        {
            _saveTimer.Stop();
            _saveTimer.Tick -= SaveTimer_Tick;
            _saveTimer = null;
        }
        if (_refreshTimer is not null)
        {
            _refreshTimer.Stop();
            _refreshTimer.Tick -= RefreshTimer_Tick;
            _refreshTimer = null;
        }
    }

    public void EnsureLoadedOnFirstLoad()
    {
        _h.SetTitleBarPanelVisibility(_h.Vm.MediaVisible, _h.Vm.InspectorVisible, _h.Vm.AgentVisible);
        if (_layoutLoaded) return;
        LoadAndApplyPersistedLayout();
        _layoutLoaded = true;
        _h.DispatcherQueue.TryEnqueue(DispatcherQueuePriority.Low, () =>
        {
            if (_h.RootGrid.ActualWidth > 0 && _h.RootGrid.ActualHeight > 0)
                ApplyResponsiveShell(_h.RootGrid.ActualWidth, _h.RootGrid.ActualHeight);
        });
    }

    public void OnTimelineBoundFitHeight()
    {
        _timelineFitPending = true;
        if (_layoutLoaded && _h.RootGrid.ActualHeight > 0)
        {
            _timelineFitPending = false;
            FitTimelineHeightToTracks(_h.RootGrid.ActualHeight);
        }
    }

    public void OnUpperGridSizeChanged() => FitVerticalPanels();

    public void OnAppWindowChanged(AppWindowChangedEventArgs args)
    {
        if (args.DidSizeChange || args.DidPresenterChange)
            ScheduleTimelineLayoutRefresh();
    }

    public void OnRootGridSizeChanged(SizeChangedEventArgs e)
    {
        if (Math.Abs(e.NewSize.Width - e.PreviousSize.Width) < 0.5
            && Math.Abs(e.NewSize.Height - e.PreviousSize.Height) < 0.5)
            return;
        ApplyResponsiveShell(e.NewSize.Width, e.NewSize.Height);
        _h.SyncZoom();
        ScheduleTimelineLayoutRefresh();
    }

    public void SetAgentVisible(bool visible)
    {
        if (IsMaximized) RestoreLayoutFromMaximize();
        _h.Vm.AgentVisible = visible;
        ApplyPanelVisibility();
        ScheduleLayoutPersist();
    }

    public void ApplyPanelVisibility()
    {
        CaptureLiveDividerSizes();

        _h.AgentPanel.Visibility = _h.Vm.AgentVisible ? Visibility.Visible : Visibility.Collapsed;
        _h.AgentSplitter.Visibility = _h.Vm.AgentVisible ? Visibility.Visible : Visibility.Collapsed;
        _h.MediaPanel.Visibility = _h.Vm.MediaVisible ? Visibility.Visible : Visibility.Collapsed;
        _h.MediaSplitter.Visibility = _h.Vm.MediaVisible ? Visibility.Visible : Visibility.Collapsed;
        _h.InspectorPanel.Visibility = !_h.Vm.AgentVisible && _h.Vm.InspectorVisible ? Visibility.Visible : Visibility.Collapsed;
        _h.InspectorSplitter.Visibility = _h.Vm.InspectorVisible ? Visibility.Visible : Visibility.Collapsed;

        if (!IsMaximized)
        {
            _h.PreviewPanel.Visibility = Visibility.Visible;
            _h.TimelinePanel.Visibility = Visibility.Visible;
            _h.TimelineSplitter.Visibility = Visibility.Visible;
            _h.UpperGrid.Visibility = Visibility.Visible;
            _h.MainStack.Visibility = Visibility.Visible;
            _h.WorkspaceGrid.Visibility = Visibility.Visible;
        }

        if (!_h.Vm.MediaVisible)
        {
            _h.MediaCol.Width = new GridLength(0);
            _h.MediaSplitterCol.Width = new GridLength(0);
        }
        else
        {
            if (!_h.MediaCol.Width.IsAbsolute || _h.MediaCol.Width.Value < 10)
                _h.MediaCol.Width = new GridLength(_mediaWidth);
            _h.MediaSplitterCol.Width = new GridLength(5);
        }

        ApplyRightDock();
        FitVerticalPanels();

        if (!IsMaximized && (!_verticalTopology || !_previewOnSide) && !_h.PreviewCol.Width.IsStar)
            _h.PreviewCol.Width = new GridLength(1, GridUnitType.Star);
        if (!IsMaximized && _h.TimelineRow.Height.IsAbsolute && _h.TimelineRow.Height.Value < 40)
            _h.TimelineRow.Height = new GridLength(_timelineHeight > 40 ? _timelineHeight : EditorLayoutPreferences.DefaultTimelineHeight);

        _h.SetTitleBarPanelVisibility(_h.Vm.MediaVisible, _h.Vm.InspectorVisible, _h.Vm.AgentVisible);
        UpdateFocusRings();
        _h.SyncAgentInspectorBanner();
    }

    public void ShowPanel(EditorShellPanel panel, bool forceVisible)
    {
        switch (panel)
        {
            case EditorShellPanel.Media:
                _h.Vm.MediaVisible = forceVisible || !_h.Vm.MediaVisible;
                if (_h.Vm.MediaVisible && _h.MediaCol.Width.Value < 10)
                    _h.MediaCol.Width = new GridLength(_mediaWidth > 10 ? _mediaWidth : EditorLayoutPreferences.DefaultMediaWidth);
                break;
            case EditorShellPanel.Inspector:
                if (_h.Vm.AgentVisible) { _h.Vm.AgentVisible = false; _h.Vm.InspectorVisible = true; }
                else _h.Vm.InspectorVisible = forceVisible || !_h.Vm.InspectorVisible;
                if (_h.Vm.InspectorVisible && _h.InspectorCol.Width.Value < 10)
                    _h.InspectorCol.Width = new GridLength(_inspectorWidth > 10 ? _inspectorWidth : 300);
                break;
            case EditorShellPanel.Agent:
                _h.Vm.AgentVisible = forceVisible || !_h.Vm.AgentVisible;
                break;
        }
        if (!_verticalTopology) EnsurePreviewInUpperGrid();
        ApplyPanelVisibility();
        ScheduleLayoutPersist();
        var status = panel switch
        {
            EditorShellPanel.Media => _h.Vm.MediaVisible ? "Media panel shown" : "Media panel hidden",
            EditorShellPanel.Inspector => _h.Vm.InspectorVisible ? "Inspector shown" : "Inspector hidden",
            EditorShellPanel.Agent => _h.Vm.AgentVisible ? "Agent panel shown" : "Agent panel hidden",
            _ => null,
        };
        if (status is not null) _h.ReportStatus(status);
    }

    public void OpenInspectorPanel()
    {
        if (IsMaximized) RestoreLayoutFromMaximize();
        ShowPanel(EditorShellPanel.Inspector, forceVisible: true);
        SetFocusedPanel(EditorShellPanel.Inspector);
    }

    public void SetFocusedPanel(EditorShellPanel panel)
    {
        FocusedPanel = panel;
        UpdateFocusRings();
        _h.ReportStatus($"Focus · {panel}" + (IsMaximized ? " (maximized)" : ""));
    }

    public void ToggleMaximizeFocused()
    {
        if (IsMaximized) { RestoreLayoutFromMaximize(); return; }
        CaptureLiveDividerSizes();
        _savedMaximize = new SavedMaximizeSnapshot(
            _h.Vm.AgentVisible, _h.Vm.MediaVisible, _h.Vm.InspectorVisible,
            _agentWidth, _mediaWidth, _inspectorWidth,
            _timelineHeight > 40 ? _timelineHeight : EditorLayoutPreferences.DefaultTimelineHeight,
            _verticalTopology);

        SetAgentShell(false);
        SetUpperPanels(media: false, preview: false, inspector: false);
        SetTimelineShell(false);
        _h.WorkspaceGrid.Visibility = Visibility.Visible;
        _h.MainStack.Visibility = Visibility.Visible;

        switch (FocusedPanel)
        {
            case EditorShellPanel.Agent:
                EnsurePreviewInUpperGrid();
                _h.UpperGrid.Visibility = Visibility.Visible;
                _h.UpperRow.MinHeight = 0;
                SetUpperPanels(false, false, false);
                _h.MediaCol.Width = new GridLength(0);
                _h.PreviewCol.Width = new GridLength(0);
                _h.UpperRow.Height = new GridLength(1, GridUnitType.Star);
                SetAgentShell(true, star: true);
                break;
            case EditorShellPanel.Media:
                EnsurePreviewInUpperGrid();
                _h.UpperGrid.Visibility = Visibility.Visible;
                _h.UpperRow.MinHeight = 0;
                SetUpperPanels(true, false, false);
                _h.MediaCol.Width = new GridLength(1, GridUnitType.Star);
                _h.PreviewCol.Width = new GridLength(0);
                _h.InspectorCol.Width = new GridLength(0);
                _h.UpperRow.Height = new GridLength(1, GridUnitType.Star);
                break;
            case EditorShellPanel.Inspector:
                EnsurePreviewInUpperGrid();
                _h.UpperGrid.Visibility = Visibility.Visible;
                _h.UpperRow.MinHeight = 0;
                SetUpperPanels(false, false, true);
                _h.MediaCol.Width = new GridLength(0);
                _h.PreviewCol.Width = new GridLength(0);
                _h.InspectorCol.Width = new GridLength(1, GridUnitType.Star);
                _h.UpperRow.Height = new GridLength(1, GridUnitType.Star);
                break;
            case EditorShellPanel.Preview:
                EnsurePreviewInUpperGrid();
                _h.UpperGrid.Visibility = Visibility.Visible;
                _h.UpperRow.MinHeight = 0;
                SetUpperPanels(false, true, false);
                _h.MediaCol.Width = new GridLength(0);
                _h.PreviewCol.Width = new GridLength(1, GridUnitType.Star);
                _h.InspectorCol.Width = new GridLength(0);
                _h.UpperRow.Height = new GridLength(1, GridUnitType.Star);
                break;
            case EditorShellPanel.Timeline:
                _h.UpperGrid.Visibility = Visibility.Collapsed;
                _h.UpperRow.MinHeight = 0;
                _h.UpperRow.Height = new GridLength(0);
                _h.TimelineSplitterRow.Height = new GridLength(0);
                _h.TimelineSplitter.Visibility = Visibility.Collapsed;
                _h.TimelinePanel.Visibility = Visibility.Visible;
                _h.TimelineRow.MinHeight = 0;
                _h.TimelineRow.MaxHeight = double.PositiveInfinity;
                _h.TimelineRow.Height = new GridLength(1, GridUnitType.Star);
                break;
        }

        _h.SetTitleBarPanelVisibility(_h.Vm.MediaVisible, _h.Vm.InspectorVisible, _h.Vm.AgentVisible);
        UpdateFocusRings();
        _h.ReportStatus($"Maximized · {FocusedPanel} (Esc or ` to restore)");
        if (FocusedPanel == EditorShellPanel.Timeline) ScheduleTimelineLayoutRefresh();
    }

    public void RestoreLayoutFromMaximize()
    {
        if (_savedMaximize is not { } saved) return;
        _savedMaximize = null;

        _agentWidth = saved.AgentWidth > 10 ? saved.AgentWidth : EditorLayoutPreferences.DefaultAgentWidth;
        _mediaWidth = saved.MediaWidth > 10 ? saved.MediaWidth : EditorLayoutPreferences.DefaultMediaWidth;
        _inspectorWidth = saved.InspectorWidth > 10 ? saved.InspectorWidth : 300;
        _timelineHeight = saved.TimelineHeight > 40 ? saved.TimelineHeight : EditorLayoutPreferences.DefaultTimelineHeight;

        _h.Vm.AgentVisible = saved.AgentVisible;
        _h.Vm.MediaVisible = saved.MediaVisible;
        _h.Vm.InspectorVisible = saved.InspectorVisible;
        if (!_h.Vm.MediaVisible && !_h.Vm.InspectorVisible && !_h.Vm.AgentVisible)
        {
            _h.Vm.MediaVisible = true;
            _h.Vm.InspectorVisible = true;
        }

        _h.UpperGrid.Visibility = Visibility.Visible;
        _h.WorkspaceGrid.Visibility = Visibility.Visible;
        _h.MainStack.Visibility = Visibility.Visible;
        _h.TimelinePanel.Visibility = Visibility.Visible;
        _h.TimelineSplitter.Visibility = Visibility.Visible;
        _h.TimelineRow.MinHeight = EditorLayoutPreferences.MinTimelineHeight;
        _h.TimelineRow.MaxHeight = Theme.Layout.TimelineMaxHeight;
        _h.UpperRow.MinHeight = 80;
        _h.UpperRow.Height = new GridLength(1, GridUnitType.Star);
        _h.TimelineSplitterRow.Height = new GridLength(5);

        EnsurePreviewInUpperGrid();
        ApplyPanelVisibility();

        _h.MediaCol.Width = _h.Vm.MediaVisible ? new GridLength(_mediaWidth) : new GridLength(0);
        _h.InspectorCol.Width = _h.Vm.InspectorVisible ? new GridLength(_inspectorWidth) : new GridLength(0);
        _h.PreviewCol.Width = new GridLength(1, GridUnitType.Star);
        _h.TimelineRow.Height = new GridLength(_timelineHeight);
        ApplyVerticalTopology(saved.VerticalTopology);
        ApplyRightDock();
        _h.ReportStatus("Layout restored");
        ScheduleTimelineLayoutRefresh();
    }

    public void ApplyLayoutPreset(EditorLayoutPreset preset)
    {
        if (IsMaximized) RestoreLayoutFromMaximize();
        var seed = EditorLayoutPreferences.ForPreset(preset);
        _activePreset = preset;
        _timelineHeightAuto = preset == EditorLayoutPreset.Default;
        _agentWidth = seed.AgentWidth;
        _mediaWidth = seed.MediaWidth;
        _inspectorWidth = seed.InspectorWidth;
        _timelineHeight = seed.TimelineHeight;
        _h.Vm.AgentVisible = seed.AgentVisible;
        _h.Vm.MediaVisible = seed.MediaVisible;
        _h.Vm.InspectorVisible = seed.InspectorVisible;

        ApplyVerticalTopology(preset == EditorLayoutPreset.Vertical);
        _h.MediaCol.Width = seed.MediaVisible ? new GridLength(seed.MediaWidth) : new GridLength(0);
        _h.InspectorCol.Width = seed.InspectorVisible ? new GridLength(seed.InspectorWidth) : new GridLength(0);
        _h.TimelineRow.Height = new GridLength(seed.TimelineHeight);
        ApplyPanelVisibility();
        PersistLayoutNow();
        _h.ReportStatus($"Layout · {preset}");
        if (_timelineHeightAuto)
            _h.DispatcherQueue.TryEnqueue(() => ApplyResponsiveShell(_h.RootGrid.ActualWidth, _h.RootGrid.ActualHeight));
    }

    public void RestoreDefaultLayout()
    {
        if (IsMaximized) RestoreLayoutFromMaximize();
        ApplyLayoutPreset(EditorLayoutPreset.Default);
        _h.Vm.MediaVisible = true;
        _h.Vm.InspectorVisible = true;
        EnsurePreviewInUpperGrid();
        _h.MediaCol.Width = new GridLength(_mediaWidth > 10 ? _mediaWidth : EditorLayoutPreferences.DefaultMediaWidth);
        _h.InspectorCol.Width = new GridLength(_inspectorWidth > 10 ? _inspectorWidth : 300);
        ApplyPanelVisibility();
        ScheduleLayoutPersist();
        _h.ReportStatus("Layout restored · Default");
    }

    public void ScheduleTimelineLayoutRefresh()
    {
        _refreshTimer ??= _h.DispatcherQueue.CreateTimer();
        _refreshTimer.Interval = TimeSpan.FromMilliseconds(50);
        _refreshTimer.IsRepeating = false;
        _refreshTimer.Tick -= RefreshTimer_Tick;
        _refreshTimer.Tick += RefreshTimer_Tick;
        _refreshTimer.Start();
    }

    public void ScheduleLayoutPersist()
    {
        if (IsMaximized) return;
        _saveTimer ??= _h.DispatcherQueue.CreateTimer();
        _saveTimer.Interval = TimeSpan.FromMilliseconds(400);
        _saveTimer.IsRepeating = false;
        _saveTimer.Tick -= SaveTimer_Tick;
        _saveTimer.Tick += SaveTimer_Tick;
        _saveTimer.Start();
    }

    public void PersistLayoutNow()
    {
        if (!IsMaximized) CaptureLiveDividerSizes();
        var s = _savedMaximize;
        var agentVis = s?.AgentVisible ?? _h.Vm.AgentVisible;
        var mediaVis = s?.MediaVisible ?? _h.Vm.MediaVisible;
        var inspVis = s?.InspectorVisible ?? _h.Vm.InspectorVisible;
        var agentW = s?.AgentWidth ?? _agentWidth;
        var mediaW = s?.MediaWidth ?? _mediaWidth;
        var inspW = s?.InspectorWidth ?? _inspectorWidth;
        var tlH = s?.TimelineHeight ?? _timelineHeight;

        var prefs = EditorLayoutPreferences.MergeLiveSizes(
            new EditorLayoutPreferences
            {
                Preset = EditorLayoutPreferences.ToWire(_activePreset),
                AgentWidth = agentW, MediaWidth = mediaW, InspectorWidth = inspW, TimelineHeight = tlH,
                AgentVisible = agentVis, MediaVisible = mediaVis, InspectorVisible = inspVis,
                TimelineHeightAuto = _timelineHeightAuto,
            },
            agentW, mediaW, inspW, tlH, agentVis, mediaVis, inspVis);
        try { EditorLayoutStore.Save(prefs); }
        catch { /* ignore disk errors */ }
    }

    private void Splitter_ResizeCompleted(object? sender, EventArgs e)
    {
        _responsiveFitActive = false;
        if (ReferenceEquals(sender, _h.TimelineSplitter)) _timelineHeightAuto = false;
        CaptureLiveDividerSizes();
        ScheduleLayoutPersist();
    }

    private void RefreshTimer_Tick(DispatcherQueueTimer sender, object args)
    {
        try { _h.RebuildTimeline(); _h.SyncZoom(); }
        catch { /* control may be mid-unload */ }
    }

    private void SaveTimer_Tick(DispatcherQueueTimer sender, object args) => PersistLayoutNow();

    private void ApplyResponsiveShell(double width, double height)
    {
        if (!_layoutLoaded || IsMaximized) return;
        FitSideColumnsToWidth(width);
        if ((_timelineFitPending || _timelineHeightAuto) && height > 0)
        {
            _timelineFitPending = false;
            FitTimelineHeightToTracks(height);
        }
    }

    private void FitSideColumnsToWidth(double width)
    {
        if (IsMaximized || _verticalTopology || _previewOnSide) return;
        var available = width - _h.RootGrid.Padding.Left - _h.RootGrid.Padding.Right;
        var (media, inspector, fitted) = ResponsiveShell.FitSideColumns(
            available,
            _h.Vm.MediaVisible ? _mediaWidth : 0,
            _h.Vm.AgentVisible ? _agentWidth : _h.Vm.InspectorVisible ? _inspectorWidth : 0,
            MinMediaColumnWidth, MinInspectorColumnWidth,
            PreviewPictureBudget.MinimumColumnWidth(_h.RootGrid.ActualHeight));
        _responsiveFitActive = fitted;
        if (_h.Vm.MediaVisible && _h.MediaCol.Width.IsAbsolute && Math.Abs(_h.MediaCol.Width.Value - media) > 0.5)
            _h.MediaCol.Width = new GridLength(media);
        if ((_h.Vm.AgentVisible || _h.Vm.InspectorVisible) && _h.InspectorCol.Width.IsAbsolute && Math.Abs(_h.InspectorCol.Width.Value - inspector) > 0.5)
            _h.InspectorCol.Width = new GridLength(inspector);
    }

    private void FitTimelineHeightToTracks(double windowHeight)
    {
        if (!_timelineHeightAuto || IsMaximized || _verticalTopology) return;
        var target = PreviewPictureBudget.TimelineHeight(windowHeight, _h.GetPreviewActualWidth(),
            _h.GetTimelineLanesHeight(), TimelineChromeHeight, EditorLayoutPreferences.DefaultTimelineHeight,
            EditorLayoutPreferences.MinTimelineHeight);
        if (_h.TimelineRow.Height.IsAbsolute && Math.Abs(_h.TimelineRow.Height.Value - target) < 1) return;
        _h.TimelineRow.Height = new GridLength(target);
        _timelineHeight = target;
        ScheduleLayoutPersist();
    }

    private void CaptureLiveDividerSizes()
    {
        if (IsMaximized) return;
        if (!_responsiveFitActive)
        {
            if (_h.MediaCol.Width.IsAbsolute && _h.MediaCol.Width.Value >= EditorLayoutPreferences.CollapsedEpsilon)
                _mediaWidth = _h.MediaCol.Width.Value;
            if (_h.InspectorCol.Width.IsAbsolute && _h.InspectorCol.Width.Value >= EditorLayoutPreferences.CollapsedEpsilon)
            {
                if (_rightDockShowsAgent) _agentWidth = _h.InspectorCol.Width.Value;
                else _inspectorWidth = _h.InspectorCol.Width.Value;
            }
        }
        if (_h.TimelineRow.Height.IsAbsolute && _h.TimelineRow.Height.Value >= EditorLayoutPreferences.MinTimelineHeight * 0.5)
            _timelineHeight = _h.TimelineRow.Height.Value;
    }

    private void UpdateFocusRings()
    {
        void Style(Border border, EditorShellPanel panel)
        {
            var focused = panel == FocusedPanel;
            border.BorderBrush = focused ? AppTheme.Accent.TimecodeBrush : AppTheme.Border.SubtleBrush;
            border.BorderThickness = new Thickness(1);
            border.Opacity = 1.0;
        }
        Style(_h.AgentPanel, EditorShellPanel.Agent);
        Style(_h.MediaPanel, EditorShellPanel.Media);
        Style(_h.PreviewPanel, EditorShellPanel.Preview);
        Style(_h.InspectorPanel, EditorShellPanel.Inspector);
        Style(_h.TimelinePanel, EditorShellPanel.Timeline);
    }

    private void ApplyRightDock(bool star = false)
    {
        _rightDockShowsAgent = _h.Vm.AgentVisible;
        var visible = _h.Vm.AgentVisible || _h.Vm.InspectorVisible;
        _h.AgentPanel.Visibility = _h.Vm.AgentVisible ? Visibility.Visible : Visibility.Collapsed;
        _h.InspectorPanel.Visibility = !_h.Vm.AgentVisible && _h.Vm.InspectorVisible ? Visibility.Visible : Visibility.Collapsed;
        _h.AgentSplitter.Visibility = _h.Vm.AgentVisible && !star ? Visibility.Visible : Visibility.Collapsed;
        _h.InspectorSplitter.Visibility = !_h.Vm.AgentVisible && _h.Vm.InspectorVisible && !star ? Visibility.Visible : Visibility.Collapsed;
        _h.InspectorSplitterCol.Width = new GridLength(visible && !star ? 5 : 0);
        _h.InspectorCol.Width = !visible ? new GridLength(0) : star ? new GridLength(1, GridUnitType.Star)
            : new GridLength(_h.Vm.AgentVisible ? _agentWidth : _inspectorWidth);
    }

    private void SetAgentShell(bool visible, bool star = false) { _h.Vm.AgentVisible = visible; ApplyRightDock(star); }

    private void SetUpperPanels(bool media, bool preview, bool inspector)
    {
        _h.Vm.MediaVisible = media;
        _h.Vm.InspectorVisible = inspector;
        _h.MediaPanel.Visibility = media ? Visibility.Visible : Visibility.Collapsed;
        _h.MediaSplitter.Visibility = media && preview ? Visibility.Visible : Visibility.Collapsed;
        _h.MediaSplitterCol.Width = media && preview ? new GridLength(5) : new GridLength(0);
        _h.PreviewPanel.Visibility = preview ? Visibility.Visible : Visibility.Collapsed;
        _h.InspectorPanel.Visibility = inspector ? Visibility.Visible : Visibility.Collapsed;
        _h.InspectorSplitter.Visibility = inspector && preview ? Visibility.Visible : Visibility.Collapsed;
        _h.InspectorSplitterCol.Width = inspector && preview ? new GridLength(5) : new GridLength(0);
        if (!media) _h.MediaCol.Width = new GridLength(0);
        if (!inspector) _h.InspectorCol.Width = new GridLength(0);
        if (!preview && !_previewOnSide) _h.PreviewCol.Width = new GridLength(0);
    }

    private void SetTimelineShell(bool visible)
    {
        _h.TimelinePanel.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
        _h.TimelineSplitter.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
        _h.TimelineSplitterRow.Height = visible ? new GridLength(5) : new GridLength(0);
        if (!visible)
        {
            _h.TimelineRow.Height = new GridLength(0);
            _h.TimelineRow.MinHeight = 0;
        }
        else
        {
            _h.TimelineRow.MinHeight = EditorLayoutPreferences.MinTimelineHeight;
            _h.TimelineRow.MaxHeight = Theme.Layout.TimelineMaxHeight;
            _h.TimelineRow.Height = new GridLength(_timelineHeight > 40 ? _timelineHeight : EditorLayoutPreferences.DefaultTimelineHeight);
            _h.UpperRow.MinHeight = 80;
            _h.UpperRow.Height = new GridLength(1, GridUnitType.Star);
        }
    }

    private void ApplyVerticalTopology(bool vertical)
    {
        _verticalTopology = vertical;
        if (vertical) EnsurePreviewOnSide();
        else EnsurePreviewInUpperGrid();
    }

    private void FitVerticalPanels()
    {
        if (!_verticalTopology || !_previewOnSide || IsMaximized) return;
        var dockVisible = _h.Vm.AgentVisible || _h.Vm.InspectorVisible;
        var dockWidth = dockVisible ? Math.Max(Theme.Layout.InspectorDefault, _h.Vm.AgentVisible ? _agentWidth : _inspectorWidth) : 0;
        _h.MainStackCol.MinWidth = (_h.Vm.MediaVisible ? MinMediaColumnWidth : 0) + dockWidth + (_h.Vm.MediaVisible && dockVisible ? Theme.Layout.PanelGap : 0);
        _h.MediaCol.Width = new GridLength(_h.Vm.MediaVisible ? 1 : 0, _h.Vm.MediaVisible ? GridUnitType.Star : GridUnitType.Pixel);
        _h.MediaSplitterCol.Width = new GridLength(0);
        _h.MediaSplitter.Visibility = Visibility.Collapsed;
        _h.InspectorCol.Width = new GridLength(dockWidth);
    }

    private void EnsurePreviewOnSide()
    {
        if (_previewOnSide && _h.PreviewPanel.Parent == _h.WorkspaceGrid) return;
        if (_h.PreviewPanel.Parent is Panel parent) parent.Children.Remove(_h.PreviewPanel);
        _h.WorkspaceGrid.Children.Add(_h.PreviewPanel);
        Grid.SetColumn(_h.PreviewPanel, 2);
        Grid.SetRow(_h.PreviewPanel, 0);
        Grid.SetRowSpan(_h.PreviewPanel, 1);
        _h.PreviewPanel.Margin = AppTheme.Padding.LeftXxs;
        _h.PreviewPanel.Visibility = Visibility.Visible;
        _h.SidePreviewSplitterCol.Width = new GridLength(5);
        _h.SidePreviewCol.Width = new GridLength(1, GridUnitType.Star);
        _h.SidePreviewSplitter.Visibility = Visibility.Visible;
        _h.MainStackCol.Width = new GridLength(1, GridUnitType.Star);
        _h.PreviewCol.Width = new GridLength(0);
        _h.MediaSplitterCol.Width = new GridLength(0);
        _h.InspectorSplitterCol.Width = new GridLength(5);
        if (_h.Vm.MediaVisible) _h.MediaCol.Width = new GridLength(1, GridUnitType.Star);
        if (_h.Vm.InspectorVisible) _h.InspectorCol.Width = new GridLength(_inspectorWidth > 0 ? _inspectorWidth : EditorLayoutPreferences.DefaultInspectorWidth);
        _previewOnSide = true;
    }

    private void EnsurePreviewInUpperGrid()
    {
        if (_h.PreviewPanel.Parent != _h.UpperGrid)
        {
            if (_h.PreviewPanel.Parent is Panel parent) parent.Children.Remove(_h.PreviewPanel);
            _h.UpperGrid.Children.Add(_h.PreviewPanel);
        }
        Grid.SetColumn(_h.PreviewPanel, 2);
        Grid.SetRow(_h.PreviewPanel, 0);
        Grid.SetRowSpan(_h.PreviewPanel, 1);
        _h.PreviewPanel.Margin = AppTheme.Padding.HXxsBottomXxs;
        _h.PreviewPanel.Visibility = Visibility.Visible;
        _h.SidePreviewSplitterCol.Width = new GridLength(0);
        _h.SidePreviewCol.Width = new GridLength(0);
        _h.SidePreviewSplitter.Visibility = Visibility.Collapsed;
        _h.MainStackCol.Width = new GridLength(1, GridUnitType.Star);
        _h.MediaSplitterCol.Width = new GridLength(5);
        _h.MainStackCol.MinWidth = EditorLayoutPreferences.MinMediaWidth;
        _h.InspectorSplitterCol.Width = new GridLength(5);
        _h.PreviewCol.Width = new GridLength(1, GridUnitType.Star);
        _h.MediaCol.Width = _h.Vm.MediaVisible ? new GridLength(_mediaWidth > 10 ? _mediaWidth : EditorLayoutPreferences.DefaultMediaWidth) : new GridLength(0);
        _h.InspectorCol.Width = _h.Vm.InspectorVisible ? new GridLength(_inspectorWidth > 10 ? _inspectorWidth : 300) : new GridLength(0);
        _previewOnSide = false;
    }

    private void LoadAndApplyPersistedLayout()
    {
        var prefs = EditorLayoutStore.Load();
        _activePreset = prefs.ParsedPreset;
        _agentWidth = prefs.AgentWidth;
        _mediaWidth = prefs.MediaWidth;
        _inspectorWidth = prefs.InspectorWidth;
        _timelineHeight = prefs.TimelineHeight;
        _timelineHeightAuto = prefs.TimelineHeightAuto;
        _h.Vm.AgentVisible = prefs.AgentVisible;
        _h.Vm.MediaVisible = prefs.MediaVisible;
        _h.Vm.InspectorVisible = prefs.InspectorVisible;
        ApplyVerticalTopology(prefs.ParsedPreset == EditorLayoutPreset.Vertical);
        _h.MediaCol.Width = prefs.MediaVisible ? new GridLength(prefs.MediaWidth) : new GridLength(0);
        _h.InspectorCol.Width = prefs.InspectorVisible ? new GridLength(prefs.InspectorWidth) : new GridLength(0);
        _h.TimelineRow.Height = new GridLength(prefs.TimelineHeight);
        ApplyPanelVisibility();
    }
}
