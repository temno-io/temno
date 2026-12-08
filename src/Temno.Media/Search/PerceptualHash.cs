using System.Numerics;

namespace Temno.Media.Search;

/// <summary>
/// Compact 64-bit perceptual frame fingerprints for rapid first-pass visual matching:
/// global difference hash (dHash), global DCT perceptual hash (pHash), and center-ROI dHash
/// to preserve central HUD/banner features (e.g. fighting-game K.O. overlays) across varied stages.
/// </summary>
public readonly record struct PerceptualFrameHash(
    ulong DHash,
    ulong PHash,
    ulong CenterDHash)
{
    public double SimilarityTo(PerceptualFrameHash other)
        => PerceptualHash.CombinedSimilarity(this, other);
}

/// <summary>
/// Fast, deterministic 64-bit perceptual hashing (dHash + DCT pHash + region dHash) and
/// Hamming-distance similarity over decoded RGBA/BGRA <see cref="VideoFrame"/>s.
/// </summary>
public static class PerceptualHash
{
    private const double RedLuma = 0.2126;
    private const double GreenLuma = 0.7152;
    private const double BlueLuma = 0.0722;

    private const int DHashWidth = 9;
    private const int DHashHeight = 8;
    private const int PHashSampleSize = 32;
    private const int PHashLowFreqSize = 8;

    // Center 60% width x 50% height region where game HUD/title banners typically appear.
    private const double CenterRoiX = 0.20;
    private const double CenterRoiY = 0.25;
    private const double CenterRoiW = 0.60;
    private const double CenterRoiH = 0.50;

    // Precomputed Type-II DCT cosine table for 32-point transform, rows 0..8 (index 8 used for 64th AC bit).
    private static readonly double[,] DctCosine = BuildDctTable();

    /// <summary>Computes global dHash, global pHash, and center-ROI dHash for a frame.</summary>
    public static PerceptualFrameHash Compute(VideoFrame frame)
    {
        ValidateFrame(frame, out var redIndex, out var blueIndex);
        var dHash = ComputeRegionDHashCore(frame, redIndex, blueIndex, 0.0, 0.0, 1.0, 1.0);
        var pHash = ComputePHashCore(frame, redIndex, blueIndex);
        var centerDHash = ComputeRegionDHashCore(frame, redIndex, blueIndex, CenterRoiX, CenterRoiY, CenterRoiW, CenterRoiH);
        return new PerceptualFrameHash(dHash, pHash, centerDHash);
    }

    /// <summary>Computes a 64-bit horizontal gradient difference hash (9x8 grayscale grid).</summary>
    public static ulong ComputeDHash(VideoFrame frame)
    {
        ValidateFrame(frame, out var redIndex, out var blueIndex);
        return ComputeRegionDHashCore(frame, redIndex, blueIndex, 0.0, 0.0, 1.0, 1.0);
    }

    /// <summary>Computes a 64-bit dHash focused on the central ROI (x: 20%..80%, y: 25%..75%).</summary>
    public static ulong ComputeCenterDHash(VideoFrame frame)
    {
        ValidateFrame(frame, out var redIndex, out var blueIndex);
        return ComputeRegionDHashCore(frame, redIndex, blueIndex, CenterRoiX, CenterRoiY, CenterRoiW, CenterRoiH);
    }

    /// <summary>Computes a 64-bit dHash on a normalized region [0..1] of the frame.</summary>
    public static ulong ComputeRegionDHash(
        VideoFrame frame,
        double xFrac,
        double yFrac,
        double wFrac,
        double hFrac)
    {
        ValidateFrame(frame, out var redIndex, out var blueIndex);
        var x = Math.Clamp(xFrac, 0.0, 1.0);
        var y = Math.Clamp(yFrac, 0.0, 1.0);
        var w = Math.Clamp(wFrac, 1e-4, 1.0 - x);
        var h = Math.Clamp(hFrac, 1e-4, 1.0 - y);
        return ComputeRegionDHashCore(frame, redIndex, blueIndex, x, y, w, h);
    }

    /// <summary>Computes a 64-bit low-frequency 2-D DCT perceptual hash (32x32 grayscale -> 8x8 AC DCT).</summary>
    public static ulong ComputePHash(VideoFrame frame)
    {
        ValidateFrame(frame, out var redIndex, out var blueIndex);
        return ComputePHashCore(frame, redIndex, blueIndex);
    }

    /// <summary>Bitwise Hamming distance in [0..64].</summary>
    public static int HammingDistance(ulong a, ulong b)
        => BitOperations.PopCount(a ^ b);

    /// <summary>Normalized similarity in [0..1] derived from Hamming distance.</summary>
    public static double Similarity(ulong a, ulong b)
        => 1.0 - HammingDistance(a, b) / 64.0;

    /// <summary>
    /// Combines global dHash/pHash similarity with center-ROI dHash similarity so both
    /// full-frame matches and recurring central HUD/overlay screens score well.
    /// </summary>
    public static double CombinedSimilarity(PerceptualFrameHash a, PerceptualFrameHash b)
    {
        var dSim = Similarity(a.DHash, b.DHash);
        var pSim = Similarity(a.PHash, b.PHash);
        var cSim = Similarity(a.CenterDHash, b.CenterDHash);
        var globalSim = 0.45 * dSim + 0.55 * pSim;
        var centerBlend = 0.35 * globalSim + 0.65 * cSim;
        return Math.Clamp(Math.Max(globalSim, centerBlend), 0.0, 1.0);
    }

    private static ulong ComputeRegionDHashCore(
        VideoFrame frame,
        int redIndex,
        int blueIndex,
        double xFrac,
        double yFrac,
        double wFrac,
        double hFrac)
    {
        Span<double> grid = stackalloc double[DHashWidth * DHashHeight];
        SampleGrayscaleGrid(frame, redIndex, blueIndex, xFrac, yFrac, wFrac, hFrac, DHashWidth, DHashHeight, grid);

        ulong hash = 0;
        var bit = 0;
        for (var y = 0; y < DHashHeight; y++)
        {
            var row = y * DHashWidth;
            for (var x = 0; x < DHashWidth - 1; x++)
            {
                if (grid[row + x] > grid[row + x + 1])
                    hash |= 1UL << bit;
                bit++;
            }
        }

        return hash;
    }

    private static ulong ComputePHashCore(VideoFrame frame, int redIndex, int blueIndex)
    {
        Span<double> pixels = stackalloc double[PHashSampleSize * PHashSampleSize];
        SampleGrayscaleGrid(frame, redIndex, blueIndex, 0.0, 0.0, 1.0, 1.0, PHashSampleSize, PHashSampleSize, pixels);

        // Separable 2-D DCT-II: compute 9 frequency bins horizontally (0..8) and 8 vertically (0..7).
        const int horizBins = PHashLowFreqSize + 1;
        Span<double> rowDct = stackalloc double[PHashSampleSize * horizBins];
        for (var y = 0; y < PHashSampleSize; y++)
        {
            var srcRow = y * PHashSampleSize;
            var dstRow = y * horizBins;
            for (var u = 0; u < horizBins; u++)
            {
                var sum = 0.0;
                for (var x = 0; x < PHashSampleSize; x++)
                    sum += pixels[srcRow + x] * DctCosine[u, x];
                rowDct[dstRow + u] = sum;
            }
        }

        // Collect 64 pure AC coefficients: (v, u) in 8x8 excluding DC (0, 0), replacing (0, 0) with (0, 8).
        Span<double> coeffs = stackalloc double[64];
        Span<double> sorted = stackalloc double[64];
        for (var v = 0; v < PHashLowFreqSize; v++)
        {
            for (var u = 0; u < PHashLowFreqSize; u++)
            {
                var srcU = (v == 0 && u == 0) ? PHashLowFreqSize : u;
                var sum = 0.0;
                for (var y = 0; y < PHashSampleSize; y++)
                    sum += rowDct[y * horizBins + srcU] * DctCosine[v, y];
                var idx = v * PHashLowFreqSize + u;
                coeffs[idx] = sum;
                sorted[idx] = sum;
            }
        }

        sorted.Sort();
        var median = 0.5 * (sorted[31] + sorted[32]);

        ulong hash = 0;
        for (var i = 0; i < 64; i++)
        {
            if (coeffs[i] > median)
                hash |= 1UL << i;
        }

        return hash;
    }

    private static void SampleGrayscaleGrid(
        VideoFrame frame,
        int redIndex,
        int blueIndex,
        double xFrac,
        double yFrac,
        double wFrac,
        double hFrac,
        int gridW,
        int gridH,
        Span<double> output)
    {
        var width = frame.Width;
        var height = frame.Height;
        var data = frame.Data;

        var roiX = xFrac * width;
        var roiY = yFrac * height;
        var roiW = Math.Max(1.0, wFrac * width);
        var roiH = Math.Max(1.0, hFrac * height);

        var cellW = roiW / gridW;
        var cellH = roiH / gridH;

        // Area-box subsample up to 4x4 taps per cell to keep large 1080p/4K frames sub-millisecond
        // while staying smooth and anti-aliased.
        var tapsX = Math.Clamp((int)Math.Ceiling(cellW), 1, 4);
        var tapsY = Math.Clamp((int)Math.Ceiling(cellH), 1, 4);
        var invTaps = 1.0 / (tapsX * tapsY);

        for (var gy = 0; gy < gridH; gy++)
        {
            var cellY0 = roiY + gy * cellH;
            for (var gx = 0; gx < gridW; gx++)
            {
                var cellX0 = roiX + gx * cellW;
                var sum = 0.0;
                for (var ty = 0; ty < tapsY; ty++)
                {
                    var sy = Math.Clamp((int)(cellY0 + (ty + 0.5) * cellH / tapsY), 0, height - 1);
                    var rowOffset = sy * width * 4;
                    for (var tx = 0; tx < tapsX; tx++)
                    {
                        var sx = Math.Clamp((int)(cellX0 + (tx + 0.5) * cellW / tapsX), 0, width - 1);
                        var idx = rowOffset + sx * 4;
                        sum += data[idx + redIndex] * RedLuma
                            + data[idx + 1] * GreenLuma
                            + data[idx + blueIndex] * BlueLuma;
                    }
                }

                output[gy * gridW + gx] = sum * invTaps;
            }
        }
    }

    private static void ValidateFrame(VideoFrame frame, out int redIndex, out int blueIndex)
    {
        ArgumentNullException.ThrowIfNull(frame);
        if (frame.Width <= 0 || frame.Height <= 0)
            throw new ArgumentOutOfRangeException(nameof(frame), "Perceptual hashes require positive frame dimensions.");

        var requiredLength = checked(frame.Width * frame.Height * 4);
        if (frame.Data.Length < requiredLength)
            throw new ArgumentException("Frame data is smaller than its declared RGBA/BGRA dimensions.", nameof(frame));

        var format = frame.PixelFormat.Trim();
        var isRgba = string.Equals(format, "rgba", StringComparison.OrdinalIgnoreCase);
        var isBgra = string.Equals(format, "bgra", StringComparison.OrdinalIgnoreCase);
        if (!isRgba && !isBgra)
            throw new NotSupportedException($"Perceptual hashes require RGBA or BGRA frames, not '{frame.PixelFormat}'.");

        redIndex = isRgba ? 0 : 2;
        blueIndex = isRgba ? 2 : 0;
    }

    private static double[,] BuildDctTable()
    {
        var table = new double[PHashLowFreqSize + 1, PHashSampleSize];
        for (var k = 0; k <= PHashLowFreqSize; k++)
        {
            var scale = k == 0 ? Math.Sqrt(1.0 / PHashSampleSize) : Math.Sqrt(2.0 / PHashSampleSize);
            for (var n = 0; n < PHashSampleSize; n++)
                table[k, n] = scale * Math.Cos(Math.PI * (2.0 * n + 1.0) * k / (2.0 * PHashSampleSize));
        }

        return table;
    }
}
