using Temno.Core.Captions;
using Temno.Core.Models;
using Temno.Media.Text;
using Xunit;

namespace Temno.Core.Tests;

public sealed class CaptionPreviewRasterTests
{
    [Theory]
    [InlineData(32, 16, 15, 7, 13, 5, 6, 6)]
    [InlineData(33, 17, 16, 8, 13, 5, 7, 7)]
    [InlineData(33, 16, 28, 3, 1, 1, 31, 14)]
    [InlineData(63, 19, 0, 18, 0, 0, 63, 19)]
    [InlineData(1, 1, 0, 0, 0, 0, 1, 1)]
    public void CenteredUsesAlphaOnlyAndIgnoresStridePadding(
        int width, int height, int x, int y, int left, int top, int w, int h)
    {
        var stride = width * 4 + 20;
        var data = new byte[stride * height];
        Array.Fill(data, (byte)255);
        for (var row = 0; row < height; row++)
            for (var col = 0; col < width; col++)
                data[row * stride + col * 4 + 3] = 0;
        Assert.Equal((0, 0, 0, 0), TextRasterBounds.Centered(data, width, height, stride));
        data[y * stride + x * 4 + 3] = 1;
        Assert.Equal((left, top, w, h), TextRasterBounds.Centered(data, width, height, stride));
    }

    [Fact]
    public void CenteredIncludesDisconnectedInkWithoutRequiringTrailingRowPadding()
    {
        const int stride = 124;
        var bytes = new byte[20 * stride + 29 * 4];
        bytes[5 * stride + 6 * 4 + 3] = 255;
        bytes[12 * stride + 22 * 4 + 3] = 128;
        Assert.Equal((3, 2, 23, 17), TextRasterBounds.Centered(bytes, 29, 21, stride));
        Assert.Equal((0, 0, 0, 0), TextRasterBounds.Centered(bytes.AsSpan(1), 29, 21, stride));
    }

    [Theory]
    [InlineData(640, 360, "wordReveal", .5, .5, .9, false)]
    [InlineData(641, 361, "wordReveal", .5, .5, .34, true)]
    [InlineData(641, 360, "wordSlide", .03, .06, .4, true)]
    [InlineData(640, 361, "highlightBlock", .97, .91, .44, true)]
    public void CompactDirectWriteMatchesFullCanvasAtEachReveal(
        int width, int height, string preset, double cx, double cy, double wrap, bool decorate)
    {
        if (!OperatingSystem.IsWindows()) return;
        const string text = "Ready for another take";
        var style = new TextStyle
        {
            FontName = "Segoe UI", FontSize = 93,
            Color = new() { R = .15, G = .8, B = .62, A = .83 },
            Shadow = new() { Enabled = decorate, OffsetX = -3, OffsetY = 4, Blur = 7 },
            Background = new() { Enabled = decorate, Color = new() { R = .27, G = .1, B = .4, A = .58 } },
            Border = new() { Enabled = decorate, Color = new() { R = .1, G = .24, B = .73 } }
        };
        var animation = new TextAnimation
        {
            Preset = preset, PerWordFrames = 6, Highlight = new() { R = .96, G = .4, B = .2, A = .9 }
        };
        var timings = text.Split(' ').Select((word, i) =>
            new WordTiming { Text = word, StartFrame = i * 11, EndFrame = i * 11 + 8 }).ToArray();
        foreach (var frame in new[] { 1, 4, 6, 11, 12, 15, 25, 35, 43 })
        {
            var state = TextAnimator.Evaluate(animation, text, frame, 44, timings, style.Color);
            var runs = state.Words!.Select(w =>
                new TextWordRun(w.Start, w.Length, w.Opacity, w.Scale, w.OffsetY, w.Color, w.Background)).ToArray();
            Assert.True(DirectWriteTextRasterizer.TryRasterize(text, style, width, height, cx, cy, wrap, 1, runs, null, out var full));
            Assert.True(DirectWriteTextRasterizer.TryRasterize(text, style, width, height, cx, cy, wrap, 1, runs, null, out var compact, compact: true));
            Assert.Equal((width, height), (full.Width, full.Height));
            AssertCrop(full, compact);
        }
    }

    [Fact]
    public void EmptyDirectWriteResultIsOneTransparentPixel()
    {
        if (!OperatingSystem.IsWindows()) return;
        Assert.True(DirectWriteTextRasterizer.TryRasterize(" ", new TextStyle(), 321, 180,
            .5, .5, 1, 1, null, null, out var empty, compact: true));
        Assert.Equal((1, 1), (empty.Width, empty.Height));
        Assert.Equal(new byte[4], empty.Bgra);
    }

    private static void AssertCrop(TextRasterization full, TextRasterization compact)
    {
        // Count empty pixels from the nearest edge independently on each axis.
        var (w, h) = (full.Width, full.Height);
        int dx = w, dy = h;
        for (var i = 0; i < w * h; i++)
        {
            if (full.Bgra[i * 4 + 3] == 0) continue;
            dx = Math.Min(dx, Math.Min(i % w, w - 1 - i % w));
            dy = Math.Min(dy, Math.Min(i / w, h - 1 - i / w));
        }
        if (dx == w)
        {
            Assert.Equal((1, 1), (compact.Width, compact.Height));
            Assert.Equal(new byte[4], compact.Bgra);
            return;
        }
        dx = Math.Max(0, dx - 2 - (w & 1));
        dy = Math.Max(0, dy - 2 - (h & 1));
        Assert.Equal((w - 2 * dx, h - 2 * dy), (compact.Width, compact.Height));
        var stride = compact.Width * 4;
        Assert.Equal(stride * compact.Height, compact.Bgra.Length);
        for (var y = 0; y < compact.Height; y++)
            Assert.True(full.Bgra.AsSpan(((y + dy) * w + dx) * 4, stride)
                .SequenceEqual(compact.Bgra.AsSpan(y * stride, stride)), $"BGRA differs at row {y}.");
    }
}
