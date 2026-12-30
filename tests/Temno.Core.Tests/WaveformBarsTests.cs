using Temno.Core.Models;
using Temno.Core.Ui;
using Temno.Media.Audio;
using Xunit;

namespace Temno.Core.Tests;

public sealed class WaveformBarsTests
{
    private const double Pitch = 3;
    private const double Width = 1.2;

    [Theory]
    [InlineData(300.0, 100, 3.0)]
    [InlineData(301.0, 101, 301.0 / 101)]
    [InlineData(4.0, 2, 2.0)]
    public void AClipInFullView_HoldsEveryBar(double clipWidth, int bars, double pitch)
    {
        var run = WaveformBars.Covering(clipWidth, 0, clipWidth, Pitch);
        Assert.Equal((0, bars), (run.First, run.Count));
        Assert.Equal(pitch, run.Pitch, 9);
        Assert.Equal(clipWidth, run.End, 6);
        Assert.True(run.Covers(clipWidth, 0, clipWidth));
    }

    [Fact]
    public void ALongClip_HoldsTheVisibleBarsAndTheMargin()
    {
        var run = WaveformBars.Covering(90_000, 30_000, 31_500, Pitch, margin: 100);
        Assert.Equal((9_900, 700), (run.First, run.Count));
        Assert.True(run.Covers(90_000, 30_000, 31_500));
        Assert.True(run.Covers(90_000, 30_250, 31_750));
        Assert.False(run.Covers(90_000, 30_400, 31_900));
        Assert.False(run.Covers(90_000, 29_600, 31_100));
        // A trim that shortens the clip changes the grid, but past the clip's end there is nothing to cover.
        Assert.True(run.Covers(31_000, 30_500, 40_000));
    }

    [Fact]
    public void TheBarsDoNotMoveWhenTheWindowDoes()
    {
        // The same bar, reached through two windows, lands on the same physical pixel of the clip.
        var a = WaveformBars.Covering(10_007, 3_000, 4_000, Pitch, margin: 10);
        var b = WaveformBars.Covering(10_007, 3_300, 4_300, Pitch, margin: 10);
        foreach (var scale in new[] { 1.0, 1.25, 1.5, 2.0 })
        {
            var fromA = Centres(a, scale);
            var fromB = Centres(b, scale);
            foreach (var bar in fromA.Keys.Intersect(fromB.Keys))
                Assert.Equal(fromA[bar], fromB[bar], 6);
            Assert.True(fromA.Keys.Intersect(fromB.Keys).Count() > 200);
        }

        static Dictionary<int, double> Centres(WaveformBars run, double scale)
        {
            var peaks = Enumerable.Repeat(1f, run.Count).ToArray();
            var points = new List<(double X, double Y)>();
            Assert.True(run.TraceOutline(peaks, 40, 16, Width, scale, points));
            return Enumerable.Range(0, run.Count).ToDictionary(
                i => run.First + i, i => run.Origin(scale) + (points[i * 4].X + points[i * 4 + 2].X) / 2);
        }
    }

    [Fact]
    public void TheOutline_IsTheUnionOfTheBars()
    {
        var run = WaveformBars.Covering(15, 0, 15, Pitch);
        var points = new List<(double X, double Y)>();
        Assert.True(run.TraceOutline([0.5f, 0f, 1f, 0.25f, 0f], 40, 16, Width, 1, points));
        // Three sounding bars, eight corners each, opened and closed on the centre line.
        Assert.Equal(24, points.Count);
        Assert.Equal(20, points[0].Y);
        Assert.Equal(points[0], points[^1]);
        // The area is the bars' own: nothing is filled between them.
        Assert.Equal(Width * 2 * 16 * (0.5 + 1 + 0.25), Math.Abs(Area(points)), 6);
        // Each bar is centred on a physical pixel.
        Assert.Equal([1.5, 7.5, 10.5], Enumerable.Range(0, 3).Select(i => (points[i * 4].X + points[i * 4 + 2].X) / 2));

        Assert.False(run.TraceOutline(new float[5], 40, 16, Width, 1, points));
        Assert.Empty(points);
    }

    [Theory]
    [InlineData(1.0)]
    [InlineData(1.5)]
    [InlineData(2.0)]
    public void AClipInFullView_MatchesTheBarsDrawnOneByOne(double scale)
    {
        // The columns and centres the timeline used when every bar was its own figure, for a clip at a whole pixel.
        const double clipWidth = 437.3;
        var clip = new Clip { MediaRef = "m", MediaType = ClipType.audio, StartFrame = 0, DurationFrames = 300, TrimStartFrame = 30 };
        var envelope = new WaveformEnvelope(Enumerable.Range(0, 4000).Select(i => (float)Math.Abs(Math.Sin(i * 0.13))).ToArray(), 200);
        var ppf = clipWidth / clip.DurationFrames;
        var columns = (int)Math.Ceiling(clipWidth / Pitch);
        var expected = WaveformSampler.SampleVisibleColumns(clip, 30, envelope, ppf, 0, clipWidth, columns);

        var run = WaveformBars.Covering(clipWidth, 0, clipWidth, Pitch);
        var peaks = WaveformSampler.SampleBars(clip, 30, envelope, ppf, run);
        Assert.Equal(expected, peaks);
        var points = new List<(double X, double Y)>();
        Assert.True(run.TraceOutline(peaks, 46, 19, Width, scale, points));
        var sounding = Enumerable.Range(0, columns).Where(i => expected[i] > 0).ToArray();
        for (var k = 0; k < sounding.Length; k++)
        {
            var i = sounding[k];
            Assert.Equal((Math.Floor((i + 0.5) * (clipWidth / columns) * scale) + 0.5) / scale, (points[k * 4].X + points[k * 4 + 2].X) / 2, 6);
            Assert.Equal(23 - (double)expected[i] * 19, points[k * 4 + 1].Y, 6);
        }
    }

    [Theory]
    [InlineData(0.3)]
    [InlineData(0.7)]
    [InlineData(1.4)]
    public void ABarKeepsItsPeak_WhereverTheClipSitsAndWhicheverRunHoldsIt(double ppf)
    {
        // At these zooms every bar starts exactly on an envelope bin, so rounding alone decides whether that bin counts.
        var envelope = new WaveformEnvelope(Enumerable.Range(0, 700).Select(i => i * 37 % 101 / 101f).ToArray(), 30);
        Clip At(int start) => new() { MediaRef = "m", MediaType = ClipType.audio, StartFrame = start, DurationFrames = 600, TrimStartFrame = 30 };
        var width = 600 * ppf;
        var whole = WaveformBars.Covering(width, 0, width, Pitch);
        var peaks = WaveformSampler.SampleBars(At(0), 30, envelope, ppf, whole);
        foreach (var start in new[] { 1, 37, 1013, 50_021 })
            Assert.Equal(peaks, WaveformSampler.SampleBars(At(start), 30, envelope, ppf, whole));
        for (var from = 0.0; from < width - 40; from += 17.3)
        {
            var run = WaveformBars.Covering(width, from, from + 40, Pitch, margin: 0);
            Assert.Equal(peaks[run.First..(run.First + run.Count)], WaveformSampler.SampleBars(At(37), 30, envelope, ppf, run));
        }
    }

    [Fact]
    public void NonsenseInput_HoldsNoBars()
    {
        Assert.Equal(0, WaveformBars.Covering(0, 0, 10, Pitch).Count);
        Assert.Equal(0, WaveformBars.Covering(double.NaN, 0, 10, Pitch).Count);
        Assert.Equal(0, WaveformBars.Covering(100, 0, 10, 0).Count);
        Assert.False(default(WaveformBars).Covers(100, 0, 10));
        Assert.True(WaveformBars.Covering(34_000_000, 1_000_000, 1_002_000, Pitch).Count <= WaveformBars.MaxCount);
    }

    private static double Area(List<(double X, double Y)> points)
        => points.Select((p, i) => (p, q: points[(i + 1) % points.Count])).Sum(e => e.p.X * e.q.Y - e.q.X * e.p.Y) / 2;
}
