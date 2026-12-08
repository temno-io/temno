using Temno.Media;
using Temno.Media.Search;
using Xunit;

namespace Temno.Core.Tests.Search;

public sealed class PerceptualHashTests
{
    [Fact]
    public void Compute_IsDeterministicAndIdenticalForRgbaAndBgra()
    {
        using var rgba = CreatePatternFrame(128, 72, seed: 17, bgra: false, withBanner: true);
        using var bgra = CreatePatternFrame(128, 72, seed: 17, bgra: true, withBanner: true);

        var first = PerceptualHash.Compute(rgba);
        var second = PerceptualHash.Compute(rgba);
        var fromBgra = PerceptualHash.Compute(bgra);

        Assert.Equal(first, second);
        Assert.Equal(first, fromBgra);
        Assert.Equal(1.0, first.SimilarityTo(fromBgra), 12);
    }

    [Fact]
    public void HammingDistance_AndSimilarity_MatchExpectedBitCounts()
    {
        Assert.Equal(0, PerceptualHash.HammingDistance(0xF0F0UL, 0xF0F0UL));
        Assert.Equal(1.0, PerceptualHash.Similarity(0xF0F0UL, 0xF0F0UL), 12);
        Assert.Equal(64, PerceptualHash.HammingDistance(0UL, ulong.MaxValue));
        Assert.Equal(0.0, PerceptualHash.Similarity(0UL, ulong.MaxValue), 12);
        Assert.Equal(1, PerceptualHash.HammingDistance(0UL, 1UL << 19));
        Assert.Equal(63.0 / 64.0, PerceptualHash.Similarity(0UL, 1UL << 19), 12);
    }

    [Fact]
    public void DHashAndPHash_AreRobustToUniformBrightnessShift()
    {
        using var original = CreatePatternFrame(160, 90, seed: 42, bgra: false, withBanner: false, brightnessOffset: 0);
        using var brighter = CreatePatternFrame(160, 90, seed: 42, bgra: false, withBanner: false, brightnessOffset: 30);

        var h1 = PerceptualHash.Compute(original);
        var h2 = PerceptualHash.Compute(brighter);

        Assert.True(PerceptualHash.HammingDistance(h1.DHash, h2.DHash) <= 4,
            $"Expected dHash Hamming <= 4 after uniform brightness shift, got {PerceptualHash.HammingDistance(h1.DHash, h2.DHash)}.");
        Assert.True(PerceptualHash.HammingDistance(h1.PHash, h2.PHash) <= 4,
            $"Expected pHash Hamming <= 4 after uniform brightness shift, got {PerceptualHash.HammingDistance(h1.PHash, h2.PHash)}.");
        Assert.True(h1.SimilarityTo(h2) >= 0.90);
    }

    [Fact]
    public void CenterDHash_PreservesSharedHudBannerAcrossDifferentBackgrounds()
    {
        using var koStageA = CreatePatternFrame(256, 256, seed: 101, bgra: false, withBanner: true);
        using var koStageB = CreatePatternFrame(256, 256, seed: 202, bgra: false, withBanner: true);
        using var plainStageB = CreatePatternFrame(256, 256, seed: 202, bgra: false, withBanner: false);
        using var plainStageC = CreatePatternFrame(256, 256, seed: 303, bgra: false, withBanner: false);

        var refHash = PerceptualHash.Compute(koStageA);
        var koHash = PerceptualHash.Compute(koStageB);
        var plainBHash = PerceptualHash.Compute(plainStageB);
        var plainCHash = PerceptualHash.Compute(plainStageC);

        var koCenterSim = PerceptualHash.Similarity(refHash.CenterDHash, koHash.CenterDHash);
        var plainBCenterSim = PerceptualHash.Similarity(refHash.CenterDHash, plainBHash.CenterDHash);
        var plainCCenterSim = PerceptualHash.Similarity(refHash.CenterDHash, plainCHash.CenterDHash);

        Assert.True(koCenterSim >= 0.85, $"Expected center-ROI dHash similarity >= 0.85 for matching banner, got {koCenterSim:F3}.");
        Assert.True(koCenterSim > plainBCenterSim + 0.15,
            $"Expected banner center similarity ({koCenterSim:F3}) to beat non-banner ({plainBCenterSim:F3}).");
        Assert.True(refHash.SimilarityTo(koHash) > refHash.SimilarityTo(plainCHash));
    }

    [Fact]
    public void Compute_HandlesEdgeDimensionsAndRejectsInvalidFrames()
    {
        using var tiny = new VideoFrame(1, 1, [10, 20, 30, 255], "rgba");
        _ = PerceptualHash.Compute(tiny);

        using var nonSquare = new VideoFrame(5, 3, new byte[5 * 3 * 4], "bgra");
        _ = PerceptualHash.Compute(nonSquare);

        Assert.Throws<ArgumentNullException>(() => PerceptualHash.Compute(null!));
        Assert.Throws<ArgumentOutOfRangeException>(() => PerceptualHash.Compute(new VideoFrame(0, 4, [], "rgba")));
        Assert.Throws<ArgumentException>(() => PerceptualHash.Compute(new VideoFrame(4, 4, new byte[8], "rgba")));
        Assert.Throws<NotSupportedException>(() => PerceptualHash.Compute(new VideoFrame(2, 2, new byte[16], "yuv420p")));
    }

    internal static VideoFrame CreatePatternFrame(
        int width,
        int height,
        int seed,
        bool bgra = false,
        bool withBanner = false,
        int brightnessOffset = 0)
    {
        var data = new byte[width * height * 4];
        var phaseX = (seed % 7) + 1;
        var phaseY = ((seed / 7) % 5) + 1;
        var invert = (seed % 2) == 1;

        for (var y = 0; y < height; y++)
        {
            var ny = (double)y / Math.Max(1, height - 1);
            for (var x = 0; x < width; x++)
            {
                var nx = (double)x / Math.Max(1, width - 1);
                var wave = 0.5 + 0.5 * Math.Sin((nx * phaseX + ny * phaseY) * Math.PI * 2.0 + seed);
                if (invert) wave = 1.0 - wave;

                var r = (int)Math.Round((40 + 130 * wave) + brightnessOffset);
                var g = (int)Math.Round((30 + 110 * (invert ? nx : 1.0 - nx)) + brightnessOffset);
                var b = (int)Math.Round((50 + 120 * (invert ? 1.0 - ny : ny)) + brightnessOffset);

                if (withBanner && nx is >= 0.22 and <= 0.78 && ny is >= 0.32 and <= 0.68)
                {
                    // Bold high-contrast striped central banner simulating a fighting-game K.O. overlay.
                    var inBorder = nx <= 0.25 || nx >= 0.75 || ny <= 0.36 || ny >= 0.64;
                    var inLetterK = nx is >= 0.30 and <= 0.44 && (nx <= 0.34 || Math.Abs((ny - 0.50) - (nx - 0.34)) < 0.05 || Math.Abs((ny - 0.50) + (nx - 0.34)) < 0.05);
                    var inLetterO = nx is >= 0.54 and <= 0.70 && ny is >= 0.40 and <= 0.60 && (nx <= 0.58 || nx >= 0.66 || ny <= 0.44 || ny >= 0.56);
                    if (inBorder)
                    {
                        r = 250; g = 215; b = 40;
                    }
                    else if (inLetterK || inLetterO)
                    {
                        r = 255; g = 255; b = 255;
                    }
                    else
                    {
                        r = 185; g = 20; b = 20;
                    }
                }

                var cr = (byte)Math.Clamp(r, 0, 255);
                var cg = (byte)Math.Clamp(g, 0, 255);
                var cb = (byte)Math.Clamp(b, 0, 255);
                var idx = (y * width + x) * 4;
                data[idx] = bgra ? cb : cr;
                data[idx + 1] = cg;
                data[idx + 2] = bgra ? cr : cb;
                data[idx + 3] = 255;
            }
        }

        return new VideoFrame(width, height, data, bgra ? "bgra" : "rgba");
    }
}
