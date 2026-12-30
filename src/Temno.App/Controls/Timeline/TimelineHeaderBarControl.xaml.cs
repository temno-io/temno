using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Temno.App.Controls.Shared;
using Temno.App.Services;
using Temno.App.ViewModels;
using Temno.App.Views.Editor;
using Temno.Core.Editing;
using Temno.Core.Models;
using Temno.Core.Session;
using Temno.Core.Ui;
using Windows.Foundation;

namespace Temno.App.Controls.TimelineChrome;

/// <summary>
/// Encapsulated timeline chrome bar: scrollable timeline tab strip, wheel scroll, tab CRUD menus,
/// Undo/Redo/Tools/Modes/Fit/AddText toolbar with responsive overflow, and logarithmic zoom slider.
/// </summary>
public sealed partial class TimelineHeaderBarControl : UserControl, IEditorPanelSurface
{
    private bool _updatingTimelineToolbarLayout;
    private bool _scrollActiveTabQueued;
    private IReadOnlyList<TimelineTabItem>? _renderedTimelineTabs;
    private IReadOnlyList<TimelineTabItem> _currentTabs = [];
    private int _totalTimelines;
    private bool _syncingZoomSlider;
    private bool _syncingToolbar;
    private bool _applyingSliderZoom;
    private double _minPixelsPerFrame = TimelineZoom.FloorPixelsPerFrame;
    private bool _sliderEventsWired;

    public event EventHandler<EditorCommand>? CommandRequested;
    public event EventHandler? EditModesChanged;
    public event EventHandler<TimelineTabActionEventArgs>? TimelineTabActionRequested;
    public event EventHandler<double>? ZoomPixelsPerFrameRequested;
    public event EventHandler? ZoomSliderInteractionEnded;

    public bool IsApplyingSliderZoom => _applyingSliderZoom;
    public bool IsLiveGestureActive => false;

    public TimelineHeaderBarControl()
    {
        InitializeComponent();
        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        if (!_sliderEventsWired)
        {
            TimelineZoomSlider.PointerCaptureLost += TimelineZoomSlider_PointerCaptureLost;
            _sliderEventsWired = true;
        }
        SyncToolAndModeState();
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        if (_sliderEventsWired)
        {
            TimelineZoomSlider.PointerCaptureLost -= TimelineZoomSlider_PointerCaptureLost;
            _sliderEventsWired = false;
        }
    }

    public void BindSession(ProjectSession? session) { }
    public void RefreshFromSession() { }
    public void SetPlayheadFrame(int frame) { }
    public void FlushPendingEdits() { }

    /// <summary>True when <paramref name="source"/> is inside the timeline zoom slider.</summary>
    public bool IsZoomSliderSource(object? source)
    {
        if (TimelineZoomSlider is null) return false;
        for (var d = source as DependencyObject; d is not null; d = VisualTreeHelper.GetParent(d))
        {
            if (ReferenceEquals(d, TimelineZoomSlider))
                return true;
        }
        return false;
    }

    public bool SyncTimelineTabs(IReadOnlyList<TimelineTabItem> next, int totalTimelines, bool force = false)
    {
        _currentTabs = next;
        _totalTimelines = totalTimelines;
        if (!force && TimelineTabsEqual(_renderedTimelineTabs, next))
            return false;
        _renderedTimelineTabs = next;
        TimelineTabsList.ItemsSource = next;
        return true;
    }

    /// <summary>
    /// Configure normalized logarithmic Slider range [0, 1] in code so travel is uniform per zoom
    /// factor across both short and multi-hour timelines without mutating Minimum/Maximum mid-drag.
    /// </summary>
    public void ConfigureZoomSliderRange(double pixelsPerFrame, double minPixelsPerFrame)
    {
        _minPixelsPerFrame = minPixelsPerFrame;
        _syncingZoomSlider = true;
        try
        {
            TimelineZoomSlider.Maximum = 1.0;
            TimelineZoomSlider.Minimum = 0.0;
            TimelineZoomSlider.StepFrequency = 0.005;
            TimelineZoomSlider.SmallChange = 0.02;
            TimelineZoomSlider.LargeChange = 0.1;
            TimelineZoomSlider.Value = TimelineZoom.NormalizedFromPixelsPerFrame(pixelsPerFrame, minPixelsPerFrame);
        }
        finally
        {
            _syncingZoomSlider = false;
        }
    }

    public void SyncZoomFromTimeline(double pixelsPerFrame, double minPixelsPerFrame, double viewportWidth, FrameRate rate)
    {
        _minPixelsPerFrame = minPixelsPerFrame;
        if (TimelineZoomSlider is null) return;
        _syncingZoomSlider = true;
        try
        {
            var norm = TimelineZoom.NormalizedFromPixelsPerFrame(pixelsPerFrame, minPixelsPerFrame);
            if (Math.Abs(TimelineZoomSlider.Value - norm) > 1e-6)
                TimelineZoomSlider.Value = norm;
            RefreshZoomReadout(viewportWidth, pixelsPerFrame, rate);
        }
        finally
        {
            _syncingZoomSlider = false;
        }
    }

    public void RefreshZoomReadout(double viewportWidth, double pixelsPerFrame, FrameRate rate)
    {
        if (TimelineZoomValue is null) return;
        TimelineZoomValue.Text = TimelineZoom.FormatViewSpan(viewportWidth, pixelsPerFrame, rate);
    }

    public void SyncToolAndModeState()
    {
        if (ToolSelect is null) return;
        _syncingToolbar = true;
        try
        {
            var mode = EditorEditContext.Current.ToolMode;
            ToolSelect.IsChecked = mode == EditorToolMode.Select;
            ToolTrim.IsChecked = mode == EditorToolMode.Trim;
            ToolBlade.IsChecked = mode == EditorToolMode.Blade;
            ToolRipple.IsChecked = EditorEditContext.Current.RippleDelete;
            ToolOverwrite.IsChecked = EditorEditContext.Current.OverwriteOnMove;
            ToolSnap.IsChecked = EditorEditContext.Current.SnapEnabled;
        }
        finally
        {
            _syncingToolbar = false;
        }
    }

    public void UpdateToolbarLayout(double? overrideToolbarWidth = null)
    {
        if (_updatingTimelineToolbarLayout
            || TimelineToolbar is null
            || TimelineTabsScroll is null
            || ToolOverflowButton is null)
            return;

        var toolbarWidth = overrideToolbarWidth ?? TimelineToolbar.ActualWidth;
        if (toolbarWidth <= 0) return;

        _updatingTimelineToolbarLayout = true;
        try
        {
            var openTabs = _currentTabs;
            var openCount = openTabs.Count;
            var totalTimelines = Math.Max(_totalTimelines, openCount);

            var estimated = TimelineToolbarLayout.EstimateTabsWidth(
                openTabs.Select(t => t.Name),
                showClose: openCount > 1);
            var realized = TimelineTabsList is not null
                && openCount > 0
                && TimelineTabsList.Items.Count == openCount
                && TimelineTabsList.ActualWidth > 1
                && TimelineTabsList.ContainerFromIndex(openCount - 1) is FrameworkElement { ActualWidth: > 0 };
            var desiredTabsWidth = realized
                ? Math.Max(Math.Ceiling(TimelineTabsList!.ActualWidth) + 2, TimelineToolbarLayout.MinTabsScrollWidth)
                : estimated;

            var metrics = TimelineToolbarLayout.Compute(toolbarWidth, desiredTabsWidth, openCount, totalTimelines);

            TimelineTabsColumn.Width = GridLength.Auto;
            TimelineTabsHost.MaxWidth = double.PositiveInfinity;
            TimelineTabsScroll.MaxWidth = metrics.MaxTabsScrollWidth;

            var secondaryVis = metrics.OverflowSecondaryTools ? Visibility.Collapsed : Visibility.Visible;
            foreach (var element in new FrameworkElement[]
            {
                ToolRipple, ToolOverwrite, ToolSnap, ToolFit, ToolAddText, ToolAddAdjustment,
                TimelineModesDivider, TimelineTextDivider,
            })
            {
                element.Visibility = secondaryVis;
            }
            ToolOverflowButton.Visibility = metrics.OverflowSecondaryTools ? Visibility.Visible : Visibility.Collapsed;

            if (TimelineZoomCluster is not null)
                TimelineZoomCluster.Visibility = metrics.HideZoomControls ? Visibility.Collapsed : Visibility.Visible;
            if (TimelineZoomValue is not null)
                TimelineZoomValue.Visibility = metrics.HideZoomReadout ? Visibility.Collapsed : Visibility.Visible;
            if (TimelineZoomSlider is not null)
                TimelineZoomSlider.Width = metrics.CompactZoomSlider
                    ? TimelineToolbarLayout.ZoomSliderCompactWidth
                    : TimelineToolbarLayout.ZoomSliderFullWidth;
            if (TimelineAllTabsButton is not null)
                TimelineAllTabsButton.Visibility = metrics.ShowAllTimelinesButton ? Visibility.Visible : Visibility.Collapsed;
        }
        finally
        {
            _updatingTimelineToolbarLayout = false;
        }
    }

    public void ScrollActiveTimelineTabIntoView()
    {
        if (TimelineTabsScroll is null || TimelineTabsList is null || _scrollActiveTabQueued) return;
        _scrollActiveTabQueued = true;
        DispatcherQueue?.TryEnqueue(() =>
        {
            _scrollActiveTabQueued = false;
            if (TimelineTabsScroll is null || TimelineTabsList is null) return;
            UpdateToolbarLayout();
            TimelineTabsScroll.UpdateLayout();

            var activeIndex = -1;
            for (var i = 0; i < _currentTabs.Count; i++)
            {
                if (_currentTabs[i].IsActive)
                {
                    activeIndex = i;
                    break;
                }
            }
            if (activeIndex < 0) return;

            var scrollable = TimelineTabsScroll.ScrollableWidth;
            if (scrollable <= 0)
            {
                if (TimelineTabsScroll.HorizontalOffset > 0)
                    TimelineTabsScroll.ChangeView(0, null, null, disableAnimation: true);
                return;
            }

            if (activeIndex == _currentTabs.Count - 1)
            {
                TimelineTabsScroll.ChangeView(scrollable, null, null, disableAnimation: true);
                return;
            }

            if (TimelineTabsList.ContainerFromIndex(activeIndex) is FrameworkElement item)
            {
                var viewport = TimelineTabsScroll.ViewportWidth;
                if (item.ActualWidth > 0 && viewport > 0)
                {
                    var pos = item.TransformToVisual(TimelineTabsList).TransformPoint(new Point(0, 0));
                    var itemLeft = pos.X;
                    var itemRight = pos.X + item.ActualWidth;
                    var viewLeft = TimelineTabsScroll.HorizontalOffset;
                    var viewRight = viewLeft + viewport;
                    if (itemLeft < viewLeft)
                        TimelineTabsScroll.ChangeView(Math.Max(0, itemLeft), null, null, disableAnimation: true);
                    else if (itemRight > viewRight)
                        TimelineTabsScroll.ChangeView(Math.Min(scrollable, itemRight - viewport), null, null, disableAnimation: true);
                    return;
                }
                item.StartBringIntoView();
            }
        });
    }

    private static bool TimelineTabsEqual(
        IReadOnlyList<TimelineTabItem>? a,
        IReadOnlyList<TimelineTabItem> b)
    {
        if (a is null || a.Count != b.Count) return false;
        for (var i = 0; i < a.Count; i++)
        {
            if (!string.Equals(a[i].Id, b[i].Id, StringComparison.Ordinal)
                || !string.Equals(a[i].Name, b[i].Name, StringComparison.Ordinal)
                || a[i].IsActive != b[i].IsActive
                || a[i].ShowClose != b[i].ShowClose)
            {
                return false;
            }
        }
        return true;
    }

    private void TimelineToolbar_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        UpdateToolbarLayout(e.NewSize.Width);
        if (Math.Abs(e.NewSize.Width - e.PreviousSize.Width) > 0.5)
            ScrollActiveTimelineTabIntoView();
    }

    private void TimelineTabsList_SizeChanged(object sender, SizeChangedEventArgs e)
        => UpdateToolbarLayout();

    private void TimelineTabsScroll_PointerWheelChanged(object sender, PointerRoutedEventArgs e)
    {
        if (TimelineTabsScroll is null || TimelineTabsScroll.ScrollableWidth <= 0) return;
        var delta = e.GetCurrentPoint(TimelineTabsScroll).Properties.MouseWheelDelta;
        if (delta == 0) return;
        var next = Math.Clamp(TimelineTabsScroll.HorizontalOffset - delta * 0.5, 0, TimelineTabsScroll.ScrollableWidth);
        TimelineTabsScroll.ChangeView(next, null, null, disableAnimation: true);
        e.Handled = true;
    }

    private void TimelineAllTabs_Click(object sender, RoutedEventArgs e)
    {
        var session = AppSession.Current.Session;
        if (session is null || TimelineAllTabsButton is null) return;

        TimelineCommands.EnsureOpenTimelineIds(session);
        var openIds = session.ProjectFile.OpenTimelineIds ?? [];
        var activeId = session.ProjectFile.ActiveTimelineId;
        var menu = new MenuFlyout();

        foreach (var tl in session.ProjectFile.Timelines)
        {
            var isOpen = openIds.Contains(tl.Id);
            var item = new ToggleMenuFlyoutItem
            {
                Text = isOpen ? tl.Name : $"{tl.Name} (closed)",
                IsChecked = string.Equals(tl.Id, activeId, StringComparison.Ordinal),
            };
            var targetId = tl.Id;
            item.Click += (_, _) => RaiseTabAction(TimelineTabAction.Activate, targetId);
            menu.Items.Add(item);
        }

        menu.Items.Add(new MenuFlyoutSeparator());
        var addItem = new MenuFlyoutItem { Text = "New Timeline" };
        addItem.Click += (_, _) => RaiseTabAction(TimelineTabAction.Add);
        menu.Items.Add(addItem);

        WindowPopout.ShowMenuAt(menu, TimelineAllTabsButton, PopoutSide.Bottom, PopoutAlignment.Left);
    }

    private void ToolOverflow_Click(object sender, RoutedEventArgs e)
    {
        var menu = new MenuFlyout();
        void Toggle(string label, ToggleButton source, RoutedEventHandler handler)
        {
            var item = new ToggleMenuFlyoutItem { Text = label, IsChecked = source.IsChecked == true };
            item.Click += (_, args) => { source.IsChecked = item.IsChecked; handler(source, args); };
            menu.Items.Add(item);
        }
        Toggle("Ripple delete", ToolRipple, ToolRipple_Click);
        Toggle("Overwrite on move", ToolOverwrite, ToolOverwrite_Click);
        Toggle("Snap", ToolSnap, ToolSnap_Click);
        menu.Items.Add(new MenuFlyoutSeparator());
        var fit = new MenuFlyoutItem { Text = "Fit timeline" };
        fit.Click += ToolFit_Click;
        menu.Items.Add(fit);
        if (TimelineZoomCluster is { Visibility: Visibility.Collapsed })
        {
            var zoomIn = new MenuFlyoutItem { Text = "Zoom in" };
            zoomIn.Click += (_, _) => RaiseCommand(EditorCommand.ZoomIn);
            menu.Items.Add(zoomIn);
            var zoomOut = new MenuFlyoutItem { Text = "Zoom out" };
            zoomOut.Click += (_, _) => RaiseCommand(EditorCommand.ZoomOut);
            menu.Items.Add(zoomOut);
        }
        var text = new MenuFlyoutItem { Text = "Add text" };
        text.Click += AddText_Click;
        menu.Items.Add(text);
        var adjustment = new MenuFlyoutItem { Text = "Add adjustment layer" };
        adjustment.Click += AddAdjustment_Click;
        menu.Items.Add(adjustment);
        WindowPopout.ShowMenuAt(menu, ToolOverflowButton, PopoutSide.Bottom, PopoutAlignment.Right);
    }

    private void TimelineTab_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: string id })
            RaiseTabAction(TimelineTabAction.Activate, id);
    }

    private void TimelineTab_DoubleTapped(object sender, DoubleTappedRoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: string id })
            RaiseTabAction(TimelineTabAction.Rename, id);
    }

    private void TimelineTabClose_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: string id })
            RaiseTabAction(TimelineTabAction.CloseTab, id);
    }

    private void TimelineTab_RightTapped(object sender, RightTappedRoutedEventArgs e)
    {
        if (sender is not FrameworkElement { Tag: string id } fe) return;
        e.Handled = true;
        var session = AppSession.Current.Session;
        if (session is null) return;
        TimelineCommands.EnsureOpenTimelineIds(session);
        var openCount = session.ProjectFile.OpenTimelineIds?.Count ?? 1;
        var projectCount = session.ProjectFile.Timelines.Count;

        var flyout = new MenuFlyout();
        var rename = new MenuFlyoutItem { Text = "Rename" };
        rename.Click += (_, _) => RaiseTabAction(TimelineTabAction.Rename, id);
        var dup = new MenuFlyoutItem { Text = "Duplicate" };
        dup.Click += (_, _) => RaiseTabAction(TimelineTabAction.Duplicate, id);
        var close = new MenuFlyoutItem { Text = "Close Tab", IsEnabled = openCount > 1 };
        close.Click += (_, _) => RaiseTabAction(TimelineTabAction.CloseTab, id);
        var closeOthers = new MenuFlyoutItem { Text = "Close Other Tabs", IsEnabled = openCount > 1 };
        closeOthers.Click += (_, _) => RaiseTabAction(TimelineTabAction.CloseOtherTabs, id);
        var del = new MenuFlyoutItem { Text = "Delete Timeline", IsEnabled = projectCount > 1 };
        del.Click += (_, _) => RaiseTabAction(TimelineTabAction.Delete, id);
        flyout.Items.Add(rename);
        flyout.Items.Add(dup);
        flyout.Items.Add(new MenuFlyoutSeparator());
        flyout.Items.Add(close);
        flyout.Items.Add(closeOthers);
        flyout.Items.Add(new MenuFlyoutSeparator());
        flyout.Items.Add(del);
        WindowPopout.ShowContextMenuAt(flyout, fe, e.GetPosition(fe));
    }

    private void AddTimeline_Click(object sender, RoutedEventArgs e)
        => RaiseTabAction(TimelineTabAction.Add);

    private void TimelineZoomSlider_ValueChanged(object sender, RangeBaseValueChangedEventArgs e)
    {
        if (_syncingZoomSlider) return;
        var targetPpf = TimelineZoom.PixelsPerFrameFromNormalized(e.NewValue, _minPixelsPerFrame);
        _applyingSliderZoom = true;
        try
        {
            ZoomPixelsPerFrameRequested?.Invoke(this, targetPpf);
        }
        finally
        {
            _applyingSliderZoom = false;
        }
    }

    private void TimelineZoomSlider_PointerCaptureLost(object sender, PointerRoutedEventArgs e)
        => ZoomSliderInteractionEnded?.Invoke(this, EventArgs.Empty);

    private void Undo_Click(object sender, RoutedEventArgs e) => RaiseCommand(EditorCommand.Undo);
    private void Redo_Click(object sender, RoutedEventArgs e) => RaiseCommand(EditorCommand.Redo);
    private void ToolSelect_Click(object sender, RoutedEventArgs e) => RaiseCommand(EditorCommand.ToolSelect);
    private void ToolTrim_Click(object sender, RoutedEventArgs e) => RaiseCommand(EditorCommand.ToolTrim);
    private void ToolBlade_Click(object sender, RoutedEventArgs e) => RaiseCommand(EditorCommand.ToolBlade);
    private void Split_Click(object sender, RoutedEventArgs e) => RaiseCommand(EditorCommand.SplitAtPlayhead);
    private void ToolFit_Click(object sender, RoutedEventArgs e) => RaiseCommand(EditorCommand.FitTimeline);
    private void AddText_Click(object sender, RoutedEventArgs e) => RaiseCommand(EditorCommand.AddTextAtPlayhead);
    private void AddAdjustment_Click(object sender, RoutedEventArgs e) => RaiseCommand(EditorCommand.AddAdjustmentLayer);

    private void ToolRipple_Click(object sender, RoutedEventArgs e)
    {
        if (_syncingToolbar) return;
        EditorEditContext.Current.RippleDelete = ToolRipple.IsChecked == true;
        EditModesChanged?.Invoke(this, EventArgs.Empty);
    }

    private void ToolOverwrite_Click(object sender, RoutedEventArgs e)
    {
        if (_syncingToolbar) return;
        EditorEditContext.Current.OverwriteOnMove = ToolOverwrite.IsChecked == true;
        EditModesChanged?.Invoke(this, EventArgs.Empty);
    }

    private void ToolSnap_Click(object sender, RoutedEventArgs e)
    {
        if (_syncingToolbar) return;
        EditorEditContext.Current.SnapEnabled = ToolSnap.IsChecked == true;
        EditModesChanged?.Invoke(this, EventArgs.Empty);
    }

    private void RaiseCommand(EditorCommand command) => CommandRequested?.Invoke(this, command);

    private void RaiseTabAction(TimelineTabAction action, string? timelineId = null)
        => TimelineTabActionRequested?.Invoke(this, new TimelineTabActionEventArgs(action, timelineId));
}
