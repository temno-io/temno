namespace Temno.Media.Text;

internal static class TextRasterBounds
{
    /// <summary>Keep the pivot on the original canvas center, including its half-pixel offset.</summary>
    internal static (int X, int Y, int Width, int Height) Centered(
        ReadOnlySpan<byte> bgra, int width, int height, int stride)
    {
        if (width <= 0 || height <= 0 || stride < (long)width * 4 ||
            bgra.Length < (long)(height - 1) * stride + (long)width * 4)
            return default;

        var left = width;
        var right = -1;
        var top = height;
        var bottom = -1;
        for (var y = 0; y < height; y++)
        {
            var row = bgra.Slice(y * stride, width * 4);
            // Vectorized skip for the transparent margins of a full-size WIC surface.
            if (!row.ContainsAnyExcept((byte)0)) continue;
            int x = 0;
            while (x < width && row[x * 4 + 3] == 0) x++;
            if (x == width) continue;
            left = Math.Min(left, x);
            x = width - 1;
            while (x > right && row[x * 4 + 3] == 0) x--;
            right = Math.Max(right, x);
            top = Math.Min(top, y);
            bottom = y;
        }
        if (right < left) return default;

        // Leave two transparent pixels for bilinear sampling. Preserve the original
        // rounding for odd-sized canvases on both sides of the text.
        var halfW = Math.Max((width + 1) / 2 - left, right + 1 - width / 2) + 2;
        var halfH = Math.Max((height + 1) / 2 - top, bottom + 1 - height / 2) + 2;
        var w = Math.Min(width, halfW * 2 + (width & 1));
        var h = Math.Min(height, halfH * 2 + (height & 1));
        return ((width - w) / 2, (height - h) / 2, w, h);
    }
}
