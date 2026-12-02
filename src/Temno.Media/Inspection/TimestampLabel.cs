namespace Temno.Media.Inspection;

/// <summary>
/// Burns a storyboard tile's time into its top-left corner: white 5x7 digits on a 65% black box, as
/// the Mac overview does with Core Text. Temno's FFmpeg has no drawtext, so the glyphs are drawn here.
/// </summary>
internal static class TimestampLabel
{
    public const int GlyphHeight = 7;
    public const int Padding = 2;
    public const int BoxHeight = GlyphHeight + 2 * Padding;

    // Rows top to bottom; bit 4 is the leftmost pixel of a 5-wide glyph.
    private static readonly byte[][] Digits =
    [
        [0x0E, 0x11, 0x13, 0x15, 0x19, 0x11, 0x0E], // 0
        [0x04, 0x0C, 0x04, 0x04, 0x04, 0x04, 0x0E], // 1
        [0x0E, 0x11, 0x01, 0x02, 0x04, 0x08, 0x1F], // 2
        [0x1F, 0x02, 0x04, 0x02, 0x01, 0x11, 0x0E], // 3
        [0x02, 0x06, 0x0A, 0x12, 0x1F, 0x02, 0x02], // 4
        [0x1F, 0x10, 0x1E, 0x01, 0x01, 0x11, 0x0E], // 5
        [0x06, 0x08, 0x10, 0x1E, 0x11, 0x11, 0x0E], // 6
        [0x1F, 0x01, 0x02, 0x04, 0x08, 0x08, 0x08], // 7
        [0x0E, 0x11, 0x11, 0x0E, 0x11, 0x11, 0x0E], // 8
        [0x0E, 0x11, 0x11, 0x0F, 0x01, 0x02, 0x0C], // 9
    ];

    private static readonly bool[] ColonRows = [false, true, true, false, true, true, false];

    /// <summary>Mac timeLabel: whole seconds as m:ss, or h:mm:ss from an hour on.</summary>
    public static string Format(double seconds)
    {
        var s = (long)Math.Round(Math.Max(0, seconds), MidpointRounding.AwayFromZero);
        return s >= 3600
            ? $"{s / 3600}:{s % 3600 / 60:00}:{s % 60:00}"
            : $"{s / 60}:{s % 60:00}";
    }

    public static int TextWidth(string text)
    {
        var width = 0;
        foreach (var c in text)
            width += (width == 0 ? 0 : 1) + (c == ':' ? 1 : 5);
        return width;
    }

    /// <summary>Draws <paramref name="text"/> (digits and ':') at the top-left of the cell, clipped to it.</summary>
    public static void Draw(byte[] rgb, int canvasWidth, int canvasHeight, int cellX, int cellY, int cellWidth, string text)
    {
        var boxWidth = Math.Min(cellWidth, TextWidth(text) + 2 * Padding + 2);
        var boxHeight = Math.Min(BoxHeight, canvasHeight - cellY);
        for (var y = cellY; y < cellY + boxHeight; y++)
        {
            for (var x = cellX; x < Math.Min(canvasWidth, cellX + boxWidth); x++)
            {
                var p = (y * canvasWidth + x) * 3;
                rgb[p] = (byte)(rgb[p] * 35 / 100);
                rgb[p + 1] = (byte)(rgb[p + 1] * 35 / 100);
                rgb[p + 2] = (byte)(rgb[p + 2] * 35 / 100);
            }
        }

        var penX = cellX + Padding + 1;
        var penY = cellY + Padding;
        foreach (var c in text)
        {
            if (c == ':')
            {
                for (var row = 0; row < GlyphHeight; row++)
                    if (ColonRows[row]) Plot(rgb, canvasWidth, canvasHeight, cellX + boxWidth, penX, penY + row);
                penX += 2;
                continue;
            }
            if (c is < '0' or > '9') continue;
            var glyph = Digits[c - '0'];
            for (var row = 0; row < GlyphHeight; row++)
                for (var col = 0; col < 5; col++)
                    if ((glyph[row] & (0x10 >> col)) != 0)
                        Plot(rgb, canvasWidth, canvasHeight, cellX + boxWidth, penX + col, penY + row);
            penX += 6;
        }
    }

    private static void Plot(byte[] rgb, int canvasWidth, int canvasHeight, int clipRight, int x, int y)
    {
        if (x < 0 || y < 0 || x >= canvasWidth || x >= clipRight || y >= canvasHeight) return;
        var p = (y * canvasWidth + x) * 3;
        rgb[p] = rgb[p + 1] = rgb[p + 2] = 255;
    }
}
