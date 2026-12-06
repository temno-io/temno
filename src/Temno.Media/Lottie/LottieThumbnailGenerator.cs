using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Temno.Core.Export;
using Temno.Core.Lottie;

namespace Temno.Media.Lottie;

/// <summary>
/// Renders Lottie frames into JPEG thumbnails for <see cref="Cache.ThumbnailCache"/> (Media Library
/// cards, list rows, and timeline filmstrips) directly through ThorVG without spawning FFmpeg.
/// </summary>
public sealed class LottieThumbnailGenerator
{
    private readonly ThorVgLottieEngine _engine;

    public LottieThumbnailGenerator(ThorVgLottieEngine? engine = null)
    {
        _engine = engine ?? ThorVgLottieEngine.Shared;
    }

    public async Task GenerateAsync(
        string mediaPath,
        double sourceSeconds,
        int height,
        string outputPath,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrEmpty(mediaPath)) throw new ArgumentException("Media path is required.", nameof(mediaPath));
        if (height <= 0) throw new ArgumentOutOfRangeException(nameof(height), "Height must be positive.");
        if (string.IsNullOrEmpty(outputPath)) throw new ArgumentException("Output path is required.", nameof(outputPath));
        if (!File.Exists(mediaPath)) throw new FileNotFoundException("Lottie file not found.", mediaPath);

        cancellationToken.ThrowIfCancellationRequested();

        if (OperatingSystem.IsWindows())
        {
            await Task.Run(() =>
            {
                cancellationToken.ThrowIfCancellationRequested();
                using var composited = RenderCompositedFrame(mediaPath, sourceSeconds, height, cancellationToken);
                EnsureParentDirectory(outputPath);
                SaveRgbaAsJpegWindows(composited, outputPath);
            }, cancellationToken).ConfigureAwait(false);
            return;
        }

        using var fallbackComposited = RenderCompositedFrame(mediaPath, sourceSeconds, height, cancellationToken);
        EnsureParentDirectory(outputPath);
        var jpegBytes = await FfmpegPngEncoder
            .EncodeStillAsync(fallbackComposited, StillImageFormat.Jpeg, fallbackComposited.Width, fallbackComposited.Height, cancellationToken)
            .ConfigureAwait(false);
        await File.WriteAllBytesAsync(outputPath, jpegBytes, cancellationToken).ConfigureAwait(false);
    }

    private VideoFrame RenderCompositedFrame(string mediaPath, double sourceSeconds, int height, CancellationToken cancellationToken)
    {
        var meta = _engine.Inspect(mediaPath);
        var aspect = meta.Width / (double)Math.Max(1, meta.Height);
        var targetH = Math.Clamp(height, 2, LottieTiming.MaxRenderDimension);
        var targetW = Math.Clamp((int)Math.Round(targetH * aspect), 2, LottieTiming.MaxRenderDimension);
        if ((targetW & 1) == 1) targetW = Math.Min(LottieTiming.MaxRenderDimension, targetW + 1);
        if ((targetH & 1) == 1) targetH = Math.Min(LottieTiming.MaxRenderDimension, targetH + 1);

        using var straight = _engine.RenderFrame(mediaPath, Math.Max(0, sourceSeconds), targetW, targetH);
        cancellationToken.ThrowIfCancellationRequested();

        // Composite transparent Lottie regions over Temno's dark preview neutral ground (#18191E)
        // so both white and dark graphics read clearly in Media Library cards and timeline filmstrips.
        return ThorVgLottieEngine.CompositeOverSolid(straight, 0x18, 0x19, 0x1E);
    }

    private static void EnsureParentDirectory(string outputPath)
    {
        var dir = Path.GetDirectoryName(outputPath);
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);
    }

    [SupportedOSPlatform("windows")]
    private static void SaveRgbaAsJpegWindows(VideoFrame rgba, string outputPath)
    {
        var w = rgba.Width;
        var h = rgba.Height;
        using var bmp = new Bitmap(w, h, PixelFormat.Format32bppRgb);
        var rect = new Rectangle(0, 0, w, h);
        var data = bmp.LockBits(rect, ImageLockMode.WriteOnly, PixelFormat.Format32bppRgb);
        try
        {
            var src = rgba.Data;
            var row = new byte[w * 4];
            for (var y = 0; y < h; y++)
            {
                var srcRow = y * w * 4;
                for (var x = 0; x < w; x++)
                {
                    var si = srcRow + x * 4;
                    var di = x * 4;
                    row[di] = src[si + 2];     // B
                    row[di + 1] = src[si + 1]; // G
                    row[di + 2] = src[si];     // R
                    row[di + 3] = 255;
                }
                Marshal.Copy(row, 0, IntPtr.Add(data.Scan0, y * data.Stride), row.Length);
            }
        }
        finally
        {
            bmp.UnlockBits(data);
        }

        var jpegCodec = ImageCodecInfo.GetImageEncoders()
            .FirstOrDefault(c => c.FormatID == ImageFormat.Jpeg.Guid);
        if (jpegCodec is null)
        {
            bmp.Save(outputPath, ImageFormat.Jpeg);
            return;
        }

        using var encParams = new EncoderParameters(1);
        encParams.Param[0] = new EncoderParameter(Encoder.Quality, 90L);
        bmp.Save(outputPath, jpegCodec, encParams);
    }
}
