using System.Globalization;
using Temno.Core.Models;

namespace Temno.Core.Editing;

/// <summary>
/// Pure WinUI-free timeline zoom bounds, logarithmic slider mapping, playhead/cursor scroll
/// anchoring, Fit math, and viewport-span readout formatting (WP-469).
/// </summary>
public static class TimelineZoom
{
    public const double DefaultPixelsPerFrame = TimelineGeometry.DefaultPixelsPerFrame;
    public const double FloorPixelsPerFrame = TimelineGeometry.MinPixelsPerFrame;
    /// <summary>Minimum zoom for an empty timeline (~1–2.5 min on desktop, never hours of empty ruler).</summary>
    public const double DefaultMinPixelsPerFrame = 0.5;
    public const double MaxPixelsPerFrame = TimelineGeometry.MaxPixelsPerFrame;
    /// <summary>Multiplicative step for keyboard / menu Zoom In and Zoom Out.</summary>
    public const double StepFactor = 1.25;
    /// <summary>Fraction of the viewport filled by [0..totalFrames] on Fit, leaving clean right margin.</summary>
    public const double FitFillFraction = 0.94;
    /// <summary>Furthest zoom-out shows ~1.5x the timeline duration (clips always occupy at least 2/3 of the viewport).</summary>
    public const double MinZoomBuffer = 1.5;
    /// <summary>Mac <c>TimelineView.updateContentSize</c> trailing workspace slack past the last clip.</summary>
    public const double TrailingSlackViewportFraction = 0.5;

    /// <summary>
    /// Relative zoom-scale equality check so low zoom scales (near <see cref="FloorPixelsPerFrame"/>)
    /// never soft-lock against an absolute epsilon.
    /// </summary>
    public static bool AreEquivalent(double a, double b)
    {
        if (!double.IsFinite(a) || !double.IsFinite(b))
            return false;
        var scale = Math.Max(Math.Abs(a), Math.Abs(b));
        return Math.Abs(a - b) <= Math.Max(1e-9, scale * 1e-6);
    }

    /// <summary>
    /// Dynamic lower zoom bound sized to the active timeline's duration: populated timelines stop at
    /// ~1.5x their duration (capped above at <see cref="DefaultPixelsPerFrame"/> so very short edits
    /// keep room to append clips and a full zoom-in range, and unlocking down to
    /// <see cref="FloorPixelsPerFrame"/> only when the timeline itself is multi-hour). Empty timelines
    /// stop at <see cref="DefaultMinPixelsPerFrame"/>.
    /// </summary>
    public static double MinPixelsPerFrame(int totalFrames, double viewportWidth)
    {
        if (totalFrames <= 0 || !double.IsFinite(viewportWidth) || viewportWidth <= 0)
            return DefaultMinPixelsPerFrame;
        var fitAll = viewportWidth / (totalFrames * MinZoomBuffer);
        return Math.Clamp(fitAll, FloorPixelsPerFrame, DefaultPixelsPerFrame);
    }

    public static double Clamp(double pixelsPerFrame, int totalFrames, double viewportWidth)
    {
        if (!double.IsFinite(pixelsPerFrame))
            return DefaultPixelsPerFrame;
        var min = MinPixelsPerFrame(totalFrames, viewportWidth);
        return Math.Clamp(pixelsPerFrame, min, MaxPixelsPerFrame);
    }

    /// <summary>
    /// Zoom scale that fits <paramref name="totalFrames"/> comfortably inside <paramref name="viewportWidth"/>.
    /// An empty timeline resets to <see cref="DefaultPixelsPerFrame"/> instead of zooming to max.
    /// </summary>
    public static double FitPixelsPerFrame(int totalFrames, double viewportWidth)
    {
        if (totalFrames <= 0)
            return DefaultPixelsPerFrame;
        var safeWidth = double.IsFinite(viewportWidth) && viewportWidth > 0 ? viewportWidth : 800.0;
        var fit = (safeWidth * FitFillFraction) / totalFrames;
        return Math.Clamp(fit, FloorPixelsPerFrame, MaxPixelsPerFrame);
    }

    /// <summary>
    /// Horizontal scrollable content width: at least the live viewport width, plus viewport-relative
    /// trailing slack past the final frame so clips can be appended and cursor-anchored zoom-in works
    /// without clamping to offset 0.
    /// </summary>
    public static double ContentWidth(int totalFrames, double pixelsPerFrame, double viewportWidth)
    {
        var safeViewport = double.IsFinite(viewportWidth) && viewportWidth > 0 ? viewportWidth : 400.0;
        if (totalFrames <= 0 || !double.IsFinite(pixelsPerFrame) || pixelsPerFrame <= 0)
            return safeViewport;
        var slack = safeViewport * TrailingSlackViewportFraction;
        return Math.Max(safeViewport, totalFrames * pixelsPerFrame + slack);
    }

    /// <summary>Maps pixels-per-frame onto a logarithmic normalized slider position in [0, 1].</summary>
    public static double NormalizedFromPixelsPerFrame(
        double pixelsPerFrame,
        double minPixelsPerFrame,
        double maxPixelsPerFrame = MaxPixelsPerFrame)
    {
        var (lo, hi) = SafeRange(minPixelsPerFrame, maxPixelsPerFrame);
        if (hi <= lo * (1.0 + 1e-9))
            return 0.0;
        var clamped = double.IsFinite(pixelsPerFrame) ? Math.Clamp(pixelsPerFrame, lo, hi) : DefaultPixelsPerFrame;
        clamped = Math.Clamp(clamped, lo, hi);
        var logLo = Math.Log(lo);
        var logHi = Math.Log(hi);
        return Math.Clamp((Math.Log(clamped) - logLo) / (logHi - logLo), 0.0, 1.0);
    }

    /// <summary>Inverse of <see cref="NormalizedFromPixelsPerFrame"/>: maps [0, 1] back to pixels-per-frame.</summary>
    public static double PixelsPerFrameFromNormalized(
        double normalized,
        double minPixelsPerFrame,
        double maxPixelsPerFrame = MaxPixelsPerFrame)
    {
        var (lo, hi) = SafeRange(minPixelsPerFrame, maxPixelsPerFrame);
        if (hi <= lo * (1.0 + 1e-9))
            return lo;
        var t = double.IsFinite(normalized) ? Math.Clamp(normalized, 0.0, 1.0) : 0.0;
        var logLo = Math.Log(lo);
        var logHi = Math.Log(hi);
        return Math.Clamp(Math.Exp(logLo + t * (logHi - logLo)), lo, hi);
    }

    /// <summary>
    /// Target horizontal scroll offset for non-cursor zoom (slider, keyboard, menu). Keeps the
    /// playhead pinned to its viewport X when it is on screen; otherwise anchors around the viewport
    /// center so the user's current view never jumps back to frame 0.
    /// </summary>
    public static double PlayheadAnchoredOffset(
        int playheadFrame,
        double oldPixelsPerFrame,
        double newPixelsPerFrame,
        double currentOffset,
        double viewportWidth,
        double maxScrollOffset)
    {
        var safeMax = double.IsFinite(maxScrollOffset) ? Math.Max(0, maxScrollOffset) : 0;
        var safeOffset = double.IsFinite(currentOffset) ? Math.Max(0, currentOffset) : 0;
        if (!double.IsFinite(viewportWidth) || viewportWidth <= 0
            || !double.IsFinite(oldPixelsPerFrame) || oldPixelsPerFrame <= 0
            || !double.IsFinite(newPixelsPerFrame) || newPixelsPerFrame <= 0)
        {
            return Math.Clamp(safeOffset, 0, safeMax);
        }

        var safePlayhead = Math.Max(0, playheadFrame);
        var playheadPrevX = safePlayhead * oldPixelsPerFrame;
        double target;
        if (playheadPrevX >= safeOffset && playheadPrevX <= safeOffset + viewportWidth)
        {
            var anchorViewportX = playheadPrevX - safeOffset;
            target = safePlayhead * newPixelsPerFrame - anchorViewportX;
        }
        else
        {
            var centerContentX = safeOffset + viewportWidth * 0.5;
            target = TimelineWheel.ZoomHorizontalOffset(centerContentX, oldPixelsPerFrame, newPixelsPerFrame, safeOffset);
        }

        return Math.Clamp(target, 0, safeMax);
    }

    /// <summary>
    /// Target horizontal scroll offset for pointer-anchored zoom (Ctrl+wheel / pinch), clamped to
    /// the new scrollable range. A cursor over the track-header column (<c>&lt; 0</c>) zooms around
    /// the viewport center.
    /// </summary>
    public static double CursorAnchoredOffset(
        double cursorViewportX,
        double oldPixelsPerFrame,
        double newPixelsPerFrame,
        double currentOffset,
        double viewportWidth,
        double maxScrollOffset)
    {
        var safeMax = double.IsFinite(maxScrollOffset) ? Math.Max(0, maxScrollOffset) : 0;
        var safeOffset = double.IsFinite(currentOffset) ? Math.Max(0, currentOffset) : 0;
        var safeViewport = double.IsFinite(viewportWidth) && viewportWidth > 0 ? viewportWidth : 1.0;
        var viewX = double.IsFinite(cursorViewportX) && cursorViewportX >= 0
            ? Math.Clamp(cursorViewportX, 0, safeViewport)
            : safeViewport * 0.5;
        var contentX = safeOffset + viewX;
        var target = TimelineWheel.ZoomHorizontalOffset(contentX, oldPixelsPerFrame, newPixelsPerFrame, safeOffset);
        return Math.Clamp(target, 0, safeMax);
    }

    /// <summary>
    /// Formats the visible timeline duration for the toolbar zoom readout (WP-181 vocabulary:
    /// time in view, never px/f) across sub-second, minute, and multi-hour spans without overflow.
    /// </summary>
    public static string FormatViewSpan(double viewportWidth, double pixelsPerFrame, FrameRate rate)
    {
        if (!double.IsFinite(viewportWidth) || viewportWidth <= 0
            || !double.IsFinite(pixelsPerFrame) || pixelsPerFrame <= 0)
        {
            return "";
        }

        var framesInView = viewportWidth / pixelsPerFrame;
        var seconds = rate.SecondsForFrames(framesInView);
        if (!double.IsFinite(seconds) || seconds <= 0)
            return "";

        if (seconds < 0.995)
        {
            var rounded = Math.Max(0.01, Math.Round(seconds, 2));
            return rounded >= 1.0
                ? "1 s in view"
                : string.Create(CultureInfo.InvariantCulture, $"{rounded:0.##} s in view");
        }

        var roundedTenths = Math.Round(seconds, 1);
        if (roundedTenths < 60.0)
            return string.Create(CultureInfo.InvariantCulture, $"{roundedTenths:0.#} s in view");

        var wholeSeconds = (long)Math.Round(seconds);
        if (wholeSeconds < 3600)
            return string.Create(CultureInfo.InvariantCulture, $"{wholeSeconds / 60}:{wholeSeconds % 60:00} in view");

        var hours = wholeSeconds / 3600;
        var minutes = (wholeSeconds % 3600) / 60;
        return minutes == 0
            ? string.Create(CultureInfo.InvariantCulture, $"{hours}h in view")
            : string.Create(CultureInfo.InvariantCulture, $"{hours}h {minutes:00}m in view");
    }

    private static (double Lo, double Hi) SafeRange(double minPixelsPerFrame, double maxPixelsPerFrame)
    {
        var lo = Math.Clamp(
            double.IsFinite(minPixelsPerFrame) ? minPixelsPerFrame : DefaultMinPixelsPerFrame,
            FloorPixelsPerFrame,
            MaxPixelsPerFrame);
        var hi = Math.Clamp(
            double.IsFinite(maxPixelsPerFrame) ? maxPixelsPerFrame : MaxPixelsPerFrame,
            lo,
            MaxPixelsPerFrame);
        return (lo, hi);
    }
}
