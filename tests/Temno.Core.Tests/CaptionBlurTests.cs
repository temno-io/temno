using Temno.Media.Text;
using Xunit;

namespace Temno.Core.Tests;

public sealed class CaptionBlurTests
{
    [Theory]
    [InlineData(1, 1, 1.0)]
    [InlineData(1, 27, 3.0)]
    [InlineData(35, 1, 1.5)]
    [InlineData(3, 5, 7.0)]
    [InlineData(17, 11, 0.3)]
    [InlineData(75, 31, 4.0)]
    [InlineData(1177, 149, 4.0)]
    public void BlackShadowMatchesSixQuantizedPassesWithTransparentEdges(int width, int height, double sigma)
    {
        var pixels = new byte[width * height * 4 + 13];
        var random = new Random(379);
        for (var i = 0; i < width * height; i++)
            pixels[i * 4 + 3] = (byte)random.Next(256);
        pixels[3] = pixels[width * height * 4 - 1] = 255;
        pixels.AsSpan(width * height * 4).Fill(0xad);
        Compare(pixels, width, height, sigma);
    }

    [Theory]
    [InlineData(0, 0)]
    [InlineData(1, 121)]
    [InlineData(2, 246)]
    public void SingleColouredPixelWithZeroAlphaUsesAllChannels(int channel, int pixel)
    {
        const int width = 19, height = 13;
        var pixels = new byte[width * height * 4];
        pixels[4 * pixel + channel] = 255;
        pixels[4 * 16 + 3] = 111;
        Compare(pixels, width, height, 1);
        Assert.True(pixels[4 * pixel + channel] > 0);
    }

    [Fact]
    public void ReusedScratchDoesNotLeakBetweenBlackAndColouredPasses()
    {
        var random = new Random(811);
        for (var pass = 0; pass < 12; pass++)
        {
            var width = 31 + pass % 3;
            const int height = 27;
            var pixels = new byte[width * height * 4];
            if (pass % 3 == 0)
                random.NextBytes(pixels);
            else if (pass % 3 == 1)
                pixels[3] = 255;
            Compare(pixels, width, height, 1 + pass % 4);
            Compare(pixels, width, height, .7);
        }
    }

    [Fact]
    public void ZeroSigmaLeavesPixelsAloneAndShortBufferIsRejected()
    {
        var pixels = new byte[] { 3, 7, 1, 200 };
        var before = (byte[])pixels.Clone();
        TextBlur.BlurPremultiplied(pixels, 1, 1, 0);
        Assert.Equal(before, pixels);
        Assert.Throws<ArgumentException>(() => TextBlur.BlurPremultiplied(pixels, 1, 2, 1));
    }

    private static void Compare(byte[] pixels, int width, int height, double sigma)
    {
        var expected = (byte[])pixels.Clone();
        var r = TextBlur.BoxRadiusFor(sigma);
        // Direct convolution, independent of both sliding-window implementations.
        for (var pass = 0; pass < 6; pass++)
        {
            var src = (byte[])expected.Clone();
            var horizontal = pass % 2 == 0;
            for (var y = 0; y < height; y++)
            for (var x = 0; x < width; x++)
            for (var c = 0; c < 4; c++)
            {
                var sum = 0;
                for (var j = -r; j <= r; j++)
                {
                    var sx = horizontal ? x + j : x;
                    var sy = horizontal ? y : y + j;
                    if ((uint)sx < width && (uint)sy < height)
                        sum += src[(sy * width + sx) * 4 + c];
                }
                expected[(y * width + x) * 4 + c] = (byte)(sum / (2 * r + 1));
            }
        }
        TextBlur.BlurPremultiplied(pixels, width, height, sigma);
        Assert.Equal(expected, pixels);
    }
}
