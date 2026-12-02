namespace Temno.Core.Preview;

/// <summary>
/// Result of one preview handle resize sample: the updated normalized transform center and
/// aspect-fitted base size, the uniform scale multiplier applied relative to drag start, and any
/// active canvas snap guides in normalized coordinates (<c>0.0</c>, <c>0.5</c>, or <c>1.0</c>).
/// </summary>
public readonly record struct PreviewTransformResizeResult(
    double CenterX,
    double CenterY,
    double Width,
    double Height,
    double ScaleFactor,
    double? SnapGuideX,
    double? SnapGuideY)
{
    public bool SnappedX => SnapGuideX.HasValue;
    public bool SnappedY => SnapGuideY.HasValue;
}

/// <summary>
/// Pure-math uniform (aspect-locked) handle resize for all 8 <see cref="PreviewTransformHandle"/>
/// control points. Anchors the opposite corner (for corners) or opposite edge midpoint (for side
/// handles) in the clip's rotated local frame, preserves crop visual offsets exactly, and snaps
/// actively dragged edges to canvas edges (<c>0.0</c>, <c>1.0</c>) and centre (<c>0.5</c>) when
/// axis-aligned and not bypassed with <c>Alt</c>.
/// </summary>
public static class PreviewTransformResize
{
    /// <summary>Minimum uniform scale matching Inspector ScaleSpec (5%).</summary>
    public const double DefaultMinScale = 0.05;

    /// <summary>Maximum uniform scale matching Inspector ScaleSpec (400%).</summary>
    public const double DefaultMaxScale = 4.0;

    /// <summary>Minimum normalized transform extent matching KeyframeCommands.WriteScaleSizeInPlace.</summary>
    public const double MinNormalizedExtent = 1e-4;

    /// <summary>Maximum normalized transform extent matching KeyframeCommands.WriteScaleSizeInPlace.</summary>
    public const double MaxNormalizedExtent = 16.0;

    private const double TieTolerance = 1e-12;
    private const double GuideMatchEpsilon = 1e-6;

    /// <summary>
    /// Computes the allowed drag-relative <c>(MinFactor, MaxFactor)</c> bounds for a clip whose
    /// starting Inspector scale is <paramref name="startScale"/> (1.0 = 100%) and whose placed
    /// uncropped normalized box is <paramref name="startBaseWidth"/> × <paramref name="startBaseHeight"/>.
    /// Includes <c>1.0</c> whenever the clip already starts outside <c>[minScale, maxScale]</c>
    /// so starting a drag never causes an abrupt jump.
    /// </summary>
    public static (double MinFactor, double MaxFactor) ComputeScaleBounds(
        double startScale,
        double startBaseWidth,
        double startBaseHeight,
        double minScale = DefaultMinScale,
        double maxScale = DefaultMaxScale)
    {
        var safeStart = double.IsFinite(startScale) && startScale > 1e-6 ? startScale : 1.0;
        var safeMin = double.IsFinite(minScale) && minScale > 0 ? minScale : DefaultMinScale;
        var safeMax = double.IsFinite(maxScale) && maxScale >= safeMin ? maxScale : Math.Max(safeMin, DefaultMaxScale);

        var minK = Math.Min(1.0, safeMin / safeStart);
        var maxK = Math.Max(1.0, safeMax / safeStart);

        if (startBaseWidth > 0 && startBaseHeight > 0
            && double.IsFinite(startBaseWidth) && double.IsFinite(startBaseHeight))
        {
            var minExtentK = Math.Max(MinNormalizedExtent / startBaseWidth, MinNormalizedExtent / startBaseHeight);
            var maxExtentK = Math.Min(MaxNormalizedExtent / startBaseWidth, MaxNormalizedExtent / startBaseHeight);
            minK = Math.Max(minK, minExtentK);
            maxK = Math.Min(maxK, maxExtentK);
            if (maxK < minK)
                return (1.0, 1.0);
        }

        return (minK, maxK);
    }

    /// <summary>
    /// Evaluates one cumulative resize-drag sample from drag-start geometry and view-space pointer delta.
    /// </summary>
    public static PreviewTransformResizeResult Compute(
        PreviewTransformHandle handle,
        double startCenterX,
        double startCenterY,
        double startBaseWidth,
        double startBaseHeight,
        double effectiveWidth,
        double effectiveHeight,
        double rotationDegrees,
        double deltaViewX,
        double deltaViewY,
        double letterboxWidth,
        double letterboxHeight,
        double minScaleFactor = DefaultMinScale,
        double maxScaleFactor = DefaultMaxScale,
        bool bypassSnap = false,
        double snapThresholdPixels = PreviewTransformDrag.DefaultSnapThresholdPixels,
        double visualCenterOffsetX = 0.0,
        double visualCenterOffsetY = 0.0)
    {
        if (handle == PreviewTransformHandle.None
            || !(letterboxWidth > 0) || !(letterboxHeight > 0)
            || !(startBaseWidth > 0) || !(startBaseHeight > 0)
            || !(effectiveWidth > 0) || !(effectiveHeight > 0)
            || !double.IsFinite(letterboxWidth) || !double.IsFinite(letterboxHeight)
            || !double.IsFinite(startBaseWidth) || !double.IsFinite(startBaseHeight)
            || !double.IsFinite(effectiveWidth) || !double.IsFinite(effectiveHeight)
            || !double.IsFinite(startCenterX) || !double.IsFinite(startCenterY))
        {
            return new PreviewTransformResizeResult(
                startCenterX, startCenterY, startBaseWidth, startBaseHeight, 1.0, null, null);
        }

        var (sx, sy) = PreviewTransformHandles.Signs(handle);
        if (sx == 0 && sy == 0)
        {
            return new PreviewTransformResizeResult(
                startCenterX, startCenterY, startBaseWidth, startBaseHeight, 1.0, null, null);
        }

        var safeMinK = double.IsFinite(minScaleFactor) && minScaleFactor > 0 ? minScaleFactor : DefaultMinScale;
        var safeMaxK = double.IsFinite(maxScaleFactor) && maxScaleFactor >= safeMinK
            ? maxScaleFactor
            : Math.Max(safeMinK, 1.0);

        var dx = double.IsFinite(deltaViewX) ? deltaViewX : 0.0;
        var dy = double.IsFinite(deltaViewY) ? deltaViewY : 0.0;

        var startBoxW = effectiveWidth * letterboxWidth;
        var startBoxH = effectiveHeight * letterboxHeight;

        var rotated = !double.IsFinite(rotationDegrees)
            || Math.Abs(rotationDegrees) > PreviewTransformDrag.RotationSnapEpsilon;
        double cos = 1.0, sin = 0.0;
        double localDx, localDy;
        if (rotated && double.IsFinite(rotationDegrees))
        {
            var rad = rotationDegrees * Math.PI / 180.0;
            cos = Math.Cos(rad);
            sin = Math.Sin(rad);
            localDx = dx * cos + dy * sin;
            localDy = -dx * sin + dy * cos;
        }
        else
        {
            localDx = dx;
            localDy = dy;
        }

        // Unified projection onto the opposite-anchor-to-handle ray in local view space:
        // exact 1D tracking for edge handles and smooth diagonal projection for corners.
        var v0x = sx * startBoxW;
        var v0y = sy * startBoxH;
        var denom = v0x * v0x + v0y * v0y;
        if (!(denom > 0) || !double.IsFinite(denom))
        {
            return new PreviewTransformResizeResult(
                startCenterX, startCenterY, startBaseWidth, startBaseHeight, 1.0, null, null);
        }

        var rawK = ((v0x + localDx) * v0x + (v0y + localDy) * v0y) / denom;
        var k = Math.Clamp(rawK, safeMinK, safeMaxK);

        var visOffsetX = double.IsFinite(visualCenterOffsetX) ? visualCenterOffsetX : 0.0;
        var visOffsetY = double.IsFinite(visualCenterOffsetY) ? visualCenterOffsetY : 0.0;
        var startVisCenterX = startCenterX + visOffsetX;
        var startVisCenterY = startCenterY + visOffsetY;

        double? snapGuideX = null;
        double? snapGuideY = null;

        if (!bypassSnap && !rotated && snapThresholdPixels > 0 && double.IsFinite(snapThresholdPixels))
        {
            var startVisLeft = startVisCenterX - effectiveWidth / 2.0;
            var startVisRight = startVisCenterX + effectiveWidth / 2.0;
            var startVisTop = startVisCenterY - effectiveHeight / 2.0;
            var startVisBottom = startVisCenterY + effectiveHeight / 2.0;

            var snapped = false;
            var bestDistPx = double.PositiveInfinity;
            var bestPriority = int.MaxValue;
            var bestK = k;

            void ConsiderSnap(double rawEdge, double guide, double axisExtentPx, double candidateK, int priority)
            {
                if (!double.IsFinite(candidateK))
                    return;
                if (candidateK < safeMinK - TieTolerance || candidateK > safeMaxK + TieTolerance)
                    return;

                var distPx = Math.Abs(rawEdge - guide) * axisExtentPx;
                if (distPx > snapThresholdPixels + TieTolerance)
                    return;

                if (distPx < bestDistPx - TieTolerance
                    || (Math.Abs(distPx - bestDistPx) <= TieTolerance && priority < bestPriority))
                {
                    bestDistPx = distPx;
                    bestPriority = priority;
                    bestK = Math.Clamp(candidateK, safeMinK, safeMaxK);
                    snapped = true;
                }
            }

            if (sx != 0)
            {
                var rawEdgeX = sx < 0 ? startVisRight - k * effectiveWidth : startVisLeft + k * effectiveWidth;
                ConsiderSnap(rawEdgeX, 0.0, letterboxWidth, sx < 0 ? (startVisRight - 0.0) / effectiveWidth : (0.0 - startVisLeft) / effectiveWidth, priority: 0);
                ConsiderSnap(rawEdgeX, 1.0, letterboxWidth, sx < 0 ? (startVisRight - 1.0) / effectiveWidth : (1.0 - startVisLeft) / effectiveWidth, priority: 0);
                ConsiderSnap(rawEdgeX, 0.5, letterboxWidth, sx < 0 ? (startVisRight - 0.5) / effectiveWidth : (0.5 - startVisLeft) / effectiveWidth, priority: 1);
            }

            if (sy != 0)
            {
                var rawEdgeY = sy < 0 ? startVisBottom - k * effectiveHeight : startVisTop + k * effectiveHeight;
                ConsiderSnap(rawEdgeY, 0.0, letterboxHeight, sy < 0 ? (startVisBottom - 0.0) / effectiveHeight : (0.0 - startVisTop) / effectiveHeight, priority: 0);
                ConsiderSnap(rawEdgeY, 1.0, letterboxHeight, sy < 0 ? (startVisBottom - 1.0) / effectiveHeight : (1.0 - startVisTop) / effectiveHeight, priority: 0);
                ConsiderSnap(rawEdgeY, 0.5, letterboxHeight, sy < 0 ? (startVisBottom - 0.5) / effectiveHeight : (0.5 - startVisTop) / effectiveHeight, priority: 1);
            }

            if (snapped)
            {
                k = bestK;
                if (sx != 0)
                {
                    var finalEdgeX = sx < 0 ? startVisRight - k * effectiveWidth : startVisLeft + k * effectiveWidth;
                    snapGuideX = MatchGuide(finalEdgeX);
                }
                if (sy != 0)
                {
                    var finalEdgeY = sy < 0 ? startVisBottom - k * effectiveHeight : startVisTop + k * effectiveHeight;
                    snapGuideY = MatchGuide(finalEdgeY);
                }
            }
        }

        // Shift center along the rotated local axes so the opposite corner/edge remains pinned.
        var localShiftX = sx * (k - 1.0) * startBoxW / 2.0;
        var localShiftY = sy * (k - 1.0) * startBoxH / 2.0;
        double shiftViewX, shiftViewY;
        if (rotated && double.IsFinite(rotationDegrees))
        {
            shiftViewX = localShiftX * cos - localShiftY * sin;
            shiftViewY = localShiftX * sin + localShiftY * cos;
        }
        else
        {
            shiftViewX = localShiftX;
            shiftViewY = localShiftY;
        }

        var newVisCenterX = startVisCenterX + shiftViewX / letterboxWidth;
        var newVisCenterY = startVisCenterY + shiftViewY / letterboxHeight;

        // Crop visual offset scales linearly with k (ClipPlacement.VisibleRegion).
        var newCenterX = newVisCenterX - visOffsetX * k;
        var newCenterY = newVisCenterY - visOffsetY * k;
        var newWidth = startBaseWidth * k;
        var newHeight = startBaseHeight * k;

        return new PreviewTransformResizeResult(
            newCenterX,
            newCenterY,
            newWidth,
            newHeight,
            k,
            snapGuideX,
            snapGuideY);
    }

    /// <summary>Overload accepting a <see cref="PreviewRect"/> letterbox directly.</summary>
    public static PreviewTransformResizeResult Compute(
        PreviewTransformHandle handle,
        double startCenterX,
        double startCenterY,
        double startBaseWidth,
        double startBaseHeight,
        double effectiveWidth,
        double effectiveHeight,
        double rotationDegrees,
        double deltaViewX,
        double deltaViewY,
        PreviewRect letterbox,
        double minScaleFactor = DefaultMinScale,
        double maxScaleFactor = DefaultMaxScale,
        bool bypassSnap = false,
        double snapThresholdPixels = PreviewTransformDrag.DefaultSnapThresholdPixels,
        double visualCenterOffsetX = 0.0,
        double visualCenterOffsetY = 0.0)
        => Compute(
            handle,
            startCenterX,
            startCenterY,
            startBaseWidth,
            startBaseHeight,
            effectiveWidth,
            effectiveHeight,
            rotationDegrees,
            deltaViewX,
            deltaViewY,
            letterbox.Width,
            letterbox.Height,
            minScaleFactor,
            maxScaleFactor,
            bypassSnap,
            snapThresholdPixels,
            visualCenterOffsetX,
            visualCenterOffsetY);

    private static double? MatchGuide(double edge)
    {
        if (Math.Abs(edge - 0.0) <= GuideMatchEpsilon) return 0.0;
        if (Math.Abs(edge - 1.0) <= GuideMatchEpsilon) return 1.0;
        if (Math.Abs(edge - 0.5) <= GuideMatchEpsilon) return 0.5;
        return null;
    }
}
