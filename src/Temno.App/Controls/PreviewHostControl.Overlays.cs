using System.Globalization;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Text.Json;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Microsoft.UI.Xaml.Shapes;
using Temno.App.Audio;
using Temno.App.Services;
using Temno.App.Theme;
using Temno.Core.Captions;
using Temno.Core.Editing;
using Temno.Core.IO;
using Temno.Core.Models;
using Temno.Core.Preview;
using Temno.Core.Session;
using Temno.Core.Ui;
using Temno.Media;
using Temno.Media.Cache;
using Temno.Media.Audio;
using Temno.Media.Playback;
using Windows.Foundation;
using Windows.Media.Playback;
using NativeMediaSource = Windows.Media.Core.MediaSource;

using Temno.App.ViewModels;

namespace Temno.App.Controls;

public sealed partial class PreviewHostControl : UserControl
{
    // ---------------------------------------------------------------- caption preview overlay
    /// <summary>
    /// Shows the Captions tab's live sample over the real preview canvas (Mac's `Preview` toggle).
    /// The overlay is rendered at the project's canvas size and stretched uniformly exactly like
    /// <c>PreviewImage</c>, so its normalized placement lines up with the video regardless of
    /// letterboxing. It is a preview only: it is never a clip and never survives a Generate.
    /// </summary>
    public void ShowCaptionOverlay(
        string content,
        TextStyle style,
        Temno.Core.Models.Transform transform,
        TextAnimation? animation,
        int canvasWidth,
        int canvasHeight)
    {
        // WP-130 Captions sample overlay keeps precedence over direct clip placement.
        DisarmTransformOverlay();

        var overlay = _captionOverlay;
        if (overlay is null)
        {
            overlay = new CaptionPreviewImage
            {
                HorizontalAlignment = HorizontalAlignment.Stretch,
                VerticalAlignment = VerticalAlignment.Stretch,
                IsHitTestVisible = false,
            };
            overlay.PointerPressed += CaptionOverlay_PointerPressed;
            overlay.PointerMoved += CaptionOverlay_PointerMoved;
            overlay.PointerReleased += CaptionOverlay_PointerReleased;
            overlay.PointerCanceled += CaptionOverlay_PointerCanceled;
            overlay.PointerCaptureLost += CaptionOverlay_PointerCaptureLost;
            overlay.Loaded += (_, _) => UpdateCaptionOverlayAutomation();
            ToolTipService.SetToolTip(overlay, "Drag to position the sample caption");
            AutomationProperties.SetName(overlay, "Caption sample overlay");
            Canvas.SetZIndex(overlay, 1);
            _captionOverlay = overlay;
            PreviewCanvasGrid.Children.Add(overlay);
        }

        _captionOverlayTransform = transform;
        _captionCanvasWidth = Math.Max(1, canvasWidth);
        _captionCanvasHeight = Math.Max(1, canvasHeight);

        // CSS / canvas pixels. CaptionPreviewImage multiplies by RasterizationScale so a 150 %
        // display does not upscale a 1× bitmap.
        overlay.RenderPixelWidth = Math.Clamp(canvasWidth, 16, 4096);
        overlay.RenderPixelHeight = Math.Clamp(canvasHeight, 16, 4096);
        overlay.Configure(content, style, transform, animation);
        overlay.Animate = animation is { } a && a.Preset is not (null or "" or "none" or "off");
        overlay.Visibility = Visibility.Visible;
        overlay.IsHitTestVisible = true;
        UpdateCaptionOverlayAutomation();

        ShowCaptionGuides(transform);
    }

    public void HideCaptionOverlay()
    {
        EndCaptionOverlayDrag(commit: false);
        if (_captionOverlay is { } overlay)
        {
            overlay.Animate = false;
            overlay.IsHitTestVisible = false;
            overlay.Visibility = Visibility.Collapsed;
        }
        if (_captionGuides is { } guides)
            guides.Visibility = Visibility.Collapsed;
    }

    /// <summary>
    /// Mac's centre guides: hairlines while X or Y is snapped to centre
    /// (<c>AppTheme.Caption.centerSnapValue</c>), so the snap is visible rather than merely felt.
    /// </summary>
    private void ShowCaptionGuides(Temno.Core.Models.Transform transform)
    {
        const double centre = CaptionOverlaySnap.Center;
        const double epsilon = 0.0005;
        var onX = Math.Abs(transform.CenterX - centre) < epsilon;
        var onY = Math.Abs(transform.CenterY - centre) < epsilon;

        if (_captionGuides is null)
        {
            if (!onX && !onY) return;
            _captionGuides = new Border { IsHitTestVisible = false };
            Canvas.SetZIndex(_captionGuides, 2);
            PreviewCanvasGrid.Children.Add(_captionGuides);
        }

        if (!onX && !onY)
        {
            _captionGuides.Visibility = Visibility.Collapsed;
            return;
        }

        var host = new Grid();
        if (onX)
        {
            host.Children.Add(new Border
            {
                Width = AppTheme.BorderWidth.Hairline,
                Background = AppTheme.Accent.TimecodeBrush,
                Opacity = AppTheme.Opacity.Prominent,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Stretch,
            });
        }
        if (onY)
        {
            host.Children.Add(new Border
            {
                Height = AppTheme.BorderWidth.Hairline,
                Background = AppTheme.Accent.TimecodeBrush,
                Opacity = AppTheme.Opacity.Prominent,
                HorizontalAlignment = HorizontalAlignment.Stretch,
                VerticalAlignment = VerticalAlignment.Center,
            });
        }
        _captionGuides.Child = host;
        _captionGuides.Visibility = Visibility.Visible;
    }

    private void CaptionOverlay_PointerPressed(object sender, PointerRoutedEventArgs e)
    {
        if (_captionOverlay is not { IsHitTestVisible: true, Visibility: Visibility.Visible } overlay)
            return;
        var point = e.GetCurrentPoint(overlay);
        if (!point.Properties.IsLeftButtonPressed) return;

        _captionOverlayDragging = true;
        _captionDragStart = point.Position;
        _captionDragOriginX = _captionOverlayTransform?.CenterX ?? 0.5;
        _captionDragOriginY = _captionOverlayTransform?.CenterY ?? 0.9;
        overlay.CapturePointer(e.Pointer);
        e.Handled = true;
    }

    private void CaptionOverlay_PointerMoved(object sender, PointerRoutedEventArgs e)
    {
        if (!_captionOverlayDragging || _captionOverlay is null) return;
        ApplyCaptionOverlayDrag(e.GetCurrentPoint(_captionOverlay).Position, isFinal: false);
        e.Handled = true;
    }

    private void CaptionOverlay_PointerReleased(object sender, PointerRoutedEventArgs e)
    {
        if (!_captionOverlayDragging || _captionOverlay is null) return;
        ApplyCaptionOverlayDrag(e.GetCurrentPoint(_captionOverlay).Position, isFinal: true);
        EndCaptionOverlayDrag(commit: false);
        e.Handled = true;
    }

    private void CaptionOverlay_PointerCanceled(object sender, PointerRoutedEventArgs e)
    {
        if (!_captionOverlayDragging) return;
        CaptionOverlayPositionChanged?.Invoke(
            this,
            new CaptionOverlayPositionEventArgs(
                _captionOverlayTransform?.CenterX ?? 0.5,
                _captionOverlayTransform?.CenterY ?? 0.9,
                isFinal: true));
        EndCaptionOverlayDrag(commit: false);
        e.Handled = true;
    }

    private void CaptionOverlay_PointerCaptureLost(object sender, PointerRoutedEventArgs e)
    {
        if (!_captionOverlayDragging) return;
        CaptionOverlayPositionChanged?.Invoke(
            this,
            new CaptionOverlayPositionEventArgs(
                _captionOverlayTransform?.CenterX ?? 0.5,
                _captionOverlayTransform?.CenterY ?? 0.9,
                isFinal: true));
        EndCaptionOverlayDrag(commit: false);
    }

    private void ApplyCaptionOverlayDrag(Windows.Foundation.Point position, bool isFinal)
    {
        if (_captionOverlay is null || _captionOverlayTransform is null) return;

        var (contentW, contentH, _, _) = CaptionOverlayContentRect();
        if (contentW <= 0 || contentH <= 0) return;

        var nx = CaptionOverlaySnap.Snap(Math.Clamp(
            _captionDragOriginX + (position.X - _captionDragStart.X) / contentW, 0, 1));
        var ny = CaptionOverlaySnap.Snap(Math.Clamp(
            _captionDragOriginY + (position.Y - _captionDragStart.Y) / contentH, 0, 1));

        if (!isFinal
            && Math.Abs(nx - _captionOverlayTransform.CenterX) < 1e-9
            && Math.Abs(ny - _captionOverlayTransform.CenterY) < 1e-9)
            return;

        _captionOverlayTransform.CenterX = nx;
        _captionOverlayTransform.CenterY = ny;
        _captionOverlay.Refresh();
        ShowCaptionGuides(_captionOverlayTransform);
        CaptionOverlayPositionChanged?.Invoke(this, new CaptionOverlayPositionEventArgs(nx, ny, isFinal));
    }

    // --- WP-145: preview guides -------------------------------------------------------------

    // Loaded at construction, not in OnLoaded. WP-144 shipped that bug: state loaded in OnLoaded
    // arrived after the surface was built and silently never applied.
    private PreviewGuideState _guides = PreviewGuideStore.Load();

    /// <summary>Current guide selection. Setting it persists and redraws.</summary>
    internal PreviewGuideState Guides
    {
        get => _guides;
        private set
        {
            _guides = value;
            PreviewGuideStore.Save(value);
            RedrawGuides();
        }
    }

    // --- WP-456: direct preview placement overlay & 8-point transform handles ---------------

    private const double TransformHandleVisualSize = AppTheme.Spacing.SmMd;
    private const double TransformHandleVisualRadius = TransformHandleVisualSize / 2.0;

    /// <summary>True while a pointer drag on an armed preview clip is open (including its ClipLiveEdit).</summary>
    public bool IsTransformDragActive => _transformDragging || _transformDragLive.IsActive;

    /// <summary>Currently armed clip id on the Timeline preview overlay, or null when disarmed.</summary>
    public string? ArmedTransformClipId => _armedTransformClipId;

    private bool IsCaptionOverlayActive => _captionOverlay is { Visibility: Visibility.Visible };

    /// <summary>
    /// Handles Escape for the preview transform overlay: cancels and rolls back an active drag
    /// (disarming afterwards), or disarms an armed overlay. Returns false when nothing was active.
    /// </summary>
    public bool TryHandleEscape()
    {
        if (_transformDragging || _transformDragLive.IsActive)
        {
            FinishTransformDrag(commit: false, releasePointer: null, disarmAfter: true, notify: true);
            return true;
        }

        if (!string.IsNullOrEmpty(_armedTransformClipId))
        {
            DisarmTransformOverlay();
            return true;
        }

        return false;
    }

    /// <summary>
    /// Ends an open preview transform drag without firing EditorPage commit/cancel refreshes
    /// (used before Undo/Redo or control teardown so no ClipLiveEdit outlives the session snapshot).
    /// </summary>
    public void EndPendingTransformDrag(bool commit)
    {
        if (!_transformDragging && !_transformDragLive.IsActive)
            return;

        FinishTransformDrag(commit: commit, releasePointer: null, disarmAfter: false, notify: false);
    }

    /// <summary>Disarms the direct-placement overlay, rolling back if a drag was still active.</summary>
    public void DisarmTransformOverlay()
    {
        if (_transformDragging || _transformDragLive.IsActive)
        {
            FinishTransformDrag(commit: false, releasePointer: null, disarmAfter: true, notify: true);
            return;
        }

        _armedTransformClipId = null;
        _transformDragHandle = PreviewTransformHandle.None;
        _hoveredTransformHandle = PreviewTransformHandle.None;
        _transformDragStartTextStyle = null;
        _transformSnapGuideX = null;
        _transformSnapGuideY = null;
        ResetPreviewCursor();
        HideTransformOverlayVisuals();
    }

    private void PreviewCanvasGrid_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        GuideOverlay_SizeChanged(sender, e);
        SyncTransformOverlay();
    }

    private void OnTransformMonitorChanged()
    {
        if (!_tabs.IsTimeline)
            DisarmTransformOverlay();
        else
            SyncTransformOverlay();
    }

    private int CurrentPictureFrame(Timeline timeline)
        => TimelineGeometry.MonitorPictureFrame(PlayheadFrame, timeline.TotalFrames);

    private static Func<Clip, (int Width, int Height)?> CreateTransformSourceSizeResolver(ProjectSession session)
        => PreviewHitTester.CreateSourceSizeResolver(session.Resolver, SessionTimelineLookup.For(session));

    private void PreviewCanvasGrid_DoubleTapped(object sender, DoubleTappedRoutedEventArgs e)
    {
        if (HandlePreviewDoubleTap(e.GetPosition(PreviewCanvasGrid)))
            e.Handled = true;
    }

    private bool HandlePreviewDoubleTap(Point pos)
    {
        if (!_tabs.IsTimeline || IsCaptionOverlayActive || _session is null)
            return false;

        var viewW = PreviewCanvasGrid.ActualWidth;
        var viewH = PreviewCanvasGrid.ActualHeight;
        if (viewW <= 0 || viewH <= 0)
            return false;

        var timeline = _session.ActiveTimeline;
        var frame = CurrentPictureFrame(timeline);
        var sourceSize = CreateTransformSourceSizeResolver(_session);
        var hitId = PreviewHitTester.HitTest(timeline, frame, pos.X, pos.Y, viewW, viewH, sourceSize);
        if (string.IsNullOrEmpty(hitId))
        {
            DisarmTransformOverlay();
            return false;
        }

        if (_transformDragging || _transformDragLive.IsActive)
            FinishTransformDrag(commit: true, releasePointer: null, disarmAfter: false, notify: true);

        _armedTransformClipId = hitId;
        _transformDragHandle = PreviewTransformHandle.None;
        _hoveredTransformHandle = PreviewTransformHandle.None;
        _transformSnapGuideX = null;
        _transformSnapGuideY = null;
        SyncTransformOverlay();
        UpdateTransformHover(pos);
        ClipTransformActivated?.Invoke(this, hitId);
        return true;
    }

    private void PreviewCanvasGrid_PointerPressed(object sender, PointerRoutedEventArgs e)
    {
        var point = e.GetCurrentPoint(PreviewCanvasGrid);
        if (!point.Properties.IsLeftButtonPressed)
            return;

        if (HandleTransformPointerPress(point.Position, e.Pointer))
            e.Handled = true;
    }

    private bool HandleTransformPointerPress(Point pos, Pointer? pointer)
    {
        if (!_tabs.IsTimeline || IsCaptionOverlayActive || _session is null || string.IsNullOrEmpty(_armedTransformClipId))
            return false;

        var viewW = PreviewCanvasGrid.ActualWidth;
        var viewH = PreviewCanvasGrid.ActualHeight;
        if (viewW <= 0 || viewH <= 0)
            return false;

        var timeline = _session.ActiveTimeline;
        var frame = CurrentPictureFrame(timeline);
        var sourceSize = CreateTransformSourceSizeResolver(_session);
        var box = PreviewHitTester.TryGetOverlayBox(
            timeline,
            _armedTransformClipId,
            frame,
            viewW,
            viewH,
            sourceSize);
        if (box is not { } activeBox)
        {
            DisarmTransformOverlay();
            return false;
        }

        var hitHandle = PreviewTransformHandles.HitTest(
            activeBox,
            pos.X,
            pos.Y,
            PreviewTransformHandles.DefaultHitRadius,
            viewW,
            viewH,
            TransformHandleVisualRadius);

        if (hitHandle == PreviewTransformHandle.None && !activeBox.ContainsViewPoint(pos.X, pos.Y))
        {
            // Single-click outside the armed clip and its 8 handles disarms.
            // Keep e.Handled false so a double-click on another element still triggers DoubleTapped.
            DisarmTransformOverlay();
            return false;
        }

        if (IsPlaying)
            PauseTransport();

        // Flush any uncommitted Inspector field/live edit before reading drag-start geometry so
        // two ClipLiveEdit sessions never overlap and startTransform reflects the committed value.
        ClipTransformDragStarting?.Invoke(this, EventArgs.Empty);
        if (_session is null || string.IsNullOrEmpty(_armedTransformClipId))
            return false;

        timeline = _session.ActiveTimeline;
        frame = CurrentPictureFrame(timeline);
        sourceSize = CreateTransformSourceSizeResolver(_session);
        var clip = FindTimelineClip(_armedTransformClipId);
        if (clip is null)
        {
            DisarmTransformOverlay();
            return false;
        }

        box = PreviewHitTester.TryGetOverlayBox(timeline, _armedTransformClipId, frame, viewW, viewH, sourceSize);
        if (box is not { } dragBox)
        {
            DisarmTransformOverlay();
            return false;
        }

        hitHandle = PreviewTransformHandles.HitTest(
            dragBox,
            pos.X,
            pos.Y,
            PreviewTransformHandles.DefaultHitRadius,
            viewW,
            viewH,
            TransformHandleVisualRadius);
        if (hitHandle == PreviewTransformHandle.None && !dragBox.ContainsViewPoint(pos.X, pos.Y))
        {
            SyncTransformOverlay();
            UpdateTransformHover(pos);
            return false;
        }

        var startTransform = clip.TransformAt(frame);
        _transformDragging = true;
        _transformDragHandle = hitHandle;
        _hoveredTransformHandle = hitHandle;
        _transformDragPointerId = pointer?.PointerId ?? 0;
        _transformDragStartPoint = pos;
        _transformDragStartCenterX = startTransform.CenterX;
        _transformDragStartCenterY = startTransform.CenterY;
        _transformDragStartBaseWidth = dragBox.BaseWidth;
        _transformDragStartBaseHeight = dragBox.BaseHeight;
        _transformDragEffectiveWidth = dragBox.EffectiveWidth;
        _transformDragEffectiveHeight = dragBox.EffectiveHeight;
        _transformDragRotation = dragBox.RotationDegrees;
        _transformDragVisualOffsetX = dragBox.VisualCenterOffsetX;
        _transformDragVisualOffsetY = dragBox.VisualCenterOffsetY;
        _transformDragLetterbox = dragBox.Letterbox;
        _transformDragPictureFrame = frame;
        _transformSnapGuideX = null;
        _transformSnapGuideY = null;
        _transformDragUsesTextFontScale = false;
        _transformDragStartFontScale = 1.0;
        _transformDragStartTextStyle = null;
        _transformDragMinScaleFactor = PreviewTransformResize.DefaultMinScale;
        _transformDragMaxScaleFactor = PreviewTransformResize.DefaultMaxScale;

        if (hitHandle != PreviewTransformHandle.None)
        {
            ConfigureResizeStartState(clip, timeline, startTransform, dragBox, sourceSize);
            ApplyPreviewCursor(PreviewTransformHandles.CursorForHandle(hitHandle, dragBox.RotationDegrees));
        }
        else
        {
            ApplyPreviewCursor(PreviewTransformCursor.Move);
        }

        if (pointer is not null)
            PreviewCanvasGrid.CapturePointer(pointer);
        RenderTransformOverlayBox(dragBox);
        return true;
    }

    private void PreviewCanvasGrid_PointerMoved(object sender, PointerRoutedEventArgs e)
    {
        if (_transformDragging)
        {
            if (e.Pointer.PointerId != _transformDragPointerId)
                return;

            ApplyTransformDragMove(e.GetCurrentPoint(PreviewCanvasGrid).Position);
            e.Handled = true;
            return;
        }

        if (!_tabs.IsTimeline || IsCaptionOverlayActive || _session is null || string.IsNullOrEmpty(_armedTransformClipId))
            return;

        UpdateTransformHover(e.GetCurrentPoint(PreviewCanvasGrid).Position);
    }

    private void PreviewCanvasGrid_PointerExited(object sender, PointerRoutedEventArgs e)
    {
        if (_transformDragging)
            return;

        if (_hoveredTransformHandle != PreviewTransformHandle.None)
        {
            _hoveredTransformHandle = PreviewTransformHandle.None;
            SyncTransformOverlay();
        }
        ResetPreviewCursor();
    }

    private void PreviewCanvasGrid_PointerReleased(object sender, PointerRoutedEventArgs e)
    {
        if (!_transformDragging || e.Pointer.PointerId != _transformDragPointerId)
            return;

        var pos = e.GetCurrentPoint(PreviewCanvasGrid).Position;
        ApplyTransformDragMove(pos);
        FinishTransformDrag(
            commit: true, releasePointer: e.Pointer, disarmAfter: false, notify: true, resetHoverAndCursor: false);
        UpdateTransformHover(pos);
        e.Handled = true;
    }

    private void PreviewCanvasGrid_PointerCanceled(object sender, PointerRoutedEventArgs e)
    {
        if (!_transformDragging || e.Pointer.PointerId != _transformDragPointerId)
            return;

        FinishTransformDrag(commit: false, releasePointer: e.Pointer, disarmAfter: false, notify: true);
        e.Handled = true;
    }

    private void PreviewCanvasGrid_PointerCaptureLost(object sender, PointerRoutedEventArgs e)
    {
        if (!_transformDragging || e.Pointer.PointerId != _transformDragPointerId)
            return;

        FinishTransformDrag(commit: false, releasePointer: null, disarmAfter: false, notify: true);
    }

    private void ApplyTransformDragMove(Point position, bool? altBypassOverride = null)
    {
        if (!_transformDragging || _session is null || string.IsNullOrEmpty(_armedTransformClipId))
            return;

        var dx = position.X - _transformDragStartPoint.X;
        var dy = position.Y - _transformDragStartPoint.Y;
        if (!_transformDragLive.IsActive
            && Math.Abs(dx) < AppTheme.Spacing.Hairline
            && Math.Abs(dy) < AppTheme.Spacing.Hairline)
        {
            return;
        }

        var clip = FindTimelineClip(_armedTransformClipId);
        if (clip is null)
        {
            FinishTransformDrag(commit: false, releasePointer: null, disarmAfter: true, notify: true);
            return;
        }

        if (_transformDragHandle != PreviewTransformHandle.None)
        {
            ApplyTransformHandleResize(clip, dx, dy, altBypassOverride);
            return;
        }

        var result = PreviewTransformDrag.Compute(
            _transformDragStartCenterX,
            _transformDragStartCenterY,
            _transformDragEffectiveWidth,
            _transformDragEffectiveHeight,
            _transformDragRotation,
            dx,
            dy,
            _transformDragLetterbox,
            bypassSnap: altBypassOverride ?? IsAltKeyDown(),
            visualCenterOffsetX: _transformDragVisualOffsetX,
            visualCenterOffsetY: _transformDragVisualOffsetY);

        var current = clip.TransformAt(_transformDragPictureFrame);
        var positionChanged = Math.Abs(result.CenterX - current.CenterX) > 1e-9
            || Math.Abs(result.CenterY - current.CenterY) > 1e-9;
        var guidesChanged = _transformSnapGuideX != result.SnapGuideX
            || _transformSnapGuideY != result.SnapGuideY;
        if (!positionChanged && !guidesChanged)
            return;

        _transformSnapGuideX = result.SnapGuideX;
        _transformSnapGuideY = result.SnapGuideY;

        if (positionChanged)
        {
            // Begin ClipLiveEdit only once position genuinely changes so a snapped zero-delta drag
            // never clears the redo stack or fires a spurious rollback/refresh on release.
            if (!_transformDragLive.IsActive)
                _transformDragLive.Begin(_session);

            _transformDragLive.Mutate(() =>
                KeyframeCommands.WritePositionCenterInPlace(
                    clip, _transformDragPictureFrame, result.CenterX, result.CenterY));

            TriggerLiveTransformPreview(clip.Id);
        }
        else
        {
            SyncTransformOverlay();
        }
    }

    private void ApplyTransformHandleResize(Clip clip, double dx, double dy, bool? altBypassOverride)
    {
        var result = PreviewTransformResize.Compute(
            _transformDragHandle,
            _transformDragStartCenterX,
            _transformDragStartCenterY,
            _transformDragStartBaseWidth,
            _transformDragStartBaseHeight,
            _transformDragEffectiveWidth,
            _transformDragEffectiveHeight,
            _transformDragRotation,
            dx,
            dy,
            _transformDragLetterbox,
            minScaleFactor: _transformDragMinScaleFactor,
            maxScaleFactor: _transformDragMaxScaleFactor,
            bypassSnap: altBypassOverride ?? IsAltKeyDown(),
            visualCenterOffsetX: _transformDragVisualOffsetX,
            visualCenterOffsetY: _transformDragVisualOffsetY);

        var current = clip.TransformAt(_transformDragPictureFrame);
        var targetFontScale = _transformDragUsesTextFontScale ? ComputeTargetTextFontScale(result.ScaleFactor) : 0.0;
        bool transformChanged;
        if (_transformDragLive.IsActive)
        {
            var currentFontScale = _transformDragUsesTextFontScale ? ReadClipTextStyle(clip).FontScale : 0.0;
            transformChanged = Math.Abs(result.Width - current.Width) > 1e-9
                || Math.Abs(result.Height - current.Height) > 1e-9
                || Math.Abs(result.CenterX - current.CenterX) > 1e-9
                || Math.Abs(result.CenterY - current.CenterY) > 1e-9
                || (_transformDragUsesTextFontScale && Math.Abs(targetFontScale - currentFontScale) > 1e-9);
        }
        else
        {
            // Before ClipLiveEdit starts, compare against drag-start scale/center so a snapped zero-move
            // drag (even on a clip whose raw Transform box differed from its FitInBox size) never dirties undo.
            transformChanged = Math.Abs(result.ScaleFactor - 1.0) > 1e-9
                || Math.Abs(result.CenterX - _transformDragStartCenterX) > 1e-9
                || Math.Abs(result.CenterY - _transformDragStartCenterY) > 1e-9;
        }

        var guidesChanged = _transformSnapGuideX != result.SnapGuideX
            || _transformSnapGuideY != result.SnapGuideY;
        if (!transformChanged && !guidesChanged)
            return;

        _transformSnapGuideX = result.SnapGuideX;
        _transformSnapGuideY = result.SnapGuideY;

        if (transformChanged)
        {
            if (!_transformDragLive.IsActive)
                _transformDragLive.Begin(_session!);

            _transformDragLive.Mutate(() =>
            {
                if (_transformDragUsesTextFontScale)
                {
                    var style = _transformDragStartTextStyle ?? new TextStyle();
                    style.FontScale = targetFontScale;
                    clip.TextStyle = JsonSerializer.SerializeToElement(style, JsonOptions.ForProject);
                }

                KeyframeCommands.WriteScaleSizeInPlace(clip, _transformDragPictureFrame, result.Width, result.Height);
                KeyframeCommands.WritePositionCenterInPlace(clip, _transformDragPictureFrame, result.CenterX, result.CenterY);
            });

            TriggerLiveTransformPreview(clip.Id);
        }
        else
        {
            SyncTransformOverlay();
        }
    }

    private void TriggerLiveTransformPreview(string clipId)
    {
        var decodeWasBusy = _decodeBusy;
        InvalidateCurrentFrame();
        if (decodeWasBusy)
        {
            // DrainPendingFrame drops same-frame invalidations once the in-flight decode sets
            // _displayFrame = PlayheadFrame. Re-trigger once that decode completes without
            // cancelling in-flight composites during continuous motion.
            _transformDragFrameDirty = true;
            ScheduleTransformDragRefresh();
        }
        else
        {
            _transformDragFrameDirty = false;
        }
        ClipTransformPreviewing?.Invoke(this, clipId);
    }

    private void ConfigureResizeStartState(
        Clip clip,
        Timeline timeline,
        Temno.Core.Models.Transform startTransform,
        PreviewOverlayBox dragBox,
        Func<Clip, (int Width, int Height)?> sourceSize)
    {
        var isText = clip.MediaType is not (ClipType.audio or ClipType.subtitle)
            && (clip.MediaType == ClipType.text || !string.IsNullOrEmpty(clip.TextContent));
        if (isText)
        {
            var style = ReadClipTextStyle(clip);
            var baseFontScale = style.FontScale > 0 && double.IsFinite(style.FontScale) ? style.FontScale : 1.0;
            if (clip.ScaleTrack is { IsActive: true })
            {
                var startScale = clip.Transform.Width > 1e-6
                    ? baseFontScale * (startTransform.Width / clip.Transform.Width)
                    : baseFontScale;
                (_transformDragMinScaleFactor, _transformDragMaxScaleFactor) =
                    PreviewTransformResize.ComputeScaleBounds(startScale, dragBox.BaseWidth, dragBox.BaseHeight);
            }
            else
            {
                _transformDragUsesTextFontScale = true;
                _transformDragStartFontScale = baseFontScale;
                _transformDragStartTextStyle = style;
                (_transformDragMinScaleFactor, _transformDragMaxScaleFactor) =
                    PreviewTransformResize.ComputeScaleBounds(baseFontScale, dragBox.BaseWidth, dragBox.BaseHeight);
            }
            return;
        }

        var fit = sourceSize(clip) is { Width: > 0, Height: > 0 } dims
            ? LayoutEngine.FitTransform(dims.Width, dims.Height, timeline.Width, timeline.Height)
            : new Temno.Core.Models.Transform();
        var mediaStartScale = fit.Width > 1e-6 ? dragBox.BaseWidth / fit.Width : 1.0;
        (_transformDragMinScaleFactor, _transformDragMaxScaleFactor) =
            PreviewTransformResize.ComputeScaleBounds(mediaStartScale, dragBox.BaseWidth, dragBox.BaseHeight);
    }

    private double ComputeTargetTextFontScale(double scaleFactor)
    {
        var minScale = Math.Min(PreviewTransformResize.DefaultMinScale, _transformDragStartFontScale);
        var maxScale = Math.Max(PreviewTransformResize.DefaultMaxScale, _transformDragStartFontScale);
        return Math.Clamp(_transformDragStartFontScale * scaleFactor, minScale, maxScale);
    }

    private static TextStyle ReadClipTextStyle(Clip clip)
    {
        if (clip.TextStyle is not { ValueKind: JsonValueKind.Object } el)
            return new TextStyle();
        try
        {
            return JsonSerializer.Deserialize<TextStyle>(el.GetRawText(), JsonOptions.ForProject) ?? new TextStyle();
        }
        catch (JsonException)
        {
            return new TextStyle();
        }
    }

    private void UpdateTransformHover(Point pos)
    {
        if (!_tabs.IsTimeline || IsCaptionOverlayActive || _session is null || string.IsNullOrEmpty(_armedTransformClipId))
        {
            if (_hoveredTransformHandle != PreviewTransformHandle.None)
                _hoveredTransformHandle = PreviewTransformHandle.None;
            ResetPreviewCursor();
            return;
        }

        var viewW = PreviewCanvasGrid.ActualWidth;
        var viewH = PreviewCanvasGrid.ActualHeight;
        if (viewW <= 0 || viewH <= 0
            || pos.X < 0 || pos.Y < 0 || pos.X > viewW || pos.Y > viewH)
        {
            if (_hoveredTransformHandle != PreviewTransformHandle.None)
            {
                _hoveredTransformHandle = PreviewTransformHandle.None;
                SyncTransformOverlay();
            }
            ResetPreviewCursor();
            return;
        }

        var timeline = _session.ActiveTimeline;
        var frame = CurrentPictureFrame(timeline);
        var sourceSize = CreateTransformSourceSizeResolver(_session);
        var box = PreviewHitTester.TryGetOverlayBox(timeline, _armedTransformClipId, frame, viewW, viewH, sourceSize);
        if (box is not { } activeBox)
        {
            if (_hoveredTransformHandle != PreviewTransformHandle.None)
                _hoveredTransformHandle = PreviewTransformHandle.None;
            ResetPreviewCursor();
            return;
        }

        var hovered = PreviewTransformHandles.HitTest(
            activeBox,
            pos.X,
            pos.Y,
            PreviewTransformHandles.DefaultHitRadius,
            viewW,
            viewH,
            TransformHandleVisualRadius);

        if (hovered != _hoveredTransformHandle)
        {
            _hoveredTransformHandle = hovered;
            RenderTransformOverlayBox(activeBox);
        }

        if (hovered != PreviewTransformHandle.None)
            ApplyPreviewCursor(PreviewTransformHandles.CursorForHandle(hovered, activeBox.RotationDegrees));
        else if (activeBox.ContainsViewPoint(pos.X, pos.Y))
            ApplyPreviewCursor(PreviewTransformCursor.Move);
        else
            ResetPreviewCursor();
    }

    private void ApplyPreviewCursor(PreviewTransformCursor cursor)
    {
        var shape = cursor switch
        {
            PreviewTransformCursor.Move => InputSystemCursorShape.SizeAll,
            PreviewTransformCursor.ResizeWestEast => InputSystemCursorShape.SizeWestEast,
            PreviewTransformCursor.ResizeNorthSouth => InputSystemCursorShape.SizeNorthSouth,
            PreviewTransformCursor.ResizeNorthWestSouthEast => InputSystemCursorShape.SizeNorthwestSoutheast,
            PreviewTransformCursor.ResizeNorthEastSouthWest => InputSystemCursorShape.SizeNortheastSouthwest,
            _ => InputSystemCursorShape.Arrow,
        };
        if (_previewCursorShape == shape)
            return;

        _previewCursorShape = shape;
        if (shape == InputSystemCursorShape.Arrow || _resourcesDisposed)
        {
            // Restore default cursor inheritance so child controls outside PreviewCanvasGrid
            // (tab bar, scrub bar, transport bar) are never overridden.
            ProtectedCursor = null;
            return;
        }

        if (!_previewCursors.TryGetValue(shape, out var cached))
        {
            cached = InputSystemCursor.Create(shape);
            _previewCursors[shape] = cached;
        }
        ProtectedCursor = cached;
    }

    private void ResetPreviewCursor()
        => ApplyPreviewCursor(PreviewTransformCursor.Arrow);

    private void DisposePreviewCursors()
    {
        _previewCursorShape = InputSystemCursorShape.Arrow;
        ProtectedCursor = null;
        foreach (var cursor in _previewCursors.Values)
            cursor.Dispose();
        _previewCursors.Clear();
    }

    private void ScheduleTransformDragRefresh()
    {
        if (_resourcesDisposed) return;
        if (_transformDragRefreshTimer is null)
        {
            _transformDragRefreshTimer = DispatcherQueue.CreateTimer();
            _transformDragRefreshTimer.Interval = TimeSpan.FromMilliseconds(25);
            _transformDragRefreshTimer.IsRepeating = false;
            _transformDragRefreshTimer.Tick += TransformDragRefreshTimer_Tick;
        }
        if (!_transformDragRefreshTimer.IsRunning)
            _transformDragRefreshTimer.Start();
    }

    private void TransformDragRefreshTimer_Tick(DispatcherQueueTimer sender, object args)
    {
        if (_resourcesDisposed || (!_transformDragging && !_transformDragLive.IsActive))
        {
            _transformDragFrameDirty = false;
            return;
        }

        if (!_transformDragFrameDirty)
            return;

        if (_decodeBusy)
        {
            sender.Start();
            return;
        }

        _transformDragFrameDirty = false;
        InvalidateCurrentFrame();
    }

    private void StopTransformDragRefreshTimer()
    {
        _transformDragFrameDirty = false;
        if (_transformDragRefreshTimer is null) return;
        _transformDragRefreshTimer.Stop();
        _transformDragRefreshTimer.Tick -= TransformDragRefreshTimer_Tick;
        _transformDragRefreshTimer = null;
    }

    private void FinishTransformDrag(
        bool commit,
        Pointer? releasePointer,
        bool disarmAfter,
        bool notify,
        bool resetHoverAndCursor = true)
    {
        var clipId = _armedTransformClipId;
        var hadLiveEdit = _transformDragLive.IsActive;

        // Clear _transformDragging before releasing pointer capture so the synchronous
        // PointerCaptureLost callback does not misread a completed drag as a cancellation.
        _transformDragging = false;
        _transformDragHandle = PreviewTransformHandle.None;
        _transformDragStartTextStyle = null;
        _transformDragPointerId = 0;
        _transformSnapGuideX = null;
        _transformSnapGuideY = null;
        StopTransformDragRefreshTimer();

        if (releasePointer is not null)
            PreviewCanvasGrid.ReleasePointerCapture(releasePointer);
        else
            PreviewCanvasGrid.ReleasePointerCaptures();

        if (hadLiveEdit)
            _transformDragLive.End(keep: commit);

        if (disarmAfter)
            _armedTransformClipId = null;

        if (disarmAfter || resetHoverAndCursor)
        {
            _hoveredTransformHandle = PreviewTransformHandle.None;
            ResetPreviewCursor();
        }

        SyncTransformOverlay();

        if (!notify || !hadLiveEdit || string.IsNullOrEmpty(clipId))
            return;

        if (commit)
            ClipTransformCommitted?.Invoke(this, clipId);
        else
            ClipTransformCanceled?.Invoke(this, clipId);
    }

    private void SyncTransformOverlay()
    {
        if (TransformOverlay is null)
            return;

        if (!_tabs.IsTimeline || IsCaptionOverlayActive || _session is null || string.IsNullOrEmpty(_armedTransformClipId))
        {
            if (!_transformDragging && !_transformDragLive.IsActive)
            {
                _armedTransformClipId = null;
                _hoveredTransformHandle = PreviewTransformHandle.None;
                ResetPreviewCursor();
            }
            HideTransformOverlayVisuals();
            return;
        }

        var viewW = PreviewCanvasGrid.ActualWidth;
        var viewH = PreviewCanvasGrid.ActualHeight;
        if (viewW <= 0 || viewH <= 0)
        {
            // Layout collapsed transiently (minimize/reparent); keep armed state until sized again.
            HideTransformOverlayVisuals();
            return;
        }

        var timeline = _session.ActiveTimeline;
        var frame = _transformDragging ? _transformDragPictureFrame : CurrentPictureFrame(timeline);
        var sourceSize = CreateTransformSourceSizeResolver(_session);
        var box = PreviewHitTester.TryGetOverlayBox(timeline, _armedTransformClipId, frame, viewW, viewH, sourceSize);
        if (box is not { } activeBox)
        {
            if (!_transformDragging && !_transformDragLive.IsActive)
            {
                _armedTransformClipId = null;
                _hoveredTransformHandle = PreviewTransformHandle.None;
                ResetPreviewCursor();
            }
            _transformSnapGuideX = null;
            _transformSnapGuideY = null;
            HideTransformOverlayVisuals();
            return;
        }

        RenderTransformOverlayBox(activeBox);
    }

    private void RenderTransformOverlayBox(PreviewOverlayBox box)
    {
        if (TransformOverlay is null)
            return;

        var viewW = PreviewCanvasGrid.ActualWidth;
        var viewH = PreviewCanvasGrid.ActualHeight;
        if (viewW <= 0 || viewH <= 0 || box.Letterbox.IsEmpty)
        {
            HideTransformOverlayVisuals();
            return;
        }

        TransformOverlay.Children.Clear();
        TransformOverlay.Clip = new RectangleGeometry { Rect = new Rect(0, 0, viewW, viewH) };

        var lb = box.Letterbox;
        if (_transformDragging)
        {
            var guideThickness = AppTheme.BorderWidth.Thin;
            if (_transformSnapGuideX is { } snapX)
            {
                var x = Math.Clamp(
                    lb.X + snapX * lb.Width - guideThickness / 2.0,
                    lb.X,
                    Math.Max(lb.X, lb.Right - guideThickness));
                var vGuide = new Border
                {
                    Width = guideThickness,
                    Height = lb.Height,
                    Background = AppTheme.Accent.TimecodeBrush,
                    Opacity = AppTheme.Opacity.Prominent,
                    IsHitTestVisible = false,
                };
                Canvas.SetLeft(vGuide, x);
                Canvas.SetTop(vGuide, lb.Y);
                TransformOverlay.Children.Add(vGuide);
            }

            if (_transformSnapGuideY is { } snapY)
            {
                var y = Math.Clamp(
                    lb.Y + snapY * lb.Height - guideThickness / 2.0,
                    lb.Y,
                    Math.Max(lb.Y, lb.Bottom - guideThickness));
                var hGuide = new Border
                {
                    Width = lb.Width,
                    Height = guideThickness,
                    Background = AppTheme.Accent.TimecodeBrush,
                    Opacity = AppTheme.Opacity.Prominent,
                    IsHitTestVisible = false,
                };
                Canvas.SetLeft(hGuide, lb.X);
                Canvas.SetTop(hGuide, y);
                TransformOverlay.Children.Add(hGuide);
            }
        }

        var stroke = AppTheme.BorderWidth.Medium;
        var boxW = Math.Max(stroke * 2, box.Width);
        var boxH = Math.Max(stroke * 2, box.Height);
        var outlineBrush = _transformDragging ? AppTheme.Accent.ReadableBrush : AppTheme.Accent.BrandBrush;
        var outline = new Border
        {
            Width = boxW,
            Height = boxH,
            BorderBrush = outlineBrush,
            BorderThickness = new Thickness(stroke),
            Background = null,
            IsHitTestVisible = false,
            RenderTransformOrigin = new Point(0.5, 0.5),
            RenderTransform = Math.Abs(box.RotationDegrees) > PreviewTransformDrag.RotationSnapEpsilon
                ? new RotateTransform { Angle = box.RotationDegrees }
                : null,
        };
        Canvas.SetLeft(outline, box.CenterX - boxW / 2.0);
        Canvas.SetTop(outline, box.CenterY - boxH / 2.0);
        TransformOverlay.Children.Add(outline);

        // 8 perimeter control points (4 corners + 4 edge midpoints), drawn above the border line
        // so the crisp circular fills cleanly break the stroke at each point (Premiere reference).
        var highlightedHandle = _transformDragging ? _transformDragHandle : _hoveredTransformHandle;
        var handlePoints = PreviewTransformHandles.GetHandlePoints(
            box, viewW, viewH, TransformHandleVisualRadius);
        for (var i = 0; i < handlePoints.Length; i++)
        {
            var pt = handlePoints[i];
            var isHighlighted = pt.Handle == highlightedHandle;
            var dot = new Ellipse
            {
                Width = TransformHandleVisualSize,
                Height = TransformHandleVisualSize,
                Fill = isHighlighted ? AppTheme.Accent.BrandBrush : AppTheme.Text.PrimaryBrush,
                Stroke = isHighlighted ? AppTheme.Text.PrimaryBrush : outlineBrush,
                StrokeThickness = stroke,
                IsHitTestVisible = false,
            };
            Canvas.SetLeft(dot, pt.X - TransformHandleVisualRadius);
            Canvas.SetTop(dot, pt.Y - TransformHandleVisualRadius);
            TransformOverlay.Children.Add(dot);
        }

        TransformOverlay.Visibility = Visibility.Visible;
        AutomationProperties.SetHelpText(
            TransformOverlay,
            "Direct transform active. Drag to position, drag any of the 8 handles to resize, hold Alt to disable snapping, press Escape to dismiss. Not included in export or capture.");
    }

    private void HideTransformOverlayVisuals()
    {
        if (TransformOverlay is null)
            return;

        TransformOverlay.Children.Clear();
        TransformOverlay.Visibility = Visibility.Collapsed;
        AutomationProperties.SetHelpText(
            TransformOverlay,
            "Direct clip placement overlay. Not included in export or capture.");
    }

    private static bool IsAltKeyDown()
        => IsTransformKeyDown(Windows.System.VirtualKey.Menu)
            || IsTransformKeyDown(Windows.System.VirtualKey.LeftMenu)
            || IsTransformKeyDown(Windows.System.VirtualKey.RightMenu);

    private static bool IsTransformKeyDown(Windows.System.VirtualKey key)
        => Microsoft.UI.Input.InputKeyboardSource.GetKeyStateForCurrentThread(key)
            .HasFlag(Windows.UI.Core.CoreVirtualKeyStates.Down);

    // --- WP-456: env-gated verification probe (TEMNO_PREVIEW_PROBE) -------------------------
    // Strictly inactive when TEMNO_PREVIEW_PROBE is unset (no timer, no filesystem polling).
    // Drives the exact shared handlers above for isolated-desktop live verification receipts,
    // matching WP-320's TimelineControl.TrimProbe.cs pattern.

    private void StartPreviewProbePoll()
    {
        if (string.IsNullOrWhiteSpace(PreviewProbePrefix))
            return;

        _previewProbeTimer = DispatcherQueue.CreateTimer();
        _previewProbeTimer.Interval = TimeSpan.FromMilliseconds(80);
        _previewProbeTimer.IsRepeating = true;
        _previewProbeTimer.Tick += PreviewProbeTimer_Tick;
        _previewProbeTimer.Start();
    }

    private void StopPreviewProbePoll()
    {
        if (_previewProbeTimer is null)
            return;

        _previewProbeTimer.Stop();
        _previewProbeTimer.Tick -= PreviewProbeTimer_Tick;
        _previewProbeTimer = null;
    }

    private void PreviewProbeTimer_Tick(DispatcherQueueTimer sender, object args)
    {
        if (_resourcesDisposed || _session is null || XamlRoot is null || string.IsNullOrWhiteSpace(PreviewProbePrefix))
            return;

        var cmdPath = PreviewProbePrefix + ".cmd";
        if (!File.Exists(cmdPath))
            return;

        string commandLine;
        try
        {
            commandLine = File.ReadAllText(cmdPath).Trim();
            File.Delete(cmdPath);
        }
        catch (IOException)
        {
            return;
        }

        string? error = null;
        try
        {
            ExecutePreviewProbeCommand(commandLine);
        }
        catch (Exception ex)
        {
            error = ex.Message;
        }

        WritePreviewProbeAck(error);
    }

    private void ExecutePreviewProbeCommand(string commandLine)
    {
        if (_session is null || string.IsNullOrWhiteSpace(commandLine))
            return;

        var parts = commandLine.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0)
            return;

        var verb = parts[0].ToLowerInvariant();
        switch (verb)
        {
            case "state":
                return;

            case "doubletap":
                HandlePreviewDoubleTap(ProbeNormalizedToViewPoint(parts));
                return;

            case "hover":
                UpdateTransformHover(ProbeNormalizedToViewPoint(parts));
                return;

            case "hover-view":
                UpdateTransformHover(ProbeViewPoint(parts));
                return;

            case "press":
                HandleTransformPointerPress(ProbeNormalizedToViewPoint(parts), pointer: null);
                return;

            case "press-view":
                HandleTransformPointerPress(ProbeViewPoint(parts), pointer: null);
                return;

            case "move":
                ApplyTransformDragMove(ProbeNormalizedToViewPoint(parts), ParseProbeAltFlag(parts, 3));
                return;

            case "move-view":
                ApplyTransformDragMove(ProbeViewPoint(parts), ParseProbeAltFlag(parts, 3));
                return;

            case "release":
            {
                var pt = ProbeNormalizedToViewPoint(parts);
                var alt = ParseProbeAltFlag(parts, 3);
                if (_transformDragging)
                {
                    ApplyTransformDragMove(pt, alt);
                    FinishTransformDrag(
                        commit: true, releasePointer: null, disarmAfter: false, notify: true, resetHoverAndCursor: false);
                    UpdateTransformHover(pt);
                }
                return;
            }

            case "release-view":
            {
                var pt = ProbeViewPoint(parts);
                var alt = ParseProbeAltFlag(parts, 3);
                if (_transformDragging)
                {
                    ApplyTransformDragMove(pt, alt);
                    FinishTransformDrag(
                        commit: true, releasePointer: null, disarmAfter: false, notify: true, resetHoverAndCursor: false);
                    UpdateTransformHover(pt);
                }
                return;
            }

            case "escape":
                TryHandleEscape();
                return;

            case "captions-show":
            {
                var tl = _session.ActiveTimeline;
                ShowCaptionOverlay(
                    "Sample caption",
                    new TextStyle(),
                    new Temno.Core.Models.Transform
                    {
                        CenterX = 0.5,
                        CenterY = 0.85,
                        Width = 0.6,
                        Height = 0.12,
                    },
                    animation: null,
                    canvasWidth: Math.Max(1, tl.Width),
                    canvasHeight: Math.Max(1, tl.Height));
                return;
            }

            case "captions-hide":
                HideCaptionOverlay();
                return;

            case "source-open":
            {
                if (parts.Length < 2)
                    throw new ArgumentException("source-open requires <mediaId>.");
                var idArg = parts[1];
                var entry = _session.Resolver.Entry(idArg)
                    ?? _session.Manifest.Entries.FirstOrDefault(e =>
                        string.Equals(e.Id, idArg, StringComparison.OrdinalIgnoreCase)
                        || e.Id.StartsWith(idArg, StringComparison.OrdinalIgnoreCase));
                var mediaId = entry?.Id ?? idArg;
                var name = string.IsNullOrWhiteSpace(entry?.Name) ? mediaId : entry.Name;
                OpenSourceTab(mediaId, name, entry?.Type ?? ClipType.video, entry?.Duration ?? 0);
                return;
            }

            case "timeline-tab":
                ActivateTimelineTab();
                return;

            default:
                throw new ArgumentException($"Unknown preview probe command: {verb}");
        }
    }

    private Point ProbeViewPoint(string[] parts)
    {
        if (parts.Length < 3)
            throw new ArgumentException($"{parts[0]} requires <vx> <vy>.");
        var vx = double.Parse(parts[1], CultureInfo.InvariantCulture);
        var vy = double.Parse(parts[2], CultureInfo.InvariantCulture);
        return new Point(vx, vy);
    }

    private Point ProbeNormalizedToViewPoint(string[] parts)
    {
        if (parts.Length < 3)
            throw new ArgumentException($"{parts[0]} requires <nx> <ny>.");
        var nx = double.Parse(parts[1], CultureInfo.InvariantCulture);
        var ny = double.Parse(parts[2], CultureInfo.InvariantCulture);
        var tl = _session!.ActiveTimeline;
        var lb = PreviewHitTester.LetterboxRect(
            PreviewCanvasGrid.ActualWidth,
            PreviewCanvasGrid.ActualHeight,
            tl.Width,
            tl.Height);
        return new Point(lb.X + nx * lb.Width, lb.Y + ny * lb.Height);
    }

    private static bool ParseProbeAltFlag(string[] parts, int index)
        => parts.Length > index
            && (parts[index].Equals("alt", StringComparison.OrdinalIgnoreCase)
                || parts[index].Equals("true", StringComparison.OrdinalIgnoreCase)
                || parts[index].Equals("1", StringComparison.Ordinal));

    private void WritePreviewProbeAck(string? error)
    {
        if (string.IsNullOrWhiteSpace(PreviewProbePrefix) || _session is null)
            return;

        var timeline = _session.ActiveTimeline;
        var frame = CurrentPictureFrame(timeline);
        var viewW = PreviewCanvasGrid.ActualWidth;
        var viewH = PreviewCanvasGrid.ActualHeight;
        var lb = PreviewHitTester.LetterboxRect(viewW, viewH, timeline.Width, timeline.Height);

        var handleList = new List<object>();
        if (!string.IsNullOrEmpty(_armedTransformClipId)
            && PreviewHitTester.TryGetOverlayBox(
                timeline,
                _armedTransformClipId,
                frame,
                viewW,
                viewH,
                CreateTransformSourceSizeResolver(_session)) is { } armedBox)
        {
            foreach (var pt in PreviewTransformHandles.GetHandlePoints(
                armedBox, viewW, viewH, TransformHandleVisualRadius))
            {
                handleList.Add(new
                {
                    name = pt.Handle.ToString(),
                    x = pt.X,
                    y = pt.Y,
                    rawX = pt.RawX,
                    rawY = pt.RawY,
                    nx = lb.Width > 0 ? (pt.X - lb.X) / lb.Width : 0.0,
                    ny = lb.Height > 0 ? (pt.Y - lb.Y) / lb.Height : 0.0,
                });
            }
        }

        var visualHandleCount = TransformOverlay?.Children.OfType<Ellipse>().Count() ?? 0;

        var clips = new List<object>();
        foreach (var track in timeline.Tracks)
        {
            foreach (var clip in track.Clips)
            {
                var sampled = clip.TransformAt(frame);
                var keyframes = clip.PositionTrack?.Keyframes is { Count: > 0 } kfs
                    ? kfs.Select(kf => (object)new { frame = kf.Frame, x = kf.Value.A, y = kf.Value.B }).ToList()
                    : [];
                var scaleKeyframes = clip.ScaleTrack?.Keyframes is { Count: > 0 } skfs
                    ? skfs.Select(kf => (object)new { frame = kf.Frame, w = kf.Value.A, h = kf.Value.B }).ToList()
                    : [];
                double? fontScale = clip.MediaType == ClipType.text || !string.IsNullOrEmpty(clip.TextContent)
                    ? ReadClipTextStyle(clip).FontScale
                    : null;
                clips.Add(new
                {
                    id = clip.Id,
                    centerX = sampled.CenterX,
                    centerY = sampled.CenterY,
                    width = sampled.Width,
                    height = sampled.Height,
                    rotation = sampled.Rotation,
                    fontScale,
                    positionTrackActive = clip.PositionTrack is { IsActive: true },
                    positionKeyframes = keyframes,
                    scaleTrackActive = clip.ScaleTrack is { IsActive: true },
                    scaleKeyframes,
                });
            }
        }

        var payload = new
        {
            armedClipId = _armedTransformClipId,
            isDragging = IsTransformDragActive,
            activeHandle = _transformDragHandle.ToString(),
            hoveredHandle = _hoveredTransformHandle.ToString(),
            cursor = _previewCursorShape.ToString(),
            overlayVisible = TransformOverlay is { Visibility: Visibility.Visible },
            visualHandleCount,
            handles = handleList,
            snapGuideX = _transformSnapGuideX,
            snapGuideY = _transformSnapGuideY,
            canUndo = _session.CanUndo(),
            canRedo = _session.CanRedo(),
            isTimelineMonitor = _tabs.IsTimeline,
            captionOverlayActive = IsCaptionOverlayActive,
            viewport = new { w = viewW, h = viewH },
            letterbox = new { x = lb.X, y = lb.Y, w = lb.Width, h = lb.Height },
            clips,
            error,
        };

        var ackPath = PreviewProbePrefix + ".ack";
        var tmpPath = ackPath + ".tmp";
        try
        {
            var json = JsonSerializer.Serialize(payload, new JsonSerializerOptions { WriteIndented = true });
            File.WriteAllText(tmpPath, json);
            File.Move(tmpPath, ackPath, overwrite: true);
        }
        catch (IOException)
        {
            // Verification harness read collision; ignore best-effort temp file.
        }
    }
}
