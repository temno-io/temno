using Temno.Core.Preview;
using Xunit;

namespace Temno.Core.Tests;

public sealed class PreviewTransformDragTests
{
    [Fact]
    public void Compute_MapsViewDeltasToNormalizedCenter_WithoutSnappingWhenFarFromGuides()
    {
        var result = PreviewTransformDrag.Compute(
            startCenterX: 0.30,
            startCenterY: 0.40,
            effectiveWidth: 0.20,
            effectiveHeight: 0.20,
            rotationDegrees: 0.0,
            deltaViewX: 100.0,
            deltaViewY: -50.0,
            letterboxWidth: 1000.0,
            letterboxHeight: 500.0);

        Assert.Equal(0.40, result.CenterX, precision: 9);
        Assert.Equal(0.30, result.CenterY, precision: 9);
        Assert.Null(result.SnapGuideX);
        Assert.Null(result.SnapGuideY);
        Assert.False(result.SnappedX);
        Assert.False(result.SnappedY);
    }

    [Fact]
    public void Compute_SnapsCenterToCanvasCenterWithin8PxThreshold()
    {
        // Letterbox 1000×500 -> 8 px is 0.008 on X and 0.016 on Y.
        // Move from (0.4, 0.4) to raw (0.506, 0.490): 6 px off X center, 5 px off Y center -> both snap to 0.5!
        var snapped = PreviewTransformDrag.Compute(
            startCenterX: 0.40,
            startCenterY: 0.40,
            effectiveWidth: 0.30,
            effectiveHeight: 0.30,
            rotationDegrees: 0.0,
            deltaViewX: 106.0, // +0.106 -> 0.506 (6 px from 0.5)
            deltaViewY: 45.0,  // +0.090 -> 0.490 (5 px from 0.5)
            letterboxWidth: 1000.0,
            letterboxHeight: 500.0);

        Assert.Equal(0.5, snapped.CenterX, precision: 9);
        Assert.Equal(0.5, snapped.CenterY, precision: 9);
        Assert.Equal(0.5, snapped.SnapGuideX);
        Assert.Equal(0.5, snapped.SnapGuideY);
        Assert.True(snapped.SnappedCenterX);
        Assert.True(snapped.SnappedCenterY);

        // Just outside 8 px (8.5 px on X, 8.5 px on Y) -> neither snaps.
        var unsnapped = PreviewTransformDrag.Compute(
            startCenterX: 0.50,
            startCenterY: 0.50,
            effectiveWidth: 0.30,
            effectiveHeight: 0.30,
            rotationDegrees: 0.0,
            deltaViewX: 8.5,
            deltaViewY: -8.5,
            letterboxWidth: 1000.0,
            letterboxHeight: 500.0);

        Assert.Equal(0.5085, unsnapped.CenterX, precision: 9);
        Assert.Equal(0.483, unsnapped.CenterY, precision: 9);
        Assert.Null(unsnapped.SnapGuideX);
        Assert.Null(unsnapped.SnapGuideY);

        // Exact 8.0 px threshold snaps (guarding IEEE 754 binary64 rounding at 0.5 + 8/1000).
        var exactBoundary = PreviewTransformDrag.Compute(
            startCenterX: 0.50,
            startCenterY: 0.50,
            effectiveWidth: 0.30,
            effectiveHeight: 0.30,
            rotationDegrees: 0.0,
            deltaViewX: 8.0,
            deltaViewY: -8.0,
            letterbox: new PreviewRect(100, 50, 1000.0, 500.0));

        Assert.Equal(0.5, exactBoundary.CenterX, precision: 9);
        Assert.Equal(0.5, exactBoundary.CenterY, precision: 9);
        Assert.Equal(0.5, exactBoundary.SnapGuideX);
        Assert.Equal(0.5, exactBoundary.SnapGuideY);
    }

    [Fact]
    public void Compute_UsesIndependentHorizontalAndVertical8PxThresholds_OnNonSquareCanvas()
    {
        // 16:9 letterbox 1600×900:
        // Vertical 7 px = 7/900 = 0.00778 > 8/1600 (0.005)! Mac's single-width edge threshold missed this.
        // Moving a 0.2-tall clip's top edge 7 px below top canvas edge (y=0.0) must STILL snap vertically.
        var result = PreviewTransformDrag.Compute(
            startCenterX: 0.30,
            startCenterY: 0.20,
            effectiveWidth: 0.20,
            effectiveHeight: 0.20,
            rotationDegrees: 0.0,
            deltaViewX: 0.0,
            deltaViewY: -(0.10 * 900.0 - 7.0), // rawCenterY = 0.10 + 7/900 -> top edge at 7 px
            letterboxWidth: 1600.0,
            letterboxHeight: 900.0);

        Assert.Equal(0.10, result.CenterY, precision: 9);
        Assert.Equal(0.0, result.SnapGuideY);
        Assert.Null(result.SnapGuideX);
    }

    [Fact]
    public void Compute_SnapsClipEdgesToCanvasLeftRightTopBottom()
    {
        // Clip size 0.30 × 0.20 on 1000×1000 canvas.
        // Left edge near 0.0: rawCenterX = 0.155 -> left = 0.005 (5 px) -> snaps to 0.15, guide 0.0.
        var leftSnap = PreviewTransformDrag.Compute(
            startCenterX: 0.50,
            startCenterY: 0.50,
            effectiveWidth: 0.30,
            effectiveHeight: 0.20,
            rotationDegrees: 0.0,
            deltaViewX: -345.0, // rawCenterX = 0.155
            deltaViewY: -396.0, // rawCenterY = 0.104 -> top = 0.004 (4 px)
            letterboxWidth: 1000.0,
            letterboxHeight: 1000.0);

        Assert.Equal(0.15, leftSnap.CenterX, precision: 9);
        Assert.Equal(0.10, leftSnap.CenterY, precision: 9);
        Assert.Equal(0.0, leftSnap.SnapGuideX);
        Assert.Equal(0.0, leftSnap.SnapGuideY);
        Assert.False(leftSnap.SnappedCenterX);
        Assert.False(leftSnap.SnappedCenterY);

        // Right & bottom edges near 1.0: rawCenterX = 0.844 -> right = 0.994 (6 px), rawCenterY = 0.893 -> bottom = 0.993 (7 px).
        var rightBottomSnap = PreviewTransformDrag.Compute(
            startCenterX: 0.50,
            startCenterY: 0.50,
            effectiveWidth: 0.30,
            effectiveHeight: 0.20,
            rotationDegrees: 0.0,
            deltaViewX: 344.0,
            deltaViewY: 393.0,
            letterboxWidth: 1000.0,
            letterboxHeight: 1000.0);

        Assert.Equal(0.85, rightBottomSnap.CenterX, precision: 9);
        Assert.Equal(0.90, rightBottomSnap.CenterY, precision: 9);
        Assert.Equal(1.0, rightBottomSnap.SnapGuideX);
        Assert.Equal(1.0, rightBottomSnap.SnapGuideY);
    }

    [Fact]
    public void Compute_FullFrameClipNearCenter_PrefersCenterGuideOverEdgeTies()
    {
        // Width = 1.0, Height = 1.0 dragged 4 px off center: center (0.5), left (0.0), and right (1.0)
        // are all 4 px away. Center guide (0.5) must win the tie.
        var result = PreviewTransformDrag.Compute(
            startCenterX: 0.5,
            startCenterY: 0.5,
            effectiveWidth: 1.0,
            effectiveHeight: 1.0,
            rotationDegrees: 0.0,
            deltaViewX: 4.0,
            deltaViewY: -4.0,
            letterboxWidth: 1000.0,
            letterboxHeight: 1000.0);

        Assert.Equal(0.5, result.CenterX, precision: 9);
        Assert.Equal(0.5, result.CenterY, precision: 9);
        Assert.Equal(0.5, result.SnapGuideX);
        Assert.Equal(0.5, result.SnapGuideY);
    }

    [Fact]
    public void Compute_SuppressesSnappingWhileRotated()
    {
        var result = PreviewTransformDrag.Compute(
            startCenterX: 0.50,
            startCenterY: 0.50,
            effectiveWidth: 0.30,
            effectiveHeight: 0.30,
            rotationDegrees: 15.0,
            deltaViewX: 3.0,
            deltaViewY: -2.0,
            letterboxWidth: 1000.0,
            letterboxHeight: 1000.0);

        Assert.Equal(0.503, result.CenterX, precision: 9);
        Assert.Equal(0.498, result.CenterY, precision: 9);
        Assert.Null(result.SnapGuideX);
        Assert.Null(result.SnapGuideY);
    }

    [Fact]
    public void Compute_AltBypassDisablesAllSnapping()
    {
        // Both center and edge would snap without bypassSnap.
        var centerBypass = PreviewTransformDrag.Compute(
            startCenterX: 0.50,
            startCenterY: 0.50,
            effectiveWidth: 0.30,
            effectiveHeight: 0.30,
            rotationDegrees: 0.0,
            deltaViewX: 2.0,
            deltaViewY: -3.0,
            letterboxWidth: 1000.0,
            letterboxHeight: 1000.0,
            bypassSnap: true);

        Assert.Equal(0.502, centerBypass.CenterX, precision: 9);
        Assert.Equal(0.497, centerBypass.CenterY, precision: 9);
        Assert.Null(centerBypass.SnapGuideX);
        Assert.Null(centerBypass.SnapGuideY);

        var edgeBypass = PreviewTransformDrag.Compute(
            startCenterX: 0.15,
            startCenterY: 0.50,
            effectiveWidth: 0.30,
            effectiveHeight: 0.30,
            rotationDegrees: 0.0,
            deltaViewX: 3.0, // left edge at 3 px
            deltaViewY: 0.0,
            letterboxWidth: 1000.0,
            letterboxHeight: 1000.0,
            bypassSnap: true);

        Assert.Equal(0.153, edgeBypass.CenterX, precision: 9);
        Assert.Null(edgeBypass.SnapGuideX);
    }

    [Fact]
    public void Compute_AccountsForVisualCenterOffsetOnAsymmetricallyCroppedClip()
    {
        // Transform width 0.8 cropped 25% on left -> visible width 0.6, visible center is Transform.CenterX + 0.1.
        // Dragging until visible left edge is 4 px from 0.0 (visible center = 0.304 -> transform center = 0.204):
        // must snap visible left edge to 0.0 (visible center = 0.30 -> transform center = 0.20)!
        var result = PreviewTransformDrag.Compute(
            startCenterX: 0.50,
            startCenterY: 0.50,
            effectiveWidth: 0.60,
            effectiveHeight: 0.80,
            rotationDegrees: 0.0,
            deltaViewX: -296.0, // rawTransformCenterX = 0.204 -> visCenter = 0.304 -> visLeft = 0.004 (4 px)
            deltaViewY: 0.0,
            letterboxWidth: 1000.0,
            letterboxHeight: 1000.0,
            visualCenterOffsetX: 0.10,
            visualCenterOffsetY: 0.0);

        Assert.Equal(0.20, result.CenterX, precision: 9);
        Assert.Equal(0.0, result.SnapGuideX);
        Assert.Equal(0.50, result.CenterY, precision: 9);
        Assert.Equal(0.5, result.SnapGuideY);
    }

    [Fact]
    public void Compute_AllowsOffCanvasPositionsWithoutClamping()
    {
        var result = PreviewTransformDrag.Compute(
            startCenterX: 0.50,
            startCenterY: 0.50,
            effectiveWidth: 0.30,
            effectiveHeight: 0.30,
            rotationDegrees: 0.0,
            deltaViewX: -750.0,
            deltaViewY: 850.0,
            letterboxWidth: 1000.0,
            letterboxHeight: 1000.0);

        Assert.Equal(-0.25, result.CenterX, precision: 9);
        Assert.Equal(1.35, result.CenterY, precision: 9);
        Assert.Null(result.SnapGuideX);
        Assert.Null(result.SnapGuideY);
    }

    [Fact]
    public void Compute_CollapsedLetterbox_ReturnsStartUnchanged()
    {
        var result = PreviewTransformDrag.Compute(
            startCenterX: 0.42,
            startCenterY: 0.68,
            effectiveWidth: 0.30,
            effectiveHeight: 0.30,
            rotationDegrees: 0.0,
            deltaViewX: 50.0,
            deltaViewY: 50.0,
            letterbox: PreviewRect.Empty);

        Assert.Equal(0.42, result.CenterX);
        Assert.Equal(0.68, result.CenterY);
        Assert.Null(result.SnapGuideX);
        Assert.Null(result.SnapGuideY);
    }
}
