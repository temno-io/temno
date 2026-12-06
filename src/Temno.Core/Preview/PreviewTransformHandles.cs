namespace Temno.Core.Preview;

/// <summary>
/// The 8 perimeter control points around an armed preview selection box (4 corners + 4 edge midpoints),
/// matching Premiere Pro's Program Monitor direct-manipulation handles.
/// </summary>
public enum PreviewTransformHandle
{
    None = 0,
    TopLeft,
    Top,
    TopRight,
    Right,
    BottomRight,
    Bottom,
    BottomLeft,
    Left,
}

/// <summary>WinUI-independent cursor intent for preview direct-manipulation hover and drag.</summary>
public enum PreviewTransformCursor
{
    Arrow = 0,
    Move,
    ResizeWestEast,
    ResizeNorthSouth,
    ResizeNorthWestSouthEast,
    ResizeNorthEastSouthWest,
    Rotate,
}

/// <summary>Direct-manipulation interaction resolved under a preview pointer.</summary>
public enum PreviewTransformHitKind
{
    None = 0,
    Move,
    Resize,
    Rotate,
}

/// <summary>Resolved preview overlay hit-test result (mode plus associated perimeter handle).</summary>
public readonly record struct PreviewTransformHit(
    PreviewTransformHitKind Kind,
    PreviewTransformHandle Handle)
{
    public static PreviewTransformHit Empty => new(PreviewTransformHitKind.None, PreviewTransformHandle.None);
}

/// <summary>View-space coordinates (DIPs) for one control point on a <see cref="PreviewOverlayBox"/>.</summary>
public readonly record struct PreviewHandlePoint(
    PreviewTransformHandle Handle,
    double X,
    double Y,
    double RawX,
    double RawY);

/// <summary>
/// Pure-math geometry, viewport edge clamping, hit-testing, and rotated cursor classification for
/// the 8 preview transform handles around <see cref="PreviewOverlayBox"/>.
/// </summary>
public static class PreviewTransformHandles
{
    /// <summary>Default hit-test capture radius in view DIPs (20×20 DIP target around an 8 DIP dot).</summary>
    public const double DefaultHitRadius = 10.0;

    /// <summary>
    /// Default outer-corner reach (DIPs from each corner dot) for Premiere-style exterior rotate zones.
    /// The active rotate band spans outside the box from <see cref="DefaultHitRadius"/> out to this radius.
    /// </summary>
    public const double DefaultRotateOuterRadius = 28.0;

    /// <summary>Number of discrete 45-degree cursor orientation buckets for rotated corner cursors.</summary>
    public const int RotateCursorBucketCount = 8;

    /// <summary>Minimum interior hit radius on tiny boxes so the visible handle dot remains clickable.</summary>
    private const double MinInteriorHitRadius = 4.5;

    /// <summary>
    /// Tolerance (DIPs) when deciding whether a handle lies on the viewport boundary (eligible for
    /// inward visual clamping) rather than strictly offscreen (zoomed > 100%).
    /// </summary>
    private const double ViewportEdgeTolerance = 1.0;

    private const double TieTolerance = 1e-9;

    /// <summary>All 8 handles in clockwise perimeter order starting at TopLeft.</summary>
    public static readonly IReadOnlyList<PreviewTransformHandle> All =
    [
        PreviewTransformHandle.TopLeft,
        PreviewTransformHandle.Top,
        PreviewTransformHandle.TopRight,
        PreviewTransformHandle.Right,
        PreviewTransformHandle.BottomRight,
        PreviewTransformHandle.Bottom,
        PreviewTransformHandle.BottomLeft,
        PreviewTransformHandle.Left,
    ];

    /// <summary>
    /// Local box-space unit signs <c>(SignX, SignY)</c> in <c>{-1, 0, +1}</c> for a handle.
    /// Returns <c>(0, 0)</c> for <see cref="PreviewTransformHandle.None"/>.
    /// </summary>
    public static (int SignX, int SignY) Signs(PreviewTransformHandle handle) => handle switch
    {
        PreviewTransformHandle.TopLeft => (-1, -1),
        PreviewTransformHandle.Top => (0, -1),
        PreviewTransformHandle.TopRight => (1, -1),
        PreviewTransformHandle.Right => (1, 0),
        PreviewTransformHandle.BottomRight => (1, 1),
        PreviewTransformHandle.Bottom => (0, 1),
        PreviewTransformHandle.BottomLeft => (-1, 1),
        PreviewTransformHandle.Left => (-1, 0),
        _ => (0, 0),
    };

    public static bool IsCorner(PreviewTransformHandle handle) => handle is
        PreviewTransformHandle.TopLeft or
        PreviewTransformHandle.TopRight or
        PreviewTransformHandle.BottomRight or
        PreviewTransformHandle.BottomLeft;

    public static bool IsEdge(PreviewTransformHandle handle) => handle is
        PreviewTransformHandle.Top or
        PreviewTransformHandle.Right or
        PreviewTransformHandle.Bottom or
        PreviewTransformHandle.Left;

    /// <summary>
    /// Returns the view-space coordinates of all 8 control points on <paramref name="box"/>.
    /// When <paramref name="viewWidth"/>, <paramref name="viewHeight"/>, and <paramref name="visualRadius"/>
    /// are positive, handles resting on the viewport edge (e.g., a 100% full-frame clip) are inset by
    /// <paramref name="visualRadius"/> so the circular dots render unclipped and fully clickable while
    /// genuinely offscreen handles (zoomed &gt; 100%) remain offscreen.
    /// </summary>
    public static PreviewHandlePoint[] GetHandlePoints(
        PreviewOverlayBox box,
        double viewWidth = 0,
        double viewHeight = 0,
        double visualRadius = 0)
    {
        if (!(box.Width > 0) || !(box.Height > 0)
            || !double.IsFinite(box.CenterX) || !double.IsFinite(box.CenterY)
            || !double.IsFinite(box.Width) || !double.IsFinite(box.Height))
        {
            return [];
        }

        var halfW = box.Width / 2.0;
        var halfH = box.Height / 2.0;
        var hasRotation = double.IsFinite(box.RotationDegrees)
            && Math.Abs(box.RotationDegrees) > PreviewTransformDrag.RotationSnapEpsilon;
        double cos = 1.0, sin = 0.0;
        if (hasRotation)
        {
            var rad = box.RotationDegrees * Math.PI / 180.0;
            cos = Math.Cos(rad);
            sin = Math.Sin(rad);
        }

        var clampToViewport = viewWidth > 0 && viewHeight > 0 && visualRadius > 0
            && double.IsFinite(viewWidth) && double.IsFinite(viewHeight) && double.IsFinite(visualRadius);

        var points = new PreviewHandlePoint[All.Count];
        for (var i = 0; i < All.Count; i++)
        {
            var handle = All[i];
            var (sx, sy) = Signs(handle);
            var lx = sx * halfW;
            var ly = sy * halfH;

            double rawX, rawY;
            if (hasRotation)
            {
                rawX = box.CenterX + lx * cos - ly * sin;
                rawY = box.CenterY + lx * sin + ly * cos;
            }
            else
            {
                rawX = box.CenterX + lx;
                rawY = box.CenterY + ly;
            }

            var x = rawX;
            var y = rawY;
            if (clampToViewport)
            {
                (x, y) = ClampEdgePointToViewport(rawX, rawY, viewWidth, viewHeight, visualRadius);
            }

            points[i] = new PreviewHandlePoint(handle, x, y, rawX, rawY);
        }

        return points;
    }

    /// <summary>
    /// Hit-tests (<paramref name="viewX"/>, <paramref name="viewY"/>) against the 8 handles of
    /// <paramref name="box"/>. Uses the nearest handle within radius (corners win exact ties).
    /// When the pointer lies inside a very small box, shrinks the interior capture radius so the
    /// center remains draggable for position moves while exterior/dot hits keep full capture reach.
    /// </summary>
    public static PreviewTransformHandle HitTest(
        PreviewOverlayBox box,
        double viewX,
        double viewY,
        double hitRadius = DefaultHitRadius,
        double viewWidth = 0,
        double viewHeight = 0,
        double visualRadius = 0)
    {
        if (!(hitRadius > 0) || !double.IsFinite(hitRadius)
            || !double.IsFinite(viewX) || !double.IsFinite(viewY))
        {
            return PreviewTransformHandle.None;
        }

        var points = GetHandlePoints(box, viewWidth, viewHeight, visualRadius);
        if (points.Length == 0)
            return PreviewTransformHandle.None;

        var hasViewport = viewWidth > 0 && viewHeight > 0
            && double.IsFinite(viewWidth) && double.IsFinite(viewHeight);
        if (hasViewport && (viewX < 0 || viewX > viewWidth || viewY < 0 || viewY > viewHeight))
            return PreviewTransformHandle.None;

        var hasVisualRadius = visualRadius > 0 && double.IsFinite(visualRadius);

        var effectiveRadius = hitRadius;
        if (box.ContainsViewPoint(viewX, viewY))
        {
            var minExtent = Math.Min(box.Width, box.Height);
            var interiorCap = Math.Max(Math.Min(hitRadius, MinInteriorHitRadius), minExtent * 0.30);
            effectiveRadius = Math.Min(hitRadius, interiorCap);
        }

        var maxDistSq = effectiveRadius * effectiveRadius;
        var bestHandle = PreviewTransformHandle.None;
        var bestDistSq = double.PositiveInfinity;

        for (var i = 0; i < points.Length; i++)
        {
            var pt = points[i];
            if (hasViewport && !IsHandleVisibleInViewport(pt.X, pt.Y, viewWidth, viewHeight, hasVisualRadius ? visualRadius : 0.0))
                continue;

            var dx = viewX - pt.X;
            var dy = viewY - pt.Y;
            var distSq = dx * dx + dy * dy;
            if (distSq > maxDistSq + TieTolerance)
                continue;

            var closer = distSq < bestDistSq - TieTolerance;
            var tiedCornerWins = Math.Abs(distSq - bestDistSq) <= TieTolerance
                && IsCorner(pt.Handle) && !IsCorner(bestHandle);
            if (closer || tiedCornerWins)
            {
                bestDistSq = distSq;
                bestHandle = pt.Handle;
            }
        }

        return bestHandle;
    }

    /// <summary>
    /// Hit-tests Premiere-style exterior rotate zones just outside the 4 corner dots of
    /// <paramref name="box"/> (outside the bounding box, up to <paramref name="rotateOuterRadius"/>
    /// DIPs from a visible corner dot, extending into letterbox/pillarbox margins inside the viewport).
    /// Returns the matching corner handle, or <see cref="PreviewTransformHandle.None"/>.
    /// </summary>
    public static PreviewTransformHandle HitTestRotateCorner(
        PreviewOverlayBox box,
        double viewX,
        double viewY,
        double rotateOuterRadius = DefaultRotateOuterRadius,
        double viewWidth = 0,
        double viewHeight = 0,
        double visualRadius = 0)
    {
        if (!(rotateOuterRadius > 0) || !double.IsFinite(rotateOuterRadius)
            || !double.IsFinite(viewX) || !double.IsFinite(viewY))
        {
            return PreviewTransformHandle.None;
        }

        var points = GetHandlePoints(box, viewWidth, viewHeight, visualRadius);
        if (points.Length == 0)
            return PreviewTransformHandle.None;

        var hasViewport = viewWidth > 0 && viewHeight > 0
            && double.IsFinite(viewWidth) && double.IsFinite(viewHeight);
        if (hasViewport && (viewX < 0 || viewX > viewWidth || viewY < 0 || viewY > viewHeight))
            return PreviewTransformHandle.None;

        if (box.ContainsViewPoint(viewX, viewY))
            return PreviewTransformHandle.None;

        var dxCenter = viewX - box.CenterX;
        var dyCenter = viewY - box.CenterY;
        double lx, ly;
        if (double.IsFinite(box.RotationDegrees)
            && Math.Abs(box.RotationDegrees) > PreviewTransformDrag.RotationSnapEpsilon)
        {
            var rad = box.RotationDegrees * Math.PI / 180.0;
            var cos = Math.Cos(rad);
            var sin = Math.Sin(rad);
            lx = dxCenter * cos + dyCenter * sin;
            ly = -dxCenter * sin + dyCenter * cos;
        }
        else
        {
            lx = dxCenter;
            ly = dyCenter;
        }

        var hasVisualRadius = visualRadius > 0 && double.IsFinite(visualRadius);
        var maxDistSq = rotateOuterRadius * rotateOuterRadius;
        var bestCorner = PreviewTransformHandle.None;
        var bestDistSq = double.PositiveInfinity;

        for (var i = 0; i < points.Length; i++)
        {
            var pt = points[i];
            if (!IsCorner(pt.Handle))
                continue;

            if (hasViewport && !IsHandleVisibleInViewport(pt.X, pt.Y, viewWidth, viewHeight, hasVisualRadius ? visualRadius : 0.0))
                continue;

            var (sx, sy) = Signs(pt.Handle);
            if (sx * lx < -TieTolerance || sy * ly < -TieTolerance)
                continue;

            var dx = viewX - pt.X;
            var dy = viewY - pt.Y;
            var distSq = dx * dx + dy * dy;
            if (distSq > maxDistSq + TieTolerance)
                continue;

            if (distSq < bestDistSq - TieTolerance)
            {
                bestDistSq = distSq;
                bestCorner = pt.Handle;
            }
        }

        return bestCorner;
    }

    /// <summary>
    /// Unified preview overlay hit-test resolving Resize handles, Rotate zones (outer-corner band
    /// plus <c>Ctrl</c>-on-corner fallback for edge-clamped 100% clips), Move interior, or None.
    /// </summary>
    public static PreviewTransformHit HitTestInteraction(
        PreviewOverlayBox box,
        double viewX,
        double viewY,
        double hitRadius = DefaultHitRadius,
        double rotateOuterRadius = DefaultRotateOuterRadius,
        double viewWidth = 0,
        double viewHeight = 0,
        double visualRadius = 0,
        bool ctrlPressed = false)
    {
        var handle = HitTest(box, viewX, viewY, hitRadius, viewWidth, viewHeight, visualRadius);
        if (handle != PreviewTransformHandle.None)
        {
            if (ctrlPressed && IsCorner(handle))
                return new PreviewTransformHit(PreviewTransformHitKind.Rotate, handle);
            return new PreviewTransformHit(PreviewTransformHitKind.Resize, handle);
        }

        var hasViewport = viewWidth > 0 && viewHeight > 0
            && double.IsFinite(viewWidth) && double.IsFinite(viewHeight);
        if (hasViewport && (viewX < 0 || viewX > viewWidth || viewY < 0 || viewY > viewHeight))
            return PreviewTransformHit.Empty;

        if (box.ContainsViewPoint(viewX, viewY))
            return new PreviewTransformHit(PreviewTransformHitKind.Move, PreviewTransformHandle.None);

        var rotateCorner = HitTestRotateCorner(
            box, viewX, viewY, rotateOuterRadius, viewWidth, viewHeight, visualRadius);
        if (rotateCorner != PreviewTransformHandle.None)
            return new PreviewTransformHit(PreviewTransformHitKind.Rotate, rotateCorner);

        return PreviewTransformHit.Empty;
    }

    /// <summary>
    /// Quantizes the screen-space outward angle of a rotated corner handle (or pointer ray) into
    /// one of 8 discrete 45-degree buckets (<c>0</c> = East/0°, <c>1</c> = SE/45°, …, <c>7</c> = NE/315°;
    /// clockwise in Y-down screen space) for orienting the curved double-arrow rotate cursor.
    /// </summary>
    public static int RotateCursorBucketForCorner(
        PreviewTransformHandle corner,
        double rotationDegrees = 0.0)
    {
        var baseDeg = corner switch
        {
            PreviewTransformHandle.BottomRight => 45.0,
            PreviewTransformHandle.BottomLeft => 135.0,
            PreviewTransformHandle.TopLeft => 225.0,
            PreviewTransformHandle.TopRight => 315.0,
            _ => 225.0,
        };
        var rot = double.IsFinite(rotationDegrees) ? rotationDegrees : 0.0;
        return RotateCursorBucketForAngle(baseDeg + rot);
    }

    /// <summary>
    /// Quantizes an arbitrary outward screen-space angle in degrees (Y-down clockwise, 0° = East)
    /// into one of <see cref="RotateCursorBucketCount"/> discrete 45-degree cursor buckets (<c>0..7</c>).
    /// </summary>
    public static int RotateCursorBucketForAngle(double outwardDegrees)
    {
        if (!double.IsFinite(outwardDegrees))
            return 0;

        var wrapped = ((outwardDegrees % 360.0) + 360.0) % 360.0;
        return ((int)Math.Floor((wrapped + 22.5) / 45.0)) % RotateCursorBucketCount;
    }

    /// <summary>
    /// Classifies the screen-space resize cursor for <paramref name="handle"/> accounting for
    /// <paramref name="rotationDegrees"/> (positive = clockwise in Y-down view space).
    /// </summary>
    public static PreviewTransformCursor CursorForHandle(
        PreviewTransformHandle handle,
        double rotationDegrees = 0.0)
    {
        if (handle == PreviewTransformHandle.None)
            return PreviewTransformCursor.Arrow;

        var baseAngle = handle switch
        {
            PreviewTransformHandle.Right or PreviewTransformHandle.Left => 0.0,
            PreviewTransformHandle.BottomRight or PreviewTransformHandle.TopLeft => 45.0,
            PreviewTransformHandle.Bottom or PreviewTransformHandle.Top => 90.0,
            PreviewTransformHandle.BottomLeft or PreviewTransformHandle.TopRight => 135.0,
            _ => 0.0,
        };

        var rot = double.IsFinite(rotationDegrees) ? rotationDegrees : 0.0;
        var angle = ((baseAngle + rot) % 180.0 + 180.0) % 180.0;

        if (angle < 22.5 || angle >= 157.5)
            return PreviewTransformCursor.ResizeWestEast;
        if (angle < 67.5)
            return PreviewTransformCursor.ResizeNorthWestSouthEast;
        if (angle < 112.5)
            return PreviewTransformCursor.ResizeNorthSouth;
        return PreviewTransformCursor.ResizeNorthEastSouthWest;
    }

    private static bool IsHandleVisibleInViewport(
        double x,
        double y,
        double viewWidth,
        double viewHeight,
        double visualRadius)
    {
        if (visualRadius > 0)
        {
            return x > -visualRadius && x < viewWidth + visualRadius
                && y > -visualRadius && y < viewHeight + visualRadius;
        }

        return x >= -ViewportEdgeTolerance && x <= viewWidth + ViewportEdgeTolerance
            && y >= -ViewportEdgeTolerance && y <= viewHeight + ViewportEdgeTolerance;
    }

    private static (double X, double Y) ClampEdgePointToViewport(
        double rawX,
        double rawY,
        double viewWidth,
        double viewHeight,
        double visualRadius)
    {
        var x = rawX;
        var y = rawY;

        if (viewWidth > visualRadius * 2.0
            && rawX >= -ViewportEdgeTolerance
            && rawX <= viewWidth + ViewportEdgeTolerance)
        {
            x = Math.Clamp(rawX, visualRadius, viewWidth - visualRadius);
        }

        if (viewHeight > visualRadius * 2.0
            && rawY >= -ViewportEdgeTolerance
            && rawY <= viewHeight + ViewportEdgeTolerance)
        {
            y = Math.Clamp(rawY, visualRadius, viewHeight - visualRadius);
        }

        return (x, y);
    }
}
