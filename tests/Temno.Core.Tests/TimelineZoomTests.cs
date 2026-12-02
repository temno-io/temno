using Temno.Core.Editing;
using Temno.Core.Models;
using Xunit;

namespace Temno.Core.Tests;

public sealed class TimelineZoomTests
{
    [Fact]
    public void AreEquivalent_DoesNotSoftLockAtLowZoomFloor()
    {
        var floor = TimelineZoom.FloorPixelsPerFrame;
        Assert.True(TimelineZoom.AreEquivalent(floor, floor));
        Assert.False(TimelineZoom.AreEquivalent(floor, floor * TimelineWheel.WheelZoomFactor));
        Assert.False(TimelineZoom.AreEquivalent(floor, floor * TimelineZoom.StepFactor));
        Assert.False(TimelineZoom.AreEquivalent(0.0005, 0.0005 * TimelineWheel.WheelZoomFactor));
        Assert.False(TimelineZoom.AreEquivalent(double.NaN, 1.0));
    }

    [Fact]
    public void MinPixelsPerFrame_AdaptsToTimelineLengthWithoutExcessiveZoomOut()
    {
        // Empty timeline stops at 0.5 px/f (~1–2.5 min on desktop), never hours of empty ruler.
        Assert.Equal(TimelineZoom.DefaultMinPixelsPerFrame, TimelineZoom.MinPixelsPerFrame(0, 1200));

        // Very short clip (1 s @ 30 fps) caps at DefaultPixelsPerFrame (4.0 px/f) so a 10x zoom-in
        // range and room to append clips always remain available.
        Assert.Equal(TimelineZoom.DefaultPixelsPerFrame, TimelineZoom.MinPixelsPerFrame(30, 1200));

        // 15 s @ 60 fps (900 frames) on a 2360 DIP viewport stops at 1.5x duration (22.5 s in view),
        // keeping the edit occupying 2/3 of the viewport instead of collapsing into a tiny sliver.
        var fifteenSec = TimelineZoom.MinPixelsPerFrame(900, 2360);
        Assert.Equal(2360.0 / (900 * TimelineZoom.MinZoomBuffer), fifteenSec, 8);
        Assert.Equal("22.5 s in view", TimelineZoom.FormatViewSpan(2360, fifteenSec, new FrameRate(60)));

        // 60 s @ 30 fps (1800 frames) stops at 1.5x duration (1:30 in view).
        var sixtySec = TimelineZoom.MinPixelsPerFrame(1800, 1200);
        Assert.Equal(1200.0 / (1800 * TimelineZoom.MinZoomBuffer), sixtySec, 8);
        Assert.Equal("1:30 in view", TimelineZoom.FormatViewSpan(1200, sixtySec, new FrameRate(30)));

        // 10-minute timeline (18,000 f @ 30 fps) stops at 15:00 in view.
        var tenMin = TimelineZoom.MinPixelsPerFrame(18_000, 1200);
        Assert.Equal(1200.0 / (18_000 * TimelineZoom.MinZoomBuffer), tenMin, 8);
        Assert.True(tenMin < TimelineZoom.DefaultMinPixelsPerFrame);

        // 8-hour timeline (864,000 f @ 30 fps) dynamically unlocks above the absolute floor.
        var eightHour = TimelineZoom.MinPixelsPerFrame(864_000, 1200);
        Assert.Equal(1200.0 / (864_000 * TimelineZoom.MinZoomBuffer), eightHour, 8);
        Assert.True(eightHour > TimelineZoom.FloorPixelsPerFrame);
    }

    [Fact]
    public void LogSliderMapping_RoundTripsAndDistributesMultiplicatively()
    {
        const double min = 0.05;
        const double max = 40.0;

        Assert.Equal(0.0, TimelineZoom.NormalizedFromPixelsPerFrame(min, min, max), 8);
        Assert.Equal(1.0, TimelineZoom.NormalizedFromPixelsPerFrame(max, min, max), 8);
        Assert.Equal(min, TimelineZoom.PixelsPerFrameFromNormalized(0.0, min, max), 8);
        Assert.Equal(max, TimelineZoom.PixelsPerFrameFromNormalized(1.0, min, max), 8);

        // Midpoint of a log slider is the geometric mean sqrt(min * max), not the arithmetic mean.
        var mid = TimelineZoom.PixelsPerFrameFromNormalized(0.5, min, max);
        Assert.Equal(Math.Sqrt(min * max), mid, 6);

        // Equal normalized increments yield equal multiplicative zoom ratios.
        var a = TimelineZoom.PixelsPerFrameFromNormalized(0.2, min, max);
        var b = TimelineZoom.PixelsPerFrameFromNormalized(0.4, min, max);
        var c = TimelineZoom.PixelsPerFrameFromNormalized(0.6, min, max);
        Assert.Equal(b / a, c / b, 6);

        // Round-trip across multi-hour minimum zoom.
        var longMin = TimelineZoom.MinPixelsPerFrame(864_000, 1200);
        foreach (var sample in new[] { longMin, 0.001, 0.05, 0.5, 4.0, 18.5, max })
        {
            var t = TimelineZoom.NormalizedFromPixelsPerFrame(sample, longMin, max);
            var back = TimelineZoom.PixelsPerFrameFromNormalized(t, longMin, max);
            Assert.Equal(sample, back, 6);
        }
    }

    [Fact]
    public void FitPixelsPerFrame_ResetsEmptyAndFitsShortAndLongTimelines()
    {
        Assert.Equal(TimelineZoom.DefaultPixelsPerFrame, TimelineZoom.FitPixelsPerFrame(0, 1200));

        // 10s @ 30fps (300 frames) in 1000 px fills 94% of viewport.
        var fitShort = TimelineZoom.FitPixelsPerFrame(300, 1000);
        Assert.Equal(940.0 / 300.0, fitShort, 6);
        Assert.True(300 * fitShort <= 1000);

        // 8h @ 30fps (864,000 frames) fits cleanly above FloorPixelsPerFrame and above MinPixelsPerFrame.
        var fitEightHour = TimelineZoom.FitPixelsPerFrame(864_000, 1200);
        Assert.True(fitEightHour >= TimelineZoom.MinPixelsPerFrame(864_000, 1200));
        Assert.True(864_000 * fitEightHour <= 1200);

        // Very short clip clamps to MaxPixelsPerFrame.
        Assert.Equal(TimelineZoom.MaxPixelsPerFrame, TimelineZoom.FitPixelsPerFrame(5, 1200));
    }

    [Fact]
    public void ContentWidth_HasViewportRelativeSlackAndNoEmptyOverflow()
    {
        Assert.Equal(1000.0, TimelineZoom.ContentWidth(0, 4.0, 1000.0));
        // Short 1s clip @ 4 px/f (120 px) + 500 px slack < 1000 px -> exactly viewport width.
        Assert.Equal(1000.0, TimelineZoom.ContentWidth(30, 4.0, 1000.0));
        // Fitted 10m clip (940 px) + 500 px slack = 1440 px -> room for cursor-anchored zoom & appends.
        Assert.Equal(1440.0, TimelineZoom.ContentWidth(18_000, 940.0 / 18_000.0, 1000.0), 6);
    }

    [Fact]
    public void PlayheadAnchoredOffset_PinsVisiblePlayheadAndCentersViewportWhenOffScreen()
    {
        // Playhead at frame 300, old ppf = 4 -> x = 1200, currentOffset = 900 -> viewportX = 300.
        // Zoom in to ppf = 8 -> playhead at x = 2400 -> newOffset = 2100 so viewportX stays 300.
        var nextVisible = TimelineZoom.PlayheadAnchoredOffset(
            playheadFrame: 300,
            oldPixelsPerFrame: 4.0,
            newPixelsPerFrame: 8.0,
            currentOffset: 900.0,
            viewportWidth: 1000.0,
            maxScrollOffset: 10_000.0);
        Assert.Equal(2100.0, nextVisible, 6);
        Assert.Equal(300.0, 300 * 8.0 - nextVisible, 6);

        // Playhead off-screen at frame 0 while user scrolled to [2000..3000] (center = 2500 -> frame 625).
        // Zooming 4 -> 8 keeps frame 625 centered (new center = 5000, offset = 4500) instead of jumping to 0.
        var nextOffScreen = TimelineZoom.PlayheadAnchoredOffset(
            playheadFrame: 0,
            oldPixelsPerFrame: 4.0,
            newPixelsPerFrame: 8.0,
            currentOffset: 2000.0,
            viewportWidth: 1000.0,
            maxScrollOffset: 10_000.0);
        Assert.Equal(4500.0, nextOffScreen, 6);
    }

    [Fact]
    public void CursorAnchoredOffset_UsesViewportCenterForHeaderNegativeXAndClampsToMax()
    {
        var centered = TimelineZoom.CursorAnchoredOffset(
            cursorViewportX: -40.0,
            oldPixelsPerFrame: 4.0,
            newPixelsPerFrame: 8.0,
            currentOffset: 1000.0,
            viewportWidth: 1000.0,
            maxScrollOffset: 10_000.0);
        // Center contentX = 1500 -> newContentX = 3000 -> offset = 2500.
        Assert.Equal(2500.0, centered, 6);

        var clamped = TimelineZoom.CursorAnchoredOffset(
            cursorViewportX: 500.0,
            oldPixelsPerFrame: 4.0,
            newPixelsPerFrame: 8.0,
            currentOffset: 1000.0,
            viewportWidth: 1000.0,
            maxScrollOffset: 1200.0);
        Assert.Equal(1200.0, clamped, 6);
    }

    [Fact]
    public void FormatViewSpan_HandlesSubSecondMinuteBoundaryAndHoursCleanly()
    {
        var fps30 = new FrameRate(30);
        Assert.Equal("", TimelineZoom.FormatViewSpan(0, 4.0, fps30));
        Assert.Equal("0.5 s in view", TimelineZoom.FormatViewSpan(600, 40.0, fps30));
        Assert.Equal("1 s in view", TimelineZoom.FormatViewSpan(1200, 40.0, fps30));
        Assert.Equal("10 s in view", TimelineZoom.FormatViewSpan(1200, 4.0, fps30));
        // 59.96 s rounds to 60.0 s and must display as 1:00, never "60 s in view".
        Assert.Equal("1:00 in view", TimelineZoom.FormatViewSpan(1798.8, 1.0, fps30));
        Assert.Equal("13:20 in view", TimelineZoom.FormatViewSpan(1200, 0.05, fps30));
        // Multi-hour spans never print 480:00 or overflow the compact readout.
        Assert.Equal("1h in view", TimelineZoom.FormatViewSpan(1080, 0.01, fps30));
        Assert.Equal("8h in view", TimelineZoom.FormatViewSpan(864, 0.001, fps30));
        Assert.Equal("1h 30m in view", TimelineZoom.FormatViewSpan(1620, 0.01, fps30));
    }
}
