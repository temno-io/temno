using System.Numerics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Temno.Core.Captions;
using Temno.Core.Models;
using Vortice.DCommon;
using Vortice.Direct2D1;
using Vortice.DirectWrite;
using Vortice.DXGI;
using Vortice.Mathematics;
using Vortice.WIC;
using D2D = Vortice.Direct2D1.D2D1;
using DWriteApi = Vortice.DirectWrite.DWrite;
using D2DFactoryType = Vortice.Direct2D1.FactoryType;
using DWriteFactoryType = Vortice.DirectWrite.FactoryType;
using PixelFormat = Vortice.DCommon.PixelFormat;
using AlphaMode = Vortice.DCommon.AlphaMode;
using CoreAlign = Temno.Core.Models.TextAlignment;

namespace Temno.Media.Text;

/// <summary>
/// Windows DirectWrite/Direct2D rasterizer (Mac CoreText equivalent). Falls back to GDI+
/// when factory creation fails.
/// </summary>
/// <remarks>
/// Draw order: caption background, blurred shadow, sliding highlight pill, then per word (or the
/// whole layout) its highlight block, vector outline and fill. Boxes are measured from real glyph
/// ink (<c>OverhangMetrics</c>), not from DirectWrite line boxes, which carry the font's full
/// <c>usWinAscent</c> headroom and left large empty space above the text on Segoe UI.
/// </remarks>
internal static class DirectWriteTextRasterizer
{
    private static readonly object Gate = new();
    private static bool _initAttempted;
    private static bool _ready;
    private static ID2D1Factory? _d2d;
    private static IDWriteFactory? _dwrite;
    private static IWICImagingFactory? _wic;

    // Default box geometry, as fractions of the font size (or half the shorter side for roundness).
    // Horizontal padding is the vertical padding plus a fixed extra, so the defaults (0.24 and 0.17)
    // are unchanged while large paddings stop ballooning sideways.
    private const float BackgroundPadY = 0.16f;
    private const float BackgroundPadXExtra = 0.08f;
    private const float BackgroundLegacyRadius = 0.12f;
    private const float BackgroundDefaultRoundness = 0.20f;
    private const float HighlightPadY = 0.14f;
    private const float HighlightPadXExtra = 0.03f;
    private const float HighlightLegacyRadius = 0.16f;
    private const float HighlightDefaultRoundness = 0.30f;
    private const float GlowSigma = 0.22f;

    // A highlight inside a caption background keeps at least this rim of background around it, so the
    // two read as nested shapes instead of one shape eating the other.
    private const float NestedRim = 0.08f;

    // A line-end highlight inside a background closes a leftover gap to the background's end when
    // it is short (uniform rim, concentric curve) and eases off by EndSnapFar, so a short line in a
    // wide background does not stretch its highlight across empty space.
    private const float EndSnapNear = 0.12f;
    private const float EndSnapFar = 0.30f;

    public static bool TryRasterize(
        string text,
        TextStyle style,
        int canvasWidth,
        int canvasHeight,
        double layoutCenterX,
        double layoutCenterY,
        double boxWidthNorm,
        double boxHeightNorm,
        IReadOnlyList<TextWordRun>? wordRuns,
        TextHighlightOptions? highlight,
        out TextRasterization result,
        bool compact = false)
    {
        result = null!;
        if (!OperatingSystem.IsWindows())
            return false;

        try
        {
            result = RasterizeWindows(
                text, style, canvasWidth, canvasHeight, layoutCenterX, layoutCenterY, boxWidthNorm, boxHeightNorm,
                wordRuns, highlight, compact);
            return true;
        }
        catch
        {
            return false;
        }
    }

    public static IReadOnlyList<string> ListFamilyNames()
    {
        if (!OperatingSystem.IsWindows() || !EnsureFactories())
            return [];

        lock (Gate)
        {
            try
            {
                return ListFamilyNamesCore();
            }
            catch
            {
                return [];
            }
        }
    }

    private readonly record struct InkRect(float Left, float Top, float Right, float Bottom)
    {
        public float Width => Right - Left;
        public float Height => Bottom - Top;
    }

    /// <summary>
    /// Rendered silhouette of a caption background box (and the vertical padding it used), so a
    /// highlight inside it can nest concentrically.
    /// </summary>
    private readonly record struct BoxShape(InkRect Rect, float Radius, float PadY);

    /// <summary>
    /// A highlight block's resting geometry: one corner radius for all four corners, plus the band-high
    /// ink it surrounds (the underline material draws from the ink, not the box).
    /// </summary>
    private readonly record struct HighlightShape(InkRect Box, float Radius, InkRect Ink);

    /// <summary>
    /// One wrapped line's vertical glyph-ink band, plus how far a box may grow above and below it
    /// before it would touch the neighbouring line's ink.
    /// </summary>
    private readonly record struct LineInkBand(int Start, int End, float Top, float Bottom, float MaxPadTop, float MaxPadBottom);

    /// <summary>A visible word, laid out once and reused by every pass.</summary>
    private sealed class WordItem : IDisposable
    {
        public required TextWordRun Run { get; init; }
        public required IDWriteTextLayout Layout { get; init; }
        public required Vector2 Origin { get; init; }
        public required InkRect Ink { get; init; }
        public required LineInkBand Band { get; init; }
        public required Matrix3x2 Transform { get; init; }
        public void Dispose() => Layout.Dispose();
    }

    /// <summary>Per-rasterization drawing state shared by the passes.</summary>
    [SupportedOSPlatform("windows")]
    private sealed class DrawContext : IDisposable
    {
        public required ID2D1RenderTarget Target { get; init; }
        public required int CanvasWidth { get; init; }
        public required int CanvasHeight { get; init; }
        public required float FontPx { get; init; }
        public required TextGeometryRenderer Geometry { get; init; }
        public required ID2D1StrokeStyle RoundStroke { get; init; }

        public void Dispose()
        {
            Geometry.Dispose();
            RoundStroke.Dispose();
        }
    }

    [SupportedOSPlatform("windows")]
    private static TextRasterization RasterizeWindows(
        string text,
        TextStyle style,
        int canvasWidth,
        int canvasHeight,
        double layoutCenterX,
        double layoutCenterY,
        double boxWidthNorm,
        double boxHeightNorm,
        IReadOnlyList<TextWordRun>? wordRuns,
        TextHighlightOptions? highlight,
        bool compact)
    {
        if (!EnsureFactories() || _d2d is null || _dwrite is null || _wic is null)
            throw new InvalidOperationException("DirectWrite is unavailable.");

        lock (Gate)
        {
            text ??= "";
            var fontPx = (float)Math.Max(8.0, style.FontSize * Math.Max(0.05, style.FontScale) * (canvasHeight / 1080.0));
            var boxW = (float)Math.Max(8.0, canvasWidth * Math.Clamp(boxWidthNorm, 0.05, 1.0));
            var maxH = (float)Math.Max(fontPx * 2, canvasHeight);
            var canvasScale = (float)(canvasHeight / 1080.0);

            using var format = CreateFormat(_dwrite, style, fontPx);
            format.WordWrapping = WordWrapping.Wrap;
            format.TextAlignment = style.Alignment switch
            {
                CoreAlign.Left => Vortice.DirectWrite.TextAlignment.Leading,
                CoreAlign.Right => Vortice.DirectWrite.TextAlignment.Trailing,
                _ => Vortice.DirectWrite.TextAlignment.Center,
            };
            format.ParagraphAlignment = ParagraphAlignment.Near;

            using var layout = _dwrite.CreateTextLayout(text, format, boxW, maxH);
            var metrics = layout.Metrics;
            var blockW = Math.Max(1f, metrics.WidthIncludingTrailingWhitespace > 0
                ? metrics.WidthIncludingTrailingWhitespace
                : metrics.Width);
            var blockH = Math.Max(1f, metrics.Height);

            var cx = (float)(Math.Clamp(layoutCenterX, 0, 1) * canvasWidth);
            var cy = (float)(Math.Clamp(layoutCenterY, 0, 1) * canvasHeight);
            var originX = cx - boxW / 2f;
            var originY = cy - blockH / 2f;
            _ = boxHeightNorm;

            using var wicBitmap = _wic.CreateBitmap(
                (uint)canvasWidth,
                (uint)canvasHeight,
                Vortice.WIC.PixelFormat.Format32bppPBGRA,
                BitmapCreateCacheOption.CacheOnLoad);

            using var rt = _d2d.CreateWicBitmapRenderTarget(wicBitmap, RenderProperties());
            rt.TextAntialiasMode = Vortice.Direct2D1.TextAntialiasMode.Grayscale;
            rt.AntialiasMode = AntialiasMode.PerPrimitive;
            rt.BeginDraw();
            rt.Clear(new Color4(0, 0, 0, 0));

            using var ctx = new DrawContext
            {
                Target = rt,
                CanvasWidth = canvasWidth,
                CanvasHeight = canvasHeight,
                FontPx = fontPx,
                Geometry = new TextGeometryRenderer(_d2d),
                RoundStroke = _d2d.CreateStrokeStyle(new StrokeStyleProperties
                {
                    StartCap = CapStyle.Round,
                    EndCap = CapStyle.Round,
                    DashCap = CapStyle.Round,
                    LineJoin = LineJoin.Round,
                    MiterLimit = 2f,
                    DashStyle = DashStyle.Solid,
                }),
            };

            var hasLayoutInk = TryGetLayoutInkBounds(layout, originX, originY, boxW, maxH, out var layoutInk);
            if (!hasLayoutInk)
                layoutInk = new InkRect(originX + metrics.Left, originY, originX + metrics.Left + blockW, originY + blockH);

            BoxShape? bgContainer = style.Background.Enabled
                ? DrawCaptionBackground(ctx, style, layoutInk)
                : null;

            var perWord = wordRuns is { Count: > 0 };
            var pill = highlight?.Pill;
            List<WordItem>? items = null;
            IDWriteTextFormat? wordFormat = null;
            LineInkBand[] bands = [];
            try
            {
                if (perWord || pill is not null)
                {
                    // A word is drawn as its own layout at the rect the full-line layout put it in,
                    // so that layout must place the word at its own origin. Reusing the line's format
                    // would re-apply the line's centring inside the word's box.
                    wordFormat = CreateFormat(_dwrite, style, fontPx);
                    wordFormat.TextAlignment = Vortice.DirectWrite.TextAlignment.Leading;
                    wordFormat.ParagraphAlignment = ParagraphAlignment.Near;
                    wordFormat.WordWrapping = WordWrapping.NoWrap;
                    bands = MeasureLineInkBands(layout, wordFormat, text, originX, originY, boxW, maxH, fontPx);
                }
                if (perWord)
                    items = BuildWordItems(layout, wordFormat!, text, wordRuns!, bands, originX, originY, fontPx);

                if (style.Shadow.Enabled)
                    DrawShadow(ctx, style, layout, new Vector2(originX, originY), layoutInk, items, canvasScale);

                var hlLook = highlight?.Look;
                var hlMaterial = hlLook?.EffectiveMaterial ?? BoxLook.Solid;
                var hasPill = pill is { Color.A: > 0.001 } && wordFormat is not null;
                var hasWordBlocks = !hasPill && pill is null && items is not null
                    && items.Any(it => it.Run.Background is { A: > 0.001 });
                (HighlightShape Shape, float Blend)? drawnPill = null;
                if (hasPill || hasWordBlocks)
                {
                    var words = new LineWords(layout, wordFormat!, text, bands, originX, originY, fontPx);
                    // Inside a caption background the highlight's geometry nests in it (rim, one
                    // concentric radius). The mask only catches what geometry cannot: a scaled word or
                    // the tail of a glow.
                    var clipShape = bgContainer is not null && hlMaterial != BoxLook.Underline
                        ? bgContainer
                        : null;
                    using var maskGeom = clipShape is { } bg
                        ? _d2d.CreateRoundedRectangleGeometry(Rounded(bg.Rect, bg.Radius))
                        : null;
                    using var clipLayer = maskGeom is not null ? rt.CreateLayer(null) : null;
                    if (maskGeom is not null && clipLayer is not null)
                    {
                        rt.PushLayer(new LayerParameters
                        {
                            ContentBounds = new Rect(0, 0, canvasWidth, canvasHeight),
                            GeometricMask = maskGeom,
                            MaskAntialiasMode = AntialiasMode.PerPrimitive,
                            MaskTransform = Matrix3x2.Identity,
                            Opacity = 1f,
                            LayerOptions = LayerOptions.None,
                        }, clipLayer);
                    }
                    try
                    {
                        if (hasPill)
                            drawnPill = DrawSlidingPill(ctx, words, pill!.Value, hlLook, clipShape);
                        else if (items is not null)
                        {
                            foreach (var item in items)
                                DrawWordBlock(ctx, words, item, hlLook, clipShape);
                        }
                    }
                    finally
                    {
                        if (maskGeom is not null && clipLayer is not null)
                            rt.PopLayer();
                    }

                    // Keep a Glass background's hairline rim crisp above the contained highlight.
                    if (clipShape is { } glassBg && style.BackgroundLook?.EffectiveMaterial == BoxLook.Glass)
                        DrawGlassEdge(ctx, rt, glassBg.Rect, glassBg.Radius, style.Background.Color);
                }

                if (items is not null)
                {
                    if (drawnPill is { Blend: > 0.001f } wipe && pill?.ActiveText is { } activeText)
                        DrawWipedWords(ctx, style, items, wipe.Shape, activeText, wipe.Blend);
                    else
                        foreach (var item in items)
                            DrawWordText(ctx, style, item);
                }
                else
                {
                    var origin = new Vector2(originX, originY);
                    if (style.Border.Enabled)
                        DrawOutline(ctx, style, layout, origin, opacity: 1f);
                    using var fill = rt.CreateSolidColorBrush(ToColor4(style.Color));
                    rt.DrawTextLayout(origin, layout, fill);
                }
            }
            finally
            {
                if (items is not null)
                    foreach (var item in items) item.Dispose();
                wordFormat?.Dispose();
            }

            rt.EndDraw();

            if (compact)
                return CopyCenteredBgra(wicBitmap, canvasWidth, canvasHeight);
            var bgra = CopyStraightBgra(wicBitmap, canvasWidth, canvasHeight);
            return new TextRasterization(canvasWidth, canvasHeight, bgra);
        }
    }

    private static RenderTargetProperties RenderProperties() => new()
    {
        Type = RenderTargetType.Default,
        PixelFormat = new PixelFormat(Format.B8G8R8A8_UNorm, AlphaMode.Premultiplied),
        DpiX = 96,
        DpiY = 96,
        Usage = RenderTargetUsage.None,
        MinLevel = FeatureLevel.Default,
    };

    // ------------------------------------------------------------------ passes

    [SupportedOSPlatform("windows")]
    private static BoxShape? DrawCaptionBackground(DrawContext ctx, TextStyle style, InkRect ink)
    {
        var look = style.BackgroundLook;
        var fontPx = ctx.FontPx;
        var color = style.Background.Color;
        if (color.A <= 0.001) return null;

        float padY, padX;
        if (look?.Padding is { } p && double.IsFinite(p))
        {
            padY = (float)Math.Clamp(p, 0, 2) * fontPx;
            padX = padY + fontPx * BackgroundPadXExtra;
        }
        else
        {
            padY = Math.Max(3f, fontPx * BackgroundPadY);
            padX = Math.Max(4f, fontPx * (BackgroundPadY + BackgroundPadXExtra));
        }

        var material = look?.EffectiveMaterial ?? BoxLook.Solid;
        if (material == BoxLook.Underline)
        {
            var extend = padX * 0.35f;
            DrawUnderlineBar(ctx, ctx.Target, ink.Left - extend, ink.Right + extend, ink.Bottom, look, color);
            return null;
        }

        var height = ink.Height + 2f * padY;
        float radius;
        if (look is null)
        {
            var box0 = new InkRect(ink.Left - padX, ink.Top - padY, ink.Right + padX, ink.Bottom + padY);
            radius = Math.Min(fontPx * BackgroundLegacyRadius, Math.Min(box0.Width, box0.Height) * 0.35f);
        }
        else
        {
            var roundness = look.Roundness is { } r && double.IsFinite(r) ? (float)Math.Clamp(r, 0, 1) : BackgroundDefaultRoundness;
            radius = roundness * height / 2f;
            // A round end must not cut the first and last letters: widen until the ink corner clears it.
            padX = Math.Max(padX, RoundedEndClearance(radius, padY));
        }

        var box = new InkRect(ink.Left - padX, ink.Top - padY, ink.Right + padX, ink.Bottom + padY);
        radius = Math.Min(radius, Math.Min(box.Width, box.Height) / 2f);
        FillBox(ctx, ctx.Target, box, radius, material, color, fontPx * GlowSigma);
        return new BoxShape(box, radius, padY);
    }

    /// <summary>
    /// Shadow of every visible glyph (and its outline), offset and Gaussian-blurred. Per-word
    /// presets shadow only the words that are on screen, at their own opacity and transform.
    /// </summary>
    [SupportedOSPlatform("windows")]
    private static void DrawShadow(
        DrawContext ctx,
        TextStyle style,
        IDWriteTextLayout layout,
        Vector2 origin,
        InkRect layoutInk,
        List<WordItem>? items,
        float canvasScale)
    {
        var offset = new Vector2(
            (float)style.Shadow.OffsetX * canvasScale,
            -(float)style.Shadow.OffsetY * canvasScale);
        var sigma = (float)Math.Max(0, style.Shadow.Blur) * canvasScale * 0.5f;
        var outline = style.Border.Enabled ? OutlineStroke(style, ctx.FontPx) : 0f;
        var color = style.Shadow.Color;

        void DrawInto(ID2D1RenderTarget target, Matrix3x2 baseTransform)
        {
            using var brush = target.CreateSolidColorBrush(ToColor4(color));
            var saved = target.Transform;
            try
            {
                if (items is null)
                {
                    target.Transform = Matrix3x2.CreateTranslation(offset) * baseTransform;
                    target.DrawTextLayout(origin, layout, brush);
                    if (outline > 0)
                        ctx.Geometry.Draw(target, layout, origin, brush, outline, ctx.RoundStroke, fill: false);
                    return;
                }

                foreach (var item in items)
                {
                    brush.Opacity = (float)Math.Clamp(item.Run.Opacity, 0, 1);
                    target.Transform = item.Transform * Matrix3x2.CreateTranslation(offset) * baseTransform;
                    target.DrawTextLayout(item.Origin, item.Layout, brush);
                    if (outline > 0)
                        ctx.Geometry.Draw(target, item.Layout, item.Origin, brush, outline, ctx.RoundStroke, fill: false);
                }
            }
            finally
            {
                target.Transform = saved;
            }
        }

        if (sigma < 0.3f)
        {
            DrawInto(ctx.Target, ctx.Target.Transform);
            return;
        }

        // Per-word scale (highlight pop) can grow a word past the layout ink; leave room for it.
        var grow = outline + ctx.FontPx * (items is null ? 0.05f : 0.35f);
        var bounds = new InkRect(
            layoutInk.Left - grow + Math.Min(0, offset.X),
            layoutInk.Top - grow + Math.Min(0, offset.Y),
            layoutInk.Right + grow + Math.Max(0, offset.X),
            layoutInk.Bottom + grow + Math.Max(0, offset.Y));
        DrawBlurred(ctx, bounds, sigma, opacity: 1f, DrawInto);
    }

    [SupportedOSPlatform("windows")]
    private static void DrawWordBlock(DrawContext ctx, LineWords words, WordItem item, BoxLook? look, BoxShape? container)
    {
        if (item.Run.Background is not { } bg || bg.A <= 0.001) return;
        var shape = RestingHighlight(
            ctx.FontPx, look, item.Ink, item.Band, words.Gaps(item.Run.Start, item.Ink, item.Band), container);
        var rt = ctx.Target;
        var saved = rt.Transform;
        rt.Transform = item.Transform * saved;
        try
        {
            DrawHighlight(ctx, rt, shape, look, bg, container);
        }
        finally
        {
            rt.Transform = saved;
        }
    }

    [SupportedOSPlatform("windows")]
    private static void DrawWordText(DrawContext ctx, TextStyle style, WordItem item, TextStyle.RGBA? colorOverride = null)
    {
        var color = colorOverride ?? item.Run.Color;
        var rt = ctx.Target;
        var saved = rt.Transform;
        rt.Transform = item.Transform * saved;
        try
        {
            var opacity = (float)Math.Clamp(item.Run.Opacity, 0, 1);
            if (style.Border.Enabled)
            {
                // An active word recoloured toward the outline colour (dark text on a light
                // highlight with a black outline) would smear into a blob; fade the outline out as
                // the two colours converge.
                var contrast = ContrastRatio(color, style.Border.Color);
                var keep = (float)Math.Clamp((contrast - 1.6) / 1.6, 0, 1);
                if (keep > 0.01f)
                    DrawOutline(ctx, style, item.Layout, item.Origin, opacity * keep);
            }

            using var brush = rt.CreateSolidColorBrush(ToColor4(color));
            brush.Opacity = opacity;
            rt.DrawTextLayout(item.Origin, item.Layout, brush);
        }
        finally
        {
            rt.Transform = saved;
        }
    }

    /// <summary>
    /// The outline is a stroke of the glyph geometry, drawn behind the fill, so the visible band
    /// outside each letter is <see cref="TextStyle.EffectiveOutlineWidth"/> of the font size and the
    /// letter itself keeps its full weight.
    /// </summary>
    [SupportedOSPlatform("windows")]
    private static void DrawOutline(DrawContext ctx, TextStyle style, IDWriteTextLayout layout, Vector2 origin, float opacity)
    {
        var stroke = OutlineStroke(style, ctx.FontPx);
        if (stroke <= 0) return;
        using var brush = ctx.Target.CreateSolidColorBrush(ToColor4(style.Border.Color));
        brush.Opacity = opacity;
        ctx.Geometry.Draw(ctx.Target, layout, origin, brush, stroke, ctx.RoundStroke, fill: false);
    }

    private static float OutlineStroke(TextStyle style, float fontPx)
    {
        var visible = (float)style.EffectiveOutlineWidth * fontPx;
        return visible <= 0 ? 0 : Math.Max(1f, visible * 2f);
    }

    /// <summary>
    /// Slide motion: one pill travelling from the previous word to the spoken word. Words on the same
    /// line interpolate between the two words' resting shapes; a jump to another line fades the pill
    /// in at the new word instead.
    /// </summary>
    /// <returns>The shape drawn and how far its active text colour applies (below 1 while it fades in), or null.</returns>
    [SupportedOSPlatform("windows")]
    private static (HighlightShape Shape, float Blend)? DrawSlidingPill(
        DrawContext ctx,
        LineWords words,
        TextHighlightPill pill,
        BoxLook? look,
        BoxShape? container)
    {
        if (pill.Color.A <= 0.001) return null;
        if (!words.TryMeasure(pill.ToStart, pill.ToLength, out var toInk, out var toBand))
            return null;

        var to = RestingHighlight(ctx.FontPx, look, toInk, toBand, words.Gaps(pill.ToStart, toInk, toBand), container);
        var shape = to;
        var t = (float)Math.Clamp(pill.Progress, 0, 1);
        var color = pill.Color;
        var blend = 1f;
        var sameWord = pill.FromStart == pill.ToStart && pill.FromLength == pill.ToLength;
        if (!sameWord && t < 1f)
        {
            if (words.TryMeasure(pill.FromStart, pill.FromLength, out var fromInk, out var fromBand)
                && fromBand.Start == toBand.Start)
            {
                var from = RestingHighlight(
                    ctx.FontPx, look, fromInk, fromBand, words.Gaps(pill.FromStart, fromInk, fromBand), container);
                // The leading edge leaves first and the trailing edge catches up, so the pill
                // stretches toward the next word and settles there instead of sliding rigidly.
                var lead = (float)TextAnimator.Smoothstep(Math.Clamp(t * 1.35f, 0f, 1f));
                var trail = (float)TextAnimator.Smoothstep(Math.Clamp((t - 0.25f) / 0.75f, 0f, 1f));
                var forward = toInk.Left >= fromInk.Left;
                var box = new InkRect(
                    Lerp(from.Box.Left, to.Box.Left, forward ? trail : lead),
                    to.Box.Top,
                    Lerp(from.Box.Right, to.Box.Right, forward ? lead : trail),
                    to.Box.Bottom);
                var ink = new InkRect(
                    Lerp(from.Ink.Left, to.Ink.Left, forward ? trail : lead),
                    to.Ink.Top,
                    Lerp(from.Ink.Right, to.Ink.Right, forward ? lead : trail),
                    to.Ink.Bottom);
                var radius = Lerp(from.Radius, to.Radius, (lead + trail) / 2f);
                shape = new HighlightShape(box, Math.Min(radius, Math.Min(box.Width, box.Height) / 2f), ink);
            }
            else
            {
                color = new TextStyle.RGBA { R = color.R, G = color.G, B = color.B, A = color.A * t };
                blend = t;
            }
        }

        DrawHighlight(ctx, ctx.Target, shape, look, color, container);
        return (shape, blend);
    }

    /// <summary>
    /// Slide motion's colour wipe: every word in its own colour outside the pill, and in the
    /// active colour inside it, through two complementary masks so the colour change follows the
    /// pill's edge across the letters.
    /// </summary>
    [SupportedOSPlatform("windows")]
    private static void DrawWipedWords(
        DrawContext ctx, TextStyle style, List<WordItem> items, HighlightShape pill, TextStyle.RGBA active, float blend)
    {
        var rt = ctx.Target;
        using var inside = _d2d!.CreateRoundedRectangleGeometry(Rounded(pill.Box, pill.Radius));
        using var canvas = _d2d.CreateRoundedRectangleGeometry(
            Rounded(new InkRect(0, 0, ctx.CanvasWidth, ctx.CanvasHeight), 0));
        using var outside = _d2d.CreatePathGeometry();
        using (var sink = outside.Open())
        {
            canvas.CombineWithGeometry(inside, CombineMode.Exclude, sink);
            sink.Close();
        }

        foreach (var (mask, inPill) in new (ID2D1Geometry Mask, bool InPill)[] { (outside, false), (inside, true) })
        {
            using var layer = rt.CreateLayer(null);
            rt.PushLayer(new LayerParameters
            {
                ContentBounds = new Rect(0, 0, ctx.CanvasWidth, ctx.CanvasHeight),
                GeometricMask = mask,
                MaskAntialiasMode = AntialiasMode.PerPrimitive,
                MaskTransform = Matrix3x2.Identity,
                Opacity = 1f,
                LayerOptions = LayerOptions.None,
            }, layer);
            try
            {
                foreach (var item in items)
                    DrawWordText(ctx, style, item, inPill ? TextAnimator.Lerp(item.Run.Color, active, blend) : null);
            }
            finally
            {
                rt.PopLayer();
            }
        }
    }

    private static (float PadX, float PadY) HighlightPads(BoxLook? look, float fontPx)
    {
        if (look?.Padding is { } p && double.IsFinite(p))
        {
            var padY = (float)Math.Clamp(p, 0, 2) * fontPx;
            return (Math.Max(2f, padY + fontPx * HighlightPadXExtra), padY);
        }
        return (Math.Max(3f, fontPx * (HighlightPadY + HighlightPadXExtra)), Math.Max(2f, fontPx * HighlightPadY));
    }

    /// <summary>
    /// Where a Highlight Block rests on one word. One radius for all four corners, so the block is
    /// never a lopsided D. It stops halfway to a neighbouring word's ink instead of covering its
    /// letters, keeps the word's ink inside its rounded corners, and inside a caption background it
    /// keeps a rim of background around it, rounds no tighter than the background's concentric curve
    /// and, at a line end, closes a short leftover to that rim so the two ends nest.
    /// </summary>
    private static HighlightShape RestingHighlight(
        float fontPx,
        BoxLook? look,
        InkRect wordInk,
        LineInkBand band,
        (float Left, float Right) gaps,
        BoxShape? container)
    {
        var (padX, padY) = HighlightPads(look, fontPx);
        var padTop = Math.Min(padY, band.MaxPadTop);
        var padBottom = Math.Min(padY, band.MaxPadBottom);
        var rimPx = fontPx * NestedRim;
        if (container is { } outer)
        {
            padTop = Math.Max(0f, Math.Min(padTop, band.Top - outer.Rect.Top - rimPx));
            padBottom = Math.Max(0f, Math.Min(padBottom, outer.Rect.Bottom - band.Bottom - rimPx));
        }

        var top = band.Top - padTop;
        var bottom = band.Bottom + padBottom;
        var extL = padX;
        var extR = padX;
        if (float.IsFinite(gaps.Left)) extL = Math.Min(extL, gaps.Left / 2f);
        if (float.IsFinite(gaps.Right)) extR = Math.Min(extR, gaps.Right / 2f);

        // Vertical rim actually left above and below (large on the inner lines of a multi-line
        // background), and the rim a single line would get, which is what the sides keep.
        var rim = 0f;
        if (container is { } c)
        {
            rim = Math.Max(0f, Math.Min(top - c.Rect.Top, c.Rect.Bottom - bottom));
            var sideRim = Math.Min(c.PadY, Math.Max(rimPx, c.PadY - padY));
            var innerLeft = c.Rect.Left + sideRim;
            var innerRight = c.Rect.Right - sideRim;
            if (!float.IsFinite(gaps.Left))
                extL += EndSnap(wordInk.Left - extL - innerLeft, fontPx);
            if (!float.IsFinite(gaps.Right))
                extR += EndSnap(innerRight - (wordInk.Right + extR), fontPx);
            extL = Math.Min(extL, wordInk.Left - innerLeft);
            extR = Math.Min(extR, innerRight - wordInk.Right);
        }
        extL = Math.Max(0f, extL);
        extR = Math.Max(0f, extR);

        var box = new InkRect(wordInk.Left - extL, top, wordInk.Right + extR, bottom);
        var half = Math.Max(0f, Math.Min(box.Width, box.Height) / 2f);
        float radius = look?.Roundness is { } r && double.IsFinite(r)
            ? (float)Math.Clamp(r, 0, 1) * half
            : look is not null
                ? HighlightDefaultRoundness * half
                : Math.Min(fontPx * HighlightLegacyRadius, half * 0.7f);
        if (container is { } nest)
            radius = Math.Max(radius, nest.Radius - rim);
        radius = Math.Min(radius, Math.Min(half, InkSafeRadius(box, wordInk)));
        if (container is { } hold)
            radius = Math.Max(radius, Math.Min(half, ContainedRadius(hold.Radius, rim)));

        return new HighlightShape(box, Math.Max(0f, radius), new InkRect(wordInk.Left, band.Top, wordInk.Right, band.Bottom));
    }

    /// <summary>How far a line-end highlight grows toward its background's end: all of a short leftover, none of a long one.</summary>
    private static float EndSnap(float leftover, float fontPx)
    {
        if (leftover <= 0f) return 0f;
        var near = fontPx * EndSnapNear;
        var far = fontPx * EndSnapFar;
        if (leftover <= near) return leftover;
        if (leftover >= far) return 0f;
        return leftover * (far - leftover) / (far - near);
    }

    /// <summary>
    /// Largest corner radius that keeps every corner of <paramref name="ink"/> inside
    /// <paramref name="box"/>'s rounded corners. For an ink corner <c>ex</c> in from the side and
    /// <c>ey</c> down from the top, the arc of radius r passes through it when
    /// <c>(r - ex)^2 + (r - ey)^2 = r^2</c>, i.e. <c>r = ex + ey + sqrt(2 ex ey)</c>.
    /// </summary>
    private static float InkSafeRadius(InkRect box, InkRect ink)
    {
        static float Corner(float ex, float ey)
        {
            ex = Math.Max(0f, ex);
            ey = Math.Max(0f, ey);
            return ex + ey + MathF.Sqrt(2f * ex * ey);
        }

        var l = ink.Left - box.Left;
        var r = box.Right - ink.Right;
        var t = ink.Top - box.Top;
        var b = box.Bottom - ink.Bottom;
        return Math.Min(Math.Min(Corner(l, t), Corner(r, t)), Math.Min(Corner(r, b), Corner(l, b)));
    }

    /// <summary>
    /// Smallest radius a box inset by <paramref name="rim"/> inside a corner of radius
    /// <paramref name="outerRadius"/> may have and still stay inside it: its 45-degree point
    /// <c>(R - rim - r) * sqrt2 + r</c> from the outer corner's centre must not exceed R.
    /// </summary>
    private static float ContainedRadius(float outerRadius, float rim)
    {
        var sqrt2 = MathF.Sqrt(2f);
        return Math.Max(0f, (sqrt2 * (outerRadius - rim) - outerRadius) / (sqrt2 - 1f));
    }

    /// <summary>
    /// Horizontal padding a box needs so an ink corner <paramref name="padY"/> below its top edge
    /// stays inside a corner of radius <paramref name="radius"/>.
    /// </summary>
    private static float RoundedEndClearance(float radius, float padY)
    {
        if (radius <= padY) return 0f;
        var dy = radius - padY;
        return radius - MathF.Sqrt(Math.Max(0f, radius * radius - dy * dy));
    }

    // ------------------------------------------------------------------ boxes

    [SupportedOSPlatform("windows")]
    private static void DrawHighlight(
        DrawContext ctx, ID2D1RenderTarget rt, HighlightShape shape, BoxLook? look, TextStyle.RGBA color, BoxShape? container)
    {
        if (color.A <= 0.001) return;
        var material = look?.EffectiveMaterial ?? BoxLook.Solid;
        if (material == BoxLook.Underline)
        {
            var reach = 0.35f;
            DrawUnderlineBar(ctx, rt,
                shape.Ink.Left - (shape.Ink.Left - shape.Box.Left) * reach,
                shape.Ink.Right + (shape.Box.Right - shape.Ink.Right) * reach,
                shape.Ink.Bottom, look, color);
            return;
        }

        // A glow nested in a background stays inside the rim instead of smearing into the
        // background's edge.
        var sigma = ctx.FontPx * GlowSigma;
        if (container is { } c)
        {
            var rim = Math.Max(0f, Math.Min(shape.Box.Top - c.Rect.Top, c.Rect.Bottom - shape.Box.Bottom));
            sigma = Math.Min(sigma, Math.Max(1f, rim * 0.45f));
        }
        FillBox(ctx, rt, shape.Box, shape.Radius, material, color, sigma);
    }

    [SupportedOSPlatform("windows")]
    private static void DrawUnderlineBar(
        DrawContext ctx, ID2D1RenderTarget rt, float left, float right, float inkBottom, BoxLook? look, TextStyle.RGBA color)
    {
        var fontPx = ctx.FontPx;
        var thickness = Math.Max(2f, fontPx * 0.11f);
        var gap = Math.Max(1.5f, fontPx * 0.06f);
        var bar = new InkRect(left, inkBottom + gap, right, inkBottom + gap + thickness);
        var barRadius = (float)Math.Clamp(look?.Roundness ?? 1.0, 0, 1) * thickness / 2f;
        using var barBrush = rt.CreateSolidColorBrush(ToColor4(color));
        rt.FillRoundedRectangle(Rounded(bar, barRadius), barBrush);
    }

    /// <summary>
    /// Fills one rounded box in the requested material under the target's current transform.
    /// </summary>
    [SupportedOSPlatform("windows")]
    private static void FillBox(
        DrawContext ctx,
        ID2D1RenderTarget rt,
        InkRect box,
        float radius,
        string material,
        TextStyle.RGBA color,
        float glowSigma)
    {
        if (color.A <= 0.001 || box.Width <= 0 || box.Height <= 0) return;
        var fontPx = ctx.FontPx;
        radius = Math.Clamp(radius, 0f, Math.Min(box.Width, box.Height) / 2f);
        using var geom = _d2d!.CreateRoundedRectangleGeometry(Rounded(box, radius));

        switch (material)
        {
            case BoxLook.Gradient:
            {
                var top = Mix(color, 1, 0.30);
                var bottom = Mix(color, 0, 0.22);
                using var stops = rt.CreateGradientStopCollection(
                [
                    new GradientStop(0f, ToColor4(top)),
                    new GradientStop(1f, ToColor4(bottom)),
                ]);
                using var brush = rt.CreateLinearGradientBrush(
                    new LinearGradientBrushProperties(new Vector2(0, box.Top), new Vector2(0, box.Bottom)), stops);
                rt.FillGeometry(geom, brush);
                break;
            }
            case BoxLook.Glass:
            {
                // Soft contact shadow under the pill, a translucent tinted body, a top sheen and a
                // hairline light edge. Frosted backdrop blur is not modelled: text is rasterized on
                // its own layer, so the video under it is not available here.
                var lift = fontPx * 0.05f;
                var shadowBox = new InkRect(box.Left, box.Top + lift, box.Right, box.Bottom + lift);
                var shadowColor = new TextStyle.RGBA { R = 0, G = 0, B = 0, A = 0.35 * color.A };
                var local = rt.Transform;
                DrawBlurred(ctx, TransformBounds(shadowBox, local), fontPx * 0.12f, 1f, (target, baseT) =>
                {
                    target.Transform = Matrix3x2.CreateTranslation(0, lift) * local * baseT;
                    using var b = target.CreateSolidColorBrush(ToColor4(shadowColor));
                    target.FillGeometry(geom, b);
                });

                var body = new TextStyle.RGBA { R = color.R, G = color.G, B = color.B, A = color.A * 0.55 };
                using (var bodyBrush = rt.CreateSolidColorBrush(ToColor4(body)))
                    rt.FillGeometry(geom, bodyBrush);

                using (var stops = rt.CreateGradientStopCollection(
                       [
                           new GradientStop(0f, new Color4(1f, 1f, 1f, (float)(0.30 * color.A))),
                           new GradientStop(0.55f, new Color4(1f, 1f, 1f, 0f)),
                       ]))
                using (var sheen = rt.CreateLinearGradientBrush(
                           new LinearGradientBrushProperties(new Vector2(0, box.Top), new Vector2(0, box.Bottom)), stops))
                {
                    rt.FillGeometry(geom, sheen);
                }

                DrawGlassEdge(ctx, rt, box, radius, color);
                break;
            }
            case BoxLook.Glow:
            {
                var local = rt.Transform;
                var glowColor = new TextStyle.RGBA { R = color.R, G = color.G, B = color.B, A = Math.Min(1, color.A) };
                if (glowSigma >= 0.5f)
                {
                    DrawBlurred(ctx, TransformBounds(box, local), glowSigma, 0.9f, (target, baseT) =>
                    {
                        target.Transform = local * baseT;
                        using var b = target.CreateSolidColorBrush(ToColor4(glowColor));
                        target.FillGeometry(geom, b);
                    });
                }
                using var brush = rt.CreateSolidColorBrush(ToColor4(color));
                rt.FillGeometry(geom, brush);
                break;
            }
            default:
            {
                using var brush = rt.CreateSolidColorBrush(ToColor4(color));
                rt.FillGeometry(geom, brush);
                break;
            }
        }
    }

    [SupportedOSPlatform("windows")]
    private static void DrawGlassEdge(DrawContext ctx, ID2D1RenderTarget rt, InkRect box, float radius, TextStyle.RGBA color)
    {
        var edgeWidth = Math.Max(1f, ctx.FontPx * 0.025f);
        var inset = edgeWidth / 2f;
        var edgeBox = new InkRect(box.Left + inset, box.Top + inset, box.Right - inset, box.Bottom - inset);
        if (edgeBox.Width <= 0 || edgeBox.Height <= 0) return;
        using var edge = rt.CreateSolidColorBrush(new Color4(1f, 1f, 1f, (float)(0.45 * color.A)));
        rt.DrawRoundedRectangle(Rounded(edgeBox, Math.Max(0f, radius - inset)), edge, edgeWidth);
    }

    /// <summary>
    /// Measures words of the laid-out caption on demand: a word's ink and line band, and the space
    /// between its ink and its neighbours' ink on the same line.
    /// </summary>
    [SupportedOSPlatform("windows")]
    private sealed class LineWords
    {
        private readonly IDWriteTextLayout _layout;
        private readonly IDWriteTextFormat _wordFormat;
        private readonly string _text;
        private readonly LineInkBand[] _bands;
        private readonly float _originX;
        private readonly float _originY;
        private readonly float _fontPx;
        private readonly List<(int Start, int Length)> _spans;

        public LineWords(
            IDWriteTextLayout layout, IDWriteTextFormat wordFormat, string text, LineInkBand[] bands,
            float originX, float originY, float fontPx)
        {
            _layout = layout;
            _wordFormat = wordFormat;
            _text = text;
            _bands = bands;
            _originX = originX;
            _originY = originY;
            _fontPx = fontPx;
            _spans = TextAnimator.WordSpans(text);
        }

        public bool TryMeasure(int start, int length, out InkRect ink, out LineInkBand band)
            => TryMeasureRange(_layout, _wordFormat, _text, start, length, _bands, _originX, _originY, _fontPx, out ink, out band);

        /// <summary>
        /// Ink-to-ink distance to the word on its left and on its right in the same line, or infinity
        /// at a line end. Visual sides, so right-to-left text works too.
        /// </summary>
        public (float Left, float Right) Gaps(int start, InkRect ink, LineInkBand band)
        {
            var left = float.PositiveInfinity;
            var right = float.PositiveInfinity;
            var index = _spans.FindIndex(s => s.Start == start);
            if (index < 0) return (left, right);
            foreach (var n in new[] { index - 1, index + 1 })
            {
                if (n < 0 || n >= _spans.Count) continue;
                if (!TryMeasure(_spans[n].Start, _spans[n].Length, out var other, out var otherBand)
                    || otherBand.Start != band.Start)
                    continue;
                if ((other.Left + other.Right) / 2f < (ink.Left + ink.Right) / 2f)
                    left = Math.Min(left, Math.Max(0f, ink.Left - other.Right));
                else
                    right = Math.Min(right, Math.Max(0f, other.Left - ink.Right));
            }
            return (left, right);
        }
    }

    /// <summary>
    /// Renders <paramref name="draw"/> into an offscreen surface covering <paramref name="canvasBounds"/>
    /// (plus the blur's reach), Gaussian-blurs it and composites it onto the main target. The callback
    /// receives the transform that maps canvas coordinates onto the offscreen surface.
    /// </summary>
    [SupportedOSPlatform("windows")]
    private static void DrawBlurred(
        DrawContext ctx,
        InkRect canvasBounds,
        float sigma,
        float opacity,
        Action<ID2D1RenderTarget, Matrix3x2> draw)
    {
        var margin = (int)Math.Ceiling(sigma * 3f) + 2;
        var x0 = Math.Clamp((int)Math.Floor(canvasBounds.Left) - margin, 0, ctx.CanvasWidth);
        var y0 = Math.Clamp((int)Math.Floor(canvasBounds.Top) - margin, 0, ctx.CanvasHeight);
        var x1 = Math.Clamp((int)Math.Ceiling(canvasBounds.Right) + margin, 0, ctx.CanvasWidth);
        var y1 = Math.Clamp((int)Math.Ceiling(canvasBounds.Bottom) + margin, 0, ctx.CanvasHeight);
        var w = x1 - x0;
        var h = y1 - y0;
        if (w <= 0 || h <= 0) return;

        var pixels = System.Buffers.ArrayPool<byte>.Shared.Rent(checked(w * h * 4));
        try
        {
            using (var surface = _wic!.CreateBitmap((uint)w, (uint)h, Vortice.WIC.PixelFormat.Format32bppPBGRA, BitmapCreateCacheOption.CacheOnLoad))
            {
                using (var off = _d2d!.CreateWicBitmapRenderTarget(surface, RenderProperties()))
                {
                    off.TextAntialiasMode = Vortice.Direct2D1.TextAntialiasMode.Grayscale;
                    off.AntialiasMode = AntialiasMode.PerPrimitive;
                    off.BeginDraw();
                    off.Clear(new Color4(0, 0, 0, 0));
                    draw(off, Matrix3x2.CreateTranslation(-x0, -y0));
                    off.EndDraw();
                }
                surface.CopyPixels((uint)(w * 4), pixels);
            }

            TextBlur.BlurPremultiplied(pixels, w, h, sigma);

            var handle = GCHandle.Alloc(pixels, GCHandleType.Pinned);
            try
            {
                using var bitmap = ctx.Target.CreateBitmap(
                    new SizeI(w, h),
                    handle.AddrOfPinnedObject(),
                    (uint)(w * 4),
                    new BitmapProperties(new PixelFormat(Format.B8G8R8A8_UNorm, AlphaMode.Premultiplied), 96, 96));
                var saved = ctx.Target.Transform;
                ctx.Target.Transform = Matrix3x2.Identity;
                ctx.Target.DrawBitmap(bitmap, new Rect(x0, y0, w, h), Math.Clamp(opacity, 0, 1),
                    Vortice.Direct2D1.BitmapInterpolationMode.NearestNeighbor, new Rect(0, 0, w, h));
                ctx.Target.Transform = saved;
            }
            finally
            {
                handle.Free();
            }
        }
        finally
        {
            System.Buffers.ArrayPool<byte>.Shared.Return(pixels);
        }
    }

    // ------------------------------------------------------------------ measurement

    /// <summary>
    /// Converts DirectWrite's layout overhangs into canvas-space glyph ink bounds. DirectWrite
    /// line/hit-test boxes include the font's full <c>usWinAscent</c> internal leading, whereas
    /// <c>OverhangMetrics</c> tracks the painted glyph black boxes.
    /// </summary>
    [SupportedOSPlatform("windows")]
    private static bool TryGetLayoutInkBounds(
        IDWriteTextLayout layout,
        float originX,
        float originY,
        float layoutWidth,
        float layoutHeight,
        out InkRect bounds)
    {
        var ov = layout.OverhangMetrics;
        var left = originX - ov.Left;
        var top = originY - ov.Top;
        var right = originX + layoutWidth + ov.Right;
        var bottom = originY + layoutHeight + ov.Bottom;
        if (float.IsFinite(left) && float.IsFinite(top) && float.IsFinite(right) && float.IsFinite(bottom)
            && right > left && bottom > top)
        {
            bounds = new InkRect(left, top, right, bottom);
            return true;
        }

        bounds = default;
        return false;
    }

    /// <summary>
    /// One consistent vertical ink band per wrapped line, so per-word blocks centre on real glyph ink
    /// without jumping up and down from word to word, and never grow into a neighbouring line.
    /// </summary>
    [SupportedOSPlatform("windows")]
    private static LineInkBand[] MeasureLineInkBands(
        IDWriteTextLayout layout,
        IDWriteTextFormat wordFormat,
        string text,
        float originX,
        float originY,
        float boxW,
        float maxH,
        float fontPx)
    {
        var expectedLines = Math.Max(1u, layout.Metrics.LineCount);
        var lineMetrics = new LineMetrics[expectedLines];
        layout.GetLineMetrics(lineMetrics, out var actualCount);
        if (actualCount > expectedLines)
        {
            lineMetrics = new LineMetrics[actualCount];
            layout.GetLineMetrics(lineMetrics, out actualCount);
        }

        var count = (int)actualCount;
        if (count <= 0)
            return [];

        var rawTop = new float[count];
        var rawBottom = new float[count];
        var starts = new int[count];
        var ends = new int[count];
        var charOffset = 0;
        var lineTop = originY;
        var singleLineMetrics = new LineMetrics[1];

        for (var i = 0; i < count; i++)
        {
            var lm = lineMetrics[i];
            var len = (int)lm.Length;
            var visLen = Math.Max(0, len - (int)lm.TrailingWhitespaceLength - (int)lm.NewlineLength);
            var baselineY = lineTop + lm.Baseline;
            starts[i] = charOffset;
            ends[i] = charOffset + len;

            float inkTop;
            float inkBottom;
            if (count == 1 && TryGetLayoutInkBounds(layout, originX, originY, boxW, maxH, out var singleInk))
            {
                inkTop = singleInk.Top;
                inkBottom = singleInk.Bottom;
            }
            else if (visLen > 0 && charOffset + visLen <= text.Length)
            {
                var lineW = boxW + fontPx;
                var lineH = lm.Height + fontPx;
                using var lineLayout = _dwrite!.CreateTextLayout(
                    text.Substring(charOffset, visLen), wordFormat, lineW, lineH);
                lineLayout.GetLineMetrics(singleLineMetrics, out var llCount);
                var singleBaseline = llCount > 0 ? singleLineMetrics[0].Baseline : lm.Baseline;
                var alignedOriginY = baselineY - singleBaseline;
                if (TryGetLayoutInkBounds(lineLayout, 0f, alignedOriginY, lineW, lineH, out var lineInk))
                {
                    inkTop = lineInk.Top;
                    inkBottom = lineInk.Bottom;
                }
                else
                {
                    inkTop = baselineY - fontPx * 0.72f;
                    inkBottom = baselineY + fontPx * 0.22f;
                }
            }
            else
            {
                inkTop = baselineY - fontPx * 0.72f;
                inkBottom = baselineY + fontPx * 0.22f;
            }

            // Keep punctuation-only lines (e.g. "...") from collapsing into a hairline strip.
            if (inkBottom - inkTop < fontPx * 0.45f)
            {
                inkTop = Math.Min(inkTop, baselineY - fontPx * 0.50f);
                inkBottom = Math.Max(inkBottom, baselineY);
            }

            rawTop[i] = inkTop;
            rawBottom[i] = inkBottom;
            charOffset += len;
            lineTop += lm.Height;
        }

        var bands = new LineInkBand[count];
        for (var i = 0; i < count; i++)
        {
            var maxTop = float.PositiveInfinity;
            var maxBottom = float.PositiveInfinity;
            if (i > 0)
                maxTop = Math.Max(1f, (rawTop[i] - rawBottom[i - 1]) * 0.5f - 0.5f);
            if (i + 1 < count)
                maxBottom = Math.Max(1f, (rawTop[i + 1] - rawBottom[i]) * 0.5f - 0.5f);
            bands[i] = new LineInkBand(starts[i], ends[i], rawTop[i], rawBottom[i], maxTop, maxBottom);
        }

        return bands;
    }

    private static bool TryFindLineBand(LineInkBand[] bands, int charIndex, out LineInkBand band)
    {
        for (var i = 0; i < bands.Length; i++)
        {
            if (charIndex >= bands[i].Start && charIndex < bands[i].End)
            {
                band = bands[i];
                return true;
            }
        }

        if (bands.Length > 0)
        {
            band = bands[^1];
            return true;
        }

        band = default;
        return false;
    }

    /// <summary>Horizontal ink and line band of one character range, without drawing it.</summary>
    [SupportedOSPlatform("windows")]
    private static bool TryMeasureRange(
        IDWriteTextLayout layout,
        IDWriteTextFormat wordFormat,
        string text,
        int start,
        int length,
        LineInkBand[] bands,
        float originX,
        float originY,
        float fontPx,
        out InkRect ink,
        out LineInkBand band)
    {
        ink = default;
        band = default;
        if (start < 0 || length <= 0 || start + length > text.Length) return false;
        var boxes = layout.HitTestTextRange((uint)start, (uint)length, originX, originY);
        if (boxes is null || boxes.Length == 0) return false;
        var box = boxes[0];
        if (box.Width <= 0 || box.Height <= 0) return false;

        var maxW = box.Width + fontPx;
        var maxH = box.Height + fontPx;
        using var wordLayout = _dwrite!.CreateTextLayout(text.Substring(start, length), wordFormat, maxW, maxH);
        ink = TryGetLayoutInkBounds(wordLayout, box.Left, box.Top, maxW, maxH, out var wordInk)
            ? wordInk
            : new InkRect(box.Left, box.Top, box.Left + box.Width, box.Top + box.Height);
        if (!TryFindLineBand(bands, start, out band))
            band = new LineInkBand(start, start + length, box.Top, box.Top + box.Height, float.PositiveInfinity, float.PositiveInfinity);
        return true;
    }

    [SupportedOSPlatform("windows")]
    private static List<WordItem> BuildWordItems(
        IDWriteTextLayout layout,
        IDWriteTextFormat wordFormat,
        string text,
        IReadOnlyList<TextWordRun> runs,
        LineInkBand[] bands,
        float originX,
        float originY,
        float fontPx)
    {
        var items = new List<WordItem>(runs.Count);
        foreach (var run in runs)
        {
            var suffix = run.Suffix ?? "";
            if (run.Start < 0 || run.Length < 0 || run.Start + run.Length > text.Length) continue;
            if (run.Length == 0 && suffix.Length == 0) continue;

            HitTestMetrics box;
            if (run.Length > 0)
            {
                var boxes = layout.HitTestTextRange((uint)run.Start, (uint)run.Length, originX, originY);
                if (boxes is null || boxes.Length == 0) continue;
                box = boxes[0];
                if (box.Width <= 0 || box.Height <= 0) continue;
            }
            else
            {
                // A suffix alone (the Typewriter caret before a word): the leading edge of the
                // character at Start, or the trailing edge of the last one at the end of the text.
                if (text.Length == 0) continue;
                var atEnd = run.Start >= text.Length;
                var anchor = layout.HitTestTextRange((uint)(atEnd ? text.Length - 1 : run.Start), 1, originX, originY);
                if (anchor is null || anchor.Length == 0 || anchor[0].Height <= 0) continue;
                box = anchor[0];
                box.Left = atEnd ? box.Left + box.Width : box.Left;
                box.Width = 0;
            }

            // Size the layout to the word's own hit-test rect: with Leading alignment and no wrap,
            // drawing at box.Left/box.Top reproduces the position the line layout chose. A suffix
            // follows the run's last letter, over text that has not been revealed yet.
            var maxW = box.Width + fontPx * (1 + suffix.Length);
            var maxH = box.Height + fontPx;
            var wordLayout = _dwrite!.CreateTextLayout(text.Substring(run.Start, run.Length) + suffix, wordFormat, maxW, maxH);

            var ink = TryGetLayoutInkBounds(wordLayout, box.Left, box.Top, maxW, maxH, out var wordInk)
                ? wordInk
                : new InkRect(box.Left, box.Top, box.Left + box.Width, box.Top + box.Height);
            if (!TryFindLineBand(bands, run.Start, out var band))
                band = new LineInkBand(run.Start, run.Start + run.Length, box.Top, box.Top + box.Height,
                    float.PositiveInfinity, float.PositiveInfinity);

            var dy = (float)(run.OffsetY * fontPx);
            var centre = new Vector2((ink.Left + ink.Right) / 2f, (band.Top + band.Bottom) / 2f);
            var scale = (float)Math.Clamp(run.Scale, 0.05, 8);

            items.Add(new WordItem
            {
                Run = run,
                Layout = wordLayout,
                Origin = new Vector2(box.Left, box.Top),
                Ink = ink,
                Band = band,
                Transform = Matrix3x2.CreateTranslation(0, dy) * Matrix3x2.CreateScale(scale, scale, centre),
            });
        }
        return items;
    }

    // ------------------------------------------------------------------ helpers

    private static RoundedRectangle Rounded(InkRect r, float radius) => new()
    {
        Rect = new Rect(r.Left, r.Top, Math.Max(0, r.Width), Math.Max(0, r.Height)),
        RadiusX = Math.Max(0, radius),
        RadiusY = Math.Max(0, radius),
    };

    private static InkRect TransformBounds(InkRect r, Matrix3x2 m)
    {
        var a = Vector2.Transform(new Vector2(r.Left, r.Top), m);
        var b = Vector2.Transform(new Vector2(r.Right, r.Top), m);
        var c = Vector2.Transform(new Vector2(r.Left, r.Bottom), m);
        var d = Vector2.Transform(new Vector2(r.Right, r.Bottom), m);
        return new InkRect(
            Math.Min(Math.Min(a.X, b.X), Math.Min(c.X, d.X)),
            Math.Min(Math.Min(a.Y, b.Y), Math.Min(c.Y, d.Y)),
            Math.Max(Math.Max(a.X, b.X), Math.Max(c.X, d.X)),
            Math.Max(Math.Max(a.Y, b.Y), Math.Max(c.Y, d.Y)));
    }

    private static float Lerp(float a, float b, float t) => a + (b - a) * t;

    private static double ContrastRatio(TextStyle.RGBA a, TextStyle.RGBA b)
    {
        var la = TextAnimation.RelativeLuminance(a);
        var lb = TextAnimation.RelativeLuminance(b);
        return (Math.Max(la, lb) + 0.05) / (Math.Min(la, lb) + 0.05);
    }

    /// <summary>Mixes the colour toward white (target 1) or black (target 0), keeping alpha.</summary>
    private static TextStyle.RGBA Mix(TextStyle.RGBA c, double target, double amount) => new()
    {
        R = c.R + (target - c.R) * amount,
        G = c.G + (target - c.G) * amount,
        B = c.B + (target - c.B) * amount,
        A = c.A,
    };

    [SupportedOSPlatform("windows")]
    private static IDWriteTextFormat CreateFormat(IDWriteFactory factory, TextStyle style, float fontPx)
    {
        var weight = style.IsBold || FontNameMap.ContainsBold(style.FontName)
            ? FontWeight.Bold
            : FontWeight.Normal;
        var slant = style.IsItalic ? FontStyle.Italic : FontStyle.Normal;
        Exception? last = null;
        foreach (var family in FontNameMap.CandidateFamilies(style.FontName))
        {
            try
            {
                return factory.CreateTextFormat(family, weight, slant, FontStretch.Normal, fontPx);
            }
            catch (Exception ex)
            {
                last = ex;
            }
        }

        throw last ?? new InvalidOperationException("No DirectWrite font family available.");
    }

    [SupportedOSPlatform("windows")]
    private static List<string> ListFamilyNamesCore()
    {
        var names = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
        using var collection = _dwrite!.GetSystemFontCollection(checkForUpdates: false);
        var count = collection.FontFamilyCount;
        for (uint i = 0; i < count; i++)
        {
            using var family = collection.GetFontFamily(i);
            using var familyNames = family.FamilyNames;
            uint index = 0;
            if (!familyNames.FindLocaleName("en-us", out index) && familyNames.Count > 0)
                index = 0;
            if (familyNames.Count == 0)
                continue;
            var name = familyNames.GetString(index);
            if (!string.IsNullOrWhiteSpace(name))
                names.Add(name);
        }

        return [.. names];
    }

    private static bool EnsureFactories()
    {
        lock (Gate)
        {
            if (_ready)
                return true;
            if (_initAttempted)
                return false;
            _initAttempted = true;
            try
            {
                _d2d = D2D.D2D1CreateFactory<ID2D1Factory>(D2DFactoryType.MultiThreaded);
                _dwrite = DWriteApi.DWriteCreateFactory<IDWriteFactory>(DWriteFactoryType.Shared);
                _wic = new IWICImagingFactory();
                _ready = _d2d is not null && _dwrite is not null && _wic is not null;
                return _ready;
            }
            catch
            {
                _ready = false;
                return false;
            }
        }
    }

    private static Color4 ToColor4(TextStyle.RGBA c)
        => new(
            (float)Math.Clamp(c.R, 0, 1),
            (float)Math.Clamp(c.G, 0, 1),
            (float)Math.Clamp(c.B, 0, 1),
            (float)Math.Clamp(c.A, 0, 1));

    // Keep the full DirectWrite layout and stroke geometry, but never materialize
    // a managed video-sized bitmap for a few words changing opacity each frame.
    [SupportedOSPlatform("windows")]
    private static unsafe TextRasterization CopyCenteredBgra(IWICBitmap bitmap, int width, int height)
    {
        using var read = bitmap.Lock(BitmapLockFlags.Read);
        var data = read.Data;
        var stride = checked((int)data.Pitch);
        var source = new ReadOnlySpan<byte>((void*)data.DataPointer, checked((height - 1) * stride + width * 4));
        var (x, y, w, h) = TextRasterBounds.Centered(source, width, height, stride);
        if (w == 0) return new TextRasterization(1, 1, new byte[4]);
        var rowBytes = checked(w * 4);
        var pixels = GC.AllocateUninitializedArray<byte>(checked(rowBytes * h));
        for (var row = 0; row < h; row++)
            source.Slice((y + row) * stride + x * 4, rowBytes).CopyTo(pixels.AsSpan(row * rowBytes));
        Unpremultiply(pixels);
        return new TextRasterization(w, h, pixels);
    }

    [SupportedOSPlatform("windows")]
    private static byte[] CopyStraightBgra(IWICBitmap bitmap, int width, int height)
    {
        var stride = checked(width * 4);
        var pixels = new byte[checked(stride * height)];
        bitmap.CopyPixels((uint)stride, pixels);
        Unpremultiply(pixels);
        return pixels;
    }

    private static void Unpremultiply(byte[] pixels)
    {
        for (var i = 0; i < pixels.Length; i += 4)
        {
            var a = pixels[i + 3];
            if (a == 0)
            {
                pixels[i] = 0;
                pixels[i + 1] = 0;
                pixels[i + 2] = 0;
                continue;
            }
            if (a == 255)
                continue;
            pixels[i] = (byte)Math.Min(255, pixels[i] * 255 / a);
            pixels[i + 1] = (byte)Math.Min(255, pixels[i + 1] * 255 / a);
            pixels[i + 2] = (byte)Math.Min(255, pixels[i + 2] * 255 / a);
        }
    }
}
