using System.Globalization;

namespace Temno.Core.Preview;

/// <summary>
/// Result of one preview direct-rotation sample: the resolved rotation angle in degrees, updated
/// unwrapped cumulative delta and pointer angle for branch-cut-free continuity across ±180°, any
/// active snapped target angle, and whether the pointer lay inside the pivot deadzone.
/// </summary>
public readonly record struct PreviewTransformRotateResult(
    double RotationDegrees,
    double UnwrappedDeltaDegrees,
    double? SnappedAngleDegrees,
    bool IsInDeadzone,
    double LastPointerAngleRadians)
{
    public bool Snapped => SnappedAngleDegrees.HasValue;
}

/// <summary>
/// Pure-math unwrapped preview rotation around an explicit <c>(pivotX, pivotY)</c> (defaulting to
/// the clip's uncropped transform center, ready for WP-317 off-center anchors). Supports soft
/// cardinal magnetic snapping (<c>0°</c>, <c>±90°</c>, <c>±180°</c>, <c>±270°</c>, <c>±360°</c>),
/// <c>Shift</c> 15° hard snapping, <c>Alt</c> snap bypass, pivot deadzone protection, and Inspector
/// range clamping (<c>[-360°, +360°]</c> without jumping out-of-range starts).
/// </summary>
public static class PreviewTransformRotate
{
    /// <summary>Minimum rotation matching Inspector RotationSpec (-360°).</summary>
    public const double DefaultMinDegrees = -360.0;

    /// <summary>Maximum rotation matching Inspector RotationSpec (+360°).</summary>
    public const double DefaultMaxDegrees = 360.0;

    /// <summary>Soft magnetic capture threshold around cardinal angles (0°, ±90°, ±180°, ±270°, ±360°).</summary>
    public const double DefaultCardinalSnapThresholdDegrees = 3.0;

    /// <summary>Hard angle increment when holding Shift during rotation.</summary>
    public const double DefaultShiftSnapStepDegrees = 15.0;

    /// <summary>Radius around the rotation pivot inside which pointer angle updates are held steady.</summary>
    public const double DefaultPivotDeadzonePixels = 6.0;

    private const double BoundTolerance = 1e-9;
    private const double CardinalStepDegrees = 90.0;

    /// <summary>
    /// Resolves the view-space rotation pivot for <paramref name="box"/>, matching the clip's true
    /// uncropped transform center around which <c>CpuCompositor</c>, <c>GpuCompositor</c>, and
    /// <c>ClipPlacement.VisibleRegion</c> rotate cropped and uncropped clips alike.
    /// </summary>
    public static (double X, double Y) TransformPivot(PreviewOverlayBox box)
    {
        var offX = double.IsFinite(box.VisualCenterOffsetX) ? box.VisualCenterOffsetX : 0.0;
        var offY = double.IsFinite(box.VisualCenterOffsetY) ? box.VisualCenterOffsetY : 0.0;
        var lbW = double.IsFinite(box.Letterbox.Width) ? box.Letterbox.Width : 0.0;
        var lbH = double.IsFinite(box.Letterbox.Height) ? box.Letterbox.Height : 0.0;
        return (box.CenterX - offX * lbW, box.CenterY - offY * lbH);
    }

    /// <summary>
    /// Computes the initial pointer ray angle in radians (Y-down clockwise) from
    /// (<paramref name="pivotX"/>, <paramref name="pivotY"/>) to (<paramref name="pointerX"/>,
    /// <paramref name="pointerY"/>). Returns <c>false</c> when inputs are non-finite or degenerate.
    /// </summary>
    public static bool TryComputePointerAngle(
        double pivotX,
        double pivotY,
        double pointerX,
        double pointerY,
        out double angleRadians)
    {
        if (!double.IsFinite(pivotX) || !double.IsFinite(pivotY)
            || !double.IsFinite(pointerX) || !double.IsFinite(pointerY))
        {
            angleRadians = 0.0;
            return false;
        }

        var dx = pointerX - pivotX;
        var dy = pointerY - pivotY;
        if (dx * dx + dy * dy <= 1e-12)
        {
            angleRadians = 0.0;
            return false;
        }

        angleRadians = Math.Atan2(dy, dx);
        return true;
    }

    /// <summary>
    /// Advances an active rotation drag by one pointer sample, unwrapping step deltas across ±180°,
    /// applying pivot deadzone and Inspector range clamping, and evaluating snap rules
    /// (<c>Alt</c> bypass &gt; <c>Shift</c> 15° hard snap &gt; soft cardinal magnetic snap).
    /// </summary>
    public static PreviewTransformRotateResult Step(
        double startRotationDegrees,
        double previousUnwrappedDeltaDegrees,
        double previousPointerAngleRadians,
        double pivotX,
        double pivotY,
        double pointerX,
        double pointerY,
        bool snapToIncrement = false,
        bool bypassSnap = false,
        double minDegrees = DefaultMinDegrees,
        double maxDegrees = DefaultMaxDegrees,
        double cardinalSnapThresholdDegrees = DefaultCardinalSnapThresholdDegrees,
        double shiftSnapStepDegrees = DefaultShiftSnapStepDegrees,
        double pivotDeadzonePixels = DefaultPivotDeadzonePixels)
    {
        var safeStart = double.IsFinite(startRotationDegrees) ? startRotationDegrees : 0.0;
        var safePrevDelta = double.IsFinite(previousUnwrappedDeltaDegrees) ? previousUnwrappedDeltaDegrees : 0.0;
        var safePrevAngle = double.IsFinite(previousPointerAngleRadians) ? previousPointerAngleRadians : 0.0;

        var safeMin = double.IsFinite(minDegrees) ? minDegrees : DefaultMinDegrees;
        var safeMax = double.IsFinite(maxDegrees) && maxDegrees >= safeMin ? maxDegrees : Math.Max(safeMin, DefaultMaxDegrees);
        var effectiveMin = Math.Min(safeMin, safeStart);
        var effectiveMax = Math.Max(safeMax, safeStart);

        var deadzone = double.IsFinite(pivotDeadzonePixels) && pivotDeadzonePixels > 0 ? pivotDeadzonePixels : 0.0;

        var unwrappedDelta = safePrevDelta;
        var lastAngle = safePrevAngle;
        var inDeadzone = false;

        if (!double.IsFinite(pivotX) || !double.IsFinite(pivotY)
            || !double.IsFinite(pointerX) || !double.IsFinite(pointerY))
        {
            inDeadzone = true;
        }
        else
        {
            var dx = pointerX - pivotX;
            var dy = pointerY - pivotY;
            var distSq = dx * dx + dy * dy;
            if (distSq < deadzone * deadzone || distSq <= 1e-12)
            {
                inDeadzone = true;
            }
            else
            {
                var curAngle = Math.Atan2(dy, dx);
                var stepRad = NormalizeSignedRadians(curAngle - safePrevAngle);
                unwrappedDelta = safePrevDelta + stepRad * (180.0 / Math.PI);
                lastAngle = curAngle;
            }
        }

        var rawClamped = Math.Clamp(safeStart + unwrappedDelta, effectiveMin, effectiveMax);
        var (finalDeg, snappedAngle) = ApplySnap(
            rawClamped,
            effectiveMin,
            effectiveMax,
            snapToIncrement,
            bypassSnap,
            cardinalSnapThresholdDegrees,
            shiftSnapStepDegrees);

        return new PreviewTransformRotateResult(
            NormalizeZero(finalDeg),
            unwrappedDelta,
            snappedAngle is { } s ? NormalizeZero(s) : null,
            inDeadzone,
            lastAngle);
    }

    /// <summary>
    /// Formats a rotation value for the drag-only preview angle pill: crisp integers when snapped or
    /// whole-valued (e.g. <c>0°</c>, <c>15°</c>, <c>-90°</c>), and one decimal place for fractional
    /// free angles (e.g. <c>12.4°</c>), never emitting <c>-0°</c>.
    /// </summary>
    public static string FormatAngleBadge(double degrees, bool snapped)
    {
        if (!double.IsFinite(degrees))
            return "0\u00B0";

        if (snapped)
        {
            var roundedInt = NormalizeZero(Math.Round(degrees, MidpointRounding.AwayFromZero));
            return string.Create(CultureInfo.InvariantCulture, $"{roundedInt:0}\u00B0");
        }

        var roundedTenths = NormalizeZero(Math.Round(degrees, 1, MidpointRounding.AwayFromZero));
        if (Math.Abs(roundedTenths - Math.Round(roundedTenths)) < 1e-9)
            return string.Create(CultureInfo.InvariantCulture, $"{roundedTenths:0}\u00B0");

        return string.Create(CultureInfo.InvariantCulture, $"{roundedTenths:0.0}\u00B0");
    }

    private static (double FinalDegrees, double? SnappedAngle) ApplySnap(
        double rawClamped,
        double effectiveMin,
        double effectiveMax,
        bool snapToIncrement,
        bool bypassSnap,
        double cardinalSnapThresholdDegrees,
        double shiftSnapStepDegrees)
    {
        if (bypassSnap)
            return (rawClamped, null);

        if (snapToIncrement && double.IsFinite(shiftSnapStepDegrees) && shiftSnapStepDegrees > 0)
        {
            var snapped = Math.Round(rawClamped / shiftSnapStepDegrees, MidpointRounding.AwayFromZero)
                * shiftSnapStepDegrees;
            snapped = Math.Clamp(snapped, effectiveMin, effectiveMax);
            return (snapped, snapped);
        }

        if (double.IsFinite(cardinalSnapThresholdDegrees) && cardinalSnapThresholdDegrees > 0)
        {
            var cardinal = Math.Round(rawClamped / CardinalStepDegrees, MidpointRounding.AwayFromZero)
                * CardinalStepDegrees;
            if (Math.Abs(rawClamped - cardinal) <= cardinalSnapThresholdDegrees + BoundTolerance
                && cardinal >= effectiveMin - BoundTolerance
                && cardinal <= effectiveMax + BoundTolerance)
            {
                cardinal = Math.Clamp(cardinal, effectiveMin, effectiveMax);
                return (cardinal, cardinal);
            }
        }

        return (rawClamped, null);
    }

    private static double NormalizeSignedRadians(double radians)
    {
        var wrapped = (radians + Math.PI) % (2.0 * Math.PI);
        if (wrapped < 0)
            wrapped += 2.0 * Math.PI;
        wrapped -= Math.PI;
        // Map exact -π to +π so a half-turn step is consistent.
        return Math.Abs(wrapped + Math.PI) <= 1e-12 ? Math.PI : wrapped;
    }

    private static double NormalizeZero(double value)
        => Math.Abs(value) < 1e-12 ? 0.0 : value;
}
