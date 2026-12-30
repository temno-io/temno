using System.Text.Json;
using Temno.Core.Captions;
using Temno.Core.Models;
using Temno.Media;
using Temno.Media.Playback;
using Temno.Media.Text;
using Xunit;

namespace Temno.Core.Tests;

/// <summary>
/// Per-word compositing, and the timing behaviour it builds on. Every vector here is
/// transcribed from Mac <c>Compositing/TextAnimator.swift</c> and <c>TextFrameRenderer.swift</c>
/// @ cfe9c18 — unlike the gap policy, this part of Mac is present and readable.
/// </summary>
public sealed class CaptionKaraokeTests
{
    private const string Line = "hello brave new world";

    private static List<WordTiming> Timings() =>
    [
        new() { Text = "hello", StartFrame = 0, EndFrame = 10 },
        new() { Text = "brave", StartFrame = 10, EndFrame = 20 },
        new() { Text = "new", StartFrame = 20, EndFrame = 30 },
        new() { Text = "world", StartFrame = 30, EndFrame = 40 },
    ];

    private static TextAnimation Anim(string preset) => new()
    {
        Preset = preset,
        PerWordFrames = 6,
        Highlight = new TextStyle.RGBA { R = 1, G = 0, B = 0, A = 1 },
    };

    private static readonly TextStyle.RGBA White = new() { R = 1, G = 1, B = 1, A = 1 };

    /// <summary>The word whose rendered text matches, or null when the animator dropped it.</summary>
    private static TextAnimator.WordRender? Word(TextAnimator.ClipState state, string text, string word)
    {
        if (state.Words is null) return null;
        foreach (var w in state.Words)
            if (text.Substring(w.Start, w.Length) == word) return w;
        return null;
    }

    // ------------------------------------------------------------------ easing (Mac parity)

    [Theory]
    [InlineData(0.0, 0.0)]
    [InlineData(0.5, 0.5)]
    [InlineData(1.0, 1.0)]
    [InlineData(0.25, 0.15625)]
    public void SmoothstepMatchesSwift(double t, double expected)
        => Assert.Equal(expected, TextAnimator.Smoothstep(t), 6);

    [Fact]
    public void OvershootPassesOneBeforeSettling()
    {
        // Mac back-ease with s = 1.70158: 0 at t=0, exactly 1 at t=1, above 1 in between.
        Assert.Equal(0, TextAnimator.Overshoot(0), 6);
        Assert.Equal(1, TextAnimator.Overshoot(1), 6);
        Assert.True(TextAnimator.Overshoot(0.75) > 1, "the back-ease must overshoot before settling");
    }

    [Fact]
    public void LinearRampClampsAtBothEnds()
    {
        Assert.Equal(0, TextAnimator.Linear(0, 0, 6), 6);
        Assert.Equal(0, TextAnimator.Linear(-5, 0, 6), 6);
        Assert.Equal(0.5, TextAnimator.Linear(3, 0, 6), 6);
        Assert.Equal(1, TextAnimator.Linear(6, 0, 6), 6);
        Assert.Equal(1, TextAnimator.Linear(99, 0, 6), 6);
    }

    [Fact]
    public void ActiveRampIsZeroOutsideTheWordAndPeaksInside()
    {
        var word = new WordTiming { Text = "w", StartFrame = 10, EndFrame = 30 };

        Assert.Equal(0, TextAnimator.ActiveRamp(9, word, 4), 6);
        Assert.Equal(0, TextAnimator.ActiveRamp(30, word, 4), 6);   // end is exclusive
        Assert.Equal(0, TextAnimator.ActiveRamp(10, word, 4), 6);   // the ramp starts at 0
        Assert.Equal(1, TextAnimator.ActiveRamp(20, word, 4), 6);   // fully on mid-word
        Assert.True(TextAnimator.ActiveRamp(11, word, 4) is > 0 and < 1, "ramps in");
        Assert.True(TextAnimator.ActiveRamp(29, word, 4) is > 0 and < 1, "ramps out");
    }

    [Fact]
    public void ActiveRampShortensSoAFastWordStillReachesOne()
    {
        // A 2-frame word: the ramp is capped at span/2 so it still reaches full strength.
        var quick = new WordTiming { Text = "a", StartFrame = 0, EndFrame = 2 };
        Assert.Equal(1, TextAnimator.ActiveRamp(1, quick, 6), 6);

        // A 1-frame word is simply on for its single frame.
        var single = new WordTiming { Text = "a", StartFrame = 5, EndFrame = 6 };
        Assert.Equal(1, TextAnimator.ActiveRamp(5, single, 6), 6);
    }

    // ------------------------------------------------------------------ entrance presets

    [Fact]
    public void EntrancePresetsAreTimedOffPerWordFrames()
    {
        // Mac clipEntry uses max(1, perWordFrames) — not the clip duration.
        var anim = new TextAnimation { Preset = "fadeIn", PerWordFrames = 6 };
        Assert.Equal(0, TextAnimator.Evaluate(anim, Line, 0, 300).Opacity, 6);
        Assert.Equal(1, TextAnimator.Evaluate(anim, Line, 6, 300).Opacity, 6);
        Assert.True(TextAnimator.Evaluate(anim, Line, 3, 300).Opacity is > 0 and < 1);
    }

    [Fact]
    public void PopInDoesNotOvershoot()
    {
        // Mac popIn is 0.6 + 0.4 * t with no back-ease; only wordPop overshoots.
        var anim = new TextAnimation { Preset = "popIn", PerWordFrames = 6 };
        for (var rel = 0; rel <= 6; rel++)
            Assert.InRange(TextAnimator.Evaluate(anim, Line, rel, 300).Scale, 0.6, 1.0);
        Assert.Equal(1.0, TextAnimator.Evaluate(anim, Line, 6, 300).Scale, 6);
    }

    [Fact]
    public void SlideUpUsesTheMacOffset()
    {
        var anim = new TextAnimation { Preset = "slideUp", PerWordFrames = 6 };
        Assert.Equal(0.05, TextAnimator.Evaluate(anim, Line, 0, 300).OffsetY, 6);
        Assert.Equal(0, TextAnimator.Evaluate(anim, Line, 6, 300).OffsetY, 6);
    }

    [Fact]
    public void EntrancePresetsProduceNoWordStates()
    {
        Assert.Null(TextAnimator.Evaluate(null, Line, 5, 40, Timings()).Words);
        Assert.Null(TextAnimator.Evaluate(Anim("fadeIn"), Line, 5, 40, Timings()).Words);
    }

    // ------------------------------------------------------------------ typewriter (Mac renderTypewriter)

    private static string Typed(int rel, List<WordTiming>? timings, int duration = 40)
        => Line[..TextAnimator.TypewriterReveal(Line, rel, duration, timings).VisibleLength];

    [Theory]
    [InlineData(0, "")]
    [InlineData(3, "h")]                       // 3 of 9 steps through a five-letter word
    [InlineData(9, "hello")]
    [InlineData(10, "hello ")]                 // the next word's turn has come, none of it typed yet
    [InlineData(15, "hello br")]
    [InlineData(29, "hello brave new")]
    [InlineData(32, "hello brave new wo")]
    [InlineData(36, "hello brave new world")]  // the last word ends 4 frames early to hold the line
    [InlineData(39, "hello brave new world")]
    public void TypewriterFollowsTheWordTimings(int rel, string expected)
        => Assert.Equal(expected, Typed(rel, Timings()));

    [Fact]
    public void TypewriterTypesEachWordAsItIsSpoken_NotAtAFixedRate()
    {
        // A slow first word and three quick ones: the old fixed rate of perWordFrames frames per
        // character (6 by default) would still be on "hello" when this caption leaves the screen.
        List<WordTiming> timings =
        [
            new() { Text = "hello", StartFrame = 0, EndFrame = 20 },
            new() { Text = "brave", StartFrame = 20, EndFrame = 25 },
            new() { Text = "new", StartFrame = 25, EndFrame = 28 },
            new() { Text = "world", StartFrame = 28, EndFrame = 40 },
        ];
        Assert.Equal("he", Typed(9, timings));
        Assert.Equal("hello brave", Typed(25, timings).TrimEnd());
        Assert.Equal(Line, Typed(39, timings));
        // perWordFrames plays no part.
        var slow = new TextAnimation { Preset = "typewriter", PerWordFrames = 60 };
        var state = TextAnimator.Evaluate(slow, Line, 39, 40, timings);
        Assert.Equal(Line.Length, state.Words!.Max(w => w.Start + w.Length));
    }

    // The Mac types by Character. An emoji is two UTF-16 units and a family emoji many more, and a letter can
    // carry its accent as a second unit: each appears whole or not at all.
    [Theory]
    [InlineData("\U0001F600")]
    [InlineData("go \U0001F468\u200D\U0001F469\u200D\U0001F467 now")]
    [InlineData("cafe\u0301 ole\u0301")]
    public void TypewriterNeverShowsPartOfACharacter(string text)
    {
        var whole = System.Globalization.StringInfo.ParseCombiningCharacters(text).Append(text.Length).ToHashSet();
        var lengths = new HashSet<int>();
        for (var rel = 0; rel < 40; rel++)
        {
            var visible = TextAnimator.TypewriterReveal(text, rel, 40).VisibleLength;
            Assert.Contains(visible, whole);
            lengths.Add(visible);
        }
        Assert.Contains(text.Length, lengths);
    }

    [Fact]
    public void TypewriterWithoutTimingsTypesAcrossTheWholeClip()
    {
        // Four words over 40 frames is the same even split as Timings().
        for (var rel = 0; rel < 40; rel++)
            Assert.Equal(Typed(rel, Timings()), Typed(rel, null));
    }

    [Theory]
    [InlineData(0, true)]
    [InlineData(14, true)]
    [InlineData(15, false)]
    [InlineData(29, false)]
    [InlineData(30, true)]
    [InlineData(45, false)]
    [InlineData(58, false)]   // 58 / 15 is odd
    [InlineData(60, false)]   // past the 18-frame hold after the last word
    public void TypewriterCaretBlinksUntilShortlyAfterTheLastWord(int rel, bool caret)
        => Assert.Equal(caret, TextAnimator.TypewriterReveal(Line, rel, 100, Timings()).Caret);

    [Fact]
    public void TypewriterDrawsTheTypedPartOfEachWordOnTheFullLine()
    {
        // The full line stays the rasterized string, so letters appear where the finished line
        // has them; the typed part of each word is a run.
        var state = TextAnimator.Evaluate(Anim("typewriter"), Line, 32, 40, Timings(), White);
        Assert.Equal(Line, state.VisibleText);
        Assert.Equal(["hello", "brave", "new", "wo"], state.Words!.Select(w => Line.Substring(w.Start, w.Length)).ToArray());
        Assert.All(state.Words!, w => Assert.Equal((1.0, 1.0, 0.0), (w.Opacity, w.Scale, w.OffsetY)));
        Assert.Equal(TextAnimator.TypewriterCaret, state.Words![^1].Suffix);   // frame 32: caret on
        Assert.All(state.Words!.Take(3), w => Assert.Null(w.Suffix));

        // Caret off: the same letters, no suffix.
        var off = TextAnimator.Evaluate(Anim("typewriter"), Line, 15, 40, Timings(), White);
        Assert.Equal(["hello", "br"], off.Words!.Select(w => Line.Substring(w.Start, w.Length)).ToArray());
        Assert.All(off.Words!, w => Assert.Null(w.Suffix));
    }

    [Fact]
    public void TypewriterCaretStandsAloneBeforeAWordIsTyped()
    {
        // Nothing typed yet: a caret at the start of the line.
        var first = Assert.Single(TextAnimator.Evaluate(Anim("typewriter"), Line, 0, 40, Timings(), White).Words!);
        Assert.Equal((0, 0, TextAnimator.TypewriterCaret), (first.Start, first.Length, first.Suffix));

        // "hello" typed and the next word's turn just come: the caret waits at that word.
        var waiting = TextAnimator.Evaluate(Anim("typewriter"), Line, 10, 40, Timings(), White).Words!;
        Assert.Equal(2, waiting.Count);
        Assert.Equal("hello", Line.Substring(waiting[0].Start, waiting[0].Length));
        Assert.Equal((6, 0, TextAnimator.TypewriterCaret), (waiting[1].Start, waiting[1].Length, waiting[1].Suffix));

        // Caret off with nothing typed: nothing to draw.
        List<WordTiming> late = [new() { Text = "hello", StartFrame = 20, EndFrame = 30 }];
        Assert.Empty(TextAnimator.Evaluate(Anim("typewriter"), "hello", 16, 40, late, White).Words!);
    }

    // ------------------------------------------------------------------ per-word states

    [Theory]
    [InlineData(5, "hello")]
    [InlineData(15, "brave")]
    [InlineData(25, "new")]
    [InlineData(35, "world")]
    public void HighlightPopTintsAndScalesTheSpokenWord(int rel, string spoken)
    {
        var state = TextAnimator.Evaluate(Anim("highlightPop"), Line, rel, 40, Timings(), White);

        Assert.Equal(Line, state.VisibleText);
        var word = Word(state, Line, spoken);
        Assert.NotNull(word);
        // Mid-word the ramp is fully on: tinted to the highlight and scaled by 1.15.
        Assert.Equal(1.15, word!.Value.Scale, 3);
        Assert.Equal(1, word.Value.Color.R, 3);
        Assert.Equal(0, word.Value.Color.G, 3);
        Assert.Null(word.Value.Background);

        // Every other word stays white and unscaled.
        foreach (var other in state.Words!)
        {
            if (other.Index == word.Value.Index) continue;
            Assert.Equal(1, other.Scale, 3);
            Assert.Equal(1, other.Color.G, 3);
        }
    }

    [Fact]
    public void HighlightBlockKeepsTheWordColourAndFillsBehindIt()
    {
        var state = TextAnimator.Evaluate(Anim("highlightBlock"), Line, 25, 40, Timings(), White);

        var word = Word(state, Line, "new");
        Assert.NotNull(word);
        // Mac: the word stays base colour and the block carries the highlight.
        Assert.Equal(1, word!.Value.Color.G, 3);
        Assert.Equal(1, word.Value.Scale, 3);
        Assert.NotNull(word.Value.Background);
        Assert.Equal(1, word.Value.Background!.R, 3);
        Assert.Equal(0, word.Value.Background.G, 3);
        Assert.Equal(1, word.Value.Background.A, 3);

        // A word that is not being spoken still carries a block, at zero alpha — Mac sets bgColor
        // unconditionally and guards on alpha at draw time, which both rasterizer paths mirror.
        Assert.Equal(0, Word(state, Line, "hello")!.Value.Background!.A, 3);
    }

    [Fact]
    public void HighlightBlockRampsItsBlockAlpha()
    {
        var timings = Timings();
        var edge = TextAnimator.Evaluate(Anim("highlightBlock"), Line, 21, 40, timings, White);
        var mid = TextAnimator.Evaluate(Anim("highlightBlock"), Line, 25, 40, timings, White);

        var edgeAlpha = Word(edge, Line, "new")!.Value.Background!.A;
        var midAlpha = Word(mid, Line, "new")!.Value.Background!.A;
        Assert.True(edgeAlpha < midAlpha, $"block alpha must ramp in: {edgeAlpha} -> {midAlpha}");
    }

    [Fact]
    public void WordRevealFadesWordsInsteadOfTruncatingTheLine()
    {
        var anim = new TextAnimation { Preset = "wordReveal", PerWordFrames = 6 };
        var state = TextAnimator.Evaluate(anim, Line, 22, 40, Timings(), White);

        // The whole line is still the rendered string — nothing is chopped off.
        Assert.Equal(Line, state.VisibleText);
        Assert.NotNull(state.Words);

        // "new" starts at frame 20, so two frames in it is partway through its fade.
        var partial = Word(state, Line, "new");
        Assert.NotNull(partial);
        Assert.InRange(partial!.Value.Opacity, 0.01, 0.99);

        // Words already spoken are fully on; words not yet reached were dropped (opacity 0).
        Assert.Equal(1, Word(state, Line, "hello")!.Value.Opacity, 3);
        Assert.Null(Word(state, Line, "world"));
    }

    [Fact]
    public void WordSlideOffsetsTheArrivingWord()
    {
        var anim = new TextAnimation { Preset = "wordSlide", PerWordFrames = 6 };
        var state = TextAnimator.Evaluate(anim, Line, 22, 40, Timings(), White);

        Assert.True(Word(state, Line, "new")!.Value.OffsetY > 0, "an arriving word slides into place");
        Assert.Equal(0, Word(state, Line, "hello")!.Value.OffsetY, 3);
    }

    [Fact]
    public void WordPopOvershootsTheArrivingWord()
    {
        var anim = new TextAnimation { Preset = "wordPop", PerWordFrames = 6 };
        var scales = new List<double>();
        for (var rel = 20; rel <= 26; rel++)
        {
            if (Word(TextAnimator.Evaluate(anim, Line, rel, 40, Timings(), White), Line, "new") is { } w)
                scales.Add(w.Scale);
        }

        Assert.NotEmpty(scales);
        Assert.True(scales.Max() > 1.0, "wordPop must overshoot past its settled size");
    }

    [Fact]
    public void WordCycleOnlyLightsTheCurrentWord()
    {
        var anim = new TextAnimation { Preset = "wordCycle", PerWordFrames = 6 };
        var state = TextAnimator.Evaluate(anim, Line, 25, 40, Timings(), White);

        Assert.Equal(1, Word(state, Line, "new")!.Value.Opacity, 3);
        // Words outside their span ramp to zero and are dropped entirely.
        Assert.Null(Word(state, Line, "hello"));
        Assert.Null(Word(state, Line, "world"));
    }

    // ------------------------------------------------------------------ token / timing alignment

    [Fact]
    public void TimingsZipWhenTheCountsAgree()
    {
        var timings = TextAnimator.TokenTimings(Line, TextAnimator.WordSpans(Line), Timings(), 40);

        Assert.Equal(4, timings.Length);
        Assert.Equal(20, timings[2].StartFrame);
        Assert.Equal("new", timings[2].Text);
    }

    [Fact]
    public void ASplitTranscriptRunStillLandsOnTheRightWord()
    {
        // The ASR split "don't" into two runs. Mac's grouping reconciles them onto one token.
        const string text = "don't stop";
        List<WordTiming> words =
        [
            new() { Text = "don", StartFrame = 0, EndFrame = 6 },
            new() { Text = "t", StartFrame = 6, EndFrame = 10 },
            new() { Text = "stop", StartFrame = 10, EndFrame = 20 },
        ];

        var timings = TextAnimator.TokenTimings(text, TextAnimator.WordSpans(text), words, 20);

        Assert.Equal(2, timings.Length);
        Assert.Equal(0, timings[0].StartFrame);
        Assert.Equal(10, timings[0].EndFrame);   // the split run's whole span
        Assert.Equal(10, timings[1].StartFrame);
        Assert.Equal(20, timings[1].EndFrame);
    }

    [Fact]
    public void CasedAndPunctuatedTextStillAlignsToRawTimings()
    {
        const string cased = "HELLO, BRAVE NEW WORLD!";
        List<WordTiming> words =
        [
            new() { Text = "hello", StartFrame = 0, EndFrame = 10 },
            new() { Text = "brave", StartFrame = 10, EndFrame = 20 },
            new() { Text = "new", StartFrame = 20, EndFrame = 30 },
            new() { Text = "world", StartFrame = 30, EndFrame = 40 },
        ];

        var state = TextAnimator.Evaluate(Anim("highlightPop"), cased, 35, 40, words, White);
        Assert.Equal(1.15, Word(state, cased, "WORLD!")!.Value.Scale, 3);
    }

    [Fact]
    public void NoTimingsFallsBackToAnEvenSplit()
    {
        var state = TextAnimator.Evaluate(Anim("highlightPop"), Line, 25, 40, wordTimings: null, White);

        // 4 words across 40 frames: frame 25 sits in the third.
        Assert.Equal(1.15, Word(state, Line, "new")!.Value.Scale, 3);
    }

    [Fact]
    public void AnIrreconcilableTimingListDegradesToAnEvenSplit()
    {
        // A dropped timing cannot be reconciled by Mac's grouping, so it falls back to an even split
        // rather than shifting every later word onto the wrong token.
        List<WordTiming> sparse =
        [
            new() { Text = "hello", StartFrame = 0, EndFrame = 10 },
            new() { Text = "new", StartFrame = 20, EndFrame = 30 },
            new() { Text = "world", StartFrame = 30, EndFrame = 40 },
        ];

        var state = TextAnimator.Evaluate(Anim("highlightPop"), Line, 25, 40, sparse, White);
        Assert.Equal(1.15, Word(state, Line, "new")!.Value.Scale, 3);
    }

    [Fact]
    public void WordSpansMapBackOntoTheSourceString()
    {
        var spans = TextAnimator.WordSpans("  a  bb   ccc ");
        Assert.Equal(3, spans.Count);
        Assert.Equal((2, 1), spans[0]);
        Assert.Equal((5, 2), spans[1]);
        Assert.Equal((10, 3), spans[2]);
    }

    // ------------------------------------------------------------------ pixels

    private const string SampleLine = "AAA BBB CCC";

    private static List<WordTiming> SampleTimings() =>
    [
        new() { Text = "AAA", StartFrame = 0, EndFrame = 20 },
        new() { Text = "BBB", StartFrame = 20, EndFrame = 40 },
        new() { Text = "CCC", StartFrame = 40, EndFrame = 60 },
    ];

    private static TextRasterization Raster(string preset, int rel)
    {
        var style = new TextStyle { FontSize = 90, Color = White };
        var state = TextAnimator.Evaluate(Anim(preset), SampleLine, rel, 60, SampleTimings(), White);
        var runs = state.Words?
            .Select(w => new TextWordRun(w.Start, w.Length, w.Opacity, w.Scale, w.OffsetY, w.Color, w.Background))
            .ToList();

        return new CpuTextRasterizer().Rasterize(SampleLine, style, 480, 160, 0.5, 0.5, 0.95, 1, runs);
    }

    private static int CountRed(TextRasterization r)
    {
        var n = 0;
        for (var i = 0; i + 3 < r.Bgra.Length; i += 4)
            if (r.Bgra[i + 2] > 120 && r.Bgra[i + 2] - r.Bgra[i + 1] > 90 && r.Bgra[i + 2] - r.Bgra[i] > 90) n++;
        return n;
    }

    private static int CountWhite(TextRasterization r)
    {
        var n = 0;
        for (var i = 0; i + 3 < r.Bgra.Length; i += 4)
            if (r.Bgra[i] > 150 && r.Bgra[i + 1] > 150 && r.Bgra[i + 2] > 150) n++;
        return n;
    }

    [Fact]
    public void HighlightBlockAndHighlightPopNoLongerRenderIdentically()
    {
        var pop = Raster("highlightPop", 30);
        var block = Raster("highlightBlock", 30);

        Assert.NotEqual(pop.Bgra, block.Bgra);

        // A filled block surrounds the white word with more red background pixels than highlightPop's
        // tinted strokes (even after subtracting the white glyphs painted on top of the block).
        Assert.True(
            CountRed(block) > CountRed(pop),
            $"block should fill behind the word: block={CountRed(block)} pop={CountRed(pop)}");

        // ...and the word itself stays readable in its base colour on top of the block.
        Assert.True(CountWhite(block) > 0, "highlightBlock must leave the word in base colour");
    }

    [Theory]
    [InlineData("much in there.", 2, "Segoe UI")]
    [InlineData("this most unbelievable,", 2, "Segoe UI")]
    [InlineData("THIS IS AWESOME", 1, "Segoe UI")]
    [InlineData("Aa Bb Cc", 1, "Segoe UI")]
    [InlineData("this most unbelievable,", 2, "Arial")]
    public void HighlightBlockCentersSymmetricallyAroundWordInk(string text, int highlightWordIndex, string fontName)
    {
        if (!OperatingSystem.IsWindows())
            return;

        // 48 px at 1080p scale rendered into a compact 1200x220 buffer.
        const int w = 1200;
        const int h = 220;
        var style = new TextStyle
        {
            FontName = fontName,
            FontSize = 48.0 * 1080.0 / h,
            FontScale = 1.0,
            IsBold = true,
            Color = White,
            Shadow = new TextStyle.ShadowStyle { Enabled = false },
        };

        var spans = TextAnimator.WordSpans(text);
        var red = new TextStyle.RGBA { R = 1, G = 0, B = 0, A = 1 };
        var runs = spans
            .Select((s, i) => new TextWordRun(s.Start, s.Length, 1, 1, 0, White, i == highlightWordIndex ? red : null))
            .ToList();

        var raster = new CpuTextRasterizer().Rasterize(text, style, w, h, 0.5, 0.5, 0.9, 1.0, runs);
        var (boxMinX, boxMinY, boxMaxX, boxMaxY) = PixelBounds(raster, IsRedPixel);
        Assert.True(boxMaxX > boxMinX && boxMaxY > boxMinY, $"expected highlight box for '{text}'");

        var (inkMinX, inkMinY, inkMaxX, inkMaxY) = PixelBounds(
            raster,
            (b, g, r, a) => a > 200 && b > 210 && g > 210 && r > 210,
            boxMinX, boxMinY, boxMaxX, boxMaxY);
        Assert.True(inkMaxX > inkMinX && inkMaxY > inkMinY, $"expected white glyphs inside box for '{text}'");

        var padTop = inkMinY - boxMinY;
        var padBottom = boxMaxY - inkMaxY;
        var padLeft = inkMinX - boxMinX;
        var padRight = boxMaxX - inkMaxX;

        Assert.True(padTop >= 4 && padBottom >= 4, $"vertical padding too tight for '{text}': top={padTop}, bot={padBottom}");
        Assert.True(
            Math.Abs(padTop - padBottom) <= 2,
            $"vertical padding imbalanced for '{text}' ({fontName}): top={padTop}, bot={padBottom}");
        Assert.True(
            Math.Abs(padLeft - padRight) <= 2,
            $"horizontal padding imbalanced for '{text}' ({fontName}): left={padLeft}, right={padRight}");
        Assert.True(
            (boxMaxY - boxMinY + 1) < 65,
            $"highlight box should not include winAscent dead headroom for '{text}': height={boxMaxY - boxMinY + 1}");
    }

    [Fact]
    public void HighlightBlockKeepsSteadyVerticalBandAcrossWordsOnSameLine()
    {
        if (!OperatingSystem.IsWindows())
            return;

        const string text = "and you realize that";
        const int w = 1200;
        const int h = 220;
        var style = new TextStyle
        {
            FontName = "Segoe UI",
            FontSize = 48.0 * 1080.0 / h,
            IsBold = true,
            Color = White,
            Shadow = new TextStyle.ShadowStyle { Enabled = false },
        };
        var spans = TextAnimator.WordSpans(text);
        var red = new TextStyle.RGBA { R = 1, G = 0, B = 0, A = 1 };

        TextRasterization RenderWord(int idx)
        {
            var runs = spans
                .Select((s, i) => new TextWordRun(s.Start, s.Length, 1, 1, 0, White, i == idx ? red : null))
                .ToList();
            return new CpuTextRasterizer().Rasterize(text, style, w, h, 0.5, 0.5, 0.9, 1.0, runs);
        }

        var (_, andTop, _, andBottom) = PixelBounds(RenderWord(0), IsRedPixel);
        var (_, youTop, _, youBottom) = PixelBounds(RenderWord(1), IsRedPixel);
        Assert.InRange(Math.Abs(andTop - youTop), 0, 1);
        Assert.InRange(Math.Abs(andBottom - youBottom), 0, 1);
    }

    [Fact]
    public void HighlightBlockOnWrappedSecondLineDoesNotOverlapFirstLineInk()
    {
        if (!OperatingSystem.IsWindows())
            return;

        const string text = "this most unbelievable,\nand you realize";
        const int w = 1200;
        const int h = 300;
        var style = new TextStyle
        {
            FontName = "Segoe UI",
            FontSize = 48.0 * 1080.0 / 220.0,
            IsBold = true,
            Color = White,
            Shadow = new TextStyle.ShadowStyle { Enabled = false },
        };
        var spans = TextAnimator.WordSpans(text);
        var red = new TextStyle.RGBA { R = 1, G = 0, B = 0, A = 1 };
        var runs = spans
            .Select((s, i) => new TextWordRun(s.Start, s.Length, 1, 1, 0, White, i == 3 ? red : null))
            .ToList();

        var raster = new CpuTextRasterizer().Rasterize(text, style, w, h, 0.5, 0.5, 0.9, 1.0, runs);
        var (_, boxTop, _, boxBottom) = PixelBounds(raster, IsRedPixel);
        Assert.True(boxBottom > boxTop);

        // Every white pixel above the second-line highlight box belongs to line 1; verify a clean gap.
        var line1MaxY = -1;
        for (var y = 0; y < boxTop; y++)
        for (var x = 0; x < w; x++)
        {
            var idx = (y * w + x) * 4;
            if (raster.Bgra[idx + 3] > 200 && raster.Bgra[idx] > 210 && raster.Bgra[idx + 1] > 210 && raster.Bgra[idx + 2] > 210)
                line1MaxY = Math.Max(line1MaxY, y);
        }

        Assert.True(line1MaxY >= 0 && boxTop > line1MaxY,
            $"second-line highlight box (top={boxTop}) overlapped first-line ink (bottom={line1MaxY})");
    }

    [Theory]
    [InlineData("this most unbelievable,")]
    [InlineData("THIS IS AWESOME")]
    public void WholeCaptionBackgroundWrapsAndCentersAroundTextInk(string text)
    {
        if (!OperatingSystem.IsWindows())
            return;

        const int w = 1200;
        const int h = 220;
        var style = new TextStyle
        {
            FontName = "Segoe UI",
            FontSize = 48.0 * 1080.0 / h,
            IsBold = true,
            Color = White,
            Shadow = new TextStyle.ShadowStyle { Enabled = false },
            Background = new TextStyle.FillStyle
            {
                Enabled = true,
                Color = new TextStyle.RGBA { R = 1, G = 0, B = 0, A = 0.85 },
            },
        };

        var raster = new CpuTextRasterizer().Rasterize(text, style, w, h, 0.5, 0.5, 0.9, 1.0);
        var (boxMinX, boxMinY, boxMaxX, boxMaxY) = PixelBounds(raster, IsRedPixel);
        var (inkMinX, inkMinY, inkMaxX, inkMaxY) = PixelBounds(
            raster,
            (b, g, r, a) => a > 200 && b > 210 && g > 210 && r > 210);

        Assert.True(boxMaxX > boxMinX && inkMaxX > inkMinX);
        var padTop = inkMinY - boxMinY;
        var padBottom = boxMaxY - inkMaxY;
        var padLeft = inkMinX - boxMinX;
        var padRight = boxMaxX - inkMaxX;

        Assert.True(Math.Abs(padTop - padBottom) <= 2, $"background vertical padding imbalanced: top={padTop}, bot={padBottom}");
        Assert.True(Math.Abs(padLeft - padRight) <= 2, $"background horizontal padding imbalanced: left={padLeft}, right={padRight}");
        Assert.True((boxMaxX - boxMinX + 1) < (int)(w * 0.75), "background should wrap caption ink, not stretch across full wrap box");
    }

    private static bool IsRedPixel(byte b, byte g, byte r, byte a)
        => a > 120 && r > 120 && r - g > 90 && r - b > 90;

    private static (int MinX, int MinY, int MaxX, int MaxY) PixelBounds(
        TextRasterization raster,
        Func<byte, byte, byte, byte, bool> predicate,
        int xStart = 0,
        int yStart = 0,
        int xEnd = -1,
        int yEnd = -1)
    {
        var maxXLimit = xEnd < 0 ? raster.Width - 1 : Math.Min(xEnd, raster.Width - 1);
        var maxYLimit = yEnd < 0 ? raster.Height - 1 : Math.Min(yEnd, raster.Height - 1);
        int minX = raster.Width, minY = raster.Height, maxX = -1, maxY = -1;
        for (var y = Math.Max(0, yStart); y <= maxYLimit; y++)
        for (var x = Math.Max(0, xStart); x <= maxXLimit; x++)
        {
            var i = (y * raster.Width + x) * 4;
            if (!predicate(raster.Bgra[i], raster.Bgra[i + 1], raster.Bgra[i + 2], raster.Bgra[i + 3]))
                continue;
            if (x < minX) minX = x;
            if (x > maxX) maxX = x;
            if (y < minY) minY = y;
            if (y > maxY) maxY = y;
        }
        return (minX, minY, maxX, maxY);
    }

    [Fact]
    public void HighlightPopTintsGlyphsWithoutFillingABlock()
    {
        var plain = Raster("none", 30);
        var pop = Raster("highlightPop", 30);

        Assert.Equal(0, CountRed(plain));
        Assert.True(CountRed(pop) > 0, "the spoken word must be tinted");
        Assert.True(CountWhite(pop) > 0, "the other words must stay white");
    }

    [Fact]
    public void PerWordDrawingReproducesTheWholeLineLayout()
    {
        // Each word is drawn as its own layout at the rect the line layout gave it. If that per-word
        // layout re-applies the line's centring, every word shifts sideways and the result stops
        // matching the plain line. At full opacity and unit scale the two must agree to within
        // antialiasing.
        var style = new TextStyle { FontSize = 90, Color = White };
        var rasterizer = new CpuTextRasterizer();

        var plain = rasterizer.Rasterize(SampleLine, style, 480, 160, 0.5, 0.5, 0.95, 1);

        // wordCycle mid-word leaves one word on; use wordReveal at the end of its loop, where every
        // word has fully arrived, so the only difference from the plain line is how it was drawn.
        var anim = new TextAnimation { Preset = "wordReveal", PerWordFrames = 6 };
        var state = TextAnimator.Evaluate(anim, SampleLine, 59, 60, SampleTimings(), White);
        var runs = state.Words!
            .Select(w => new TextWordRun(w.Start, w.Length, w.Opacity, w.Scale, w.OffsetY, w.Color, w.Background))
            .ToList();
        Assert.Equal(3, runs.Count);
        Assert.All(runs, r => Assert.Equal(1, r.Opacity, 3));

        var perWord = rasterizer.Rasterize(SampleLine, style, 480, 160, 0.5, 0.5, 0.95, 1, runs);

        var plainLit = CountLit(plain);
        var perWordLit = CountLit(perWord);
        Assert.True(plainLit > 0);
        var drift = Math.Abs(perWordLit - plainLit) / (double)plainLit;
        Assert.True(
            drift < 0.05,
            $"per-word drawing drifted from the line layout: plain={plainLit} perWord={perWordLit} ({drift:P1})");
    }

    [Fact]
    public void APerWordPresetWithNothingVisibleDrawsNothing()
    {
        // At frame 0 of wordReveal every word is still at zero opacity. An empty run list must not
        // fall through to the plain whole-line draw.
        var anim = new TextAnimation { Preset = "wordReveal", PerWordFrames = 6 };
        var state = TextAnimator.Evaluate(anim, SampleLine, 0, 60, SampleTimings(), White);

        Assert.NotNull(state.Words);
        Assert.Empty(state.Words!);
    }

    [Fact]
    public async Task NothingIsRenderedWhileEveryWordIsStillHidden()
    {
        var clip = new Clip
        {
            MediaRef = "",
            MediaType = ClipType.text,
            SourceClipType = ClipType.text,
            StartFrame = 0,
            DurationFrames = 60,
            Opacity = 1,
            TextContent = SampleLine,
            Transform = new Transform { CenterX = 0.5, CenterY = 0.5, Width = 0.95, Height = 1 },
            TextStyle = JsonSerializer.SerializeToElement(
                new TextStyle { FontSize = 90, Color = White }, JsonOptions.ForProject),
            TextAnimation = JsonSerializer.SerializeToElement(
                new TextAnimation { Preset = "wordReveal", PerWordFrames = 6 }, JsonOptions.ForProject),
            WordTimings = SampleTimings(),
        };
        var timeline = new Timeline
        {
            Fps = 30,
            Width = 480,
            Height = 160,
            Tracks = [new Track { Type = ClipType.video, Clips = [clip] }],
        };
        var renderer = new TimelineFrameRenderer(new NeverFrameSource());

        using var hidden = await renderer.RenderAsync(timeline, 0, 480, 160);
        using var shown = await renderer.RenderAsync(timeline, 59, 480, 160);

        Assert.Null(hidden);            // no visible layer at all
        Assert.NotNull(shown);
    }

    private static int CountLit(TextRasterization r)
    {
        var n = 0;
        for (var i = 0; i + 3 < r.Bgra.Length; i += 4)
            if (r.Bgra[i + 3] > 40) n++;
        return n;
    }

    [Fact]
    public async Task RenderedFramesEmphasizeDifferentWordsOverTime()
    {
        var clip = new Clip
        {
            MediaRef = "",
            MediaType = ClipType.text,
            SourceClipType = ClipType.text,
            StartFrame = 0,
            DurationFrames = 60,
            Opacity = 1,
            TextContent = SampleLine,
            Transform = new Transform { CenterX = 0.5, CenterY = 0.5, Width = 0.95, Height = 1 },
            TextStyle = JsonSerializer.SerializeToElement(
                new TextStyle { FontSize = 90, Color = White }, JsonOptions.ForProject),
            TextAnimation = JsonSerializer.SerializeToElement(Anim("highlightPop"), JsonOptions.ForProject),
            WordTimings = SampleTimings(),
        };
        var timeline = new Timeline
        {
            Fps = 30,
            Width = 480,
            Height = 160,
            Tracks = [new Track { Type = ClipType.video, Clips = [clip] }],
        };
        var renderer = new TimelineFrameRenderer(new NeverFrameSource());

        using var early = await renderer.RenderAsync(timeline, 10, 480, 160);
        using var late = await renderer.RenderAsync(timeline, 50, 480, 160);
        Assert.NotNull(early);
        Assert.NotNull(late);

        var earlyColumns = TintedColumns(early!.Data, early.Width, early.PixelFormat);
        var lateColumns = TintedColumns(late!.Data, late.Width, late.PixelFormat);
        Assert.NotEmpty(earlyColumns);
        Assert.NotEmpty(lateColumns);
        Assert.True(
            earlyColumns.Max() < lateColumns.Min(),
            $"the emphasized word must move right: early={earlyColumns.Min()}..{earlyColumns.Max()}, "
            + $"late={lateColumns.Min()}..{lateColumns.Max()}");
    }

    private static List<int> TintedColumns(byte[] pixels, int width, string pixelFormat)
    {
        // The rasterizer emits BGRA; the compositor emits RGBA.
        var redOffset = pixelFormat.Equals("bgra", StringComparison.OrdinalIgnoreCase) ? 2 : 0;
        var blueOffset = 2 - redOffset;
        var columns = new List<int>();
        for (var i = 0; i + 3 < pixels.Length; i += 4)
        {
            var r = pixels[i + redOffset];
            var g = pixels[i + 1];
            var b = pixels[i + blueOffset];
            if (r > 120 && r - g > 90 && r - b > 90) columns.Add(i / 4 % width);
        }
        return columns;
    }

    private sealed class NeverFrameSource : IFrameSource
    {
        public Task<VideoFrame> GetFrameAsync(
            string path, double sourceSeconds, CancellationToken cancellationToken = default)
            => throw new FileNotFoundException(path);
    }
}
