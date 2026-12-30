using Temno.Core.Captions;
using Temno.Core.Models;
using Xunit;

namespace Temno.Core.Tests;

/// <summary>
/// Gap-closing and overlap-ownership vectors for <see cref="CaptionSpecBuilder"/>, read from the Mac's
/// CaptionSpecBuilder.adjustedCaptionTiming and CaptionGapSettings at the last GPL source.
/// </summary>
public sealed class CaptionSpecBuilderTests
{
    private const int Fps = 30;

    private static Clip Caption(int start, int duration) => new()
    {
        MediaRef = "",
        MediaType = ClipType.text,
        SourceClipType = ClipType.text,
        StartFrame = start,
        DurationFrames = duration,
        TextContent = $"c{start}",
    };

    [Fact]
    public void DefaultGap_IsHalfASecond_FifteenFramesAtThirtyFps()
    {
        Assert.Equal(0.5, CaptionSpecBuilder.DefaultMaximumGapSeconds);
        Assert.Equal(15, CaptionSpecBuilder.GapFrames(CaptionSpecBuilder.DefaultMaximumGapSeconds, Fps));
    }

    [Fact]
    public void GapWithinMaximum_ExtendsTheEarlierCaption()
    {
        // 10-frame hole is inside the 15-frame default budget.
        var clips = new List<Clip> { Caption(0, 10), Caption(20, 10) };
        CaptionSpecBuilder.Apply(clips, Fps);

        Assert.Equal(20, clips[0].DurationFrames);
        Assert.Equal(20, clips[0].EndFrame);
        Assert.Equal(20, clips[1].StartFrame);
        Assert.Equal(10, clips[1].DurationFrames);
    }

    [Fact]
    public void GapBeyondMaximum_IsLeftAsTranscribed()
    {
        // 20-frame hole exceeds the 15-frame default budget.
        var clips = new List<Clip> { Caption(0, 10), Caption(30, 10) };
        CaptionSpecBuilder.Apply(clips, Fps);

        Assert.Equal(10, clips[0].DurationFrames);
        Assert.Equal(30, clips[1].StartFrame);
    }

    [Fact]
    public void ZeroGap_ClosesNothing()
    {
        var clips = new List<Clip> { Caption(0, 10), Caption(20, 10) };
        CaptionSpecBuilder.Apply(clips, Fps, maximumGapSeconds: 0);

        Assert.Equal(10, clips[0].DurationFrames);
        Assert.Equal(20, clips[1].StartFrame);
    }

    [Fact]
    public void LastCaption_IsHeldForTheMaximumGap_OrToTheEndIfThatComesSooner()
    {
        var shortTail = new List<Clip> { Caption(0, 10) };
        CaptionSpecBuilder.Apply(shortTail, Fps, timelineEndFrame: 20);
        Assert.Equal(20, shortTail[0].DurationFrames);

        // A long tail still earns the hold: 15 frames, not the whole 30 and not nothing.
        var longTail = new List<Clip> { Caption(0, 10) };
        CaptionSpecBuilder.Apply(longTail, Fps, timelineEndFrame: 40);
        Assert.Equal(25, longTail[0].DurationFrames);

        var noEnd = new List<Clip> { Caption(0, 10) };
        CaptionSpecBuilder.Apply(noEnd, Fps);
        Assert.Equal(10, noEnd[0].DurationFrames);

        var noGap = new List<Clip> { Caption(0, 10) };
        CaptionSpecBuilder.Apply(noGap, Fps, maximumGapSeconds: 0, timelineEndFrame: 40);
        Assert.Equal(10, noGap[0].DurationFrames);
    }

    [Theory]
    [InlineData(0.5, 30.0, 15)]
    [InlineData(0.5, 25.0, 12)]      // 12.5 rounds down, as the Mac's does
    [InlineData(0.99, 30.0, 29)]
    [InlineData(0.5, 23.976, 11)]
    [InlineData(0.0, 30.0, 0)]
    public void TheMaximumGapIsCountedInWholeFramesRoundedDown(double seconds, double fps, int frames)
        => Assert.Equal(frames, CaptionSpecBuilder.GapFrames(seconds, fps));

    [Fact]
    public void OneFrameOverlap_GoesToTheShorterOriginal()
    {
        // Previous caption is the shorter original, so it keeps the contested frame.
        var prevShorter = new List<Clip> { Caption(0, 5), Caption(4, 20) };
        CaptionSpecBuilder.Apply(prevShorter, Fps, maximumGapSeconds: 0);
        Assert.Equal(5, prevShorter[0].DurationFrames);
        Assert.Equal(5, prevShorter[1].StartFrame);
        Assert.Equal(19, prevShorter[1].DurationFrames);

        // Next caption is the shorter original, so the previous one yields the frame instead.
        var nextShorter = new List<Clip> { Caption(0, 20), Caption(19, 5) };
        CaptionSpecBuilder.Apply(nextShorter, Fps, maximumGapSeconds: 0);
        Assert.Equal(19, nextShorter[0].DurationFrames);
        Assert.Equal(19, nextShorter[1].StartFrame);
        Assert.Equal(5, nextShorter[1].DurationFrames);
    }

    [Fact]
    public void MultiFrameOverlap_TrimsThePreviousCaption()
    {
        var clips = new List<Clip> { Caption(0, 20), Caption(12, 20) };
        CaptionSpecBuilder.Apply(clips, Fps, maximumGapSeconds: 0);

        Assert.Equal(12, clips[0].DurationFrames);
        Assert.Equal(12, clips[1].StartFrame);
        Assert.Equal(20, clips[1].DurationFrames);
    }

    // The generator and the importer never hand over an empty caption. One that arrives anyway gets the Mac's
    // one-frame floor, and its word timings are held inside that frame.
    [Fact]
    public void AnEmptyCaption_IsGivenOneFrame_AndItsWordTimingsAreHeldInsideIt()
    {
        var empty = Caption(10, 0);
        empty.WordTimings = [new WordTiming { Text = "a", StartFrame = 0, EndFrame = 3 }];
        var clips = new List<Clip> { empty };

        CaptionSpecBuilder.Apply(clips, Fps);

        Assert.Equal((10, 1), (clips[0].StartFrame, clips[0].DurationFrames));
        var word = Assert.Single(clips[0].WordTimings!);
        Assert.Equal((0, 1), (word.StartFrame, word.EndFrame));
    }

    [Fact]
    public void SameFrameStart_KeepsBothCaptionsInOrder()
    {
        // Mac resolveOverlap: the earlier caption keeps one frame and the later one starts on the next.
        var clips = new List<Clip> { Caption(10, 8), Caption(10, 20) };
        clips[0].TextContent = "first";
        clips[1].TextContent = "second";
        CaptionSpecBuilder.Apply(clips, Fps, maximumGapSeconds: 0);

        Assert.Equal(["first", "second"], clips.Select(c => c.TextContent ?? "").ToArray());
        Assert.Equal((10, 1), (clips[0].StartFrame, clips[0].DurationFrames));
        Assert.Equal((11, 19), (clips[1].StartFrame, clips[1].DurationFrames));
        Assert.Equal(30, clips[1].EndFrame);
    }

    [Fact]
    public void ThreeCaptionsOnOneFrameAllSurviveInAuthoredOrder()
    {
        // Ordering must be stable, or which caption lands first would depend on the sort's internals.
        var clips = new List<Clip> { Caption(10, 8), Caption(10, 20), Caption(10, 5) };
        clips[0].TextContent = "first";
        clips[1].TextContent = "second";
        clips[2].TextContent = "third";

        CaptionSpecBuilder.Apply(clips, Fps, maximumGapSeconds: 0);

        Assert.Equal(["first", "second", "third"], clips.Select(c => c.TextContent ?? "").ToArray());
        Assert.Equal([(10, 11), (11, 12), (12, 15)], clips.Select(c => (c.StartFrame, c.EndFrame)).ToArray());
    }

    [Fact]
    public void ImportedCuesThatShareAStartAreBothKept_AndTheChangeIsReported()
    {
        // Two speakers' lines stamped with the same start, as subtitle files sometimes carry them.
        var result = CaptionImporter.BuildTextClips(
        [
            new CaptionEntry { Index = 1, StartSeconds = 1.0, EndSeconds = 3.0, Text = "First speaker." },
            new CaptionEntry { Index = 2, StartSeconds = 1.0, EndSeconds = 3.0, Text = "Second speaker." },
        ], Fps);

        Assert.Equal(["First speaker.", "Second speaker."], result.Clips.Select(c => c.TextContent ?? "").ToArray());
        Assert.Equal([(30, 31), (31, 90)], result.Clips.Select(c => (c.StartFrame, c.EndFrame)).ToArray());
        Assert.Equal(
        [
            "Cue 1: trimmed to the next cue's start to avoid overlap.",
            "Cue 2: starts 1 frame later so it does not overlap the cue before it.",
        ], result.Warnings);
    }

    [Fact]
    public void WordTimingsFollowACaptionWhoseStartMoves()
    {
        // The second caption loses its first frame to the shorter first one; its words are
        // clip-relative, so they move a frame earlier to stay on the same timeline frames.
        var clips = new List<Clip> { Caption(0, 5), Caption(4, 20) };
        clips[1].WordTimings =
        [
            new WordTiming { Text = "one", StartFrame = 0, EndFrame = 6 },
            new WordTiming { Text = "two", StartFrame = 8, EndFrame = 20 },
        ];
        CaptionSpecBuilder.Apply(clips, Fps, maximumGapSeconds: 0);

        Assert.Equal((5, 19), (clips[1].StartFrame, clips[1].DurationFrames));
        Assert.Equal([("one", 0, 5), ("two", 7, 19)],
            clips[1].WordTimings!.Select(w => (w.Text, w.StartFrame, w.EndFrame)).ToArray());
    }

    [Fact]
    public void WordTimingsAreClippedToACaptionThatIsCutShort()
    {
        var clips = new List<Clip> { Caption(0, 20), Caption(12, 20) };
        clips[0].WordTimings =
        [
            new WordTiming { Text = "kept", StartFrame = 0, EndFrame = 8 },
            new WordTiming { Text = "cut", StartFrame = 10, EndFrame = 16 },
            new WordTiming { Text = "gone", StartFrame = 16, EndFrame = 20 },
        ];
        CaptionSpecBuilder.Apply(clips, Fps, maximumGapSeconds: 0);

        Assert.Equal(12, clips[0].DurationFrames);
        Assert.Equal([("kept", 0, 8), ("cut", 10, 12)],
            clips[0].WordTimings!.Select(w => (w.Text, w.StartFrame, w.EndFrame)).ToArray());
    }

    [Fact]
    public void WinningAOneFrameDisputeNeverCostsTheCaptionItsPlace()
    {
        // A beats B for the contested frame, which shifts B onto C's start frame. B then keeps one
        // frame and C starts on the next: three phrases in, three phrases out.
        var clips = new List<Clip> { Caption(0, 5), Caption(4, 20), Caption(5, 3) };
        clips[0].TextContent = "a";
        clips[1].TextContent = "b";
        clips[2].TextContent = "c";

        CaptionSpecBuilder.Apply(clips, Fps, maximumGapSeconds: 0);

        Assert.Equal(["a", "b", "c"], clips.Select(c => c.TextContent ?? "").ToArray());
        Assert.Equal([(0, 5), (5, 6), (6, 8)], clips.Select(c => (c.StartFrame, c.EndFrame)).ToArray());
        Assert.All(clips, c => Assert.True(c.DurationFrames >= 1));
        for (var i = 0; i + 1 < clips.Count; i++)
            Assert.True(clips[i].EndFrame <= clips[i + 1].StartFrame);
    }

    [Fact]
    public void NoCaptionIsSilentlyLostToOverlapResolution()
    {
        // Densely packed captions with assorted one- and multi-frame overlaps: every phrase must
        // survive unless a later one genuinely starts on or before its start frame.
        var clips = new List<Clip>
        {
            Caption(0, 5), Caption(4, 20), Caption(5, 3), Caption(7, 9), Caption(15, 2), Caption(16, 30),
        };
        var before = clips.Count;

        CaptionSpecBuilder.Apply(clips, Fps, maximumGapSeconds: 0);

        Assert.Equal(before, clips.Count);
        for (var i = 0; i + 1 < clips.Count; i++)
            Assert.True(clips[i].EndFrame <= clips[i + 1].StartFrame, "captions must not overlap");
    }

    [Fact]
    public void ResultIsAlwaysOrderedAndNonOverlapping()
    {
        var clips = new List<Clip>
        {
            Caption(40, 30), Caption(0, 25), Caption(20, 12), Caption(60, 5),
        };
        CaptionSpecBuilder.Apply(clips, Fps);

        for (var i = 0; i + 1 < clips.Count; i++)
        {
            Assert.True(clips[i].StartFrame <= clips[i + 1].StartFrame, "captions must stay ordered");
            Assert.True(clips[i].EndFrame <= clips[i + 1].StartFrame, "captions must not overlap");
            Assert.True(clips[i].DurationFrames >= 1, "captions must stay at least one frame long");
        }
    }

    [Theory]
    [InlineData(0.5, 0.5)]
    [InlineData(0.0, 0.0)]
    [InlineData(2.0, 2.0)]
    [InlineData(3.5, 2.0)]
    [InlineData(-1.0, 0.0)]
    public void GapSecondsClampToTheMacRange(double input, double expected)
        => Assert.Equal(expected, CaptionSpecBuilder.ClampGapSeconds(input));

    [Fact]
    public void NonFiniteGapFallsBackToTheDefault()
    {
        Assert.Equal(CaptionSpecBuilder.DefaultMaximumGapSeconds, CaptionSpecBuilder.ClampGapSeconds(double.NaN));
        Assert.False(CaptionSpecBuilder.IsValidGapSeconds(double.NaN));
        Assert.False(CaptionSpecBuilder.IsValidGapSeconds(2.5));
        Assert.True(CaptionSpecBuilder.IsValidGapSeconds(0));
        Assert.True(CaptionSpecBuilder.IsValidGapSeconds(2));
    }

    [Fact]
    public void SubtitleImportUsesGapZero()
        => Assert.Equal(0.0, CaptionSpecBuilder.SubtitleImportGapSeconds);
}
