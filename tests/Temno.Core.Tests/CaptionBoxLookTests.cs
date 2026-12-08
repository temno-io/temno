using System.Text.Json;
using System.Text.Json.Nodes;
using Temno.Core.Captions;
using Temno.Core.Models;
using Temno.Core.Session;
using Temno.Core.Transcription;
using Temno.Mcp;
using Temno.Media;
using Temno.Media.Playback;
using Temno.Media.Text;
using Xunit;

namespace Temno.Core.Tests;

/// <summary>
/// Caption box looks: shadow blur, vector outline width, box material/roundness/padding, sliding
/// Highlight Block and active-word text colour, plus the additive project fields behind them.
/// </summary>
public sealed class CaptionBoxLookTests
{
    private static readonly TextStyle.RGBA White = new() { R = 1, G = 1, B = 1, A = 1 };
    private static readonly TextStyle.RGBA Red = new() { R = 1, G = 0, B = 0, A = 1 };
    private static readonly TextStyle.RGBA Yellow = new() { R = 1, G = 0.85, B = 0, A = 1 };
    private static readonly TextStyle.RGBA Purple = new() { R = 0.2667, G = 0.2824, B = 0.651, A = 1 };

    private const int W = 900;
    private const int H = 160;
    private const string Line = "this most unbelievable,";

    private static TextStyle Style(Action<TextStyle>? tweak = null)
    {
        var s = new TextStyle
        {
            FontName = "Segoe UI",
            FontSize = 48.0 * 1080.0 / H,
            IsBold = true,
            Color = White,
            Shadow = new TextStyle.ShadowStyle { Enabled = false },
        };
        tweak?.Invoke(s);
        return s;
    }

    private static List<TextWordRun> Runs(string text, int highlighted, TextStyle.RGBA? block, TextStyle.RGBA? activeColor = null)
        => TextAnimator.WordSpans(text)
            .Select((s, i) => new TextWordRun(s.Start, s.Length, 1, 1, 0,
                i == highlighted ? activeColor ?? White : White,
                i == highlighted ? block : null))
            .ToList();

    private static TextRasterization Raster(TextStyle style, IReadOnlyList<TextWordRun>? runs = null, TextHighlightOptions? hl = null, string text = Line)
        => new CpuTextRasterizer().Rasterize(text, style, W, H, 0.5, 0.5, 0.95, 1, runs, hl);

    // ------------------------------------------------------------------ schema

    [Fact]
    public void NewStyleFieldsAreOmittedByDefaultAndRoundTrip()
    {
        var plain = JsonSerializer.SerializeToElement(new TextStyle(), JsonOptions.ForProject);
        Assert.False(plain.TryGetProperty("backgroundLook", out _));
        Assert.False(plain.TryGetProperty("outlineWidth", out _));
        Assert.False(plain.TryGetProperty("EffectiveOutlineWidth", out _));
        Assert.False(plain.TryGetProperty("effectiveOutlineWidth", out _));

        var style = new TextStyle
        {
            BackgroundLook = new BoxLook { Material = BoxLook.Glass, Roundness = 1, Padding = 0.2 },
            OutlineWidth = 0.08,
        };
        var json = JsonSerializer.Serialize(style, JsonOptions.ForProject);
        Assert.Contains("\"backgroundLook\"", json);
        Assert.Contains("\"outlineWidth\"", json);
        Assert.DoesNotContain("EffectiveOutlineWidth", json, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("EffectiveMaterial", json, StringComparison.OrdinalIgnoreCase);

        var back = JsonSerializer.Deserialize<TextStyle>(json, JsonOptions.ForProject)!;
        Assert.Equal(BoxLook.Glass, back.BackgroundLook!.Material);
        Assert.Equal(1, back.BackgroundLook.Roundness);
        Assert.Equal(0.2, back.BackgroundLook.Padding);
        Assert.Equal(0.08, back.OutlineWidth);
    }

    [Fact]
    public void NewAnimationFieldsAreOmittedByDefaultAndRoundTrip()
    {
        var plain = JsonSerializer.Serialize(new TextAnimation { Preset = "highlightBlock" }, JsonOptions.ForProject);
        Assert.DoesNotContain("highlightMotion", plain);
        Assert.DoesNotContain("highlightLook", plain);
        Assert.DoesNotContain("activeText", plain);

        var anim = new TextAnimation
        {
            Preset = "highlightBlock",
            HighlightMotion = TextAnimation.MotionSlide,
            HighlightLook = new BoxLook { Material = BoxLook.Underline },
            ActiveText = TextAnimation.ActiveTextCustom,
            ActiveTextColor = Red,
        };
        var back = JsonSerializer.Deserialize<TextAnimation>(
            JsonSerializer.Serialize(anim, JsonOptions.ForProject), JsonOptions.ForProject)!;
        Assert.True(back.SlidesHighlight);
        Assert.Equal(BoxLook.Underline, back.HighlightLook!.EffectiveMaterial);
        Assert.Equal(TextAnimation.ActiveTextCustom, back.ActiveText);
        Assert.Equal(1, back.ActiveTextColor!.R, 3);
    }

    [Fact]
    public void MacJsonWithoutTheNewKeysLoadsWithDefaults()
    {
        const string mac = """{"fontName":"Helvetica-Bold","fontSize":48,"background":{"enabled":true,"color":{"r":0,"g":0,"b":0,"a":0.6}}}""";
        var style = JsonSerializer.Deserialize<TextStyle>(mac, JsonOptions.ForProject)!;
        Assert.Null(style.BackgroundLook);
        Assert.Null(style.OutlineWidth);
        Assert.Equal(TextStyle.DefaultOutlineWidth, style.EffectiveOutlineWidth);
    }

    [Fact]
    public void UnknownMaterialRendersAsSolid()
    {
        Assert.Equal(BoxLook.Solid, BoxLook.NormalizeMaterial("holographic"));
        Assert.Equal(BoxLook.Glow, BoxLook.NormalizeMaterial("GLOW"));
        Assert.True(new BoxLook { Material = "solid" }.IsDefault);
        Assert.False(new BoxLook { Padding = 0.1 }.IsDefault);
    }

    [Fact]
    public void StylePatchStoresLooksAndClearsThemAtDefaults()
    {
        var style = new TextStyle();
        new TextStylePatch { BackgroundLook = new BoxLook { Material = BoxLook.Glow }, OutlineWidth = 0.1 }.ApplyTo(style);
        Assert.Equal(BoxLook.Glow, style.BackgroundLook!.Material);
        Assert.Equal(0.1, style.OutlineWidth);

        new TextStylePatch { BackgroundLook = new BoxLook(), OutlineWidth = TextStyle.DefaultOutlineWidth }.ApplyTo(style);
        Assert.Null(style.BackgroundLook);
        Assert.Null(style.OutlineWidth);
    }

    [Fact]
    public void UpdateTextMergesHighlightOptionsAndKeepsThemAcrossPresetEdits()
    {
        var session = ProjectSession.CreateNew(width: 1920, height: 1080);
        Assert.True(TextClipCommands.AddTexts(session,
            [new TextClipSpec(null, 0, 60, "hello world", new TextStyle(), null, new TextAnimation { Preset = "highlightBlock" })],
            out var ids).Ok);

        Assert.True(TextClipCommands.UpdateText(session, ids, null, new TextPatch
        {
            SetAnimation = true,
            Animation = new TextAnimation
            {
                Preset = "highlightBlock",
                HighlightMotion = "slide",
                HighlightLook = new BoxLook { Material = BoxLook.Glass, Roundness = 1 },
                ActiveText = "auto",
            },
        }, out _, out _).Ok);

        // An edit that only names the preset (the Inspector's per-word frames edit) keeps them.
        Assert.True(TextClipCommands.UpdateText(session, ids, null, new TextPatch
        {
            SetAnimation = true,
            Animation = new TextAnimation { Preset = "highlightBlock", PerWordFrames = 9 },
        }, out _, out _).Ok);

        var anim = ReadAnim(session, ids[0]);
        Assert.Equal("slide", anim.HighlightMotion);
        Assert.Equal(BoxLook.Glass, anim.HighlightLook!.Material);
        Assert.Equal("auto", anim.ActiveText);
        Assert.Equal(9, anim.PerWordFrames);

        // Explicit defaults clear the stored values so the file matches Mac's again.
        Assert.True(TextClipCommands.UpdateText(session, ids, null, new TextPatch
        {
            SetAnimation = true,
            Animation = new TextAnimation
            {
                Preset = "highlightBlock",
                HighlightMotion = "fade",
                HighlightLook = new BoxLook(),
                ActiveText = "base",
            },
        }, out _, out _).Ok);
        anim = ReadAnim(session, ids[0]);
        Assert.Null(anim.HighlightMotion);
        Assert.Null(anim.HighlightLook);
        Assert.Null(anim.ActiveText);
    }

    private static TextAnimation ReadAnim(ProjectSession session, string clipId)
    {
        var clip = session.ActiveTimeline.Tracks.SelectMany(t => t.Clips).First(c => c.Id == clipId);
        return clip.TextAnimation!.Value.Deserialize<TextAnimation>(JsonOptions.ForProject)!;
    }

    // ------------------------------------------------------------------ animator

    private static List<WordTiming> Timings() =>
    [
        new() { Text = "this", StartFrame = 0, EndFrame = 20 },
        new() { Text = "most", StartFrame = 20, EndFrame = 40 },
        new() { Text = "unbelievable,", StartFrame = 40, EndFrame = 70 },
    ];

    private static TextAnimation Slide() => new()
    {
        Preset = "highlightBlock",
        PerWordFrames = 8,
        Highlight = Red,
        HighlightMotion = TextAnimation.MotionSlide,
    };

    [Fact]
    public void SlideMotionTravelsBetweenWordsAndParksInGaps()
    {
        var spans = TextAnimator.WordSpans(Line);

        var travelling = TextAnimator.Evaluate(Slide(), Line, 44, 70, Timings(), White);
        Assert.NotNull(travelling.Pill);
        var pill = travelling.Pill!.Value;
        Assert.Equal(spans[1].Start, pill.FromStart);
        Assert.Equal(spans[2].Start, pill.ToStart);
        Assert.InRange(pill.Progress, 0.01, 0.99);
        // No per-word blocks in slide mode: the single pill replaces them.
        Assert.All(travelling.Words!, w => Assert.Null(w.Background));

        var arrived = TextAnimator.Evaluate(Slide(), Line, 60, 70, Timings(), White).Pill!.Value;
        Assert.Equal(1, arrived.Progress, 3);

        // Timing with a gap: the pill stays on the last spoken word instead of blinking off.
        List<WordTiming> gapped =
        [
            new() { Text = "this", StartFrame = 0, EndFrame = 10 },
            new() { Text = "most", StartFrame = 10, EndFrame = 20 },
            new() { Text = "unbelievable,", StartFrame = 40, EndFrame = 70 },
        ];
        var parked = TextAnimator.Evaluate(Slide(), Line, 30, 70, gapped, White).Pill!.Value;
        Assert.Equal(spans[1].Start, parked.ToStart);
        Assert.Equal(1, parked.Color.A, 3);
    }

    [Fact]
    public void SlideMotionFadesInOnTheFirstWordAndIsAbsentBeforeIt()
    {
        List<WordTiming> late =
        [
            new() { Text = "this", StartFrame = 10, EndFrame = 20 },
            new() { Text = "most", StartFrame = 20, EndFrame = 40 },
            new() { Text = "unbelievable,", StartFrame = 40, EndFrame = 70 },
        ];
        Assert.Null(TextAnimator.Evaluate(Slide(), Line, 5, 70, late, White).Pill);
        var entering = TextAnimator.Evaluate(Slide(), Line, 11, 70, late, White).Pill!.Value;
        Assert.InRange(entering.Color.A, 0.01, 0.99);
        Assert.Equal(entering.FromStart, entering.ToStart);
    }

    [Fact]
    public void ActiveTextAutoPicksTheLegibleColour()
    {
        var anim = new TextAnimation { Preset = "highlightBlock", ActiveText = TextAnimation.ActiveTextAuto };
        var onYellow = TextAnimator.ActiveTextColor(anim, Yellow, White);
        Assert.True(onYellow.R < 0.2, "yellow highlight needs dark text");
        var onPurple = TextAnimator.ActiveTextColor(anim, Purple, White);
        Assert.Equal(1, onPurple.R, 3);

        anim.HighlightLook = new BoxLook { Material = BoxLook.Underline };
        Assert.Equal(1, TextAnimator.ActiveTextColor(anim, Yellow, White).R, 3);

        var custom = new TextAnimation { ActiveText = TextAnimation.ActiveTextCustom, ActiveTextColor = Red };
        Assert.Equal(0, TextAnimator.ActiveTextColor(custom, Yellow, White).G, 3);
        Assert.Equal(1, TextAnimator.ActiveTextColor(new TextAnimation(), Yellow, White).B, 3);
    }

    [Fact]
    public void HighlightBlockTintsTheSpokenWordWithTheActiveColour()
    {
        var anim = new TextAnimation
        {
            Preset = "highlightBlock", PerWordFrames = 6, Highlight = Yellow, ActiveText = TextAnimation.ActiveTextAuto,
        };
        var state = TextAnimator.Evaluate(anim, Line, 30, 70, Timings(), White);
        var spans = TextAnimator.WordSpans(Line);
        var spoken = state.Words!.First(w => w.Start == spans[1].Start);
        var other = state.Words!.First(w => w.Start == spans[0].Start);
        Assert.True(spoken.Color.R < 0.2, "spoken word should be dark on yellow");
        Assert.Equal(1, other.Color.R, 3);
    }

    [Fact]
    public void ContrastingTextFollowsWcagLuminance()
    {
        Assert.True(TextAnimation.ContrastingText(White).R < 0.2);
        Assert.Equal(1, TextAnimation.ContrastingText(new TextStyle.RGBA { R = 0, G = 0, B = 0, A = 1 }).R, 3);
    }

    // ------------------------------------------------------------------ pixels (DirectWrite)

    private static (int MinX, int MinY, int MaxX, int MaxY, int Count) Bounds(TextRasterization r, Func<byte, byte, byte, byte, bool> pick)
    {
        int minX = r.Width, minY = r.Height, maxX = -1, maxY = -1, n = 0;
        for (var y = 0; y < r.Height; y++)
        for (var x = 0; x < r.Width; x++)
        {
            var i = (y * r.Width + x) * 4;
            if (!pick(r.Bgra[i], r.Bgra[i + 1], r.Bgra[i + 2], r.Bgra[i + 3])) continue;
            n++;
            if (x < minX) minX = x;
            if (x > maxX) maxX = x;
            if (y < minY) minY = y;
            if (y > maxY) maxY = y;
        }
        return (minX, minY, maxX, maxY, n);
    }

    private static bool IsRed(byte b, byte g, byte r, byte a) => a > 120 && r > 150 && g < 90 && b < 90;
    private static bool IsAnyRed(byte b, byte g, byte r, byte a) => a > 8 && r > 120 && g < 110 && b < 110;
    private static bool IsWhite(byte b, byte g, byte r, byte a) => a > 200 && b > 210 && g > 210 && r > 210;
    private static bool IsDarkSoft(byte b, byte g, byte r, byte a) => a is > 4 and < 180 && r < 60 && g < 60 && b < 60;
    private static bool IsDark(byte b, byte g, byte r, byte a) => a > 150 && r < 60 && g < 60 && b < 60;

    [Fact]
    public void ShadowBlurSoftensAndSpreadsTheShadow()
    {
        if (!OperatingSystem.IsWindows()) return;
        // Offsets and blur are in 1080p points; this 160 px canvas scales them by 160/1080.
        TextStyle WithBlur(double blur) => Style(s => s.Shadow = new TextStyle.ShadowStyle
        {
            Enabled = true, Color = new TextStyle.RGBA { R = 0, G = 0, B = 0, A = 1 }, OffsetY = -30, Blur = blur,
        });

        var hard = Raster(WithBlur(0));
        var soft = Raster(WithBlur(60));
        Assert.True(Bounds(soft, IsDarkSoft).Count > Bounds(hard, IsDarkSoft).Count * 3,
            "a blurred shadow has a wide soft falloff");
        Assert.True(Bounds(hard, IsDark).Count > Bounds(soft, IsDark).Count,
            "a hard shadow keeps solid dark edges");
        var hardBox = Bounds(hard, (b, g, r, a) => a > 4);
        var softBox = Bounds(soft, (b, g, r, a) => a > 4);
        Assert.True(softBox.MaxY > hardBox.MaxY + 3, "blur reaches further below the glyphs");
    }

    [Fact]
    public void OutlineWidthControlsTheStrokeThickness()
    {
        if (!OperatingSystem.IsWindows()) return;
        TextStyle WithOutline(double w) => Style(s =>
        {
            s.Border = new TextStyle.FillStyle { Enabled = true, Color = new TextStyle.RGBA { R = 0, G = 0, B = 0, A = 1 } };
            s.OutlineWidth = w;
        });

        var thin = Bounds(Raster(WithOutline(0.02)), IsDark).Count;
        var thick = Bounds(Raster(WithOutline(0.10)), IsDark).Count;
        Assert.True(thick > thin * 2, $"thicker outline paints more: thin={thin} thick={thick}");

        // Drawn behind the fill, so the letters keep their full white weight.
        var plainWhite = Bounds(Raster(Style()), IsWhite).Count;
        var outlinedWhite = Bounds(Raster(WithOutline(0.10)), IsWhite).Count;
        Assert.True(outlinedWhite > plainWhite * 0.9, $"outline must not eat the fill: {plainWhite} -> {outlinedWhite}");
    }

    [Fact]
    public void OutlineFadesOnAnActiveWordRecolouredToTheOutlineColour()
    {
        if (!OperatingSystem.IsWindows()) return;
        var dark = TextAnimation.DarkActiveText;
        TextRasterization Render(bool outline) => Raster(
            Style(s =>
            {
                s.Border = new TextStyle.FillStyle { Enabled = outline, Color = new TextStyle.RGBA { R = 0, G = 0, B = 0, A = 1 } };
                s.OutlineWidth = 0.10;
            }),
            Runs(Line, 1, Yellow, dark));

        bool IsYellow(byte b, byte g, byte r, byte a) => a > 200 && r > 200 && g > 170 && b < 80;
        var block = Bounds(Render(false), IsYellow);
        var without = CountIn(Render(false), block, IsDark);
        var with = CountIn(Render(true), block, IsDark);
        Assert.True(with < without * 1.15, $"a dark active word must not grow a black outline blob: {without} -> {with}");
    }

    private static int CountIn(TextRasterization r, (int MinX, int MinY, int MaxX, int MaxY, int Count) box, Func<byte, byte, byte, byte, bool> pick)
    {
        var n = 0;
        for (var y = box.MinY; y <= box.MaxY; y++)
        for (var x = box.MinX; x <= box.MaxX; x++)
        {
            var i = (y * r.Width + x) * 4;
            if (pick(r.Bgra[i], r.Bgra[i + 1], r.Bgra[i + 2], r.Bgra[i + 3])) n++;
        }
        return n;
    }

    [Fact]
    public void BackgroundMaterialsRenderDistinctly()
    {
        if (!OperatingSystem.IsWindows()) return;
        TextRasterization WithMaterial(string m) => Raster(Style(s =>
        {
            s.Background = new TextStyle.FillStyle { Enabled = true, Color = Red };
            s.BackgroundLook = new BoxLook { Material = m };
        }));

        var renders = BoxLook.Materials.ToDictionary(m => m, WithMaterial);
        foreach (var a in BoxLook.Materials)
        foreach (var b in BoxLook.Materials)
            if (string.CompareOrdinal(a, b) < 0)
                Assert.NotEqual(renders[a].Bgra, renders[b].Bgra);

        var solid = Bounds(renders[BoxLook.Solid], IsRed);
        var glow = Bounds(renders[BoxLook.Glow], IsAnyRed);
        Assert.True(glow.MinX < solid.MinX - 2 && glow.MaxY > solid.MaxY + 2, "glow spills past the box");

        var text = Bounds(Raster(Style()), IsWhite);
        var underline = Bounds(renders[BoxLook.Underline], IsRed);
        Assert.True(underline.MinY > text.MaxY - 2, "underline sits below the glyphs, not behind them");
        Assert.True(underline.MaxY - underline.MinY < 20, "underline is a bar, not a box");
    }

    [Fact]
    public void RoundnessAndPaddingShapeTheHighlightBlock()
    {
        if (!OperatingSystem.IsWindows()) return;
        TextRasterization Block(double roundness, double padding) => Raster(Style(), Runs(Line, 1, Red),
            new TextHighlightOptions(new BoxLook { Roundness = roundness, Padding = padding }, null));

        var square = Block(0, 0.14);
        var pill = Block(1, 0.14);
        var box = Bounds(square, IsRed);
        bool CornerRed(TextRasterization r)
        {
            var i = ((box.MinY + 1) * r.Width + box.MinX + 1) * 4;
            return IsRed(r.Bgra[i], r.Bgra[i + 1], r.Bgra[i + 2], r.Bgra[i + 3]);
        }
        Assert.True(CornerRed(square), "square corners are filled");
        Assert.False(CornerRed(pill), "pill corners are cut away");

        var tight = Bounds(Block(0, 0.04), IsRed);
        var roomy = Bounds(Block(0, 0.40), IsRed);
        Assert.True(roomy.MaxY - roomy.MinY > tight.MaxY - tight.MinY + 10, "padding grows the block");
    }

    [Fact]
    public void SlidingPillSitsBetweenTheTwoWordsMidway()
    {
        if (!OperatingSystem.IsWindows()) return;
        var spans = TextAnimator.WordSpans(Line);
        TextRasterization At(double progress) => Raster(Style(),
            Runs(Line, -1, null),
            new TextHighlightOptions(null, new TextHighlightPill(
                spans[1].Start, spans[1].Length, spans[2].Start, spans[2].Length, progress, Red)));

        var start = Bounds(At(0), IsRed);
        var mid = Bounds(At(0.5), IsRed);
        var end = Bounds(At(1), IsRed);
        Assert.True(start.MaxX < end.MaxX && start.MinX < end.MinX);
        Assert.InRange((mid.MinX + mid.MaxX) / 2.0, (start.MinX + start.MaxX) / 2.0 + 5, (end.MinX + end.MaxX) / 2.0 - 5);
        // The vertical band is the line's, so the pill never bobs while it travels.
        Assert.InRange(Math.Abs(mid.MinY - start.MinY), 0, 1);
        Assert.InRange(Math.Abs(mid.MaxY - end.MaxY), 0, 1);
    }

    [Fact]
    public void HighlightInsideBackground_NeverExtendsBeyondBackgroundSilhouette()
    {
        if (!OperatingSystem.IsWindows()) return;
        var bgStyle = Style(s =>
        {
            s.Background = new TextStyle.FillStyle { Enabled = true, Color = Red };
            s.BackgroundLook = new BoxLook { Material = BoxLook.Solid, Roundness = 1.0, Padding = 0.35 };
        });
        var bgOnly = Raster(bgStyle, text: "Live preview updates");
        var spans = TextAnimator.WordSpans("Live preview updates");

        // Oversized square Glow highlight on the first word: both sliding pill and per-word block
        // must stay strictly inside the pill background silhouette (zero overhang, zero outer glow bleed).
        var hlLook = new BoxLook { Material = BoxLook.Glow, Roundness = 0.0, Padding = 0.70 };
        var slide = Raster(bgStyle, Runs("Live preview updates", -1, null),
            new TextHighlightOptions(hlLook, new TextHighlightPill(spans[0].Start, spans[0].Length, spans[0].Start, spans[0].Length, 1.0, Yellow)),
            text: "Live preview updates");
        var block = Raster(bgStyle, Runs("Live preview updates", 0, Yellow),
            new TextHighlightOptions(hlLook, null),
            text: "Live preview updates");

        foreach (var (name, render) in new[] { ("slide", slide), ("block", block) })
        {
            var leaked = 0;
            var yellowInside = 0;
            for (var i = 0; i < render.Bgra.Length; i += 4)
            {
                var bgAlpha = bgOnly.Bgra[i + 3];
                var a = render.Bgra[i + 3];
                var r = render.Bgra[i + 2];
                var g = render.Bgra[i + 1];
                var b = render.Bgra[i];
                if (bgAlpha == 0 && a > 0)
                    leaked++;
                if (bgAlpha > 200 && a > 200 && r > 200 && g > 170 && b < 80)
                    yellowInside++;
            }
            Assert.True(yellowInside > 400, $"{name}: highlight should still render inside background (got {yellowInside} px)");
            Assert.Equal(0, leaked);
        }
    }

    // ---- Highlight Block geometry: one radius, no neighbour overlap, nested rim, ink inside ----

    private const string Phrase = "Live preview updates";
    private static readonly TextStyle.RGBA Clear = new() { R = 1, G = 1, B = 1, A = 0 };

    private static bool IsYellow(byte b, byte g, byte r, byte a) => a > 200 && r > 200 && g > 170 && b < 80;

    private static TextStyle PillBackground(double padding) => Style(s =>
    {
        s.Background = new TextStyle.FillStyle { Enabled = true, Color = Red };
        s.BackgroundLook = new BoxLook { Material = BoxLook.Solid, Roundness = 1.0, Padding = padding };
    });

    /// <summary>Only the highlight block is painted: every word's text is transparent.</summary>
    private static List<TextWordRun> BlockOnly(string text, int highlighted, TextStyle.RGBA block)
        => TextAnimator.WordSpans(text)
            .Select((s, i) => new TextWordRun(s.Start, s.Length, 1, 1, 0, Clear, i == highlighted ? block : null))
            .ToList();

    /// <summary>Only one word's text is painted, with no block.</summary>
    private static List<TextWordRun> WordOnly(string text, int word)
        => TextAnimator.WordSpans(text)
            .Select((s, i) => new TextWordRun(s.Start, s.Length, i == word ? 1 : 0, 1, 0, White, null))
            .ToList();

    /// <summary>Left and right ink column of each word in a plain render (letter gaps merged).</summary>
    private static List<(int Left, int Right)> WordColumns(TextRasterization plain)
    {
        var inked = new bool[plain.Width];
        for (var y = 0; y < plain.Height; y++)
        for (var x = 0; x < plain.Width; x++)
            if (plain.Bgra[(y * plain.Width + x) * 4 + 3] > 40) inked[x] = true;

        var words = new List<(int Left, int Right)>();
        for (var x = 0; x < plain.Width; x++)
        {
            if (!inked[x]) continue;
            if (words.Count > 0 && x - words[^1].Right <= 7)
                words[^1] = (words[^1].Left, x);
            else
                words.Add((x, x));
        }
        return words;
    }

    /// <summary>How far each row of a block sits in from the block's bounding box, left and right.</summary>
    private static List<(int Left, int Right)> RowInsets(TextRasterization r, (int MinX, int MinY, int MaxX, int MaxY, int Count) box)
    {
        var rows = new List<(int, int)>();
        for (var y = box.MinY; y <= box.MaxY; y++)
        {
            int first = -1, last = -1;
            for (var x = box.MinX; x <= box.MaxX; x++)
            {
                var i = (y * r.Width + x) * 4;
                if (!IsYellow(r.Bgra[i], r.Bgra[i + 1], r.Bgra[i + 2], r.Bgra[i + 3])) continue;
                if (first < 0) first = x;
                last = x;
            }
            if (first >= 0) rows.Add((first - box.MinX, box.MaxX - last));
        }
        return rows;
    }

    [Fact]
    public void HighlightBlockUsesOneRadiusOnAllFourCorners()
    {
        if (!OperatingSystem.IsWindows()) return;
        // The look the owner rejected: a 30% block with 60% padding inside a 75% pill background.
        // The first word used to curve with the pill on its left and stay square-ish on its right.
        var look = new BoxLook { Material = BoxLook.Solid, Roundness = 0.30, Padding = 0.60 };
        foreach (var style in new[] { PillBackground(0.75), Style() })
        for (var word = 0; word < 3; word++)
        {
            var render = Raster(style, BlockOnly(Phrase, word, Yellow), new TextHighlightOptions(look, null), Phrase);
            var box = Bounds(render, IsYellow);
            var rows = RowInsets(render, box);
            Assert.NotEmpty(rows);
            var worst = rows.Max(r => Math.Abs(r.Left - r.Right));
            Assert.True(worst <= 2, $"word {word}: left and right corners must match (worst row differs by {worst} px)");
            Assert.True(rows[0].Left >= 3, $"word {word}: corners are rounded");
        }
    }

    [Fact]
    public void HighlightBlockStopsHalfwayToTheNeighbouringWords()
    {
        if (!OperatingSystem.IsWindows()) return;
        var look = new BoxLook { Material = BoxLook.Solid, Roundness = 0.30, Padding = 0.60 };
        foreach (var style in new[] { Style(), PillBackground(0.75) })
        {
            var columns = WordColumns(Raster(Style(), text: Phrase));
            Assert.Equal(3, columns.Count);

            var first = Bounds(Raster(style, BlockOnly(Phrase, 0, Yellow), new TextHighlightOptions(look, null), Phrase), IsYellow);
            var gap01 = (columns[0].Right + columns[1].Left) / 2.0;
            Assert.True(first.MaxX <= gap01 + 1, $"first block ends at {first.MaxX}, past the midpoint {gap01} into 'preview'");
            Assert.True(first.MaxX > columns[0].Right + 2, "the block still clears its own word");

            var middle = Bounds(Raster(style, BlockOnly(Phrase, 1, Yellow), new TextHighlightOptions(look, null), Phrase), IsYellow);
            var gap12 = (columns[1].Right + columns[2].Left) / 2.0;
            Assert.True(middle.MinX >= gap01 - 1 && middle.MaxX <= gap12 + 1,
                $"middle block {middle.MinX}..{middle.MaxX} must stay between the midpoints {gap01}..{gap12}");
        }
    }

    [Fact]
    public void HighlightInsideBackgroundKeepsAUniformRim()
    {
        if (!OperatingSystem.IsWindows()) return;
        // Default paddings (16% background, 14% highlight) used to leave a 1 px rim, so the block
        // read as part of the background's edge. Rim is 8% of the 48 px font = 3.8 px.
        var render = Raster(PillBackground(0.16), BlockOnly(Phrase, 0, Yellow), new TextHighlightOptions(new BoxLook(), null), Phrase);
        var yellow = Bounds(render, IsYellow);
        var red = Bounds(render, IsRed);
        var top = yellow.MinY - red.MinY;
        var bottom = red.MaxY - yellow.MaxY;
        var left = yellow.MinX - red.MinX;
        Assert.InRange(top, 3, 6);
        Assert.InRange(bottom, 3, 6);
        Assert.True(Math.Abs(left - top) <= 2, $"line-end rim {left} px should match the vertical rim {top} px");
    }

    [Fact]
    public void LineEndHighlightNestsConcentricallyInAPillBackground()
    {
        if (!OperatingSystem.IsWindows()) return;
        var look = new BoxLook { Material = BoxLook.Solid, Roundness = 0.30, Padding = 0.60 };
        var render = Raster(PillBackground(0.75), BlockOnly(Phrase, 0, Yellow), new TextHighlightOptions(look, null), Phrase);
        var yellow = Bounds(render, IsYellow);
        var red = Bounds(render, IsRed);
        var verticalRim = yellow.MinY - red.MinY;

        // Walk out at 45 degrees from the centre of the background's left cap: the red ring between
        // the yellow end and the transparent canvas is as thick as the rim above the block.
        var radius = (red.MaxY - red.MinY) / 2.0;
        var cx = red.MinX + radius;
        var cy = (red.MinY + red.MaxY) / 2.0;
        int? yellowEnd = null, redEnd = null;
        for (var d = 0.0; d <= radius + 4; d += 0.5)
        {
            var x = (int)Math.Round(cx - d * Math.Sqrt(0.5));
            var y = (int)Math.Round(cy - d * Math.Sqrt(0.5));
            var i = (y * render.Width + x) * 4;
            if (IsYellow(render.Bgra[i], render.Bgra[i + 1], render.Bgra[i + 2], render.Bgra[i + 3])) yellowEnd = (int)d;
            else if (IsRed(render.Bgra[i], render.Bgra[i + 1], render.Bgra[i + 2], render.Bgra[i + 3])) redEnd = (int)d;
        }
        Assert.NotNull(yellowEnd);
        Assert.NotNull(redEnd);
        var diagonalRim = redEnd!.Value - yellowEnd!.Value;
        Assert.True(Math.Abs(diagonalRim - verticalRim) <= 3,
            $"the curve keeps the rim: {diagonalRim} px at 45 degrees vs {verticalRim} px above");
    }

    [Fact]
    public void GlowInsideBackgroundFadesBeforeTheBackgroundEdge()
    {
        if (!OperatingSystem.IsWindows()) return;
        var look = new BoxLook { Material = BoxLook.Glow, Roundness = 0.30, Padding = 0.60 };
        var render = Raster(PillBackground(0.75), BlockOnly(Phrase, 1, Yellow), new TextHighlightOptions(look, null), Phrase);
        var yellow = Bounds(render, IsYellow);
        var red = Bounds(render, IsAnyRed);
        var x = (yellow.MinX + yellow.MaxX) / 2;
        foreach (var y in new[] { red.MinY + 1, red.MaxY - 1 })
        {
            var i = (y * render.Width + x) * 4;
            Assert.True(render.Bgra[i + 1] < 40,
                $"glow reached the background edge at row {y}: green {render.Bgra[i + 1]} on the red edge");
        }
    }

    [Fact]
    public void RoundHighlightKeepsTheWordsInkInside()
    {
        if (!OperatingSystem.IsWindows()) return;
        // A tight 100% pill used to shave the top-left corner of the capital L.
        var look = new BoxLook { Material = BoxLook.Solid, Roundness = 1.0, Padding = 0.04 };
        var block = Raster(Style(), BlockOnly(Phrase, 0, Yellow), new TextHighlightOptions(look, null), Phrase);
        var ink = Raster(Style(), WordOnly(Phrase, 0), text: Phrase);
        var outside = 0;
        for (var i = 0; i < ink.Bgra.Length; i += 4)
            if (ink.Bgra[i + 3] > 160 && block.Bgra[i + 3] < 200)
                outside++;
        Assert.True(outside <= 3, $"{outside} ink pixels of 'Live' fall outside its highlight");
    }

    [Fact]
    public void SlidePillAtRestMatchesThePerWordBlock()
    {
        if (!OperatingSystem.IsWindows()) return;
        var look = new BoxLook { Material = BoxLook.Solid, Roundness = 0.30, Padding = 0.60 };
        var spans = TextAnimator.WordSpans(Phrase);
        foreach (var word in new[] { 0, 1, 2 })
        {
            var block = Bounds(Raster(PillBackground(0.75), BlockOnly(Phrase, word, Yellow),
                new TextHighlightOptions(look, null), Phrase), IsYellow);
            var pill = Bounds(Raster(PillBackground(0.75), BlockOnly(Phrase, -1, Yellow),
                new TextHighlightOptions(look, new TextHighlightPill(
                    spans[word].Start, spans[word].Length, spans[word].Start, spans[word].Length, 1, Yellow)), Phrase), IsYellow);
            Assert.Equal((block.MinX, block.MinY, block.MaxX, block.MaxY), (pill.MinX, pill.MinY, pill.MaxX, pill.MaxY));
        }
    }

    [Fact]
    public void SlideMotionHandsTheActiveColourToThePillInsteadOfFadingWords()
    {
        var anim = Slide();
        anim.Highlight = Yellow;
        anim.ActiveText = TextAnimation.ActiveTextAuto;
        var travelling = TextAnimator.Evaluate(anim, Line, 44, 70, Timings(), White);
        Assert.All(travelling.Words!, w => Assert.Equal(1, w.Color.R, 3));
        var pill = travelling.Pill!.Value;
        Assert.NotNull(pill.ActiveText);
        Assert.True(pill.ActiveText!.R < 0.2, "auto text on yellow is dark");

        // Caption-colour text and the underline material have nothing to wipe.
        var plain = Slide();
        Assert.Null(TextAnimator.Evaluate(plain, Line, 44, 70, Timings(), White).Pill!.Value.ActiveText);
        anim.HighlightLook = new BoxLook { Material = BoxLook.Underline };
        Assert.Null(TextAnimator.Evaluate(anim, Line, 44, 70, Timings(), White).Pill!.Value.ActiveText);
    }

    [Fact]
    public void SlidingPillWipesTheActiveColourAcrossLettersWithoutGreyWords()
    {
        if (!OperatingSystem.IsWindows()) return;
        var spans = TextAnimator.WordSpans(Phrase);
        var dark = TextAnimation.DarkActiveText;
        bool IsGrey(byte b, byte g, byte r, byte a) => a > 200 && r is > 70 and < 190 && Math.Abs(r - g) < 14 && Math.Abs(g - b) < 14;
        bool IsDarkInk(byte b, byte g, byte r, byte a) => a > 200 && r < 60 && g < 60 && b < 60;

        // Midway from "Live" to "preview": the pill covers part of both words.
        var wiped = Raster(Style(), Runs(Phrase, -1, null), new TextHighlightOptions(null, new TextHighlightPill(
            spans[0].Start, spans[0].Length, spans[1].Start, spans[1].Length, 0.5, Yellow, dark)), Phrase);
        var pill = Bounds(wiped, IsYellow);
        Assert.True(CountIn(wiped, pill, IsDarkInk) > 200, "letters inside the pill take the active colour");
        Assert.True(Bounds(wiped, IsWhite).MaxX > pill.MaxX + 20, "letters past the pill keep the caption colour");
        Assert.True(Bounds(wiped, IsGrey).Count < 40, $"no letter fades through grey ({Bounds(wiped, IsGrey).Count} px)");

        // The old per-word fade at the same moment painted both words grey.
        var grey = new TextStyle.RGBA { R = 0.5, G = 0.5, B = 0.52, A = 1 };
        var faded = Raster(Style(), TextAnimator.WordSpans(Phrase)
                .Select((w, i) => new TextWordRun(w.Start, w.Length, 1, 1, 0, i < 2 ? grey : White, null)).ToList(),
            new TextHighlightOptions(null, new TextHighlightPill(
                spans[0].Start, spans[0].Length, spans[1].Start, spans[1].Length, 0.5, Yellow)), Phrase);
        Assert.True(Bounds(faded, IsGrey).Count > 400, "control: a faded word is grey");
    }

    [Fact]
    public void HighlightUnderline_IsNotClippedByTightBackground()
    {
        if (!OperatingSystem.IsWindows()) return;
        var bgStyle = Style(s =>
        {
            s.Background = new TextStyle.FillStyle { Enabled = true, Color = Red };
            s.BackgroundLook = new BoxLook { Material = BoxLook.Solid, Roundness = 0.2, Padding = 0.0 };
        });
        var render = Raster(bgStyle, Runs(Line, 1, Yellow),
            new TextHighlightOptions(new BoxLook { Material = BoxLook.Underline }, null));
        bool IsYellow(byte b, byte g, byte r, byte a) => a > 180 && r > 200 && g > 170 && b < 80;
        Assert.True(Bounds(render, IsYellow).Count > 100, "underline highlight must still render below a 0% background");
    }

    [Fact]
    public async Task RendererCacheKeysOnTheNewLookFields()
    {
        if (!OperatingSystem.IsWindows()) return;
        Clip MakeClip(BoxLook? look, double? outline) => new()
        {
            Id = "t", MediaRef = "", MediaType = ClipType.text, SourceClipType = ClipType.text,
            StartFrame = 0, DurationFrames = 30, Opacity = 1, TextContent = Line,
            Transform = new Transform { CenterX = 0.5, CenterY = 0.5, Width = 0.95, Height = 1 },
            TextStyle = JsonSerializer.SerializeToElement(Style(s =>
            {
                s.Background = new TextStyle.FillStyle { Enabled = true, Color = Red };
                s.BackgroundLook = look;
                s.Border = new TextStyle.FillStyle { Enabled = outline is not null, Color = new TextStyle.RGBA { A = 1 } };
                s.OutlineWidth = outline;
            }), JsonOptions.ForProject),
        };
        using var renderer = new TimelineFrameRenderer(new NeverFrameSource());
        async Task<byte[]> Render(Clip clip)
        {
            var timeline = new Timeline
            {
                Fps = 30, Width = W, Height = H,
                Tracks = [new Track { Type = ClipType.video, Clips = [clip] }],
            };
            using var frame = await renderer.RenderAsync(timeline, 5, W, H);
            return frame!.Data.ToArray();
        }

        var solid = await Render(MakeClip(null, null));
        var glow = await Render(MakeClip(new BoxLook { Material = BoxLook.Glow }, null));
        var outlined = await Render(MakeClip(null, 0.12));
        Assert.NotEqual(solid, glow);
        Assert.NotEqual(solid, outlined);
    }

    [Fact]
    public void ApplyTextPatchInPlace_InsideLiveEdit_UpdatesImmediatelyAndCommitsAsOneUndo()
    {
        var session = ProjectSession.CreateNew(fps: 30);
        var add = TextClipCommands.AddTexts(session,
        [
            new TextClipSpec(
                TrackIndex: 0, StartFrame: 0, EndFrame: 60, Content: "hello world",
                Style: new TextStyle { Background = new TextStyle.FillStyle { Enabled = true, Color = Red } },
                Transform: null, Animation: null),
        ], out var ids);
        Assert.True(add.Ok);
        var clipId = Assert.Single(ids);
        // Baseline undo step is AddTexts; clear by starting from a fresh live edit.
        var undoDepthBefore = 0;
        var live = new ClipLiveEdit();
        live.Begin(session);

        foreach (var (roundness, padding) in new[] { (0.25, 0.20), (0.60, 0.30), (0.90, 0.45) })
        {
            live.Mutate(() =>
            {
                var r = TextClipCommands.ApplyTextPatchInPlace(session, [clipId], new TextPatch
                {
                    Style = new TextStylePatch
                    {
                        BackgroundLook = new BoxLook { Roundness = roundness, Padding = padding },
                    },
                });
                Assert.True(r.Ok, r.Error);
            });

            var liveClip = session.ActiveTimeline.Tracks[0].Clips.Single(c => c.Id == clipId);
            var liveStyle = JsonSerializer.Deserialize<TextStyle>(liveClip.TextStyle!.Value.GetRawText(), JsonOptions.ForProject)!;
            Assert.Equal(roundness, liveStyle.BackgroundLook?.Roundness);
            Assert.Equal(padding, liveStyle.BackgroundLook?.Padding);
        }

        live.End(keep: true);
        Assert.True(session.CanUndo());
        session.Undo();
        undoDepthBefore++;
        Assert.Equal(1, undoDepthBefore);

        // One undo restores pre-gesture state (default BackgroundLook == null), while keeping the clip.
        var afterUndo = session.ActiveTimeline.Tracks[0].Clips.Single(c => c.Id == clipId);
        var undoneStyle = JsonSerializer.Deserialize<TextStyle>(afterUndo.TextStyle!.Value.GetRawText(), JsonOptions.ForProject)!;
        Assert.Null(undoneStyle.BackgroundLook);
    }

    [Fact]
    public void ApplyTextPatchInPlace_InsideLiveEdit_CancelRollsBackCleanly()
    {
        var session = ProjectSession.CreateNew(fps: 30);
        session.ActiveTimeline.Tracks[0].Clips.Add(new Clip
        {
            Id = "cap1", MediaRef = "", MediaType = ClipType.text, SourceClipType = ClipType.text,
            StartFrame = 0, DurationFrames = 60, TextContent = "live",
            TextStyle = JsonSerializer.SerializeToElement(new TextStyle
            {
                Border = new TextStyle.FillStyle { Enabled = true, Color = new TextStyle.RGBA { A = 1 } },
            }, JsonOptions.ForProject),
        });
        Assert.False(session.CanUndo());

        var live = new ClipLiveEdit();
        live.Begin(session);
        live.Mutate(() =>
        {
            var r = TextClipCommands.ApplyTextPatchInPlace(session, ["cap1"], new TextPatch
            {
                Style = new TextStylePatch { OutlineWidth = 0.14 },
            });
            Assert.True(r.Ok, r.Error);
        });

        var mutated = JsonSerializer.Deserialize<TextStyle>(
            session.ActiveTimeline.Tracks[0].Clips[0].TextStyle!.Value.GetRawText(), JsonOptions.ForProject)!;
        Assert.Equal(0.14, mutated.OutlineWidth);

        live.End(keep: false);
        Assert.False(session.CanUndo());
        var reverted = JsonSerializer.Deserialize<TextStyle>(
            session.ActiveTimeline.Tracks[0].Clips[0].TextStyle!.Value.GetRawText(), JsonOptions.ForProject)!;
        Assert.Null(reverted.OutlineWidth);
    }

    [Fact]
    public void ApplyTextPatchInPlace_LiveContentRestore_PreservesWordTimings()
    {
        var session = ProjectSession.CreateNew(fps: 30);
        session.ActiveTimeline.Tracks[0].Clips.Add(new Clip
        {
            Id = "cap1", MediaRef = "", MediaType = ClipType.text, SourceClipType = ClipType.text,
            StartFrame = 0, DurationFrames = 60, TextContent = "hello world",
            WordTimings =
            [
                new WordTiming { Text = "hello", StartFrame = 0, EndFrame = 25 },
                new WordTiming { Text = "world", StartFrame = 30, EndFrame = 55 },
            ],
        });

        var live = new ClipLiveEdit();
        live.Begin(session);
        var baselines = TextClipCommands.CaptureContentTimings(session, ["cap1"]);

        // Type an extra char (clears timings while modified), then backspace back to original text.
        live.Mutate(() =>
        {
            Assert.True(TextClipCommands.ApplyTextPatchInPlace(session, ["cap1"],
                new TextPatch { HasContent = true, Content = "hello world!" }).Ok);
            TextClipCommands.RestoreUnchangedWordTimings(session, baselines);
        });
        Assert.Null(session.ActiveTimeline.Tracks[0].Clips[0].WordTimings);

        live.Mutate(() =>
        {
            Assert.True(TextClipCommands.ApplyTextPatchInPlace(session, ["cap1"],
                new TextPatch { HasContent = true, Content = "hello world" }).Ok);
            TextClipCommands.RestoreUnchangedWordTimings(session, baselines);
        });
        live.End(keep: true);

        var timings = session.ActiveTimeline.Tracks[0].Clips[0].WordTimings;
        Assert.NotNull(timings);
        Assert.Equal(2, timings!.Count);
        Assert.Equal((0, 25), (timings[0].StartFrame, timings[0].EndFrame));
        Assert.Equal((30, 55), (timings[1].StartFrame, timings[1].EndFrame));
    }

    private sealed class NeverFrameSource : IFrameSource
    {
        public Task<VideoFrame> GetFrameAsync(string path, double sourceSeconds, CancellationToken cancellationToken = default)
            => throw new FileNotFoundException(path);
    }
}

/// <summary>
/// MCP tool coverage for caption box looks, vector outline width, shadow blur/color/offset, and
/// Highlight Block options across add_texts, update_text, add_captions, save_text_style and apply_style.
/// </summary>
[Collection("EnvRegistry")]
public sealed class CaptionBoxLookMcpTests : IDisposable
{
    private readonly string _dir;

    public CaptionBoxLookMcpTests()
    {
        _dir = Path.Combine(Path.GetTempPath(), "temno-boxlook-mcp-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_dir);
        TranscriptDiskCache.SetRootForTests(Path.Combine(_dir, "cache"));
        ProjectHub.ActiveSession = null;
        ToolExecutor.TranscriptionProviderOverride = null;
    }

    public void Dispose()
    {
        ToolExecutor.TranscriptionProviderOverride = null;
        ProjectHub.ActiveSession = null;
        TranscriptDiskCache.SetRootForTests(null);
        try { Directory.Delete(_dir, recursive: true); } catch { /* best effort */ }
    }

    private static JsonObject Ok(string tool, JsonObject args)
    {
        var r = ToolExecutor.Execute(tool, args);
        Assert.False(r.IsError, $"{tool} failed: {r.Content[0].Text}");
        return JsonNode.Parse(r.Content[0].Text ?? "{}")!.AsObject();
    }

    private static string Fail(string tool, JsonObject args)
    {
        var r = ToolExecutor.Execute(tool, args);
        Assert.True(r.IsError, $"{tool} unexpectedly succeeded: {r.Content[0].Text}");
        return r.Content[0].Text ?? "";
    }

    [Fact]
    public void AddTexts_ExposesBoxLookShadowOutlineAndHighlightOptions()
    {
        var session = ProjectSession.CreateNew(fps: 30, width: 1920, height: 1080);
        ProjectHub.ActiveSession = session;

        Ok("add_texts", new JsonObject
        {
            ["entries"] = new JsonArray(new JsonObject
            {
                ["startFrame"] = 0,
                ["endFrame"] = 90,
                ["content"] = "Live preview updates",
                ["fontSize"] = 64,
                ["borderColor"] = "#101010FF",
                ["outlineWidth"] = 0.08,
                ["backgroundColor"] = "#E02848CC",
                ["backgroundLook"] = new JsonObject
                {
                    ["material"] = "glass",
                    ["roundness"] = 1.0,
                    ["padding"] = 0.35,
                },
                ["shadowColor"] = "#000000AA",
                ["shadowBlur"] = 14,
                ["shadowOffsetX"] = 3,
                ["shadowOffsetY"] = -4,
                ["animation"] = "highlightBlock",
                ["perWordFrames"] = 9,
                ["highlightColor"] = "#FFD900FF",
                ["highlightMotion"] = "slide",
                ["highlightLook"] = new JsonObject
                {
                    ["material"] = "glow",
                    ["roundness"] = 1.0,
                    ["padding"] = 0.25,
                },
                ["activeText"] = "auto",
            }),
        });

        var clip = session.ActiveTimeline.Tracks[0].Clips.Single();
        var style = clip.TextStyle!.Value.Deserialize<TextStyle>(JsonOptions.ForProject)!;
        Assert.True(style.Border.Enabled);
        Assert.Equal(0.08, style.OutlineWidth);
        Assert.True(style.Background.Enabled);
        Assert.Equal(BoxLook.Glass, style.BackgroundLook!.Material);
        Assert.Equal(1.0, style.BackgroundLook.Roundness);
        Assert.Equal(0.35, style.BackgroundLook.Padding);
        Assert.True(style.Shadow.Enabled);
        Assert.Equal(14, style.Shadow.Blur);
        Assert.Equal(3, style.Shadow.OffsetX);
        Assert.Equal(-4, style.Shadow.OffsetY);
        Assert.InRange(style.Shadow.Color.A, 0.65, 0.68);

        var anim = clip.TextAnimation!.Value.Deserialize<TextAnimation>(JsonOptions.ForProject)!;
        Assert.Equal("highlightBlock", anim.Preset);
        Assert.Equal(9, anim.PerWordFrames);
        Assert.Equal(TextAnimation.MotionSlide, anim.HighlightMotion);
        Assert.Equal(BoxLook.Glow, anim.HighlightLook!.Material);
        Assert.Equal(1.0, anim.HighlightLook.Roundness);
        Assert.Equal(0.25, anim.HighlightLook.Padding);
        Assert.Equal(TextAnimation.ActiveTextAuto, anim.ActiveText);
    }

    [Fact]
    public void UpdateText_MergesPartialHighlightOptionsWithoutPreset_AndResetsDefaults()
    {
        var session = ProjectSession.CreateNew(fps: 30, width: 1920, height: 1080);
        ProjectHub.ActiveSession = session;

        Ok("add_texts", new JsonObject
        {
            ["entries"] = new JsonArray(new JsonObject
            {
                ["startFrame"] = 0,
                ["endFrame"] = 90,
                ["content"] = "One two three",
                ["borderColor"] = "#000000",
                ["outlineWidth"] = 0.10,
                ["backgroundColor"] = "#112233",
                ["backgroundLook"] = new JsonObject { ["material"] = "glow", ["roundness"] = 0.8 },
                ["animation"] = "highlightBlock",
                ["perWordFrames"] = 10,
                ["highlightMotion"] = "slide",
                ["activeText"] = "auto",
            }),
        });
        var clip = session.ActiveTimeline.Tracks[0].Clips.Single();

        // Partial update without repeating "animation": keeps preset and perWordFrames,
        // implies activeText="custom" when activeTextColor is supplied, toggles border/shadow off.
        Ok("update_text", new JsonObject
        {
            ["clipIds"] = new JsonArray(clip.Id),
            ["borderEnabled"] = false,
            ["shadowEnabled"] = false,
            ["highlightLook"] = new JsonObject { ["material"] = "underline", ["roundness"] = 0.5 },
            ["activeTextColor"] = "#123456",
        });

        var style = clip.TextStyle!.Value.Deserialize<TextStyle>(JsonOptions.ForProject)!;
        Assert.False(style.Border.Enabled);
        Assert.False(style.Shadow.Enabled);
        var anim = clip.TextAnimation!.Value.Deserialize<TextAnimation>(JsonOptions.ForProject)!;
        Assert.Equal("highlightBlock", anim.Preset);
        Assert.Equal(10, anim.PerWordFrames);
        Assert.Equal(TextAnimation.MotionSlide, anim.HighlightMotion);
        Assert.Equal(BoxLook.Underline, anim.HighlightLook!.Material);
        Assert.Equal(TextAnimation.ActiveTextCustom, anim.ActiveText);
        Assert.InRange(anim.ActiveTextColor!.B, 0.33, 0.35);

        // Batch entries mode resetting back to Mac-compatible defaults omits the Windows keys.
        Ok("update_text", new JsonObject
        {
            ["entries"] = new JsonArray(new JsonObject
            {
                ["clipId"] = clip.Id,
                ["outlineWidth"] = TextStyle.DefaultOutlineWidth,
                ["backgroundLook"] = new JsonObject(),
                ["highlightMotion"] = "fade",
                ["highlightLook"] = new JsonObject(),
                ["activeText"] = "base",
            }),
        });

        var resetStyle = clip.TextStyle!.Value;
        Assert.False(resetStyle.TryGetProperty("backgroundLook", out _));
        Assert.False(resetStyle.TryGetProperty("outlineWidth", out _));
        var resetAnim = clip.TextAnimation!.Value;
        Assert.Equal("highlightBlock", resetAnim.GetProperty("preset").GetString());
        Assert.Equal(10, resetAnim.GetProperty("perWordFrames").GetInt32());
        Assert.False(resetAnim.TryGetProperty("highlightMotion", out _));
        Assert.False(resetAnim.TryGetProperty("highlightLook", out _));
        Assert.False(resetAnim.TryGetProperty("activeText", out _));
    }

    [Fact]
    public void SaveTextStyle_And_ApplyStyle_RoundTripBoxLookOutlineAndShadowColor()
    {
        var session = ProjectSession.CreateNew(fps: 30, width: 1920, height: 1080);
        ProjectHub.ActiveSession = session;
        var presetName = "TestBoxLook-" + Guid.NewGuid().ToString("N")[..8];

        Ok("add_texts", new JsonObject
        {
            ["entries"] = new JsonArray(new JsonObject
            {
                ["startFrame"] = 0,
                ["endFrame"] = 60,
                ["content"] = "Target title",
            }),
        });
        var clip = session.ActiveTimeline.Tracks[0].Clips.Single();

        try
        {
            Ok("save_text_style", new JsonObject
            {
                ["name"] = presetName,
                ["fontSize"] = 58,
                ["borderColor"] = "#050505",
                ["outlineWidth"] = 0.09,
                ["backgroundColor"] = "#204080DD",
                ["backgroundLook"] = new JsonObject
                {
                    ["material"] = "gradient",
                    ["roundness"] = 0.75,
                    ["padding"] = 0.30,
                },
                ["shadowColor"] = "#102030CC",
                ["shadowBlur"] = 12,
                ["shadowOffsetX"] = 2,
                ["shadowOffsetY"] = -3,
            });

            Ok("apply_style", new JsonObject
            {
                ["styleId"] = presetName,
                ["clipIds"] = new JsonArray(clip.Id),
            });

            var applied = clip.TextStyle!.Value.Deserialize<TextStyle>(JsonOptions.ForProject)!;
            Assert.Equal(58, applied.FontSize);
            Assert.True(applied.Border.Enabled);
            Assert.Equal(0.09, applied.OutlineWidth);
            Assert.True(applied.Background.Enabled);
            Assert.Equal(BoxLook.Gradient, applied.BackgroundLook!.Material);
            Assert.Equal(0.75, applied.BackgroundLook.Roundness);
            Assert.Equal(0.30, applied.BackgroundLook.Padding);
            Assert.True(applied.Shadow.Enabled);
            Assert.Equal(12, applied.Shadow.Blur);
            Assert.InRange(applied.Shadow.Color.B, 0.18, 0.20);
        }
        finally
        {
            ToolExecutor.Execute("remove_text_style", new JsonObject { ["styleId"] = presetName });
        }
    }

    [Fact]
    public void AddCaptions_AppliesBoxLookAndHighlightOptions()
    {
        var session = ProjectSession.CreateNew(fps: 30, width: 1920, height: 1080);
        var mediaPath = Path.Combine(_dir, "speech.mp4");
        File.WriteAllText(mediaPath, "audio");
        session.Manifest.Entries.Add(new MediaManifestEntry
        {
            Id = "M1", Name = "speech", Type = ClipType.video, HasAudio = true,
            Source = MediaSource.External(mediaPath), Duration = 5,
        });
        session.ActiveTimeline.Tracks[0].Clips.Add(new Clip
        {
            Id = "src", MediaRef = "M1", MediaType = ClipType.video, StartFrame = 0, DurationFrames = 120,
        });
        ProjectHub.ActiveSession = session;
        ToolExecutor.TranscriptionProviderOverride = new FakeTranscriptionProvider(
            FakeTranscriptionProvider.MakeTranscript(["captions", "look", "sharp", "now"]));

        Ok("add_captions", new JsonObject
        {
            ["backgroundColor"] = "#00000099",
            ["backgroundLook"] = new JsonObject { ["material"] = "glass", ["roundness"] = 1.0, ["padding"] = 0.2 },
            ["borderColor"] = "#000000",
            ["outlineWidth"] = 0.06,
            ["shadowBlur"] = 8,
            ["animation"] = "highlightBlock",
            ["perWordFrames"] = 7,
            ["highlightColor"] = "#FFD900",
            ["highlightMotion"] = "slide",
            ["highlightLook"] = new JsonObject { ["material"] = "glow", ["roundness"] = 1.0 },
            ["activeText"] = "auto",
        });

        var cap = session.ActiveTimeline.Tracks[0].Clips.First(c => c.MediaType == ClipType.text);
        var style = cap.TextStyle!.Value.Deserialize<TextStyle>(JsonOptions.ForProject)!;
        Assert.Equal(BoxLook.Glass, style.BackgroundLook!.Material);
        Assert.Equal(0.06, style.OutlineWidth);
        Assert.Equal(8, style.Shadow.Blur);

        var anim = cap.TextAnimation!.Value.Deserialize<TextAnimation>(JsonOptions.ForProject)!;
        Assert.Equal("highlightBlock", anim.Preset);
        Assert.Equal(7, anim.PerWordFrames);
        Assert.Equal(TextAnimation.MotionSlide, anim.HighlightMotion);
        Assert.Equal(BoxLook.Glow, anim.HighlightLook!.Material);
        Assert.Equal(TextAnimation.ActiveTextAuto, anim.ActiveText);
    }

    [Fact]
    public void McpCaptionLookValidation_RejectsBadNestedKeysAndOutOfRangeValues()
    {
        var session = ProjectSession.CreateNew(fps: 30, width: 1920, height: 1080);
        ProjectHub.ActiveSession = session;
        Ok("add_texts", new JsonObject
        {
            ["entries"] = new JsonArray(new JsonObject { ["startFrame"] = 0, ["endFrame"] = 30, ["content"] = "Hi" }),
        });
        var id = session.ActiveTimeline.Tracks[0].Clips.Single().Id;

        Assert.Contains("unknown argument", Fail("update_text", new JsonObject
        {
            ["clipIds"] = new JsonArray(id),
            ["backgroundLook"] = new JsonObject { ["radius"] = 0.5 },
        }), StringComparison.OrdinalIgnoreCase);

        Assert.Contains("material", Fail("update_text", new JsonObject
        {
            ["clipIds"] = new JsonArray(id),
            ["backgroundLook"] = new JsonObject { ["material"] = "neon" },
        }), StringComparison.OrdinalIgnoreCase);

        Assert.Contains("roundness", Fail("update_text", new JsonObject
        {
            ["clipIds"] = new JsonArray(id),
            ["highlightLook"] = new JsonObject { ["roundness"] = 1.5 },
        }), StringComparison.OrdinalIgnoreCase);

        Assert.Contains("padding", Fail("update_text", new JsonObject
        {
            ["clipIds"] = new JsonArray(id),
            ["backgroundLook"] = new JsonObject { ["padding"] = 0.95 },
        }), StringComparison.OrdinalIgnoreCase);

        Assert.Contains("outlineWidth", Fail("update_text", new JsonObject
        {
            ["clipIds"] = new JsonArray(id),
            ["outlineWidth"] = 0.5,
        }), StringComparison.OrdinalIgnoreCase);

        Assert.Contains("shadowBlur", Fail("update_text", new JsonObject
        {
            ["clipIds"] = new JsonArray(id),
            ["shadowBlur"] = -1,
        }), StringComparison.OrdinalIgnoreCase);

        Assert.Contains("perWordFrames", Fail("update_text", new JsonObject
        {
            ["clipIds"] = new JsonArray(id),
            ["perWordFrames"] = 0,
        }), StringComparison.OrdinalIgnoreCase);

        Assert.Contains("integer", Fail("update_text", new JsonObject
        {
            ["clipIds"] = new JsonArray(id),
            ["perWordFrames"] = 4.5,
        }), StringComparison.OrdinalIgnoreCase);

        Assert.Contains("highlightMotion", Fail("update_text", new JsonObject
        {
            ["clipIds"] = new JsonArray(id),
            ["highlightMotion"] = "bounce",
        }), StringComparison.OrdinalIgnoreCase);

        Assert.Contains("activeText", Fail("update_text", new JsonObject
        {
            ["clipIds"] = new JsonArray(id),
            ["activeText"] = "invert",
        }), StringComparison.OrdinalIgnoreCase);

        Assert.Contains("activeTextColor", Fail("update_text", new JsonObject
        {
            ["clipIds"] = new JsonArray(id),
            ["activeTextColor"] = "not-a-color",
        }), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void UpdateText_BoxLookEditsPreserveUnknownExtensionDataKeys()
    {
        var session = ProjectSession.CreateNew(fps: 30, width: 1920, height: 1080);
        var clip = new Clip
        {
            Id = "ext1", MediaRef = "", MediaType = ClipType.text, SourceClipType = ClipType.text,
            StartFrame = 0, DurationFrames = 60, TextContent = "future keys",
            TextStyle = JsonDocument.Parse("""{"background":{"enabled":true,"color":{"r":0,"g":0,"b":0,"a":0.6}},"backgroundLook":{"material":"glass","futureKey":42}}""").RootElement.Clone(),
            TextAnimation = JsonDocument.Parse("""{"preset":"highlightBlock","highlightLook":{"material":"glow","futureHl":"keep"}}""").RootElement.Clone(),
        };
        session.ActiveTimeline.Tracks[0].Clips.Add(clip);
        ProjectHub.ActiveSession = session;

        // Edit padding on backgroundLook and roundness on highlightLook without repeating preset.
        Ok("update_text", new JsonObject
        {
            ["clipIds"] = new JsonArray("ext1"),
            ["backgroundLook"] = new JsonObject { ["padding"] = 0.2 },
            ["highlightLook"] = new JsonObject { ["roundness"] = 0.9 },
        });

        var bgLook = clip.TextStyle!.Value.GetProperty("backgroundLook");
        Assert.Equal(42, bgLook.GetProperty("futureKey").GetInt32());
        Assert.Equal(0.2, bgLook.GetProperty("padding").GetDouble(), 3);
        var hlLook = clip.TextAnimation!.Value.GetProperty("highlightLook");
        Assert.Equal("keep", hlLook.GetProperty("futureHl").GetString());
        Assert.Equal(0.9, hlLook.GetProperty("roundness").GetDouble(), 3);

        // Even resetting known fields with {} keeps unknown extension keys intact.
        Ok("update_text", new JsonObject
        {
            ["clipIds"] = new JsonArray("ext1"),
            ["backgroundLook"] = new JsonObject(),
            ["highlightLook"] = new JsonObject(),
        });
        Assert.Equal(42, clip.TextStyle!.Value.GetProperty("backgroundLook").GetProperty("futureKey").GetInt32());
        Assert.Equal("keep", clip.TextAnimation!.Value.GetProperty("highlightLook").GetProperty("futureHl").GetString());
    }
}
