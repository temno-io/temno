using Temno.Core.IO;
using Temno.Core.Models;
using Temno.Core.Preview;
using Temno.Core.Session;
using Xunit;

namespace Temno.Core.Tests;

public sealed class PreviewTransformRotateTests
{
    private static (double X, double Y) PointOnCircle(double pivotX, double pivotY, double radius, double degreesCw)
    {
        var rad = degreesCw * Math.PI / 180.0;
        return (pivotX + radius * Math.Cos(rad), pivotY + radius * Math.Sin(rad));
    }

    [Fact]
    public void Step_TracksContinuousUnwrappedRotationAcross180DegreeBranchCut()
    {
        const double px = 500.0;
        const double py = 300.0;
        const double radius = 120.0;

        // Start at 150° ray (lower-left) with clip at 0°, sweep CW through +180° to +220° (270° ray -> +120° delta)
        // and continue all the way around to +260° total without snapping across the ±π branch cut.
        var (startX, startY) = PointOnCircle(px, py, radius, 150.0);
        Assert.True(PreviewTransformRotate.TryComputePointerAngle(px, py, startX, startY, out var angle));

        double unwrapped = 0.0;
        PreviewTransformRotateResult last = default;
        double[] waypoints = [170.0, 185.0, 210.0, 260.0, 320.0, 380.0, 410.0];
        foreach (var rayDeg in waypoints)
        {
            var (x, y) = PointOnCircle(px, py, radius, rayDeg);
            last = PreviewTransformRotate.Step(
                startRotationDegrees: 0.0,
                previousUnwrappedDeltaDegrees: unwrapped,
                previousPointerAngleRadians: angle,
                pivotX: px,
                pivotY: py,
                pointerX: x,
                pointerY: y,
                bypassSnap: true);
            unwrapped = last.UnwrappedDeltaDegrees;
            angle = last.LastPointerAngleRadians;
        }

        // 410 - 150 = +260° clockwise (no branch-cut wrap to -100°).
        Assert.Equal(260.0, last.RotationDegrees, precision: 6);
        Assert.Equal(260.0, last.UnwrappedDeltaDegrees, precision: 6);
        Assert.False(last.Snapped);
        Assert.False(last.IsInDeadzone);
    }

    [Fact]
    public void Step_TracksCounterClockwiseRotationIntoNegativeAngles()
    {
        const double px = 400.0;
        const double py = 250.0;
        const double radius = 100.0;

        var (startX, startY) = PointOnCircle(px, py, radius, -150.0);
        Assert.True(PreviewTransformRotate.TryComputePointerAngle(px, py, startX, startY, out var angle));

        double unwrapped = 0.0;
        PreviewTransformRotateResult last = default;
        foreach (var rayDeg in new[] { -175.0, -210.0, -280.0 })
        {
            var (x, y) = PointOnCircle(px, py, radius, rayDeg);
            last = PreviewTransformRotate.Step(
                startRotationDegrees: 0.0,
                previousUnwrappedDeltaDegrees: unwrapped,
                previousPointerAngleRadians: angle,
                pivotX: px,
                pivotY: py,
                pointerX: x,
                pointerY: y,
                bypassSnap: true);
            unwrapped = last.UnwrappedDeltaDegrees;
            angle = last.LastPointerAngleRadians;
        }

        // -280 - (-150) = -130° CCW.
        Assert.Equal(-130.0, last.RotationDegrees, precision: 6);
    }

    [Theory]
    [InlineData(2.5, 0.0)]
    [InlineData(-2.9, 0.0)]
    [InlineData(88.0, 90.0)]
    [InlineData(92.9, 90.0)]
    [InlineData(-91.5, -90.0)]
    [InlineData(178.0, 180.0)]
    [InlineData(-182.0, -180.0)]
    [InlineData(271.5, 270.0)]
    [InlineData(-268.0, -270.0)]
    [InlineData(358.0, 360.0)]
    [InlineData(-357.5, -360.0)]
    public void Step_SoftCardinalSnapCapturesWithinThreeDegrees_AndAltBypasses(double targetDeg, double expectedSnap)
    {
        const double px = 500.0;
        const double py = 300.0;
        var (startX, startY) = PointOnCircle(px, py, 100.0, 0.0);
        Assert.True(PreviewTransformRotate.TryComputePointerAngle(px, py, startX, startY, out var startAngle));

        // Reach targetDeg via small steps so unwrapping never aliases.
        double unwrapped = 0.0;
        var angle = startAngle;
        const int segments = 12;
        PreviewTransformRotateResult snapped = default;
        PreviewTransformRotateResult bypassed = default;

        for (var i = 1; i <= segments; i++)
        {
            var deg = targetDeg * i / segments;
            var (x, y) = PointOnCircle(px, py, 100.0, deg);
            snapped = PreviewTransformRotate.Step(
                0.0, unwrapped, angle, px, py, x, y, snapToIncrement: false, bypassSnap: false);
            bypassed = PreviewTransformRotate.Step(
                0.0, unwrapped, angle, px, py, x, y, snapToIncrement: false, bypassSnap: true);
            unwrapped = snapped.UnwrappedDeltaDegrees;
            angle = snapped.LastPointerAngleRadians;
        }

        Assert.True(snapped.Snapped);
        Assert.Equal(expectedSnap, snapped.RotationDegrees, precision: 6);
        Assert.Equal(expectedSnap, snapped.SnappedAngleDegrees!.Value, precision: 6);

        Assert.False(bypassed.Snapped);
        Assert.Equal(targetDeg, bypassed.RotationDegrees, precision: 5);
    }

    [Fact]
    public void Step_FreeRotationOutsideCardinalThresholdDoesNotSnap()
    {
        const double px = 500.0;
        const double py = 300.0;
        var (startX, startY) = PointOnCircle(px, py, 100.0, 0.0);
        Assert.True(PreviewTransformRotate.TryComputePointerAngle(px, py, startX, startY, out var startAngle));

        var (x, y) = PointOnCircle(px, py, 100.0, 34.5);
        var result = PreviewTransformRotate.Step(
            0.0, 0.0, startAngle, px, py, x, y, snapToIncrement: false, bypassSnap: false);

        Assert.False(result.Snapped);
        Assert.Null(result.SnappedAngleDegrees);
        Assert.Equal(34.5, result.RotationDegrees, precision: 5);
    }

    [Theory]
    [InlineData(7.4, 0.0)]
    [InlineData(7.6, 15.0)]
    [InlineData(22.0, 15.0)]
    [InlineData(23.0, 30.0)]
    [InlineData(44.0, 45.0)]
    [InlineData(-38.0, -45.0)]
    [InlineData(-11.0, -15.0)]
    public void Step_ShiftSnapsTo15DegreeIncrements_AndAltOverridesShift(double deltaDeg, double expectedShiftSnap)
    {
        const double px = 500.0;
        const double py = 300.0;
        var (startX, startY) = PointOnCircle(px, py, 100.0, 0.0);
        Assert.True(PreviewTransformRotate.TryComputePointerAngle(px, py, startX, startY, out var startAngle));

        var (x, y) = PointOnCircle(px, py, 100.0, deltaDeg);
        var shifted = PreviewTransformRotate.Step(
            0.0, 0.0, startAngle, px, py, x, y, snapToIncrement: true, bypassSnap: false);
        Assert.True(shifted.Snapped);
        Assert.Equal(expectedShiftSnap, shifted.RotationDegrees, precision: 6);

        var altAndShift = PreviewTransformRotate.Step(
            0.0, 0.0, startAngle, px, py, x, y, snapToIncrement: true, bypassSnap: true);
        Assert.False(altAndShift.Snapped);
        Assert.Equal(deltaDeg, altAndShift.RotationDegrees, precision: 5);
    }

    [Fact]
    public void Step_ClampsToInspectorRange_AndPreservesOutOfRangeStartsWithoutJump()
    {
        const double px = 500.0;
        const double py = 300.0;
        var (startX, startY) = PointOnCircle(px, py, 100.0, 0.0);
        Assert.True(PreviewTransformRotate.TryComputePointerAngle(px, py, startX, startY, out var startAngle));

        // Starting at +350° and dragging +30° -> clamps to +360°.
        var (x30, y30) = PointOnCircle(px, py, 100.0, 30.0);
        var clampedPos = PreviewTransformRotate.Step(350.0, 0.0, startAngle, px, py, x30, y30, bypassSnap: true);
        Assert.Equal(360.0, clampedPos.RotationDegrees, precision: 6);

        // Starting at -350° and dragging -30° -> clamps to -360°.
        var (xm30, ym30) = PointOnCircle(px, py, 100.0, -30.0);
        var clampedNeg = PreviewTransformRotate.Step(-350.0, 0.0, startAngle, px, py, xm30, ym30, bypassSnap: true);
        Assert.Equal(-360.0, clampedNeg.RotationDegrees, precision: 6);

        // Starting at +500° (e.g. from MCP/Mac) and barely moving +0° stays at +500° without abruptly snapping down to 360°.
        var outOfRange = PreviewTransformRotate.Step(500.0, 0.0, startAngle, px, py, startX, startY, bypassSnap: true);
        Assert.Equal(500.0, outOfRange.RotationDegrees, precision: 6);
    }

    [Fact]
    public void Step_PivotDeadzoneHoldsPreviousAngleWithoutJitter()
    {
        const double px = 500.0;
        const double py = 300.0;
        var (startX, startY) = PointOnCircle(px, py, 100.0, 0.0);
        Assert.True(PreviewTransformRotate.TryComputePointerAngle(px, py, startX, startY, out var startAngle));

        // Rotate first to +30° outside deadzone.
        var (x30, y30) = PointOnCircle(px, py, 100.0, 30.0);
        var moved = PreviewTransformRotate.Step(0.0, 0.0, startAngle, px, py, x30, y30, bypassSnap: true);
        Assert.Equal(30.0, moved.RotationDegrees, precision: 5);

        // Pointer enters within 2 DIPs of pivot on the opposite side -> deadzone holds 30° and keeps LastPointerAngleRadians.
        var inside = PreviewTransformRotate.Step(
            0.0, moved.UnwrappedDeltaDegrees, moved.LastPointerAngleRadians, px, py, px - 2.0, py - 1.0, bypassSnap: true);
        Assert.True(inside.IsInDeadzone);
        Assert.Equal(30.0, inside.RotationDegrees, precision: 5);
        Assert.Equal(moved.LastPointerAngleRadians, inside.LastPointerAngleRadians, precision: 9);
    }

    [Fact]
    public void TransformPivot_UsesTrueUncroppedTransformCenterOnCroppedClip()
    {
        var clip = new Clip
        {
            Id = "C-CROP-ROT",
            MediaType = ClipType.image,
            SourceClipType = ClipType.image,
            MediaRef = "M1",
            StartFrame = 0,
            DurationFrames = 60,
            Transform = new Transform { CenterX = 0.40, CenterY = 0.55, Width = 0.50, Height = 0.50, Rotation = 20.0 },
            Crop = new Crop { Left = 0.30, Top = 0.10, Right = 0.05, Bottom = 0.20 },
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
            Entries = [new MediaManifestEntry { Id = "M1", Type = ClipType.image, SourceWidth = 1920, SourceHeight = 1080 }],
        };
        var sourceSize = PreviewHitTester.CreateSourceSizeResolver(manifest);
        var box = PreviewHitTester.TryGetOverlayBox(timeline, clip.Id, frame: 0, viewWidth: 1600, viewHeight: 900, sourceSize)!.Value;

        // Cropped visual box center differs from uncropped transform center, but TransformPivot recovers exact transform center.
        Assert.NotEqual(box.CenterX, box.Letterbox.X + 0.40 * box.Letterbox.Width, precision: 1);

        var (pivotX, pivotY) = PreviewTransformRotate.TransformPivot(box);
        Assert.Equal(box.Letterbox.X + 0.40 * box.Letterbox.Width, pivotX, precision: 6);
        Assert.Equal(box.Letterbox.Y + 0.55 * box.Letterbox.Height, pivotY, precision: 6);
    }

    [Fact]
    public void RotateMutation_WithActiveRotationTrack_UpsertsKeyframeAndUndoesInOneStep()
    {
        var clip = new Clip
        {
            Id = "C-RKF",
            MediaType = ClipType.video,
            SourceClipType = ClipType.video,
            StartFrame = 0,
            DurationFrames = 90,
            Transform = new Transform { CenterX = 0.5, CenterY = 0.5, Width = 0.4, Height = 0.4, Rotation = 0.0 },
            RotationTrack = new KeyframeTrack<double>
            {
                Keyframes =
                [
                    new Keyframe<double> { Frame = 0, Value = 10.0 },
                    new Keyframe<double> { Frame = 60, Value = 90.0 },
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

        live.Mutate(() => KeyframeCommands.WriteRotationInPlace(clip, timelineFrame: 0, 45.0));
        live.End(keep: true);

        Assert.Equal(0.0, clip.Transform.Rotation, precision: 9);
        Assert.Equal(45.0, clip.RotationAt(0), precision: 9);
        Assert.Equal(90.0, clip.RotationAt(60), precision: 9);

        Assert.True(session.CanUndo());
        session.Undo();
        var restored = session.ActiveTimeline.Tracks[0].Clips[0];
        Assert.Equal(10.0, restored.RotationAt(0), precision: 9);
        Assert.Equal(90.0, restored.RotationAt(60), precision: 9);
    }

    [Theory]
    [InlineData(0.0, true, "0\u00B0")]
    [InlineData(-0.02, false, "0\u00B0")]
    [InlineData(15.0, true, "15\u00B0")]
    [InlineData(-90.0, true, "-90\u00B0")]
    [InlineData(30.0, false, "30\u00B0")]
    [InlineData(12.44, false, "12.4\u00B0")]
    [InlineData(-45.76, false, "-45.8\u00B0")]
    [InlineData(double.NaN, false, "0\u00B0")]
    public void FormatAngleBadge_FormatsCleanlyWithoutNegativeZero(double degrees, bool snapped, string expected)
    {
        Assert.Equal(expected, PreviewTransformRotate.FormatAngleBadge(degrees, snapped));
    }

    [Fact]
    public void FormatAngleBadge_NormalizesNegativeZeroBitPattern()
    {
        Assert.Equal("0\u00B0", PreviewTransformRotate.FormatAngleBadge(-0.0, snapped: true));
        Assert.Equal("0\u00B0", PreviewTransformRotate.FormatAngleBadge(-0.0, snapped: false));
    }
}
