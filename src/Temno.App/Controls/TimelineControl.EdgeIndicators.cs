using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Temno.App.Services;
using Temno.App.Theme;
using Temno.Core.Editing;
using Temno.Core.Models;
using Temno.Core.Ui;
using Windows.Foundation;

namespace Temno.App.Controls;

public sealed partial class TimelineControl : UserControl
{
    private const int EdgeHighlightZIndex = 2;
    private const int TrackResizeHandleZIndex = 2;
    private const int TrackResizeIndicatorZIndex = 10;

    private readonly record struct HoveredClipEdge(string ClipId, int TrackIndex, ClipTrimEdge Edge);

    private readonly Dictionary<InputSystemCursorShape, InputSystemCursor> _systemCursors = new();
    private InputSystemCursorShape? _activeSystemCursorShape;
    private bool _activeBladeCursorApplied;

    private HoveredClipEdge? _hoveredClipEdge;
    private string? _hoveredTrackResizeId;
    private bool _transitionTabHover;
    /// <summary>Where the pointer last moved over the lanes, from the viewport's top left. Null once it has left.</summary>
    private Point? _hoverPoint;
    private Point? _headerHoverPoint;

    private readonly List<Border> _clipEdgeOverlays = [];
    private Grid? _trackResizeHeaderIndicator;
    private Border? _trackResizeHeaderLine;
    private Border? _trackResizeHeaderPill;
    private Border? _trackResizeLaneGuide;

    private void SyncTimelineCursor()
    {
        if (_bladeBodyCursor)
        {
            if (!_activeBladeCursorApplied)
            {
                _transparentBladeCursor ??= CreateTransparentCursor();
                ProtectedCursor = _transparentBladeCursor ?? GetOrCreateSystemCursor(InputSystemCursorShape.Arrow);
                _activeBladeCursorApplied = true;
                _activeSystemCursorShape = null;
            }
            return;
        }

        _activeBladeCursorApplied = false;

        InputSystemCursorShape? desired = null;
        if (_trackResize is not null || _hoveredTrackResizeId is not null)
        {
            desired = InputSystemCursorShape.SizeNorthSouth;
        }
        else if (_dragKind is DragKind.TrimLeft or DragKind.TrimRight or DragKind.Transition
            || _hoveredClipEdge is not null
            || _resizeCursor
            || _transitionTabHover)
        {
            desired = InputSystemCursorShape.SizeWestEast;
        }

        if (_activeSystemCursorShape == desired)
            return;

        _activeSystemCursorShape = desired;
        ProtectedCursor = desired is { } shape
            ? GetOrCreateSystemCursor(shape)
            : null;
    }

    private InputSystemCursor GetOrCreateSystemCursor(InputSystemCursorShape shape)
    {
        if (!_systemCursors.TryGetValue(shape, out var cursor))
        {
            cursor = InputSystemCursor.Create(shape);
            _systemCursors[shape] = cursor;
        }
        return cursor;
    }

    private void DisposeTimelineCursors()
    {
        ClearAllEdgeHovers();
        _bladeBodyCursor = false;
        _activeBladeCursorApplied = false;
        _activeSystemCursorShape = null;
        ProtectedCursor = null;
        foreach (var cursor in _systemCursors.Values)
            cursor.Dispose();
        _systemCursors.Clear();
        _transparentBladeCursor?.Dispose();
        _transparentBladeCursor = null;
    }

    private void SetTransitionTabHover(bool on)
    {
        var effective = on && EditorEditContext.Current.ToolMode != EditorToolMode.Blade;
        if (_transitionTabHover == effective) return;
        _transitionTabHover = effective;
        if (effective)
            ClearClipTrimHover();
        SyncTimelineCursor();
    }

    private void UpdateClipTrimHover(Point lanePoint)
    {
        if (_trackResize is null && _hoveredTrackResizeId is not null)
            ClearTrackResizeHover();

        if (_session is null
            || _dragKind != DragKind.None
            || _marqueeSelecting
            || _seeking
            || _draggingPlayhead
            || _transitionTabHover
            || _resizeCursor
            || EditorEditContext.Current.ToolMode == EditorToolMode.Blade)
        {
            ClearClipTrimHover();
            return;
        }

        var next = HitTestClipTrimEdgeAt(lanePoint);
        if (_hoveredClipEdge == next)
        {
            SyncTimelineCursor();
            return;
        }

        _hoveredClipEdge = next;
        UpdateClipTrimEdgeIndicators();
        SyncTimelineCursor();
    }

    private HoveredClipEdge? HitTestClipTrimEdgeAt(Point lanePoint)
    {
        if (_session is null || !TryFindClipAtLanePoint(lanePoint, out var clip, out var ti))
            return null;

        var (clipX, _, clipWidth, _) = _geo.ClipRect(clip, ti);
        var trimEdge = TimelineGeometry.HitTestClipTrimEdge(
            ContentX(lanePoint.X),
            clipX,
            clipWidth,
            EdgeHitPx,
            trimToolActive: EditorEditContext.Current.ToolMode == EditorToolMode.Trim,
            allowLeft: !EdgeHasCut(clip, left: true),
            allowRight: !EdgeHasCut(clip, left: false));

        return trimEdge == ClipTrimEdge.None
            ? null
            : new HoveredClipEdge(clip.Id, ti, trimEdge);
    }

    private void ClearClipTrimHover()
    {
        if (_hoveredClipEdge is null)
        {
            SyncTimelineCursor();
            return;
        }

        _hoveredClipEdge = null;
        UpdateClipTrimEdgeIndicators();
        SyncTimelineCursor();
    }

    private void UpdateTrackResizeHover(Point headerPoint)
    {
        if (_dragKind == DragKind.None && _hoveredClipEdge is not null)
            ClearClipTrimHover();

        if (_session is null || _trackResize is not null || _trackReorder is not null)
        {
            SyncTimelineCursor();
            return;
        }

        string? nextTrackId = null;
        var headerWidth = HeaderCol.Width.Value;
        if (headerPoint.X >= 0 && headerPoint.X <= headerWidth)
        {
            var hitIndex = _geo.HitTestTrackResizeEdge(headerPoint.Y);
            var tracks = _session.ActiveTimeline.Tracks;
            if (hitIndex >= 0 && hitIndex < tracks.Count)
                nextTrackId = tracks[hitIndex].Id;
        }

        if (string.Equals(_hoveredTrackResizeId, nextTrackId, StringComparison.Ordinal))
        {
            SyncTimelineCursor();
            return;
        }

        _hoveredTrackResizeId = nextTrackId;
        UpdateTrackResizeIndicators();
        SyncTimelineCursor();
    }

    private void ClearTrackResizeHover()
    {
        if (_hoveredTrackResizeId is null)
        {
            UpdateTrackResizeIndicators();
            SyncTimelineCursor();
            return;
        }

        _hoveredTrackResizeId = null;
        UpdateTrackResizeIndicators();
        SyncTimelineCursor();
    }

    private void ClearAllEdgeHovers()
    {
        _hoveredClipEdge = null;
        _hoveredTrackResizeId = null;
        _transitionTabHover = false;
        _resizeCursor = false;
        HideClipTrimEdgeIndicators();
        HideTrackResizeIndicators();
        SyncTimelineCursor();
    }

    /// <summary>
    /// Works out again what a resting pointer is over. A redraw moves the retained visuals under it, and a tool switch
    /// changes what it would do, without WinUI raising a pointer event.
    /// </summary>
    private void RefreshHover()
    {
        if (_hoverPoint is not { } hover || _dragKind != DragKind.None || _marqueeSelecting) return;
        // Layout puts the lanes on a physical pixel; a pointer event, and so a click, measures from there.
        var scale = RasterScale();
        var lanesLeft = Math.Floor(_viewLeft * scale + 0.5) / scale;
        var lanePoint = new Point(
            hover.X + (_pendingScrollX ?? BodyScroll.HorizontalOffset) - lanesLeft,
            hover.Y + BodyScroll.VerticalOffset);
        UpdateBladeIndication(lanePoint);
        UpdateTransitionHover(lanePoint);
        UpdateClipTrimHover(lanePoint);
    }

    private void RefreshEdgeIndicators()
    {
        UpdateClipTrimEdgeIndicators();
        UpdateTrackResizeIndicators();
        SyncTimelineCursor();
    }

    private void UpdateClipTrimEdgeIndicators()
    {
        if (_session?.ActiveTimeline is not { } timeline)
        {
            HideClipTrimEdgeIndicators();
            return;
        }

        var shown = 0;
        if (IsLiveTrim && _dragSnapshots.Count > 0)
        {
            var leftEdge = _dragKind == DragKind.TrimLeft;
            foreach (var snapshot in _dragSnapshots)
            {
                if ((uint)snapshot.TrackIndex >= (uint)timeline.Tracks.Count) continue;
                var clip = timeline.Tracks[snapshot.TrackIndex].Clips
                    .FirstOrDefault(candidate => string.Equals(candidate.Id, snapshot.ClipId, StringComparison.Ordinal));
                if (clip is null) continue;
                var (cx, cy, cw, ch) = _geo.ClipRect(clip, snapshot.TrackIndex);
                if (TryPlaceClipEdgeOverlay(shown, cx, cy, cw, ch, leftEdge, isActive: true))
                    shown++;
            }
        }
        else if (_hoveredClipEdge is { } hover
            && _dragKind == DragKind.None
            && EditorEditContext.Current.ToolMode != EditorToolMode.Blade)
        {
            if ((uint)hover.TrackIndex < (uint)timeline.Tracks.Count)
            {
                var track = timeline.Tracks[hover.TrackIndex];
                if (!track.Locked)
                {
                    var clip = track.Clips.FirstOrDefault(candidate => string.Equals(candidate.Id, hover.ClipId, StringComparison.Ordinal));
                    if (clip is not null)
                    {
                        var leftEdge = hover.Edge == ClipTrimEdge.Left;
                        if (!EdgeHasCut(clip, leftEdge))
                        {
                            var (cx, cy, cw, ch) = _geo.ClipRect(clip, hover.TrackIndex);
                            if (TryPlaceClipEdgeOverlay(shown, cx, cy, cw, ch, leftEdge, isActive: false))
                                shown++;
                        }
                    }
                }
            }
        }

        for (var i = shown; i < _clipEdgeOverlays.Count; i++)
            _clipEdgeOverlays[i].Visibility = Visibility.Collapsed;
    }

    private bool TryPlaceClipEdgeOverlay(
        int index,
        double cx,
        double cy,
        double cw,
        double ch,
        bool leftEdge,
        bool isActive)
    {
        var handleW = TimelineGeometry.TrimHandleVisualWidth(
            cw,
            AppTheme.Spacing.Sm,
            trimToolActive: EditorEditContext.Current.ToolMode == EditorToolMode.Trim);
        if (handleW <= 0)
            return false;

        var contentX = leftEdge ? cx : cx + cw - handleW;
        if (contentX + handleW < _viewLeft - AppTheme.Spacing.MdLg
            || contentX > _viewLeft + _viewWidth + AppTheme.Spacing.MdLg)
        {
            return false;
        }

        var overlay = ClipEdgeOverlayAt(index);
        var height = Math.Max(AppTheme.Spacing.SmMd, ch);
        overlay.Width = handleW;
        overlay.Height = height;
        overlay.CornerRadius = leftEdge
            ? new CornerRadius(AppTheme.Radius.XsSm, 0, 0, AppTheme.Radius.XsSm)
            : new CornerRadius(0, AppTheme.Radius.XsSm, AppTheme.Radius.XsSm, 0);
        overlay.Background = isActive ? AppTheme.Accent.ReadableBrush : AppTheme.Accent.BrandBrush;
        overlay.BorderBrush = isActive ? AppTheme.Accent.PrimaryBrush : AppTheme.Accent.ReadableBrush;
        overlay.BorderThickness = leftEdge
            ? new Thickness(AppTheme.BorderWidth.Medium, 0, 0, 0)
            : new Thickness(0, 0, AppTheme.BorderWidth.Medium, 0);
        overlay.Opacity = AppTheme.Opacity.Opaque;

        if (overlay.Child is Border grip)
        {
            var showGrip = handleW >= AppTheme.Spacing.Xs && height >= AppTheme.Spacing.LgXl;
            grip.Visibility = showGrip ? Visibility.Visible : Visibility.Collapsed;
            if (showGrip)
            {
                var minGrip = Math.Min(AppTheme.Spacing.SmMd, Math.Max(AppTheme.Spacing.Xxs, height - AppTheme.Spacing.Xs));
                grip.Width = AppTheme.BorderWidth.Thick;
                grip.Height = Math.Clamp(height * 0.42, minGrip, AppTheme.Spacing.Xl);
                grip.Background = isActive ? AppTheme.Background.BaseBrush : AppTheme.Accent.PrimaryBrush;
            }
        }

        Canvas.SetLeft(overlay, LocalX(contentX));
        Canvas.SetTop(overlay, cy);
        Canvas.SetZIndex(overlay, EdgeHighlightZIndex);
        overlay.Visibility = Visibility.Visible;
        return true;
    }

    private Border ClipEdgeOverlayAt(int index)
    {
        while (_clipEdgeOverlays.Count <= index)
        {
            var grip = new Border
            {
                Width = AppTheme.BorderWidth.Thick,
                CornerRadius = AppTheme.CornerRadius.Hairline,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                IsHitTestVisible = false,
            };
            var overlay = new Border
            {
                IsHitTestVisible = false,
                Visibility = Visibility.Collapsed,
                Child = grip,
            };
            Canvas.SetZIndex(overlay, EdgeHighlightZIndex);
            OverlayCanvas.Children.Add(overlay);
            _clipEdgeOverlays.Add(overlay);
        }

        var existing = _clipEdgeOverlays[index];
        if (!OverlayCanvas.Children.Contains(existing))
            OverlayCanvas.Children.Add(existing);
        return existing;
    }

    private void HideClipTrimEdgeIndicators()
    {
        foreach (var overlay in _clipEdgeOverlays)
            overlay.Visibility = Visibility.Collapsed;
    }

    private void UpdateTrackResizeIndicators()
    {
        var targetTrackId = _trackResize?.TrackId ?? _hoveredTrackResizeId;
        var active = _trackResize is not null;
        if (targetTrackId is null || _session?.ActiveTimeline is not { } timeline)
        {
            HideTrackResizeIndicators();
            return;
        }

        var ti = timeline.Tracks.FindIndex(track => string.Equals(track.Id, targetTrackId, StringComparison.Ordinal));
        if (ti < 0)
        {
            HideTrackResizeIndicators();
            return;
        }

        var dividerY = HeaderTrackY(ti) + _geo.TrackHeightAt(ti) - AppTheme.BorderWidth.Thin;
        EnsureTrackResizeVisuals();

        if (_trackResizeHeaderIndicator is not null
            && _trackResizeHeaderLine is not null
            && _trackResizeHeaderPill is not null)
        {
            if (!HeaderCanvas.Children.Contains(_trackResizeHeaderIndicator))
                HeaderCanvas.Children.Add(_trackResizeHeaderIndicator);

            _trackResizeHeaderIndicator.Width = HeaderCol.Width.Value;
            _trackResizeHeaderLine.Background = AppTheme.Accent.BrandBrush;
            _trackResizeHeaderLine.Opacity = active ? AppTheme.Opacity.Opaque : AppTheme.Opacity.Prominent;
            _trackResizeHeaderPill.Background = active ? AppTheme.Accent.PrimaryBrush : AppTheme.Accent.ReadableBrush;
            Canvas.SetLeft(_trackResizeHeaderIndicator, 0);
            Canvas.SetTop(_trackResizeHeaderIndicator, Math.Max(0, dividerY - AppTheme.Spacing.Xxs));
            Canvas.SetZIndex(_trackResizeHeaderIndicator, TrackResizeIndicatorZIndex);
            _trackResizeHeaderIndicator.Visibility = Visibility.Visible;
        }

        if (_trackResizeLaneGuide is not null)
        {
            if (!OverlayCanvas.Children.Contains(_trackResizeLaneGuide))
                OverlayCanvas.Children.Add(_trackResizeLaneGuide);

            _trackResizeLaneGuide.Width = Math.Max(1, _viewWidth);
            _trackResizeLaneGuide.Height = active ? AppTheme.BorderWidth.Thick : AppTheme.BorderWidth.Thin;
            _trackResizeLaneGuide.Background = active ? AppTheme.Accent.BrandBrush : AppTheme.Accent.ReadableBrush;
            _trackResizeLaneGuide.Opacity = active ? AppTheme.Opacity.Prominent : AppTheme.Opacity.Strong;
            Canvas.SetLeft(_trackResizeLaneGuide, 0);
            Canvas.SetTop(_trackResizeLaneGuide, Math.Max(0, active ? dividerY - AppTheme.BorderWidth.Hairline : dividerY));
            Canvas.SetZIndex(_trackResizeLaneGuide, EdgeHighlightZIndex);
            _trackResizeLaneGuide.Visibility = Visibility.Visible;
        }
    }

    private void EnsureTrackResizeVisuals()
    {
        if (_trackResizeHeaderIndicator is null)
        {
            _trackResizeHeaderLine = new Border
            {
                Height = AppTheme.BorderWidth.Thick,
                HorizontalAlignment = HorizontalAlignment.Stretch,
                VerticalAlignment = VerticalAlignment.Center,
                Background = AppTheme.Accent.BrandBrush,
                IsHitTestVisible = false,
            };
            _trackResizeHeaderPill = new Border
            {
                Width = AppTheme.Spacing.XlXxl,
                Height = AppTheme.Spacing.Xs,
                CornerRadius = AppTheme.CornerRadius.Xxs,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                Background = AppTheme.Accent.ReadableBrush,
                IsHitTestVisible = false,
            };
            _trackResizeHeaderIndicator = new Grid
            {
                Height = AppTheme.Spacing.Sm,
                IsHitTestVisible = false,
                Visibility = Visibility.Collapsed,
            };
            _trackResizeHeaderIndicator.Children.Add(_trackResizeHeaderLine);
            _trackResizeHeaderIndicator.Children.Add(_trackResizeHeaderPill);
        }

        _trackResizeLaneGuide ??= new Border
        {
            Height = AppTheme.BorderWidth.Thin,
            Background = AppTheme.Accent.ReadableBrush,
            IsHitTestVisible = false,
            Visibility = Visibility.Collapsed,
        };
    }

    private void HideTrackResizeIndicators()
    {
        if (_trackResizeHeaderIndicator is not null)
            _trackResizeHeaderIndicator.Visibility = Visibility.Collapsed;
        if (_trackResizeLaneGuide is not null)
            _trackResizeLaneGuide.Visibility = Visibility.Collapsed;
    }
}
