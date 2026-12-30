using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using Temno.App.Theme;
using Temno.Core.Models;
using Temno.Core.Preview;
using Temno.Core.Session;
using Windows.Foundation;

namespace Temno.App.Controls;

/// <summary>
/// What the Program monitor's mask editor works on: an existing mask (<see cref="MaskId"/>), or a
/// new path being drawn with the pen (<see cref="DrawShape"/> = path). <see cref="EffectId"/> null
/// means a clip mask. Rectangles and ellipses are added centred and then dragged into place.
/// </summary>
public sealed record MaskEditTarget(string ClipId, string? EffectId, string? MaskId, string? DrawShape = null);

/// <summary>
/// Drawing and editing masks in the Program monitor. The overlay is a sibling of the
/// transform overlay: never captured into a frame or an export. One gesture is one undo step.
/// </summary>
public sealed partial class PreviewHostControl
{
    private const double MaskHandleSize = AppTheme.Spacing.SmMd;
    private const double MaskHitRadius = AppTheme.Spacing.Sm;
    private const double MaskRotateReach = AppTheme.Spacing.Xl;

    private enum MaskDragKind { None, Move, Corner, EdgeX, EdgeY, Rotate, Vertex }

    private Canvas? _maskOverlay;
    private MaskEditTarget? _maskTarget;
    private readonly ClipLiveEdit _maskLive = new();
    private MaskDragKind _maskDrag;
    private int _maskDragIndex;
    private bool _maskDragCurve;
    private (double U, double V) _maskDragStart;
    private Point _maskDragStartView;
    private MaskGeometry? _maskDragGeometry;
    private double _maskDragStartAngle;
    private int _maskDragRelativeFrame;
    private uint _maskPointerId;
    private List<MaskPoint>? _penPoints;
    private (double U, double V)? _maskCursor;

    /// <summary>The armed mask target changed: armed, a drawn mask got its id, or disarmed (null).</summary>
    public event EventHandler<MaskEditTarget?>? MaskEditorChanged;

    public MaskEditTarget? ArmedMask => _maskTarget;

    private bool IsMaskDragActive => _maskDrag != MaskDragKind.None || _maskLive.IsActive;

    /// <summary>Arms the monitor on <paramref name="target"/>, or disarms it with null.</summary>
    public void ArmMaskEditor(MaskEditTarget? target)
    {
        if (IsMaskDragActive) FinishMaskDrag(commit: true, releasePointer: null);
        _penPoints = null;
        _maskCursor = null;
        _maskTarget = target;
        if (target is not null)
        {
            if (!_tabs.IsTimeline) ActivateTimelineTab();
            DisarmTransformOverlay();
            if (target.DrawShape == Mask.ShapePath) _penPoints = [];
        }
        SyncMaskOverlay();
        MaskEditorChanged?.Invoke(this, target);
    }

    private bool TryMaskContext(out Clip clip, out Mask? mask, out MaskViewMapping mapping, out int relativeFrame)
    {
        clip = null!;
        mask = null;
        mapping = null!;
        relativeFrame = 0;
        if (_maskTarget is not { } target || _session is null || !_tabs.IsTimeline) return false;
        var viewW = PreviewCanvasGrid.ActualWidth;
        var viewH = PreviewCanvasGrid.ActualHeight;
        if (viewW <= 0 || viewH <= 0) return false;
        var timeline = _session.ActiveTimeline;
        var frame = IsMaskDragActive ? _maskDragRelativeFrame : -1;
        var found = FindTimelineClip(target.ClipId);
        if (found is null) return false;
        var pictureFrame = frame >= 0 ? found.StartFrame + frame : CurrentPictureFrame(timeline);
        if (!found.Contains(pictureFrame)) return false;
        var size = CreateTransformSourceSizeResolver(_session)(found);
        if (MaskViewMapping.TryCreate(timeline, found, pictureFrame, viewW, viewH, size) is not { } map) return false;
        clip = found;
        mapping = map;
        relativeFrame = pictureFrame - found.StartFrame;
        if (target.MaskId is { } id)
            mask = MaskCommands.MasksOf(found, target.EffectId)?.FirstOrDefault(m => m.Id == id);
        return true;
    }

    private Canvas EnsureMaskOverlay()
    {
        if (_maskOverlay is not null) return _maskOverlay;
        _maskOverlay = new Canvas
        {
            HorizontalAlignment = HorizontalAlignment.Stretch,
            VerticalAlignment = VerticalAlignment.Stretch,
            IsHitTestVisible = false,
            Visibility = Visibility.Collapsed,
        };
        AutomationProperties.SetName(_maskOverlay, "Preview mask overlay");
        var index = PreviewCanvasGrid.Children.IndexOf(TransformOverlay);
        PreviewCanvasGrid.Children.Insert(index < 0 ? PreviewCanvasGrid.Children.Count : index + 1, _maskOverlay);
        return _maskOverlay;
    }

    private void HideMaskOverlay()
    {
        if (_maskOverlay is null) return;
        _maskOverlay.Children.Clear();
        _maskOverlay.Visibility = Visibility.Collapsed;
    }

    private void SyncMaskOverlay()
    {
        if (_maskTarget is not { } target)
        {
            HideMaskOverlay();
            return;
        }

        var overlay = EnsureMaskOverlay();
        overlay.Children.Clear();
        var viewW = PreviewCanvasGrid.ActualWidth;
        var viewH = PreviewCanvasGrid.ActualHeight;
        overlay.Clip = new RectangleGeometry { Rect = new Rect(0, 0, Math.Max(0, viewW), Math.Max(0, viewH)) };

        if (!TryMaskContext(out var clip, out var armed, out var mapping, out var rel))
        {
            AddMaskHint(overlay, "Move the playhead onto the clip to edit its mask.");
            overlay.Visibility = Visibility.Visible;
            return;
        }

        var stroke = AppTheme.BorderWidth.Medium;
        foreach (var mask in MaskCommands.MasksOf(clip, target.EffectId) ?? [])
        {
            if (ReferenceEquals(mask, armed)) continue;
            AddMaskOutline(overlay, mapping.Outline(mask.Shape, mask.GeometryAt(rel)), AppTheme.Text.TertiaryBrush, AppTheme.BorderWidth.Thin);
        }

        if (target.DrawShape is not null)
        {
            RenderMaskDrawing(overlay, mapping, stroke);
        }
        else if (armed is not null)
        {
            var geometry = armed.GeometryAt(rel);
            var brush = IsMaskDragActive ? AppTheme.Accent.ReadableBrush : AppTheme.Accent.BrandBrush;
            AddMaskOutline(overlay, mapping.Outline(armed.Shape, geometry), brush, stroke);
            foreach (var handle in MaskHandles(armed, geometry, mapping))
            {
                if (handle.Kind == MaskDragKind.Rotate)
                {
                    overlay.Children.Add(new Line
                    {
                        X1 = handle.AnchorX, Y1 = handle.AnchorY, X2 = handle.X, Y2 = handle.Y,
                        Stroke = brush, StrokeThickness = AppTheme.BorderWidth.Thin, IsHitTestVisible = false,
                    });
                }
                if (handle.CurveFrom is { } from)
                {
                    overlay.Children.Add(new Line
                    {
                        X1 = from.X, Y1 = from.Y, X2 = handle.X, Y2 = handle.Y,
                        Stroke = AppTheme.Text.SecondaryBrush, StrokeThickness = AppTheme.BorderWidth.Thin, IsHitTestVisible = false,
                    });
                    continue;
                }
                AddMaskDot(overlay, handle.X, handle.Y, brush, stroke, handle.Kind == MaskDragKind.Rotate);
            }
            AddMaskHint(overlay, armed.Shape == Mask.ShapePath
                ? "Drag inside to move, drag a point to reshape, Alt-drag a point to curve it. Esc to finish."
                : "Drag inside to move, a handle to resize, the top dot to rotate. Esc to finish.");
            if (armed.GeometryTrack is { IsActive: true })
                AddMaskHint(overlay, "Animated: edits set a key at the playhead.", row: 1);
        }

        overlay.Visibility = Visibility.Visible;
        AutomationProperties.SetHelpText(overlay, "Mask editor. Not included in export or capture.");
    }

    private void RenderMaskDrawing(Canvas overlay, MaskViewMapping mapping, double stroke)
    {
        var brush = AppTheme.Accent.BrandBrush;
        {
            var points = (_penPoints ?? []).Select(p => mapping.PictureToView(p.X, p.Y)).ToList();
            if (_maskCursor is { } cursor && points.Count > 0)
            {
                var c = mapping.PictureToView(cursor.U, cursor.V);
                overlay.Children.Add(new Polyline
                {
                    Points = ToPoints(points.Append(c)),
                    Stroke = brush, StrokeThickness = stroke, IsHitTestVisible = false,
                });
            }
            for (var i = 0; i < points.Count; i++)
                AddMaskDot(overlay, points[i].X, points[i].Y, brush, stroke, highlight: i == 0 && points.Count >= Mask.MinPathPoints);
            AddMaskHint(overlay, points.Count < Mask.MinPathPoints
                ? "Click to place points. Esc cancels."
                : "Click the first point or double-click to close the shape. Esc cancels.");
        }
    }

    private static PointCollection ToPoints(IEnumerable<(double X, double Y)> points)
    {
        var collection = new PointCollection();
        foreach (var (x, y) in points) collection.Add(new Point(x, y));
        return collection;
    }

    private static void AddMaskOutline(Canvas overlay, List<(double X, double Y)> outline, Brush brush, double thickness)
    {
        if (outline.Count < 2) return;
        overlay.Children.Add(new Polygon
        {
            Points = ToPoints(outline),
            Stroke = brush,
            StrokeThickness = thickness,
            Fill = null,
            IsHitTestVisible = false,
        });
    }

    private static void AddMaskDot(Canvas overlay, double x, double y, Brush brush, double stroke, bool highlight)
    {
        var dot = new Ellipse
        {
            Width = MaskHandleSize,
            Height = MaskHandleSize,
            Fill = highlight ? AppTheme.Accent.BrandBrush : AppTheme.Text.PrimaryBrush,
            Stroke = highlight ? AppTheme.Text.PrimaryBrush : brush,
            StrokeThickness = stroke,
            IsHitTestVisible = false,
        };
        Canvas.SetLeft(dot, x - MaskHandleSize / 2);
        Canvas.SetTop(dot, y - MaskHandleSize / 2);
        overlay.Children.Add(dot);
    }

    private void AddMaskHint(Canvas overlay, string text, int row = 0)
    {
        if (_session is null) return;
        var lb = PreviewHitTester.LetterboxRect(PreviewCanvasGrid.ActualWidth, PreviewCanvasGrid.ActualHeight, _session.ActiveTimeline.Width, _session.ActiveTimeline.Height);
        if (lb.IsEmpty) return;
        var pill = new Border
        {
            Background = AppTheme.Background.RaisedBrush,
            BorderBrush = AppTheme.Border.PrimaryBrush,
            BorderThickness = new Thickness(AppTheme.BorderWidth.Thin),
            CornerRadius = new CornerRadius(AppTheme.Radius.Sm),
            Padding = new Thickness(AppTheme.Spacing.Sm, AppTheme.Spacing.Xxs, AppTheme.Spacing.Sm, AppTheme.Spacing.Xxs),
            Opacity = AppTheme.Opacity.Prominent,
            IsHitTestVisible = false,
            Child = new TextBlock { Text = text, FontSize = AppTheme.FontSize.Xs, Foreground = AppTheme.Text.PrimaryBrush },
        };
        Canvas.SetLeft(pill, lb.X + AppTheme.Spacing.Sm);
        Canvas.SetTop(pill, lb.Y + AppTheme.Spacing.Sm + row * (AppTheme.Spacing.Xl + AppTheme.Spacing.Xxs));
        overlay.Children.Add(pill);
    }

    private readonly record struct MaskHandle(MaskDragKind Kind, int Index, double X, double Y, double AnchorX = 0, double AnchorY = 0, (double X, double Y)? CurveFrom = null);

    /// <summary>Box: 4 corners (index = quadrant), 4 edges, rotate dot. Path: one dot per point, plus curve handles.</summary>
    private static List<MaskHandle> MaskHandles(Mask mask, MaskGeometry g, MaskViewMapping mapping)
    {
        var handles = new List<MaskHandle>();
        if (mask.Shape == Mask.ShapePath)
        {
            var points = g.Points ?? [];
            for (var i = 0; i < points.Count; i++)
            {
                var p = points[i];
                var at = mapping.PictureToView(p.X, p.Y);
                if (!p.IsCorner)
                {
                    var inn = mapping.PictureToView(p.X + p.InX, p.Y + p.InY);
                    var outt = mapping.PictureToView(p.X + p.OutX, p.Y + p.OutY);
                    handles.Add(new MaskHandle(MaskDragKind.None, i, inn.X, inn.Y, CurveFrom: at));
                    handles.Add(new MaskHandle(MaskDragKind.None, i, outt.X, outt.Y, CurveFrom: at));
                }
                handles.Add(new MaskHandle(MaskDragKind.Vertex, i, at.X, at.Y));
            }
            return handles;
        }

        var hx = g.Width * mapping.PictureWidth / 2;
        var hy = g.Height * mapping.PictureHeight / 2;
        (double X, double Y) View(double lx, double ly)
        {
            var (u, v) = mapping.BoxLocalToPicture(g, lx, ly);
            return mapping.PictureToView(u, v);
        }

        var quadrant = 0;
        foreach (var (sx, sy) in new[] { (-1, -1), (1, -1), (1, 1), (-1, 1) })
        {
            var c = View(sx * hx, sy * hy);
            handles.Add(new MaskHandle(MaskDragKind.Corner, quadrant++, c.X, c.Y));
        }
        foreach (var (sx, kind) in new[] { (-1, MaskDragKind.EdgeX), (1, MaskDragKind.EdgeX) })
        {
            var c = View(sx * hx, 0);
            handles.Add(new MaskHandle(kind, sx, c.X, c.Y));
        }
        foreach (var sy in new[] { -1, 1 })
        {
            var c = View(0, sy * hy);
            handles.Add(new MaskHandle(MaskDragKind.EdgeY, sy, c.X, c.Y));
        }

        var top = View(0, -hy);
        var centre = View(0, 0);
        var dx = top.X - centre.X;
        var dy = top.Y - centre.Y;
        var len = Math.Sqrt(dx * dx + dy * dy);
        var (ux, uy) = len > 1e-6 ? (dx / len, dy / len) : (0.0, -1.0);
        handles.Add(new MaskHandle(MaskDragKind.Rotate, 0, top.X + ux * MaskRotateReach, top.Y + uy * MaskRotateReach, top.X, top.Y));
        return handles;
    }

    private static bool InsidePolygon(List<(double X, double Y)> polygon, double x, double y)
    {
        var inside = false;
        for (int i = 0, j = polygon.Count - 1; i < polygon.Count; j = i++)
        {
            var (xi, yi) = polygon[i];
            var (xj, yj) = polygon[j];
            if ((yi > y) != (yj > y) && x < (xj - xi) * (y - yi) / (yj - yi) + xi)
                inside = !inside;
        }
        return inside;
    }

    // ------------------------------------------------------------------ pointer

    /// <summary>A press for the mask editor. True when it consumed the press.</summary>
    private bool HandleMaskPointerPressed(Point pos, Pointer? pointer, bool alt)
    {
        if (_maskTarget is not { } target || _session is null) return false;
        if (!TryMaskContext(out var clip, out var mask, out var mapping, out var rel)) return false;
        if (IsPlaying) PauseTransport();
        var picture = mapping.ViewToPicture(pos.X, pos.Y);

        if (target.DrawShape == Mask.ShapePath)
        {
            _penPoints ??= [];
            if (_penPoints.Count >= Mask.MinPathPoints)
            {
                var first = mapping.PictureToView(_penPoints[0].X, _penPoints[0].Y);
                if (Math.Abs(first.X - pos.X) <= MaskHitRadius && Math.Abs(first.Y - pos.Y) <= MaskHitRadius)
                {
                    CommitDrawnPath(clip, target);
                    return true;
                }
            }
            if (_penPoints.Count < Mask.MaxPathPoints)
                _penPoints.Add(new MaskPoint(picture.U, picture.V));
            SyncMaskOverlay();
            return true;
        }

        if (mask is null) return false;
        var geometry = mask.GeometryAt(rel);
        var kind = MaskDragKind.None;
        var index = 0;
        foreach (var handle in MaskHandles(mask, geometry, mapping))
        {
            if (handle.Kind == MaskDragKind.None) continue;
            if (Math.Abs(handle.X - pos.X) > MaskHitRadius || Math.Abs(handle.Y - pos.Y) > MaskHitRadius) continue;
            kind = handle.Kind;
            index = handle.Index;
            break;
        }
        if (kind == MaskDragKind.None && InsidePolygon(mapping.Outline(mask.Shape, geometry), pos.X, pos.Y))
            kind = MaskDragKind.Move;
        if (kind == MaskDragKind.None) return false;

        ClipTransformDragStarting?.Invoke(this, EventArgs.Empty);
        _maskDrag = kind;
        _maskDragIndex = index;
        _maskDragCurve = alt && kind == MaskDragKind.Vertex;
        _maskDragStart = picture;
        _maskDragGeometry = geometry.Clone();
        _maskDragRelativeFrame = rel;
        if (kind == MaskDragKind.Rotate)
        {
            var local = mapping.PictureToBoxLocal(geometry, picture.U, picture.V);
            _maskDragStartAngle = Math.Atan2(local.Y, local.X) * 180 / Math.PI;
        }
        _maskPointerId = pointer?.PointerId ?? 0;
        _maskDragStartView = pos;
        // The live edit (and its undo step) begins on the first real move, as the transform drag's does: a click
        // that does not move changes nothing.
        if (pointer is not null) PreviewCanvasGrid.CapturePointer(pointer);
        SyncMaskOverlay();
        return true;
    }

    private bool HandleMaskPointerMoved(Point pos, bool shift)
    {
        if (_maskTarget is not { } target || _session is null) return false;
        if (target.DrawShape == Mask.ShapePath && _penPoints is not null)
        {
            if (TryMaskContext(out _, out _, out var penMapping, out _))
            {
                _maskCursor = penMapping.ViewToPicture(pos.X, pos.Y);
                SyncMaskOverlay();
            }
            return false;
        }
        if (_maskDrag == MaskDragKind.None) return false;
        if (!TryMaskContext(out var clip, out var mask, out var mapping, out var rel)) return true;
        var picture = mapping.ViewToPicture(pos.X, pos.Y);

        if (mask is null || _maskDragGeometry is null) return true;
        if (!_maskLive.IsActive)
        {
            if (Math.Abs(pos.X - _maskDragStartView.X) < AppTheme.Spacing.Hairline
                && Math.Abs(pos.Y - _maskDragStartView.Y) < AppTheme.Spacing.Hairline)
                return true;
            _maskLive.Begin(_session);
        }
        var g = DraggedGeometry(_maskDragGeometry, picture, mapping, shift);
        try
        {
            _maskLive.Mutate(() =>
            {
                var result = MaskCommands.UpdateMaskInPlace(_session, clip.Id, target.EffectId, mask.Id, m => MaskCommands.SetGeometryAt(m, rel, g));
                if (!result.Ok) throw new InvalidOperationException(result.Error);
            });
        }
        catch (InvalidOperationException)
        {
            // A shape the renderer would refuse (zero size): keep the last valid one.
            return true;
        }

        InvalidateCurrentFrame();
        ClipTransformPreviewing?.Invoke(this, clip.Id);
        SyncMaskOverlay();
        return true;
    }

    private MaskGeometry DraggedGeometry(MaskGeometry start, (double U, double V) picture, MaskViewMapping mapping, bool shift)
    {
        var g = start.Clone();
        var du = picture.U - _maskDragStart.U;
        var dv = picture.V - _maskDragStart.V;
        switch (_maskDrag)
        {
            case MaskDragKind.Move when g.Points is { } points:
                foreach (var p in points)
                {
                    p.X += du;
                    p.Y += dv;
                }
                break;
            case MaskDragKind.Move:
                g.CenterX += du;
                g.CenterY += dv;
                break;
            case MaskDragKind.Corner:
            case MaskDragKind.EdgeX:
            case MaskDragKind.EdgeY:
            {
                // Symmetric about the centre, in the mask's own turned frame, keeping where the handle was
                // grabbed: the size moves by the pointer's travel, so a grab off the handle's centre does not jump.
                var local = mapping.PictureToBoxLocal(start, picture.U, picture.V);
                var grab = mapping.PictureToBoxLocal(start, _maskDragStart.U, _maskDragStart.V);
                if (_maskDrag != MaskDragKind.EdgeY)
                    g.Width = Math.Max(4, start.Width * mapping.PictureWidth + 2 * (Math.Abs(local.X) - Math.Abs(grab.X))) / mapping.PictureWidth;
                if (_maskDrag != MaskDragKind.EdgeX)
                    g.Height = Math.Max(4, start.Height * mapping.PictureHeight + 2 * (Math.Abs(local.Y) - Math.Abs(grab.Y))) / mapping.PictureHeight;
                break;
            }
            case MaskDragKind.Rotate:
            {
                var local = mapping.PictureToBoxLocal(start, picture.U, picture.V);
                var angle = Math.Atan2(local.Y, local.X) * 180 / Math.PI;
                var rotation = start.Rotation + angle - _maskDragStartAngle;
                rotation = ((rotation + 180) % 360 + 360) % 360 - 180;
                g.Rotation = shift ? Math.Round(rotation / 15) * 15 : Math.Round(rotation, 2);
                break;
            }
            case MaskDragKind.Vertex when g.Points is { } path && _maskDragIndex < path.Count:
            {
                var p = path[_maskDragIndex];
                if (_maskDragCurve)
                {
                    // Alt-drag pulls out a smooth point's handles: out follows the pointer, in mirrors it.
                    p.OutX = picture.U - p.X;
                    p.OutY = picture.V - p.Y;
                    p.InX = -p.OutX;
                    p.InY = -p.OutY;
                }
                else
                {
                    p.X += du;
                    p.Y += dv;
                }
                break;
            }
        }
        return g;
    }

    private bool HandleMaskPointerReleased(Point pos, Pointer? pointer, bool shift)
    {
        if (_maskDrag == MaskDragKind.None) return false;
        HandleMaskPointerMoved(pos, shift);
        FinishMaskDrag(commit: true, pointer);
        return true;
    }

    private void FinishMaskDrag(bool commit, Pointer? releasePointer)
    {
        var clipId = _maskTarget?.ClipId;
        var hadLive = _maskLive.IsActive;
        ResetMaskDrag(releasePointer);
        if (hadLive) _maskLive.End(keep: commit);
        SyncMaskOverlay();
        if (!hadLive || string.IsNullOrEmpty(clipId)) return;
        if (commit) ClipTransformCommitted?.Invoke(this, clipId);
        else ClipTransformCanceled?.Invoke(this, clipId);
    }

    private void ResetMaskDrag(Pointer? releasePointer)
    {
        var dragging = _maskDrag != MaskDragKind.None;
        _maskDrag = MaskDragKind.None;
        _maskDragGeometry = null;
        _maskCursor = null;
        _maskPointerId = 0;
        if (!dragging) return;
        if (releasePointer is not null) PreviewCanvasGrid.ReleasePointerCapture(releasePointer);
        else PreviewCanvasGrid.ReleasePointerCaptures();
    }

    private void CommitDrawnPath(Clip clip, MaskEditTarget target)
    {
        if (_penPoints is not { Count: >= Mask.MinPathPoints } points) return;
        var mask = new Mask { Shape = Mask.ShapePath, Geometry = new MaskGeometry { Points = points.Select(p => p.Clone()).ToList() } };
        _penPoints = null;
        _maskCursor = null;
        CommitDrawnMask(clip, target, mask);
    }

    private void CommitDrawnMask(Clip clip, MaskEditTarget target, Mask mask)
    {
        if (_session is null) return;
        var result = MaskCommands.AddMask(_session, clip.Id, target.EffectId, mask);
        if (!result.Ok)
        {
            ArmMaskEditor(null);
            return;
        }
        _maskTarget = target with { MaskId = mask.Id, DrawShape = null };
        SyncMaskOverlay();
        ClipTransformCommitted?.Invoke(this, clip.Id);
        MaskEditorChanged?.Invoke(this, _maskTarget);
    }

    /// <summary>Double-click closes a path being drawn. True when it did.</summary>
    private bool HandleMaskDoubleTap(Point pos)
    {
        if (_maskTarget is not { DrawShape: Mask.ShapePath } target || _penPoints is null) return _maskTarget is not null;
        // The double-click's own presses placed up to two points on top of each other; drop them.
        while (_penPoints.Count > Mask.MinPathPoints && TryMaskContext(out _, out _, out var mapping, out _))
        {
            var last = mapping.PictureToView(_penPoints[^1].X, _penPoints[^1].Y);
            var prev = mapping.PictureToView(_penPoints[^2].X, _penPoints[^2].Y);
            if (Math.Abs(last.X - prev.X) > MaskHitRadius || Math.Abs(last.Y - prev.Y) > MaskHitRadius) break;
            _penPoints.RemoveAt(_penPoints.Count - 1);
        }
        if (_penPoints.Count >= Mask.MinPathPoints && TryMaskContext(out var clip, out _, out _, out _))
            CommitDrawnPath(clip, target);
        return true;
    }

    /// <summary>Escape: cancels a mask gesture or drawing, else disarms the mask editor.</summary>
    private bool TryHandleMaskEscape()
    {
        if (_maskTarget is null) return false;
        if (IsMaskDragActive)
        {
            FinishMaskDrag(commit: false, releasePointer: null);
            return true;
        }
        ArmMaskEditor(null);
        return true;
    }

    // ------------------------------------------------------------------ probe verbs (receipts)

    /// <summary>The armed mask and the geometry it shows, for the probe's acknowledgement file.</summary>
    private object? MaskProbeState()
    {
        if (_maskTarget is not { } target) return null;
        object? shown = null;
        if (TryMaskContext(out _, out var mask, out _, out var rel) && mask is not null)
        {
            var g = mask.GeometryAt(rel);
            shown = new
            {
                shape = mask.Shape, g.CenterX, g.CenterY, g.Width, g.Height, g.Rotation,
                points = g.Points?.Select(p => new[] { p.X, p.Y }).ToList(),
                mask.Feather, mask.Inverted, mask.Mode,
                keyframes = mask.GeometryTrack?.Keyframes.Select(k => k.Frame).ToList(),
            };
        }
        return new
        {
            target.ClipId, target.EffectId, target.MaskId, target.DrawShape,
            dragging = IsMaskDragActive,
            penPoints = _penPoints?.Count,
            overlayChildren = _maskOverlay?.Children.Count ?? 0,
            geometry = shown,
        };
    }

    private bool TryExecuteMaskProbe(string verb, string[] parts)
    {
        switch (verb)
        {
            case "mask-press":
                HandleMaskPointerPressed(ProbeNormalizedToViewPoint(parts), pointer: null, alt: HasProbeFlag(parts, 3, "alt"));
                return true;
            case "mask-move":
                HandleMaskPointerMoved(ProbeNormalizedToViewPoint(parts), HasProbeFlag(parts, 3, "shift"));
                return true;
            case "mask-release":
                HandleMaskPointerReleased(ProbeNormalizedToViewPoint(parts), pointer: null, HasProbeFlag(parts, 3, "shift"));
                return true;
            case "mask-doubletap":
                HandleMaskDoubleTap(ProbeNormalizedToViewPoint(parts));
                return true;
            default:
                return false;
        }
    }
}
