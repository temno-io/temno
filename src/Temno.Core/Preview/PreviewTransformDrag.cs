namespace Temno.Core.Preview;

/// <summary>
/// Result of one preview position-drag sample: the updated normalized transform center plus any
/// active canvas snap guide positions in normalized canvas coordinates (<c>0.0</c>, <c>0.5</c>, or <c>1.0</c>).
/// </summary>
public readonly record struct PreviewTransformDragResult(
    double CenterX,
    double CenterY,
    double? SnapGuideX,
    double? SnapGuideY)
{
    public bool SnappedX => SnapGuideX.HasValue;
    public bool SnappedY => SnapGuideY.HasValue;
    public bool SnappedCenterX => SnapGuideX is { } x && Math.Abs(x - 0.5) < 1e-9;
    public bool SnappedCenterY => SnapGuideY is { } y && Math.Abs(y - 0.5) < 1e-9;
}

/// <summary>
/// Pure-math view-delta to normalized position translation and WP-456 D-3 canvas snapping
/// (centre <c>0.5</c> and edges <c>0.0</c>/<c>1.0</c> within 8 DIPs, suppressed while rotated,
/// bypassed while holding <c>Alt</c>). Always evaluates cumulatively from drag-start coordinates.
/// </summary>
public static class PreviewTransformDrag
{
    /// <summary>WP-456 D-3 / Mac <c>Snap.thresholdPixels</c> snap capture distance in view DIPs.</summary>
    public const double DefaultSnapThresholdPixels = 8.0;

    /// <summary>Rotation angles above this magnitude suppress axis-aligned canvas snapping.</summary>
    public const double RotationSnapEpsilon = 1e-6;

    private const double TieTolerance = 1e-12;

    /// <summary>
    /// Translates cumulative view-space drag deltas into normalized <c>CenterX</c>/<c>CenterY</c>
    /// and applies axis-aligned canvas centre and edge snapping when eligible.
    /// </summary>
    public static PreviewTransformDragResult Compute(
        double startCenterX,
        double startCenterY,
        double effectiveWidth,
        double effectiveHeight,
        double rotationDegrees,
        double deltaViewX,
        double deltaViewY,
        double letterboxWidth,
        double letterboxHeight,
        bool bypassSnap = false,
        double snapThresholdPixels = DefaultSnapThresholdPixels,
        double visualCenterOffsetX = 0.0,
        double visualCenterOffsetY = 0.0)
    {
        if (!(letterboxWidth > 0) || !(letterboxHeight > 0)
            || !double.IsFinite(letterboxWidth) || !double.IsFinite(letterboxHeight))
        {
            return new PreviewTransformDragResult(startCenterX, startCenterY, null, null);
        }

        var dx = double.IsFinite(deltaViewX) ? deltaViewX : 0.0;
        var dy = double.IsFinite(deltaViewY) ? deltaViewY : 0.0;
        var rawCenterX = startCenterX + dx / letterboxWidth;
        var rawCenterY = startCenterY + dy / letterboxHeight;

        var rotated = !double.IsFinite(rotationDegrees) || Math.Abs(rotationDegrees) > RotationSnapEpsilon;
        if (bypassSnap || rotated || !(snapThresholdPixels > 0) || !double.IsFinite(snapThresholdPixels))
            return new PreviewTransformDragResult(rawCenterX, rawCenterY, null, null);

        var offsetX = double.IsFinite(visualCenterOffsetX) ? visualCenterOffsetX : 0.0;
        var offsetY = double.IsFinite(visualCenterOffsetY) ? visualCenterOffsetY : 0.0;

        var thresholdX = snapThresholdPixels / letterboxWidth;
        var thresholdY = snapThresholdPixels / letterboxHeight;

        var (snappedX, guideX) = SnapAxis(rawCenterX, offsetX, effectiveWidth, thresholdX);
        var (snappedY, guideY) = SnapAxis(rawCenterY, offsetY, effectiveHeight, thresholdY);
        return new PreviewTransformDragResult(snappedX, snappedY, guideX, guideY);
    }

    /// <summary>Overload accepting a <see cref="PreviewRect"/> letterbox directly.</summary>
    public static PreviewTransformDragResult Compute(
        double startCenterX,
        double startCenterY,
        double effectiveWidth,
        double effectiveHeight,
        double rotationDegrees,
        double deltaViewX,
        double deltaViewY,
        PreviewRect letterbox,
        bool bypassSnap = false,
        double snapThresholdPixels = DefaultSnapThresholdPixels,
        double visualCenterOffsetX = 0.0,
        double visualCenterOffsetY = 0.0)
        => Compute(
            startCenterX,
            startCenterY,
            effectiveWidth,
            effectiveHeight,
            rotationDegrees,
            deltaViewX,
            deltaViewY,
            letterbox.Width,
            letterbox.Height,
            bypassSnap,
            snapThresholdPixels,
            visualCenterOffsetX,
            visualCenterOffsetY);

    private static (double Center, double? Guide) SnapAxis(
        double rawTransformCenter,
        double visualOffset,
        double effectiveExtent,
        double threshold)
    {
        var visCenter = rawTransformCenter + visualOffset;
        var half = effectiveExtent > 0 && double.IsFinite(effectiveExtent)
            ? effectiveExtent / 2.0
            : 0.0;
        var leading = visCenter - half;
        var trailing = visCenter + half;

        var bestCenter = rawTransformCenter;
        double? bestGuide = null;
        var bestDist = double.PositiveInfinity;
        var bestPriority = int.MaxValue;

        void Consider(double currentValue, double targetGuide, double snappedVisCenter, int priority)
        {
            var dist = Math.Abs(currentValue - targetGuide);
            if (dist > threshold + TieTolerance)
                return;

            if (dist < bestDist - TieTolerance || (Math.Abs(dist - bestDist) <= TieTolerance && priority < bestPriority))
            {
                bestDist = dist;
                bestPriority = priority;
                bestCenter = snappedVisCenter - visualOffset;
                bestGuide = targetGuide;
            }
        }

        // Priority 0: canvas centre (0.5). Wins ties on full-width/full-height clips.
        Consider(visCenter, 0.5, 0.5, priority: 0);

        // Priority 1: inside-canvas edge alignment (leading -> 0.0, trailing -> 1.0).
        Consider(leading, 0.0, 0.0 + half, priority: 1);
        Consider(trailing, 1.0, 1.0 - half, priority: 1);

        // Priority 2: flush-outside edge alignment (trailing -> 0.0, leading -> 1.0), matching Mac snapToBoundary.
        Consider(trailing, 0.0, 0.0 - half, priority: 2);
        Consider(leading, 1.0, 1.0 + half, priority: 2);

        return (bestCenter, bestGuide);
    }
}
