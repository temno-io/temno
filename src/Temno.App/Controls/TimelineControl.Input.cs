using System.Runtime.InteropServices;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Microsoft.UI.Xaml.Shapes;
using Temno.App.Controls.Shared;
using Temno.App.Services;
using Temno.App.Theme;
using Temno.Core.Audio;
using Temno.Core.Editing;
using Temno.Core.Models;
using Temno.Core.Session;
using Temno.Core.Ui;
using Temno.Media.Audio;
using Temno.Media.Cache;
using Windows.ApplicationModel.DataTransfer;
using Windows.Foundation;
using Windows.System;
using Windows.UI;
using Windows.UI.Core;
using Colors = Microsoft.UI.Colors;

namespace Temno.App.Controls;

public sealed partial class TimelineControl : UserControl
{
    private string ClipLabel(Clip clip)
    {
        if (clip.IsAdjustmentLayer) return ClipPresentation.Title(clip, _session?.Manifest);
        if (!string.IsNullOrWhiteSpace(clip.TextContent)) return clip.TextContent!;
        if (_session is not null)
        {
            var entry = _session.Manifest.Entries.FirstOrDefault(e => e.Id == clip.MediaRef);
            if (entry is not null && !string.IsNullOrWhiteSpace(entry.Name)) return entry.Name;
        }
        return string.IsNullOrEmpty(clip.MediaRef) ? clip.MediaType.ToString() : clip.MediaRef;
    }

    private static Color TrackColor(ClipType type) => type switch
    {
        ClipType.video => AppTheme.TrackColor.Video,
        ClipType.audio => AppTheme.TrackColor.Audio,
        ClipType.image => AppTheme.TrackColor.Image,
        ClipType.text => AppTheme.TrackColor.Text,
        ClipType.lottie => AppTheme.TrackColor.Lottie,
        ClipType.sequence => AppTheme.TrackColor.Sequence,
        _ => AppTheme.Background.Prominent,
    };

    private void SyncPlayheadTransforms(double? overrideLiveLeft = null)
    {
        var liveLeft = overrideLiveLeft ?? _pendingScrollX ?? BodyScroll.HorizontalOffset;
        var contentX = _playheadFrame * _pixelsPerFrame;
        var viewX = contentX - liveLeft;
        RulerTransform.X = _viewLeft - liveLeft;
        PlayheadTransform.X = LocalX(contentX);
        RulerPlayheadTransform.X = viewX;
        PlayheadHeadTransform.X = viewX - 3;
    }

    private void UpdatePlayheadVisual(double? overrideLiveLeft = null)
    {
        SyncPlayheadTransforms(overrideLiveLeft);
        PlayheadLine.Height = Math.Max(BodyContent.Height, 40);
        if (EditorEditContext.Current.ToolMode == EditorToolMode.Blade && _bladeHoverPoint is { } hover)
            UpdateBladeIndication(hover);
    }

    private void UpdateLabels()
    {
        var timeline = _session?.ActiveTimeline;
        var rate = timeline?.Rate ?? new FrameRate(30);
        PlayheadLabel.Text = TimelineGeometry.FormatTimecode(_playheadFrame, rate.Nominal, timeline?.UsesDropFrame == true);
        var span = TimelineZoom.FormatViewSpan(_viewWidth, _pixelsPerFrame, rate);
        ZoomLabel.Text = span.Length == 0 ? "Zoom" : $"Zoom · {span}";
    }

    private void PersistPlayhead() => PersistViewState();

    private void PersistViewState(string? timelineId = null)
    {
        if (_session is null) return;
        var id = timelineId ?? _session.ProjectFile.ActiveTimelineId ?? _session.ActiveTimeline.Id;
        _session.ProjectFile.ViewStates ??= new Dictionary<string, TimelineViewState>();
        if (!_session.ProjectFile.ViewStates.TryGetValue(id, out var vs))
        {
            vs = new TimelineViewState();
            _session.ProjectFile.ViewStates[id] = vs;
        }
        vs.PlayheadFrame = _playheadFrame;
        vs.ZoomScale = _pixelsPerFrame;
        vs.ScrollOffsetX = Math.Max(0, _pendingScrollX ?? BodyScroll.HorizontalOffset);
    }

    private void Mode_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not ToggleButton { Tag: string tag }) return;
        EditorEditContext.Current.ToolMode = Enum.Parse<EditorToolMode>(tag);
        SyncModeUi();
        Rebuild();
    }

    private void Option_Click(object sender, RoutedEventArgs e)
    {
        EditorEditContext.Current.RippleDelete = ToggleRipple.IsChecked == true;
        EditorEditContext.Current.OverwriteOnMove = ToggleOverwrite.IsChecked == true;
        EditorEditContext.Current.SnapEnabled = ToggleSnap.IsChecked == true;
    }

    private void SyncModeUi()
    {
        var mode = EditorEditContext.Current.ToolMode;
        ModeSelect.IsChecked = mode == EditorToolMode.Select;
        ModeTrim.IsChecked = mode == EditorToolMode.Trim;
        ModeBlade.IsChecked = mode == EditorToolMode.Blade;
        ToggleRipple.IsChecked = EditorEditContext.Current.RippleDelete;
        ToggleOverwrite.IsChecked = EditorEditContext.Current.OverwriteOnMove;
        ToggleSnap.IsChecked = EditorEditContext.Current.SnapEnabled;
        if (mode != EditorToolMode.Blade)
        {
            ClearBladeIndication();
            UpdateClipTrimEdgeIndicators();
        }
        else
        {
            _hoveredClipEdge = null;
            _transitionTabHover = false;
            _resizeCursor = false;
            HideClipTrimEdgeIndicators();
            if (_bladeHoverPoint is { } hover)
                UpdateBladeIndication(hover);
        }
        SyncTimelineCursor();
    }

    private void ZoomIn_Click(object sender, RoutedEventArgs e) => ZoomIn();
    private void ZoomOut_Click(object sender, RoutedEventArgs e) => ZoomOut();

    public void ZoomIn() => ApplyZoom(_pixelsPerFrame * TimelineZoom.StepFactor, anchorViewportX: null, persistImmediately: true);
    public void ZoomOut() => ApplyZoom(_pixelsPerFrame / TimelineZoom.StepFactor, anchorViewportX: null, persistImmediately: true);

    public void SyncEditModeUi() => SyncModeUi();

    public void FitToWindow()
    {
        if (_session is null) return;
        _pendingInitialFit = false;
        _pendingRestoreScrollX = null;
        var fit = TimelineZoom.FitPixelsPerFrame(_session.ActiveTimeline.TotalFrames, LiveViewportWidth());
        ApplyZoomToOffset(fit, targetOffset: 0.0, pinnedY: null, persistImmediately: true, forceRedrawIfSameZoom: true);
    }

    private void MaybeFitLongTimeline(int durationFrames, bool wasEmpty)
    {
        if (!wasEmpty) return;
        var viewW = LiveViewportWidth();
        var framesOnScreen = viewW / Math.Max(_pixelsPerFrame, TimelineZoom.FloorPixelsPerFrame);
        if (durationFrames > framesOnScreen * 1.5)
            FitToWindow();
    }

    private void Fit_Click(object sender, RoutedEventArgs e) => FitToWindow();

    private bool ApplyZoom(
        double requestedPpf,
        double? anchorViewportX,
        double? pinnedY = null,
        bool persistImmediately = false)
    {
        if (_session is null) return false;
        _pendingInitialFit = false;
        _pendingRestoreScrollX = null;
        var timeline = _session.ActiveTimeline;
        var viewportW = LiveViewportWidth();
        var minPpf = TimelineZoom.MinPixelsPerFrame(timeline.TotalFrames, viewportW);
        var oldPpf = _pixelsPerFrame;
        var newPpf = double.IsFinite(requestedPpf)
            ? Math.Clamp(requestedPpf, minPpf, TimelineZoom.MaxPixelsPerFrame)
            : oldPpf;
        if (TimelineZoom.AreEquivalent(newPpf, oldPpf))
            return false;

        var currentOffset = _pendingScrollX ?? BodyScroll.HorizontalOffset;
        var newContentW = TimelineZoom.ContentWidth(timeline.TotalFrames, newPpf, viewportW);
        var maxOffset = Math.Max(0, newContentW - viewportW);
        var targetOffset = anchorViewportX is double vx
            ? TimelineZoom.CursorAnchoredOffset(vx, oldPpf, newPpf, currentOffset, viewportW, maxOffset)
            : TimelineZoom.PlayheadAnchoredOffset(_playheadFrame, oldPpf, newPpf, currentOffset, viewportW, maxOffset);

        ApplyZoomToOffset(newPpf, targetOffset, pinnedY, persistImmediately, forceRedrawIfSameZoom: false);
        return true;
    }

    private void ApplyZoomToOffset(
        double newPpf,
        double targetOffset,
        double? pinnedY,
        bool persistImmediately,
        bool forceRedrawIfSameZoom)
    {
        var timeline = _session?.ActiveTimeline;
        if (timeline is null) return;

        var zoomChanged = !TimelineZoom.AreEquivalent(newPpf, _pixelsPerFrame);
        var currentX = _pendingScrollX ?? BodyScroll.HorizontalOffset;
        var viewportW = LiveViewportWidth();
        var newContentW = TimelineZoom.ContentWidth(timeline.TotalFrames, newPpf, viewportW);
        var maxOffset = Math.Max(0, newContentW - viewportW);
        var clampedX = Math.Clamp(double.IsFinite(targetOffset) ? targetOffset : 0, 0, maxOffset);
        if (!zoomChanged && (!forceRedrawIfSameZoom || Math.Abs(currentX - clampedX) <= 0.5))
            return;

        var targetY = pinnedY ?? BodyScroll.VerticalOffset;
        _pixelsPerFrame = newPpf;
        _pendingScrollX = clampedX;
        BeginZoomGesture();

        if (_rebuilding)
        {
            if (!_rebuildDeferred)
            {
                _rebuildDeferred = true;
                DispatcherQueue.TryEnqueue(() => { _rebuildDeferred = false; Rebuild(); });
            }
        }
        else
        {
            _geo = TimelineGeometry.FromTimeline(timeline, _pixelsPerFrame, headerWidth: 0, rulerHeight: 0);
            var contentH = Math.Max(120, _geo.ContentHeight);

            _rebuilding = true;
            _viewportTimer?.Stop();
            var headerHeightChanged = false;
            try
            {
                BodyContent.Width = newContentW;
                BodyContent.Height = contentH;
                // Update layout before ChangeView so ScrollViewer knows the new ScrollableWidth and does not clamp.
                BodyScroll.UpdateLayout();
                viewportW = LiveViewportWidth();
                maxOffset = Math.Max(0, newContentW - viewportW);
                clampedX = Math.Clamp(clampedX, 0, maxOffset);
                _pendingScrollX = clampedX;

                if (SyncViewportSurfaces(contentH, clampedX))
                    headerHeightChanged = true;
                DrawLanes(timeline);
                BodyScroll.ChangeView(clampedX, targetY, null, disableAnimation: true);
                if (pinnedY.HasValue)
                    ApplyHeaderVerticalOffset(targetY);
                UpdatePlayheadVisual(clampedX);
                UpdateLabels();
            }
            finally
            {
                _rebuilding = false;
            }

            if (headerHeightChanged)
                ScheduleHeaderVerticalSync();
            ScheduleScrollCommitVerification(clampedX, targetY, enforceY: pinnedY.HasValue);
            NotifyViewportWidthIfChanged();
        }

        if (persistImmediately)
            PersistViewState();
        if (zoomChanged)
            ZoomChanged?.Invoke(this, _pixelsPerFrame);
    }

    private void BeginZoomGesture()
    {
        _isZooming = true;
        if (_zoomSettleTimer is null)
        {
            _zoomSettleTimer = DispatcherQueue.CreateTimer();
            _zoomSettleTimer.Interval = TimeSpan.FromMilliseconds(150);
            _zoomSettleTimer.IsRepeating = false;
            _zoomSettleTimer.Tick += ZoomSettleTimer_Tick;
        }
        _zoomSettleTimer.Stop();
        _zoomSettleTimer.Start();
    }

    private void ZoomSettleTimer_Tick(Microsoft.UI.Dispatching.DispatcherQueueTimer sender, object args)
    {
        sender.Stop();
        if (!_isZooming) return;
        _isZooming = false;
        _preferCachedStrip = true;
        PersistViewState();
        if (_session?.ActiveTimeline is not { } timeline || _rebuilding) return;
        var headerHeightChanged = SyncViewportSurfaces(Math.Max(120, BodyContent.Height));
        DrawLanes(timeline);
        UpdatePlayheadVisual();
        if (headerHeightChanged)
            ScheduleHeaderVerticalSync();
    }

    private void ScheduleScrollCommitVerification(double targetX, double targetY, bool enforceY)
    {
        var version = ++_scrollCommitVersion;
        if (!DispatcherQueue.TryEnqueue(() =>
            {
                if (_scrollCommitVersion != version)
                    return;
                var needX = Math.Abs(BodyScroll.HorizontalOffset - targetX) > 0.5;
                var needY = enforceY && Math.Abs(BodyScroll.VerticalOffset - targetY) > 0.5;
                if (needX || needY)
                {
                    BodyScroll.ChangeView(
                        needX ? targetX : BodyScroll.HorizontalOffset,
                        enforceY ? targetY : BodyScroll.VerticalOffset,
                        null,
                        disableAnimation: true);
                    if (enforceY)
                        ApplyHeaderVerticalOffset(targetY);
                }
                if (!needX && _pendingScrollX is double settled && Math.Abs(settled - targetX) <= 0.5)
                    _pendingScrollX = null;
                _pinningVerticalScroll = false;
            }))
        {
            _pinningVerticalScroll = false;
        }
    }

    private void BodyScroll_ViewChanged(object? sender, ScrollViewerViewChangedEventArgs e)
    {
        if (!_pinningVerticalScroll)
            _lastBodyScrollY = BodyScroll.VerticalOffset;
        if (_pendingScrollX is double pending)
        {
            if (Math.Abs(BodyScroll.HorizontalOffset - pending) <= 0.5
                || (!e.IsIntermediate && !_rebuilding && !_isZooming))
            {
                _pendingScrollX = null;
            }
        }
        SyncPlayheadTransforms();
        if (_dragKind == DragKind.None && _hoveredClipEdge is not null)
            ClearClipTrimHover();
        if (EditorEditContext.Current.ToolMode == EditorToolMode.Blade && _bladeHoverPoint is { } hover)
        {
            var adjusted = new Point(
                hover.X,
                hover.Y + BodyScroll.VerticalOffset - _bladeHoverVerticalOffset);
            UpdateBladeIndication(adjusted);
        }
        if (_syncingScroll || _rebuilding)
            return;
        SyncHeaderScrollToBody();
        // Skip redrawing at an intermediate stale offset when lanes are already drawn at the in-flight zoom target.
        if (_pendingScrollX is double pendingTarget && Math.Abs(pendingTarget - _viewLeft) <= 0.5)
            return;
        if (Math.Abs(BodyScroll.HorizontalOffset - _viewLeft) > 0.5
            || Math.Abs(LiveViewportWidth() - _viewWidth) > 0.5)
        {
            RequestViewportRedraw();
        }
        else if (!e.IsIntermediate)
        {
            PersistViewState();
        }
    }

    private void HeaderScroll_ViewChanged(object? sender, ScrollViewerViewChangedEventArgs e)
    {
        if (_trackResize is null && _hoveredTrackResizeId is not null)
            ClearTrackResizeHover();
        if (_syncingScroll) return;
        if (_expectedHeaderSyncY is double expected)
        {
            _expectedHeaderSyncY = null;
            if (Math.Abs(HeaderScroll.VerticalOffset - expected) <= 0.5)
                return;
        }
        if (Math.Abs(BodyScroll.VerticalOffset - HeaderScroll.VerticalOffset) <= 0.5)
            return;
        _syncingScroll = true;
        BodyScroll.ChangeView(BodyScroll.HorizontalOffset, HeaderScroll.VerticalOffset, null, disableAnimation: true);
        _syncingScroll = false;
    }

    private void Timeline_PointerWheelChanged(object sender, PointerRoutedEventArgs e)
    {
        var point = e.GetCurrentPoint(this);
        var props = point.Properties;
        var delta = props.MouseWheelDelta;
        // WM_MOUSEWHEEL stamps Control in KeyModifiers; Shift/Alt are usually missing.
        // WinUI GetKeyStateForCurrentThread is also unreliable on wheel. Ask user32.
        var ctrl = ModifierHeld(VirtualKey.Control) || e.KeyModifiers.HasFlag(VirtualKeyModifiers.Control);
        var shift = ModifierHeld(VirtualKey.Shift) || e.KeyModifiers.HasFlag(VirtualKeyModifiers.Shift);
        var alt = ModifierHeld(VirtualKey.Menu) || e.KeyModifiers.HasFlag(VirtualKeyModifiers.Menu);

        var action = TimelineWheel.Resolve(ctrl, shift, alt, props.IsHorizontalMouseWheel);
        if (action == TimelineWheelAction.VerticalScroll)
            return;

        e.Handled = true;
        if (point.Timestamp == _lastWheelTimestamp)
            return;
        _lastWheelTimestamp = point.Timestamp;
        if (delta == 0)
            return;

        // When handledEventsToo catches an event outside BodyContent, ScrollViewer already applied the
        // vertical notch; pin Y back to the last committed offset so tracks do not drift vertically.
        var pinVertical = ReferenceEquals(sender, BodyScroll) || ReferenceEquals(sender, HeaderScroll);
        var pinnedY = pinVertical ? _lastBodyScrollY : BodyScroll.VerticalOffset;
        if (pinVertical)
            _pinningVerticalScroll = true;

        if (action == TimelineWheelAction.Zoom)
        {
            var factor = TimelineWheel.ZoomFactorForDelta(delta);
            var viewX = WheelViewportX(e);
            if (!ApplyZoom(_pixelsPerFrame * factor, anchorViewportX: viewX, pinnedY: pinVertical ? pinnedY : null))
            {
                if (pinVertical)
                {
                    var keepX = _pendingScrollX ?? BodyScroll.HorizontalOffset;
                    BodyScroll.ChangeView(keepX, pinnedY, null, disableAnimation: true);
                    ApplyHeaderVerticalOffset(pinnedY);
                    ScheduleScrollCommitVerification(keepX, pinnedY, enforceY: true);
                }
            }
            return;
        }

        var dx = props.IsHorizontalMouseWheel ? delta : -delta;
        var viewportW = LiveViewportWidth();
        var contentW = double.IsNaN(BodyContent.Width) ? viewportW : BodyContent.Width;
        var maxX = Math.Max(0, contentW - viewportW);
        var nextX = Math.Clamp((_pendingScrollX ?? BodyScroll.HorizontalOffset) + dx, 0, maxX);
        _pendingScrollX = nextX;
        BodyScroll.ChangeView(nextX, pinnedY, null, disableAnimation: true);
        if (pinVertical)
            ApplyHeaderVerticalOffset(pinnedY);
        ScheduleScrollCommitVerification(nextX, pinnedY, enforceY: pinVertical);
    }

    private double WheelViewportX(PointerRoutedEventArgs e)
    {
        var viewportW = Math.Max(1, LiveViewportWidth());
        var x = e.GetCurrentPoint(BodyScroll).Position.X;
        // Header column is to the left of BodyScroll → negative X. Zoom about centre,
        // not the viewport edge.
        if (double.IsNaN(x) || x < 0)
            return viewportW * 0.5;
        return Math.Clamp(x, 0, viewportW);
    }

    private const int VkShift = 0x10;
    private const int VkControl = 0x11;
    private const int VkMenu = 0x12;

    [DllImport("user32.dll")]
    private static extern short GetAsyncKeyState(int vKey);

    private static bool ModifierHeld(VirtualKey key)
    {
        var vk = key switch
        {
            VirtualKey.Shift or VirtualKey.LeftShift or VirtualKey.RightShift => VkShift,
            VirtualKey.Control or VirtualKey.LeftControl or VirtualKey.RightControl => VkControl,
            VirtualKey.Menu => VkMenu,
            _ => (int)key,
        };
        if ((GetAsyncKeyState(vk) & 0x8000) != 0)
            return true;
        return InputKeyboardSource.GetKeyStateForCurrentThread(key).HasFlag(CoreVirtualKeyStates.Down);
    }
}
