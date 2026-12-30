using Temno.Core.Models;

namespace Temno.Core.Captions;

/// <summary>
/// Contract for rendering styled text into a pixel buffer. Temno.Core ships
/// no implementation: the real one lives in Temno.Media (DirectWrite on Windows,
/// GDI+ then stick-font fallbacks). Mac: Compositing/TextFrameRenderer.swift.
/// </summary>
public interface ITextRasterizer
{
    /// <summary>
    /// Rasterizes text with the given style onto a transparent canvas of
    /// canvasWidth x canvasHeight pixels. Effective font pixel size =
    /// FontSize * FontScale * (canvasHeight / 1080.0), mirroring Mac
    /// TextLayout's referenceCanvasHeight of 1080.
    /// </summary>
    TextRasterization Rasterize(string text, TextStyle style, int canvasWidth, int canvasHeight);
}

/// <summary>
/// One word of a per-word animated caption: a character range in the rasterized string plus the
/// state it should be drawn with. Mac: TextFrameRenderer.renderPerWord draws each word as its own
/// line with these values applied.
/// </summary>
/// <param name="Start">Index of the word's first character in the rasterized string.</param>
/// <param name="Length">Number of characters in the word.</param>
/// <param name="Opacity">0–1 alpha for this word alone.</param>
/// <param name="Scale">Uniform scale about the word's centre.</param>
/// <param name="OffsetY">Vertical offset in multiples of the font size, positive = down.</param>
/// <param name="Color">Fill colour for this word.</param>
/// <param name="Background">Optional block filled behind the word before it is drawn.</param>
/// <param name="Suffix">
/// Text drawn straight after the run that is not part of the rasterized string: the Typewriter
/// caret. A run of length 0 with a suffix draws the suffix alone at <paramref name="Start"/>.
/// </param>
public readonly record struct TextWordRun(
    int Start,
    int Length,
    double Opacity,
    double Scale,
    double OffsetY,
    TextStyle.RGBA Color,
    TextStyle.RGBA? Background,
    string? Suffix = null);

/// <summary>
/// One sliding Highlight Block pill (<see cref="TextAnimation.MotionSlide"/>): the pill travels from
/// the word at <paramref name="FromStart"/> to the word at <paramref name="ToStart"/> and is drawn
/// <paramref name="Progress"/> of the way there. Equal ranges mean it rests on one word. When
/// <paramref name="ActiveText"/> is set, text is that colour exactly where it lies inside the pill
/// and keeps its own colour outside, so a moving pill wipes the colour across letters instead of
/// fading whole words through grey.
/// </summary>
public readonly record struct TextHighlightPill(
    int FromStart,
    int FromLength,
    int ToStart,
    int ToLength,
    double Progress,
    TextStyle.RGBA Color,
    TextStyle.RGBA? ActiveText = null);

/// <summary>
/// Highlight Block drawing options for one rasterization: the block's look (shape and material) and,
/// for slide motion, the single pill to draw instead of per-word blocks.
/// </summary>
public sealed record TextHighlightOptions(BoxLook? Look, TextHighlightPill? Pill)
{
    /// <summary>Stable text form for raster cache keys.</summary>
    public string Signature()
    {
        var pill = Pill is { } p
            ? string.Create(System.Globalization.CultureInfo.InvariantCulture,
                $"{p.FromStart}:{p.FromLength}>{p.ToStart}:{p.ToLength}@{Math.Round(p.Progress, 4)}#{Rgba(p.Color)}~{(p.ActiveText is { } t ? Rgba(t) : "-")}")
            : "-";
        return $"{BoxLook.Signature(Look)}/{pill}";
    }

    private static string Rgba(TextStyle.RGBA c) => string.Create(System.Globalization.CultureInfo.InvariantCulture,
        $"{Math.Round(c.R, 3)},{Math.Round(c.G, 3)},{Math.Round(c.B, 3)},{Math.Round(c.A, 3)}");
}

/// <summary>
/// Top-down 32-bit BGRA buffer with premultiplied alpha; stride = Width * 4.
/// </summary>
public sealed class TextRasterization
{
    public int Width { get; }

    public int Height { get; }

    public byte[] Bgra { get; }

    public TextRasterization(int width, int height, byte[] bgra)
    {
        if (width <= 0)
            throw new ArgumentOutOfRangeException(nameof(width), "width must be positive");
        if (height <= 0)
            throw new ArgumentOutOfRangeException(nameof(height), "height must be positive");
        ArgumentNullException.ThrowIfNull(bgra);
        if (bgra.Length != checked(width * height * 4))
            throw new ArgumentException("Buffer length must be width * height * 4.", nameof(bgra));
        Width = width;
        Height = height;
        Bgra = bgra;
    }
}
