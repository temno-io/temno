using Temno.Core.Editing;
using Temno.Core.IO;
using Temno.Core.Models;
using Temno.Core.Preview;
using Temno.Core.Session;
using Xunit;

namespace Temno.Core.Tests;

public sealed class PreviewTransformHandlesTests
{
    private static PreviewOverlayBox MakeBox(
        double centerX = 500,
        double centerY = 300,
        double width = 400,
        double height = 200,
        double rotationDegrees = 0,
        PreviewRect? letterbox = null)
    {
        var lb = letterbox ?? new PreviewRect(0, 0, 1000, 600);
        var effW = width / lb.Width;
        var effH = height / lb.Height;
        return new PreviewOverlayBox(
            ClipId: "C1",
            CenterX: centerX,
            CenterY: centerY,
            Width: width,
            Height: height,
            RotationDegrees: rotationDegrees,
            Letterbox: lb,
            EffectiveWidth: effW,
            EffectiveHeight: effH,
            VisualCenterOffsetX: 0,
            VisualCenterOffsetY: 0,
            PlacedWidth: effW,
            PlacedHeight: effH);
    }

    private static PreviewTransformHandle Opposite(PreviewTransformHandle handle) => handle switch
    {
        PreviewTransformHandle.TopLeft => PreviewTransformHandle.BottomRight,
        PreviewTransformHandle.Top => PreviewTransformHandle.Bottom,
        PreviewTransformHandle.TopRight => PreviewTransformHandle.BottomLeft,
        PreviewTransformHandle.Right => PreviewTransformHandle.Left,
        PreviewTransformHandle.BottomRight => PreviewTransformHandle.TopLeft,
        PreviewTransformHandle.Bottom => PreviewTransformHandle.Top,
        PreviewTransformHandle.BottomLeft => PreviewTransformHandle.TopRight,
        PreviewTransformHandle.Left => PreviewTransformHandle.Right,
        _ => PreviewTransformHandle.None,
    };

    // ------------------------------------------------------------------ GetHandlePoints

    [Fact]
    public void GetHandlePoints_ReturnsAllEightPointsInClockwiseOrder_Unrotated()
    {
        var box = MakeBox(centerX: 500, centerY: 300, width: 400, height: 200);
        var points = PreviewTransformHandles.GetHandlePoints(box);

        Assert.Equal(8, points.Length);
        var byHandle = points.ToDictionary(p => p.Handle);

        Assert.Equal((300.0, 200.0), (byHandle[PreviewTransformHandle.TopLeft].X, byHandle[PreviewTransformHandle.TopLeft].Y));
        Assert.Equal((500.0, 200.0), (byHandle[PreviewTransformHandle.Top].X, byHandle[PreviewTransformHandle.Top].Y));
        Assert.Equal((700.0, 200.0), (byHandle[PreviewTransformHandle.TopRight].X, byHandle[PreviewTransformHandle.TopRight].Y));
        Assert.Equal((700.0, 300.0), (byHandle[PreviewTransformHandle.Right].X, byHandle[PreviewTransformHandle.Right].Y));
        Assert.Equal((700.0, 400.0), (byHandle[PreviewTransformHandle.BottomRight].X, byHandle[PreviewTransformHandle.BottomRight].Y));
        Assert.Equal((500.0, 400.0), (byHandle[PreviewTransformHandle.Bottom].X, byHandle[PreviewTransformHandle.Bottom].Y));
        Assert.Equal((300.0, 400.0), (byHandle[PreviewTransformHandle.BottomLeft].X, byHandle[PreviewTransformHandle.BottomLeft].Y));
        Assert.Equal((300.0, 300.0), (byHandle[PreviewTransformHandle.Left].X, byHandle[PreviewTransformHandle.Left].Y));
    }

    [Fact]
    public void GetHandlePoints_RotatesClockwiseAboutBoxCenter()
    {
        // 90 degrees CW: Top (0, -100) -> (+100, 0), Right (+200, 0) -> (0, +200).
        var box = MakeBox(centerX: 500, centerY: 300, width: 400, height: 200, rotationDegrees: 90);
        var byHandle = PreviewTransformHandles.GetHandlePoints(box).ToDictionary(p => p.Handle);

        Assert.Equal(600.0, byHandle[PreviewTransformHandle.Top].X, precision: 6);
        Assert.Equal(300.0, byHandle[PreviewTransformHandle.Top].Y, precision: 6);
        Assert.Equal(500.0, byHandle[PreviewTransformHandle.Right].X, precision: 6);
        Assert.Equal(500.0, byHandle[PreviewTransformHandle.Right].Y, precision: 6);
        Assert.Equal(600.0, byHandle[PreviewTransformHandle.TopLeft].X, precision: 6);
        Assert.Equal(100.0, byHandle[PreviewTransformHandle.TopLeft].Y, precision: 6);
        Assert.Equal(400.0, byHandle[PreviewTransformHandle.BottomRight].X, precision: 6);
        Assert.Equal(500.0, byHandle[PreviewTransformHandle.BottomRight].Y, precision: 6);
    }

    [Fact]
    public void GetHandlePoints_ClampsViewportBoundaryHandlesInward_WithoutClampingOffscreenHandles()
    {
        // 100% full-frame clip filling a 1000×600 viewport -> all 8 handles rest on viewport edges.
        var fullFrame = MakeBox(centerX: 500, centerY: 300, width: 1000, height: 600);
        var clamped = PreviewTransformHandles.GetHandlePoints(fullFrame, viewWidth: 1000, viewHeight: 600, visualRadius: 4.0)
            .ToDictionary(p => p.Handle);

        Assert.Equal(4.0, clamped[PreviewTransformHandle.TopLeft].X, precision: 6);
        Assert.Equal(4.0, clamped[PreviewTransformHandle.TopLeft].Y, precision: 6);
        Assert.Equal(0.0, clamped[PreviewTransformHandle.TopLeft].RawX, precision: 6);
        Assert.Equal(0.0, clamped[PreviewTransformHandle.TopLeft].RawY, precision: 6);

        Assert.Equal(500.0, clamped[PreviewTransformHandle.Top].X, precision: 6);
        Assert.Equal(4.0, clamped[PreviewTransformHandle.Top].Y, precision: 6);
        Assert.Equal(996.0, clamped[PreviewTransformHandle.BottomRight].X, precision: 6);
        Assert.Equal(596.0, clamped[PreviewTransformHandle.BottomRight].Y, precision: 6);

        // Zoomed-in 200% clip -> corners at (-500, -300) and (1500, 900) are offscreen and must NOT clamp into view.
        var zoomed = MakeBox(centerX: 500, centerY: 300, width: 2000, height: 1200);
        var zoomedPts = PreviewTransformHandles.GetHandlePoints(zoomed, viewWidth: 1000, viewHeight: 600, visualRadius: 4.0)
            .ToDictionary(p => p.Handle);

        Assert.Equal(-500.0, zoomedPts[PreviewTransformHandle.TopLeft].X, precision: 6);
        Assert.Equal(-300.0, zoomedPts[PreviewTransformHandle.TopLeft].Y, precision: 6);
        Assert.Equal(1500.0, zoomedPts[PreviewTransformHandle.BottomRight].X, precision: 6);
        Assert.Equal(900.0, zoomedPts[PreviewTransformHandle.BottomRight].Y, precision: 6);
    }

    [Fact]
    public void GetHandlePoints_ReturnsEmptyForInvalidBoxes()
    {
        Assert.Empty(PreviewTransformHandles.GetHandlePoints(MakeBox(width: 0)));
        Assert.Empty(PreviewTransformHandles.GetHandlePoints(MakeBox(height: -10)));
        Assert.Empty(PreviewTransformHandles.GetHandlePoints(MakeBox(centerX: double.NaN)));
    }

    // ------------------------------------------------------------------ HitTest

    [Fact]
    public void HitTest_HitsAllEightHandles_IncludingOuterHalfOutsideBox()
    {
        var box = MakeBox(centerX: 500, centerY: 300, width: 400, height: 200);
        var points = PreviewTransformHandles.GetHandlePoints(box);

        foreach (var pt in points)
        {
            var (sx, sy) = PreviewTransformHandles.Signs(pt.Handle);
            // Exact center
            Assert.Equal(pt.Handle, PreviewTransformHandles.HitTest(box, pt.X, pt.Y));
            // Outer half (5 DIPs outside the bounding box!) must still grab the handle rather than disarming.
            var outerX = pt.X + sx * 5.0;
            var outerY = pt.Y + sy * 5.0;
            Assert.False(box.ContainsViewPoint(outerX, outerY));
            Assert.Equal(pt.Handle, PreviewTransformHandles.HitTest(box, outerX, outerY));
        }

        // Box interior far from handles returns None (move-drag).
        Assert.Equal(PreviewTransformHandle.None, PreviewTransformHandles.HitTest(box, 500, 300));
    }

    [Fact]
    public void HitTest_FullFrameClampedHandle_IsClickableAcrossEntireVisibleDot()
    {
        var fullFrame = MakeBox(centerX: 500, centerY: 300, width: 1000, height: 600);
        // Clamped TopLeft center is (4, 4); its far inner pixel at (7.5, 7.5) is > 10 DIPs from raw (0, 0)
        // but only ~4.95 DIPs from clamped (4, 4) -> must hit TopLeft cleanly.
        Assert.Equal(
            PreviewTransformHandle.TopLeft,
            PreviewTransformHandles.HitTest(fullFrame, 7.5, 7.5, viewWidth: 1000, viewHeight: 600, visualRadius: 4.0));

        // Zoomed-in 200% clip has offscreen handles -> clicking viewport corner (4, 4) must NOT grab an offscreen handle.
        var zoomed = MakeBox(centerX: 500, centerY: 300, width: 2000, height: 1200);
        Assert.Equal(
            PreviewTransformHandle.None,
            PreviewTransformHandles.HitTest(zoomed, 4.0, 4.0, viewWidth: 1000, viewHeight: 600, visualRadius: 4.0));
    }

    [Fact]
    public void HitTest_TinyBoxPreservesMovableCenterWhileKeepingHandlesGrabbable()
    {
        var tiny = MakeBox(centerX: 200, centerY: 200, width: 16, height: 16);

        // Exact center of a 16×16 box is 8 DIPs from edges -> interior cap shrinks to 4.8 DIPs so center moves the clip.
        Assert.Equal(PreviewTransformHandle.None, PreviewTransformHandles.HitTest(tiny, 200, 200));

        // Clicking directly on a handle or slightly outside a corner grabs the handle cleanly.
        Assert.Equal(PreviewTransformHandle.TopLeft, PreviewTransformHandles.HitTest(tiny, 192, 192));
        Assert.Equal(PreviewTransformHandle.TopLeft, PreviewTransformHandles.HitTest(tiny, 187, 187));
        Assert.Equal(PreviewTransformHandle.Right, PreviewTransformHandles.HitTest(tiny, 212, 200));
    }

    [Fact]
    public void HitTest_RotatedClipHitsAllEightRotatedHandles()
    {
        var box = MakeBox(centerX: 500, centerY: 300, width: 400, height: 200, rotationDegrees: 37.0);
        foreach (var pt in PreviewTransformHandles.GetHandlePoints(box))
        {
            Assert.Equal(pt.Handle, PreviewTransformHandles.HitTest(box, pt.X, pt.Y));
        }
    }

    // ------------------------------------------------------------------ CursorForHandle

    [Theory]
    [InlineData(PreviewTransformHandle.None, 0, PreviewTransformCursor.Arrow)]
    [InlineData(PreviewTransformHandle.Left, 0, PreviewTransformCursor.ResizeWestEast)]
    [InlineData(PreviewTransformHandle.Right, 0, PreviewTransformCursor.ResizeWestEast)]
    [InlineData(PreviewTransformHandle.Top, 0, PreviewTransformCursor.ResizeNorthSouth)]
    [InlineData(PreviewTransformHandle.Bottom, 0, PreviewTransformCursor.ResizeNorthSouth)]
    [InlineData(PreviewTransformHandle.TopLeft, 0, PreviewTransformCursor.ResizeNorthWestSouthEast)]
    [InlineData(PreviewTransformHandle.BottomRight, 0, PreviewTransformCursor.ResizeNorthWestSouthEast)]
    [InlineData(PreviewTransformHandle.TopRight, 0, PreviewTransformCursor.ResizeNorthEastSouthWest)]
    [InlineData(PreviewTransformHandle.BottomLeft, 0, PreviewTransformCursor.ResizeNorthEastSouthWest)]
    [InlineData(PreviewTransformHandle.Right, 90, PreviewTransformCursor.ResizeNorthSouth)]
    [InlineData(PreviewTransformHandle.Top, 90, PreviewTransformCursor.ResizeWestEast)]
    [InlineData(PreviewTransformHandle.TopLeft, 90, PreviewTransformCursor.ResizeNorthEastSouthWest)]
    [InlineData(PreviewTransformHandle.Right, 45, PreviewTransformCursor.ResizeNorthWestSouthEast)]
    [InlineData(PreviewTransformHandle.Bottom, 45, PreviewTransformCursor.ResizeNorthEastSouthWest)]
    [InlineData(PreviewTransformHandle.Right, -45, PreviewTransformCursor.ResizeNorthEastSouthWest)]
    public void CursorForHandle_RotatesWithClipOrientation(
        PreviewTransformHandle handle,
        double rotationDegrees,
        PreviewTransformCursor expected)
    {
        Assert.Equal(expected, PreviewTransformHandles.CursorForHandle(handle, rotationDegrees));
    }

    // ------------------------------------------------------------------ ComputeScaleBounds

    [Fact]
    public void ComputeScaleBounds_MatchesInspectorRangeAndNeverJumpsOutOfRangeStarts()
    {
        var (min100, max100) = PreviewTransformResize.ComputeScaleBounds(1.0, 1.0, 1.0);
        Assert.Equal(0.05, min100, precision: 9);
        Assert.Equal(4.0, max100, precision: 9);

        var (min200, max200) = PreviewTransformResize.ComputeScaleBounds(2.0, 2.0, 2.0);
        Assert.Equal(0.025, min200, precision: 9);
        Assert.Equal(2.0, max200, precision: 9);

        // Clip already at 500% -> maxK stays >= 1.0 so starting a drag does not abruptly snap down to 400%.
        var (min500, max500) = PreviewTransformResize.ComputeScaleBounds(5.0, 5.0, 5.0);
        Assert.Equal(0.01, min500, precision: 9);
        Assert.Equal(1.0, max500, precision: 9);

        // Clip already at 2% -> minK stays <= 1.0 so starting a drag does not abruptly jump up to 5%.
        var (min2, max2) = PreviewTransformResize.ComputeScaleBounds(0.02, 0.02, 0.02);
        Assert.Equal(1.0, min2, precision: 9);
        Assert.Equal(200.0, max2, precision: 9);
    }

    // ------------------------------------------------------------------ Resize all 8 handles

    [Theory]
    [InlineData(PreviewTransformHandle.TopLeft, -100, -50, 1.25)]
    [InlineData(PreviewTransformHandle.TopLeft, 200, 100, 0.5)]
    [InlineData(PreviewTransformHandle.TopRight, 100, -50, 1.25)]
    [InlineData(PreviewTransformHandle.BottomRight, 200, 100, 1.5)]
    [InlineData(PreviewTransformHandle.BottomLeft, -200, 100, 1.5)]
    [InlineData(PreviewTransformHandle.Right, 100, 999, 1.25)]   // perpendicular Y ignored on side handle
    [InlineData(PreviewTransformHandle.Left, -100, -999, 1.25)]  // perpendicular Y ignored on side handle
    [InlineData(PreviewTransformHandle.Bottom, 999, 100, 1.5)]   // perpendicular X ignored on side handle
    [InlineData(PreviewTransformHandle.Top, -999, -50, 1.25)]    // perpendicular X ignored on side handle
    public void Compute_AllEightHandlesScaleUniformlyAndPinOppositeAnchor(
        PreviewTransformHandle handle,
        double deltaX,
        double deltaY,
        double expectedScale)
    {
        // 1000×500 letterbox; start box 400×200 (0.4×0.4 normalized) centered at (0.5, 0.5).
        var lb = new PreviewRect(0, 0, 1000, 500);
        var startBox = MakeBox(centerX: 500, centerY: 250, width: 400, height: 200, rotationDegrees: 0, letterbox: lb);
        var anchorHandle = Opposite(handle);
        var startAnchor = PreviewTransformHandles.GetHandlePoints(startBox).First(p => p.Handle == anchorHandle);

        var result = PreviewTransformResize.Compute(
            handle,
            startCenterX: 0.5,
            startCenterY: 0.5,
            startBaseWidth: 0.4,
            startBaseHeight: 0.4,
            effectiveWidth: 0.4,
            effectiveHeight: 0.4,
            rotationDegrees: 0.0,
            deltaViewX: deltaX,
            deltaViewY: deltaY,
            letterbox: lb,
            bypassSnap: true);

        Assert.Equal(expectedScale, result.ScaleFactor, precision: 9);
        Assert.Equal(0.4 * expectedScale, result.Width, precision: 9);
        Assert.Equal(0.4 * expectedScale, result.Height, precision: 9);

        // Verify the opposite corner/edge midpoint remained pinned in view space.
        var endBox = MakeBox(
            centerX: lb.X + result.CenterX * lb.Width,
            centerY: lb.Y + result.CenterY * lb.Height,
            width: result.Width * lb.Width,
            height: result.Height * lb.Height,
            rotationDegrees: 0,
            letterbox: lb);
        var endAnchor = PreviewTransformHandles.GetHandlePoints(endBox).First(p => p.Handle == anchorHandle);

        Assert.Equal(startAnchor.X, endAnchor.X, precision: 6);
        Assert.Equal(startAnchor.Y, endAnchor.Y, precision: 6);
    }

    [Fact]
    public void Compute_DraggingPastOppositeAnchorClampsCleanlyWithoutInversion()
    {
        var lb = new PreviewRect(0, 0, 1000, 500);
        var result = PreviewTransformResize.Compute(
            PreviewTransformHandle.BottomRight,
            startCenterX: 0.5,
            startCenterY: 0.5,
            startBaseWidth: 0.4,
            startBaseHeight: 0.4,
            effectiveWidth: 0.4,
            effectiveHeight: 0.4,
            rotationDegrees: 0.0,
            deltaViewX: -2000,
            deltaViewY: -1000,
            letterbox: lb,
            minScaleFactor: 0.05,
            maxScaleFactor: 4.0,
            bypassSnap: true);

        Assert.Equal(0.05, result.ScaleFactor, precision: 9);
        Assert.Equal(0.02, result.Width, precision: 9);
        Assert.Equal(0.02, result.Height, precision: 9);
        // TopLeft stays pinned at (0.3, 0.3) -> new center is (0.31, 0.31).
        Assert.Equal(0.31, result.CenterX, precision: 9);
        Assert.Equal(0.31, result.CenterY, precision: 9);
    }

    [Theory]
    [InlineData(35.0)]
    [InlineData(90.0)]
    [InlineData(-60.0)]
    [InlineData(180.0)]
    public void Compute_RotatedClipOnNonSquareCanvas_PinsOppositeAnchorForAllEightHandles(double rotationDegrees)
    {
        var lb = new PreviewRect(80, 40, 1600, 900);
        const double startCx = 0.45;
        const double startCy = 0.52;
        const double startW = 0.25;
        const double startH = 0.25;
        var startBox = MakeBox(
            centerX: lb.X + startCx * lb.Width,
            centerY: lb.Y + startCy * lb.Height,
            width: startW * lb.Width,
            height: startH * lb.Height,
            rotationDegrees: rotationDegrees,
            letterbox: lb);
        var startPoints = PreviewTransformHandles.GetHandlePoints(startBox).ToDictionary(p => p.Handle);

        foreach (var handle in PreviewTransformHandles.All)
        {
            var anchor = Opposite(handle);
            var startAnchor = startPoints[anchor];
            var startHandle = startPoints[handle];
            // Drag 50% further outward along the exact rotated ray from anchor to handle.
            var deltaX = 0.5 * (startHandle.X - startAnchor.X);
            var deltaY = 0.5 * (startHandle.Y - startAnchor.Y);

            var result = PreviewTransformResize.Compute(
                handle,
                startCx,
                startCy,
                startW,
                startH,
                startW,
                startH,
                rotationDegrees,
                deltaX,
                deltaY,
                lb,
                bypassSnap: false); // snapping must also be suppressed while rotated

            Assert.Equal(1.5, result.ScaleFactor, precision: 6);
            Assert.Null(result.SnapGuideX);
            Assert.Null(result.SnapGuideY);

            var endBox = MakeBox(
                centerX: lb.X + result.CenterX * lb.Width,
                centerY: lb.Y + result.CenterY * lb.Height,
                width: result.Width * lb.Width,
                height: result.Height * lb.Height,
                rotationDegrees: rotationDegrees,
                letterbox: lb);
            var endPoints = PreviewTransformHandles.GetHandlePoints(endBox).ToDictionary(p => p.Handle);

            // Opposite anchor pinned in view space; dragged handle tracks pointer exact-to-subpixel.
            Assert.Equal(startAnchor.X, endPoints[anchor].X, precision: 5);
            Assert.Equal(startAnchor.Y, endPoints[anchor].Y, precision: 5);
            Assert.Equal(startHandle.X + deltaX, endPoints[handle].X, precision: 5);
            Assert.Equal(startHandle.Y + deltaY, endPoints[handle].Y, precision: 5);
        }
    }

    [Fact]
    public void Compute_CroppedRotatedFlippedPortraitClip_PinsVisibleOppositeCornerThroughPreviewHitTester()
    {
        // Portrait 900×1600 media inside an aspect-mismatched 1.0×1.0 transform box, cropped, flipped, and rotated.
        var clip = new Clip
        {
            Id = "C-CROP",
            MediaType = ClipType.image,
            SourceClipType = ClipType.image,
            MediaRef = "M1",
            StartFrame = 0,
            DurationFrames = 60,
            Transform = new Transform
            {
                CenterX = 0.42,
                CenterY = 0.55,
                Width = 0.5,
                Height = 0.5,
                Rotation = 25.0,
                FlipHorizontal = true,
                FlipVertical = false,
            },
            Crop = new Crop { Left = 0.2, Top = 0.1, Right = 0.1, Bottom = 0.25 },
        };
        var timeline = new Timeline
        {
            Width = 1920,
            Height = 1080,
            Fps = 30,
            Tracks = [new Track { Type = ClipType.video, Clips = [clip] }],
        };
        var manifest = new MediaManifest
        {
            Entries = [new MediaManifestEntry { Id = "M1", Type = ClipType.image, SourceWidth = 900, SourceHeight = 1600 }],
        };
        var sourceSize = PreviewHitTester.CreateSourceSizeResolver(manifest);

        var startBox = PreviewHitTester.TryGetOverlayBox(timeline, clip.Id, frame: 10, viewWidth: 1600, viewHeight: 900, sourceSize)!.Value;
        var startPoints = PreviewTransformHandles.GetHandlePoints(startBox).ToDictionary(p => p.Handle);
        var startAnchor = startPoints[PreviewTransformHandle.TopLeft];
        var startHandle = startPoints[PreviewTransformHandle.BottomRight];
        var deltaX = 0.4 * (startHandle.X - startAnchor.X);
        var deltaY = 0.4 * (startHandle.Y - startAnchor.Y);

        var resized = PreviewTransformResize.Compute(
            PreviewTransformHandle.BottomRight,
            clip.Transform.CenterX,
            clip.Transform.CenterY,
            startBox.BaseWidth,
            startBox.BaseHeight,
            startBox.EffectiveWidth,
            startBox.EffectiveHeight,
            startBox.RotationDegrees,
            deltaX,
            deltaY,
            startBox.Letterbox,
            bypassSnap: true,
            visualCenterOffsetX: startBox.VisualCenterOffsetX,
            visualCenterOffsetY: startBox.VisualCenterOffsetY);

        clip.Transform.CenterX = resized.CenterX;
        clip.Transform.CenterY = resized.CenterY;
        clip.Transform.Width = resized.Width;
        clip.Transform.Height = resized.Height;

        var endBox = PreviewHitTester.TryGetOverlayBox(timeline, clip.Id, frame: 10, viewWidth: 1600, viewHeight: 900, sourceSize)!.Value;
        var endPoints = PreviewTransformHandles.GetHandlePoints(endBox).ToDictionary(p => p.Handle);

        Assert.Equal(startAnchor.X, endPoints[PreviewTransformHandle.TopLeft].X, precision: 4);
        Assert.Equal(startAnchor.Y, endPoints[PreviewTransformHandle.TopLeft].Y, precision: 4);
        Assert.Equal(startHandle.X + deltaX, endPoints[PreviewTransformHandle.BottomRight].X, precision: 4);
        Assert.Equal(startHandle.Y + deltaY, endPoints[PreviewTransformHandle.BottomRight].Y, precision: 4);
    }

    // ------------------------------------------------------------------ Canvas snapping during resize

    [Fact]
    public void Compute_SnapsDraggedEdgesToCanvasEdgesAndCenter_AndRespectsAltBypass()
    {
        var lb = new PreviewRect(0, 0, 1000, 500);
        // Box spans [0.0..0.5, 0.0..0.5] (center 0.25, 0.25, size 0.5×0.5).
        // Drag BottomRight to (995, 497.5): 5 px from X=1.0, 2.5 px from Y=1.0 -> snaps cleanly to k=2.0 with both guides!
        var snapped = PreviewTransformResize.Compute(
            PreviewTransformHandle.BottomRight,
            startCenterX: 0.25,
            startCenterY: 0.25,
            startBaseWidth: 0.5,
            startBaseHeight: 0.5,
            effectiveWidth: 0.5,
            effectiveHeight: 0.5,
            rotationDegrees: 0.0,
            deltaViewX: 495.0,
            deltaViewY: 247.5,
            letterbox: lb,
            bypassSnap: false);

        Assert.Equal(2.0, snapped.ScaleFactor, precision: 9);
        Assert.Equal(1.0, snapped.Width, precision: 9);
        Assert.Equal(1.0, snapped.Height, precision: 9);
        Assert.Equal(0.5, snapped.CenterX, precision: 9);
        Assert.Equal(0.5, snapped.CenterY, precision: 9);
        Assert.Equal(1.0, snapped.SnapGuideX);
        Assert.Equal(1.0, snapped.SnapGuideY);

        // Same drag with Alt bypass does not snap.
        var bypassed = PreviewTransformResize.Compute(
            PreviewTransformHandle.BottomRight,
            startCenterX: 0.25,
            startCenterY: 0.25,
            startBaseWidth: 0.5,
            startBaseHeight: 0.5,
            effectiveWidth: 0.5,
            effectiveHeight: 0.5,
            rotationDegrees: 0.0,
            deltaViewX: 495.0,
            deltaViewY: 247.5,
            letterbox: lb,
            bypassSnap: true);

        Assert.Equal(1.99, bypassed.ScaleFactor, precision: 6);
        Assert.Null(bypassed.SnapGuideX);
        Assert.Null(bypassed.SnapGuideY);

        // Side handle Right snapping right edge to canvas centre 0.5:
        // Box spans [0.1..0.3, 0.4..0.6] (center 0.2, 0.5, size 0.2×0.2). Drag Right +196 px -> raw right = 0.496 (4 px from 0.5).
        var sideCenterSnap = PreviewTransformResize.Compute(
            PreviewTransformHandle.Right,
            startCenterX: 0.2,
            startCenterY: 0.5,
            startBaseWidth: 0.2,
            startBaseHeight: 0.2,
            effectiveWidth: 0.2,
            effectiveHeight: 0.2,
            rotationDegrees: 0.0,
            deltaViewX: 196.0,
            deltaViewY: 0.0,
            letterbox: lb,
            bypassSnap: false);

        Assert.Equal(2.0, sideCenterSnap.ScaleFactor, precision: 9);
        Assert.Equal(0.4, sideCenterSnap.Width, precision: 9);
        Assert.Equal(0.3, sideCenterSnap.CenterX, precision: 9); // left pinned at 0.1, right snapped to 0.5
        Assert.Equal(0.5, sideCenterSnap.SnapGuideX);
        Assert.Null(sideCenterSnap.SnapGuideY);
    }

    [Fact]
    public void Compute_HandlesDegenerateInputsSafely()
    {
        var lb = new PreviewRect(0, 0, 1000, 500);

        var none = PreviewTransformResize.Compute(
            PreviewTransformHandle.None, 0.5, 0.5, 0.4, 0.4, 0.4, 0.4, 0, 100, 50, lb);
        Assert.Equal(1.0, none.ScaleFactor);
        Assert.Equal(0.4, none.Width);

        var emptyLb = PreviewTransformResize.Compute(
            PreviewTransformHandle.Right, 0.5, 0.5, 0.4, 0.4, 0.4, 0.4, 0, 100, 50, PreviewRect.Empty);
        Assert.Equal(1.0, emptyLb.ScaleFactor);

        var nanDelta = PreviewTransformResize.Compute(
            PreviewTransformHandle.BottomRight, 0.5, 0.5, 0.4, 0.4, 0.4, 0.4, 0, double.NaN, double.PositiveInfinity, lb, bypassSnap: true);
        Assert.Equal(1.0, nanDelta.ScaleFactor);
        Assert.Equal(0.5, nanDelta.CenterX);
        Assert.Equal(0.5, nanDelta.CenterY);
    }

    // ------------------------------------------------------------------ Keyframe + Undo integration

    [Fact]
    public void HandleResizeMutation_WithActivePositionTrack_PinsOppositeCornerAtPlayheadAndPreservesOtherKeyframeCenters()
    {
        var clip = new Clip
        {
            Id = "C-KF",
            MediaType = ClipType.video,
            SourceClipType = ClipType.video,
            StartFrame = 0,
            DurationFrames = 90,
            Transform = new Transform { CenterX = 0.5, CenterY = 0.5, Width = 0.4, Height = 0.4 },
            PositionTrack = new KeyframeTrack<AnimPair>
            {
                Keyframes =
                [
                    new Keyframe<AnimPair> { Frame = 0, Value = new AnimPair(0.10, 0.10) },  // center (0.30, 0.30)
                    new Keyframe<AnimPair> { Frame = 60, Value = new AnimPair(0.50, 0.50) }, // center (0.70, 0.70)
                ],
            },
        };
        var project = new ProjectFile
        {
            Timelines =
            [
                new Timeline
                {
                    Id = "TL-1",
                    Width = 1000,
                    Height = 500,
                    Fps = 30,
                    Tracks = [new Track { Type = ClipType.video, Clips = [clip] }],
                },
            ],
        };
        var session = new ProjectSession(project, new MediaManifest(), packagePath: null);
        var live = new ClipLiveEdit();
        live.Begin(session);

        var lb = new PreviewRect(0, 0, 1000, 500);
        // At frame 0, box spans [0.10..0.50, 0.10..0.50] (center 0.30, 0.30).
        // Resize via BottomRight by +200 px X, +100 px Y -> k=1.5 (size 0.6×0.6, TopLeft pinned at 0.10, 0.10, center 0.40, 0.40).
        var resized = PreviewTransformResize.Compute(
            PreviewTransformHandle.BottomRight,
            startCenterX: 0.30,
            startCenterY: 0.30,
            startBaseWidth: 0.40,
            startBaseHeight: 0.40,
            effectiveWidth: 0.40,
            effectiveHeight: 0.40,
            rotationDegrees: 0.0,
            deltaViewX: 200.0,
            deltaViewY: 100.0,
            letterbox: lb,
            bypassSnap: true);

        live.Mutate(() =>
        {
            KeyframeCommands.WriteScaleSizeInPlace(clip, timelineFrame: 0, resized.Width, resized.Height);
            KeyframeCommands.WritePositionCenterInPlace(clip, timelineFrame: 0, resized.CenterX, resized.CenterY);
        });
        live.End(keep: true);

        var at0 = clip.TransformAt(0);
        Assert.Equal(0.60, at0.Width, precision: 9);
        Assert.Equal(0.60, at0.Height, precision: 9);
        Assert.Equal(0.40, at0.CenterX, precision: 9);
        Assert.Equal(0.40, at0.CenterY, precision: 9);
        Assert.Equal(0.10, at0.TopLeft.X, precision: 9);
        Assert.Equal(0.10, at0.TopLeft.Y, precision: 9);

        // Frame 60's visual center stayed at (0.70, 0.70) instead of drifting.
        var at60 = clip.TransformAt(60);
        Assert.Equal(0.70, at60.CenterX, precision: 9);
        Assert.Equal(0.70, at60.CenterY, precision: 9);

        // Single undo restores both frame 0 and frame 60 and static transform completely.
        Assert.True(session.CanUndo());
        session.Undo();
        var restored = session.ActiveTimeline.Tracks[0].Clips[0];
        Assert.Equal(0.40, restored.Transform.Width, precision: 9);
        Assert.Equal(0.30, restored.TransformAt(0).CenterX, precision: 9);
        Assert.Equal(0.70, restored.TransformAt(60).CenterX, precision: 9);
    }

    [Fact]
    public void HitTest_SkipsCompletelyClippedOffscreenHandles_AndRejectsOutOfViewportPointers()
    {
        // Right edge sits at x = 1004.5 with visualRadius = 4.0 -> circle spans [1000.5..1008.5],
        // zero pixels visible inside a 1000px viewport. Clicking x = 999 inside the viewport must NOT hit Right.
        var justClipped = MakeBox(centerX: 804.5, centerY: 300, width: 400, height: 200);
        Assert.Equal(
            PreviewTransformHandle.None,
            PreviewTransformHandles.HitTest(justClipped, 999.0, 300.0, viewWidth: 1000, viewHeight: 600, visualRadius: 4.0));

        // Right edge sits at x = 1002.0 with visualRadius = 4.0 -> circle spans [998.0..1006.0] (2px visible) -> hittable.
        var partiallyVisible = MakeBox(centerX: 802.0, centerY: 300, width: 400, height: 200);
        Assert.Equal(
            PreviewTransformHandle.Right,
            PreviewTransformHandles.HitTest(partiallyVisible, 999.0, 300.0, viewWidth: 1000, viewHeight: 600, visualRadius: 4.0));

        // Pointer strictly outside the viewport (e.g. released over ScrubBar/TransportBar) must never hit a clamped edge handle.
        var fullFrame = MakeBox(centerX: 500, centerY: 300, width: 1000, height: 600);
        Assert.Equal(
            PreviewTransformHandle.None,
            PreviewTransformHandles.HitTest(fullFrame, 500.0, 602.0, viewWidth: 1000, viewHeight: 600, visualRadius: 4.0));
        Assert.Equal(
            PreviewTransformHandle.None,
            PreviewTransformHandles.HitTest(fullFrame, -2.0, 4.0, viewWidth: 1000, viewHeight: 600, visualRadius: 4.0));
    }

    [Fact]
    public void HitTest_CornersWinExactTies_AndHandlesNonFiniteInputsSafely()
    {
        // Box 10×10 centered at (100, 100): TopLeft=(95, 95), Top=(100, 95).
        // Point (97.5, 90) is equidistant from TopLeft and Top (sqrt(2.5^2 + 5^2) = 5.59 <= 10) -> corner wins.
        var box = MakeBox(centerX: 100, centerY: 100, width: 10, height: 10);
        Assert.Equal(PreviewTransformHandle.TopLeft, PreviewTransformHandles.HitTest(box, 97.5, 90.0));

        // Non-finite or non-positive inputs safely return None / Arrow.
        Assert.Equal(PreviewTransformHandle.None, PreviewTransformHandles.HitTest(box, double.NaN, 100));
        Assert.Equal(PreviewTransformHandle.None, PreviewTransformHandles.HitTest(box, 95, 95, hitRadius: 0));
        Assert.Equal(PreviewTransformHandle.None, PreviewTransformHandles.HitTest(box, 95, 95, hitRadius: double.NaN));
        Assert.Equal(PreviewTransformCursor.ResizeWestEast, PreviewTransformHandles.CursorForHandle(PreviewTransformHandle.Right, double.NaN));

        // Non-finite rotation falls back to unrotated handle placement.
        var nanRotBox = MakeBox(centerX: 500, centerY: 300, width: 400, height: 200, rotationDegrees: double.NaN);
        var pts = PreviewTransformHandles.GetHandlePoints(nanRotBox).ToDictionary(p => p.Handle);
        Assert.Equal(8, pts.Count);
        Assert.Equal((300.0, 200.0), (pts[PreviewTransformHandle.TopLeft].X, pts[PreviewTransformHandle.TopLeft].Y));
    }

    [Fact]
    public void Compute_SnappingRespectsScaleBoundsAndSupportsNegativeHandlesAndCroppedClips()
    {
        var lb = new PreviewRect(0, 0, 1000, 500);

        // Box spans [0.0..0.2, 0.0..0.2]. With maxScaleFactor = 4.98, max right edge is 0.996 (4px from 1.0),
        // but candidateK = 5.0 exceeds maxScaleFactor -> must NOT snap past the scale bound.
        var clampedMax = PreviewTransformResize.Compute(
            PreviewTransformHandle.Right,
            startCenterX: 0.1,
            startCenterY: 0.1,
            startBaseWidth: 0.2,
            startBaseHeight: 0.2,
            effectiveWidth: 0.2,
            effectiveHeight: 0.2,
            rotationDegrees: 0.0,
            deltaViewX: 800.0,
            deltaViewY: 0.0,
            letterbox: lb,
            minScaleFactor: 0.05,
            maxScaleFactor: 4.98,
            bypassSnap: false);
        Assert.Equal(4.98, clampedMax.ScaleFactor, precision: 9);
        Assert.Null(clampedMax.SnapGuideX);

        // Negative-side handle TopLeft snapping left & top edges to canvas (0.0, 0.0).
        // Start box [0.5..1.0, 0.5..1.0] (center 0.75, 0.75, size 0.5×0.5); drag TopLeft (-496, -248) -> within 4px of (0, 0).
        var topLeftSnap = PreviewTransformResize.Compute(
            PreviewTransformHandle.TopLeft,
            startCenterX: 0.75,
            startCenterY: 0.75,
            startBaseWidth: 0.5,
            startBaseHeight: 0.5,
            effectiveWidth: 0.5,
            effectiveHeight: 0.5,
            rotationDegrees: 0.0,
            deltaViewX: -496.0,
            deltaViewY: -248.0,
            letterbox: lb,
            bypassSnap: false);
        Assert.Equal(2.0, topLeftSnap.ScaleFactor, precision: 9);
        Assert.Equal(0.5, topLeftSnap.CenterX, precision: 9);
        Assert.Equal(0.5, topLeftSnap.CenterY, precision: 9);
        Assert.Equal(0.0, topLeftSnap.SnapGuideX);
        Assert.Equal(0.0, topLeftSnap.SnapGuideY);

        // Top handle snapping top edge to canvas centre 0.5 with a non-zero crop visual offset.
        // Start visible center = (0.5, 0.75), effectiveHeight = 0.2 -> visible top = 0.65, bottom = 0.85.
        // Drag Top upward by -73px on 500px height -> raw top = 0.65 - 0.146 = 0.504 (2px from 0.5) -> snaps to 0.5 (k = 1.75).
        var croppedTopSnap = PreviewTransformResize.Compute(
            PreviewTransformHandle.Top,
            startCenterX: 0.5,
            startCenterY: 0.70,
            startBaseWidth: 0.4,
            startBaseHeight: 0.4,
            effectiveWidth: 0.4,
            effectiveHeight: 0.2,
            rotationDegrees: 0.0,
            deltaViewX: 0.0,
            deltaViewY: -73.0,
            letterbox: lb,
            bypassSnap: false,
            visualCenterOffsetX: 0.0,
            visualCenterOffsetY: 0.05);
        Assert.Equal(1.75, croppedTopSnap.ScaleFactor, precision: 9);
        Assert.Equal(0.5, croppedTopSnap.SnapGuideY);
        Assert.Null(croppedTopSnap.SnapGuideX);
        // Visible center = 0.85 - (1.75 * 0.2)/2 = 0.675; transform center = 0.675 - 0.05 * 1.75 = 0.5875.
        Assert.Equal(0.5875, croppedTopSnap.CenterY, precision: 9);
    }

    [Fact]
    public void HandleResizeMutation_WithActiveScaleTrackOnly_UpdatesScaleKeyframeAndPinsOppositeCorner()
    {
        var clip = new Clip
        {
            Id = "C-SKF",
            MediaType = ClipType.video,
            SourceClipType = ClipType.video,
            StartFrame = 0,
            DurationFrames = 90,
            Transform = new Transform { CenterX = 0.5, CenterY = 0.5, Width = 0.4, Height = 0.4 },
            ScaleTrack = new KeyframeTrack<AnimPair>
            {
                Keyframes =
                [
                    new Keyframe<AnimPair> { Frame = 0, Value = new AnimPair(0.4, 0.4) },
                    new Keyframe<AnimPair> { Frame = 60, Value = new AnimPair(0.8, 0.8) },
                ],
            },
        };
        var project = new ProjectFile
        {
            Timelines =
            [
                new Timeline
                {
                    Id = "TL-1",
                    Width = 1000,
                    Height = 500,
                    Fps = 30,
                    Tracks = [new Track { Type = ClipType.video, Clips = [clip] }],
                },
            ],
        };
        var session = new ProjectSession(project, new MediaManifest(), packagePath: null);
        var live = new ClipLiveEdit();
        live.Begin(session);

        var lb = new PreviewRect(0, 0, 1000, 500);
        // At frame 0, box spans [0.30..0.70, 0.30..0.70]. Drag BottomRight (+200, +100) -> k=1.5 (size 0.6×0.6, center 0.60, 0.60).
        var resized = PreviewTransformResize.Compute(
            PreviewTransformHandle.BottomRight,
            startCenterX: 0.50,
            startCenterY: 0.50,
            startBaseWidth: 0.40,
            startBaseHeight: 0.40,
            effectiveWidth: 0.40,
            effectiveHeight: 0.40,
            rotationDegrees: 0.0,
            deltaViewX: 200.0,
            deltaViewY: 100.0,
            letterbox: lb,
            bypassSnap: true);

        live.Mutate(() =>
        {
            KeyframeCommands.WriteScaleSizeInPlace(clip, timelineFrame: 0, resized.Width, resized.Height);
            KeyframeCommands.WritePositionCenterInPlace(clip, timelineFrame: 0, resized.CenterX, resized.CenterY);
        });
        live.End(keep: true);

        // Static Transform.Width/Height stay untouched; ScaleTrack@0 updated; ScaleTrack@60 untouched.
        Assert.Equal(0.40, clip.Transform.Width, precision: 9);
        var at0 = clip.TransformAt(0);
        Assert.Equal(0.60, at0.Width, precision: 9);
        Assert.Equal(0.60, at0.Height, precision: 9);
        Assert.Equal(0.30, at0.TopLeft.X, precision: 9);
        Assert.Equal(0.30, at0.TopLeft.Y, precision: 9);
        Assert.Equal(0.80, clip.TransformAt(60).Width, precision: 9);

        session.Undo();
        var restored = session.ActiveTimeline.Tracks[0].Clips[0];
        Assert.Equal(0.40, restored.TransformAt(0).Width, precision: 9);
        Assert.Equal(0.50, restored.TransformAt(0).CenterX, precision: 9);
    }

    [Fact]
    public void HandleResizeMutation_WithBothScaleAndPositionTracksActive_PreservesOtherKeyframesAndUndoesInOneStep()
    {
        var clip = new Clip
        {
            Id = "C-BOTH",
            MediaType = ClipType.video,
            SourceClipType = ClipType.video,
            StartFrame = 0,
            DurationFrames = 90,
            Transform = new Transform { CenterX = 0.5, CenterY = 0.5, Width = 0.4, Height = 0.4 },
            PositionTrack = new KeyframeTrack<AnimPair>
            {
                Keyframes =
                [
                    new Keyframe<AnimPair> { Frame = 0, Value = new AnimPair(0.10, 0.10) },  // center (0.30, 0.30)
                    new Keyframe<AnimPair> { Frame = 60, Value = new AnimPair(0.20, 0.20) }, // center (0.60, 0.60) with size 0.8
                ],
            },
            ScaleTrack = new KeyframeTrack<AnimPair>
            {
                Keyframes =
                [
                    new Keyframe<AnimPair> { Frame = 0, Value = new AnimPair(0.40, 0.40) },
                    new Keyframe<AnimPair> { Frame = 60, Value = new AnimPair(0.80, 0.80) },
                ],
            },
        };
        var project = new ProjectFile
        {
            Timelines =
            [
                new Timeline
                {
                    Id = "TL-1",
                    Width = 1000,
                    Height = 500,
                    Fps = 30,
                    Tracks = [new Track { Type = ClipType.video, Clips = [clip] }],
                },
            ],
        };
        var session = new ProjectSession(project, new MediaManifest(), packagePath: null);
        var live = new ClipLiveEdit();
        live.Begin(session);

        var lb = new PreviewRect(0, 0, 1000, 500);
        var resized = PreviewTransformResize.Compute(
            PreviewTransformHandle.BottomRight,
            startCenterX: 0.30,
            startCenterY: 0.30,
            startBaseWidth: 0.40,
            startBaseHeight: 0.40,
            effectiveWidth: 0.40,
            effectiveHeight: 0.40,
            rotationDegrees: 0.0,
            deltaViewX: 200.0,
            deltaViewY: 100.0,
            letterbox: lb,
            bypassSnap: true);

        live.Mutate(() =>
        {
            KeyframeCommands.WriteScaleSizeInPlace(clip, timelineFrame: 0, resized.Width, resized.Height);
            KeyframeCommands.WritePositionCenterInPlace(clip, timelineFrame: 0, resized.CenterX, resized.CenterY);
        });
        live.End(keep: true);

        var at0 = clip.TransformAt(0);
        Assert.Equal(0.60, at0.Width, precision: 9);
        Assert.Equal(0.40, at0.CenterX, precision: 9);
        Assert.Equal(0.10, at0.TopLeft.X, precision: 9);

        var at60 = clip.TransformAt(60);
        Assert.Equal(0.80, at60.Width, precision: 9);
        Assert.Equal(0.60, at60.CenterX, precision: 9);
        Assert.Equal(0.20, at60.TopLeft.X, precision: 9);

        session.Undo();
        var restored = session.ActiveTimeline.Tracks[0].Clips[0];
        Assert.Equal(0.40, restored.TransformAt(0).Width, precision: 9);
        Assert.Equal(0.30, restored.TransformAt(0).CenterX, precision: 9);
        Assert.Equal(0.80, restored.TransformAt(60).Width, precision: 9);
        Assert.Equal(0.60, restored.TransformAt(60).CenterX, precision: 9);
    }

    // ------------------------------------------------------------------ WP-475 Outer-corner rotate zones

    [Fact]
    public void HitTestInteraction_OuterCornerRotateZone_HitsOutsideAllFourCornersAndPrioritizesResizeDot()
    {
        var box = MakeBox(centerX: 500, centerY: 300, width: 400, height: 200);
        var points = PreviewTransformHandles.GetHandlePoints(box);

        foreach (var pt in points)
        {
            if (!PreviewTransformHandles.IsCorner(pt.Handle))
                continue;

            var (sx, sy) = PreviewTransformHandles.Signs(pt.Handle);

            // On corner dot (0 DIP) and within resize capture radius (6 DIP) -> Resize wins.
            Assert.Equal(
                new PreviewTransformHit(PreviewTransformHitKind.Resize, pt.Handle),
                PreviewTransformHandles.HitTestInteraction(box, pt.X, pt.Y));
            Assert.Equal(
                new PreviewTransformHit(PreviewTransformHitKind.Resize, pt.Handle),
                PreviewTransformHandles.HitTestInteraction(box, pt.X + sx * 4.0, pt.Y + sy * 4.0));

            // Outside resize dot (~17 DIP diagonal) and within rotate outer radius (28 DIP) -> Rotate!
            var rotX = pt.X + sx * 12.0;
            var rotY = pt.Y + sy * 12.0;
            Assert.Equal(
                new PreviewTransformHit(PreviewTransformHitKind.Rotate, pt.Handle),
                PreviewTransformHandles.HitTestInteraction(box, rotX, rotY));

            // Beyond rotate outer radius (~35 DIP diagonal) -> None (disarm click).
            var farX = pt.X + sx * 25.0;
            var farY = pt.Y + sy * 25.0;
            Assert.Equal(
                PreviewTransformHit.Empty,
                PreviewTransformHandles.HitTestInteraction(box, farX, farY));
        }

        // Exterior midpoint far from corners -> None (does not falsely trigger rotate).
        Assert.Equal(
            PreviewTransformHit.Empty,
            PreviewTransformHandles.HitTestInteraction(box, 500, 182));

        // Interior far from handles -> Move.
        Assert.Equal(
            new PreviewTransformHit(PreviewTransformHitKind.Move, PreviewTransformHandle.None),
            PreviewTransformHandles.HitTestInteraction(box, 500, 300));
    }

    [Fact]
    public void HitTestInteraction_RotatedBox_HitsOuterCornerRotateZonesAtRotatedPositions()
    {
        var box = MakeBox(centerX: 500, centerY: 300, width: 400, height: 200, rotationDegrees: 35.0);
        var rad = 35.0 * Math.PI / 180.0;
        var cos = Math.Cos(rad);
        var sin = Math.Sin(rad);

        foreach (var pt in PreviewTransformHandles.GetHandlePoints(box))
        {
            if (!PreviewTransformHandles.IsCorner(pt.Handle))
                continue;

            var (sx, sy) = PreviewTransformHandles.Signs(pt.Handle);
            // Offset +12 DIP along both local axes outward from the corner (~16.97 DIP distance).
            var lx = sx * 12.0;
            var ly = sy * 12.0;
            var wx = pt.X + lx * cos - ly * sin;
            var wy = pt.Y + lx * sin + ly * cos;

            Assert.Equal(
                new PreviewTransformHit(PreviewTransformHitKind.Rotate, pt.Handle),
                PreviewTransformHandles.HitTestInteraction(box, wx, wy));
        }
    }

    [Fact]
    public void HitTestInteraction_FullFrameLetterboxMarginAndCtrlCornerFallback()
    {
        // 16:9 clip filling full width of 1000×600 viewport with 20 DIP top/bottom letterbox margins.
        var letterboxed = MakeBox(
            centerX: 500,
            centerY: 300,
            width: 1000,
            height: 560,
            letterbox: new PreviewRect(0, 20, 1000, 560));

        // Hovering inside top letterbox strip above clamped TopLeft (4, 20) at (10, 6) -> distance ~15.2 <= 28 -> Rotate TopLeft!
        Assert.Equal(
            new PreviewTransformHit(PreviewTransformHitKind.Rotate, PreviewTransformHandle.TopLeft),
            PreviewTransformHandles.HitTestInteraction(
                letterboxed, 10, 6, viewWidth: 1000, viewHeight: 600, visualRadius: 4.0));

        // 100% clip flush against all 4 viewport edges (0 DIP exterior margin):
        // Ctrl + corner dot switches directly to Rotate; Ctrl + edge midpoint stays Resize; non-Ctrl stays Resize.
        var flush = MakeBox(centerX: 500, centerY: 300, width: 1000, height: 600);
        Assert.Equal(
            new PreviewTransformHit(PreviewTransformHitKind.Resize, PreviewTransformHandle.TopLeft),
            PreviewTransformHandles.HitTestInteraction(
                flush, 4, 4, viewWidth: 1000, viewHeight: 600, visualRadius: 4.0, ctrlPressed: false));
        Assert.Equal(
            new PreviewTransformHit(PreviewTransformHitKind.Rotate, PreviewTransformHandle.TopLeft),
            PreviewTransformHandles.HitTestInteraction(
                flush, 4, 4, viewWidth: 1000, viewHeight: 600, visualRadius: 4.0, ctrlPressed: true));
        Assert.Equal(
            new PreviewTransformHit(PreviewTransformHitKind.Resize, PreviewTransformHandle.Top),
            PreviewTransformHandles.HitTestInteraction(
                flush, 500, 4, viewWidth: 1000, viewHeight: 600, visualRadius: 4.0, ctrlPressed: true));

        // Zoomed-in 200% offscreen corners must never produce phantom rotate zones inside the viewport.
        var zoomed = MakeBox(centerX: 500, centerY: 300, width: 2000, height: 1200);
        Assert.Equal(
            PreviewTransformHandle.None,
            PreviewTransformHandles.HitTestRotateCorner(zoomed, 4, 4, viewWidth: 1000, viewHeight: 600, visualRadius: 4.0));
    }

    [Theory]
    [InlineData(PreviewTransformHandle.BottomRight, 0, 1)]  // 45° (SE)
    [InlineData(PreviewTransformHandle.BottomLeft, 0, 3)]   // 135° (SW)
    [InlineData(PreviewTransformHandle.TopLeft, 0, 5)]      // 225° (NW)
    [InlineData(PreviewTransformHandle.TopRight, 0, 7)]     // 315° (NE)
    [InlineData(PreviewTransformHandle.TopLeft, 45, 6)]     // 270° (N)
    [InlineData(PreviewTransformHandle.TopRight, 45, 0)]    // 0° (E)
    [InlineData(PreviewTransformHandle.TopLeft, -45, 4)]    // 180° (W)
    [InlineData(PreviewTransformHandle.BottomRight, 90, 3)] // 135° (SW)
    public void RotateCursorBucketForCorner_QuantizesIntoEightDirectionalBuckets(
        PreviewTransformHandle corner,
        double rotationDegrees,
        int expectedBucket)
    {
        Assert.Equal(expectedBucket, PreviewTransformHandles.RotateCursorBucketForCorner(corner, rotationDegrees));
    }
}
