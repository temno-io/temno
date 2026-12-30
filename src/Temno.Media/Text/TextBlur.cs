using System.Buffers;
using System.Numerics;
using System.Runtime.InteropServices;

namespace Temno.Media.Text;

/// <summary>
/// Separable Gaussian approximation (three box passes per axis) over a premultiplied BGRA buffer.
/// Premultiplied input keeps soft edges free of dark fringes. Used for caption shadows and glows.
/// </summary>
internal static class TextBlur
{
    /// <summary>Box radius whose three-pass variance r(r+1) best matches <paramref name="sigma"/>².</summary>
    public static int BoxRadiusFor(double sigma)
    {
        if (!(sigma > 0) || !double.IsFinite(sigma)) return 0;
        var r = (int)Math.Round(Math.Sqrt(sigma * sigma + 0.25) - 0.5);
        return Math.Max(1, r);
    }

    /// <summary>Blurs <paramref name="pixels"/> (width × height × 4, premultiplied) in place.</summary>
    public static void BlurPremultiplied(byte[] pixels, int width, int height, double sigma)
    {
        ArgumentNullException.ThrowIfNull(pixels);
        if (width <= 0 || height <= 0) return;
        var bytes = checked(width * height * 4);
        if (pixels.Length < bytes) throw new ArgumentException("Buffer too small.", nameof(pixels));
        var r = BoxRadiusFor(sigma);
        if (r <= 0) return;

        var alphaOnly = IsBlack(pixels.AsSpan(0, bytes));
        var scratch = ArrayPool<byte>.Shared.Rent(alphaOnly ? bytes / 4 : bytes);
        try
        {
            for (var pass = 0; pass < 3; pass++)
            {
                if (alphaOnly)
                {
                    // Black shadows stay black in every pass. Only the intermediate alpha
                    // needs storage, with the original integer truncation at each axis.
                    for (var y = 0; y < height; y++)
                        AlphaLine(pixels, y * width * 4 + 3, 4, scratch, y * width, 1, width, r);
                    for (var x = 0; x < width; x++)
                        AlphaLine(scratch, x, width, pixels, x * 4 + 3, width * 4, height, r);
                }
                else
                {
                    BoxHorizontal(pixels, scratch, width, height, r);
                    BoxVertical(scratch, pixels, width, height, r);
                }
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(scratch);
        }
    }

    private static bool IsBlack(ReadOnlySpan<byte> bgra)
    {
        // Test the actual colour bytes, even on pixels with alpha zero.
        var pixels = MemoryMarshal.Cast<byte, uint>(bgra);
        var rgbMask = BitConverter.IsLittleEndian ? 0x00ffffffu : 0xffffff00u;
        var mask = new Vector<uint>(rgbMask);
        var i = 0;
        for (; i <= pixels.Length - Vector<uint>.Count; i += Vector<uint>.Count)
            if ((new Vector<uint>(pixels[i..]) & mask) != Vector<uint>.Zero) return false;
        for (; i < pixels.Length; i++)
            if ((pixels[i] & rgbMask) != 0) return false;
        return true;
    }

    private static void AlphaLine(byte[] src, int input, int inputStride,
        byte[] dst, int output, int outputStride, int count, int r)
    {
        // Transparent padding contributes nothing to the sum but still counts in the divisor.
        var window = 2 * r + 1;
        var sum = 0;
        for (var i = 0; i < r && i < count; i++)
            sum += src[input + i * inputStride];
        for (var i = 0; i < count; i++)
        {
            if (i < count - r) sum += src[input + (i + r) * inputStride];
            if (i > r) sum -= src[input + (i - r - 1) * inputStride];
            dst[output + i * outputStride] = (byte)(sum / window);
        }
    }

    private static void BoxHorizontal(byte[] src, byte[] dst, int w, int h, int r)
    {
        var window = 2 * r + 1;
        for (var y = 0; y < h; y++)
        {
            var row = y * w * 4;
            int s0 = 0, s1 = 0, s2 = 0, s3 = 0;
            // Prime the window with clamped-to-transparent edges (out-of-range samples are 0).
            for (var i = 0; i <= r && i < w; i++)
            {
                var p = row + i * 4;
                s0 += src[p]; s1 += src[p + 1]; s2 += src[p + 2]; s3 += src[p + 3];
            }
            for (var x = 0; x < w; x++)
            {
                var o = row + x * 4;
                dst[o] = (byte)(s0 / window);
                dst[o + 1] = (byte)(s1 / window);
                dst[o + 2] = (byte)(s2 / window);
                dst[o + 3] = (byte)(s3 / window);

                var add = x + r + 1;
                if (add < w)
                {
                    var p = row + add * 4;
                    s0 += src[p]; s1 += src[p + 1]; s2 += src[p + 2]; s3 += src[p + 3];
                }
                var sub = x - r;
                if (sub >= 0)
                {
                    var p = row + sub * 4;
                    s0 -= src[p]; s1 -= src[p + 1]; s2 -= src[p + 2]; s3 -= src[p + 3];
                }
            }
        }
    }

    private static void BoxVertical(byte[] src, byte[] dst, int w, int h, int r)
    {
        var window = 2 * r + 1;
        var stride = w * 4;
        for (var x = 0; x < w; x++)
        {
            var col = x * 4;
            int s0 = 0, s1 = 0, s2 = 0, s3 = 0;
            for (var i = 0; i <= r && i < h; i++)
            {
                var p = i * stride + col;
                s0 += src[p]; s1 += src[p + 1]; s2 += src[p + 2]; s3 += src[p + 3];
            }
            for (var y = 0; y < h; y++)
            {
                var o = y * stride + col;
                dst[o] = (byte)(s0 / window);
                dst[o + 1] = (byte)(s1 / window);
                dst[o + 2] = (byte)(s2 / window);
                dst[o + 3] = (byte)(s3 / window);

                var add = y + r + 1;
                if (add < h)
                {
                    var p = add * stride + col;
                    s0 += src[p]; s1 += src[p + 1]; s2 += src[p + 2]; s3 += src[p + 3];
                }
                var sub = y - r;
                if (sub >= 0)
                {
                    var p = sub * stride + col;
                    s0 -= src[p]; s1 -= src[p + 1]; s2 -= src[p + 2]; s3 -= src[p + 3];
                }
            }
        }
    }
}
