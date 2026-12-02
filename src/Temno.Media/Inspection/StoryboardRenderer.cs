using System.Diagnostics;
using System.Globalization;
using System.Text.RegularExpressions;

namespace Temno.Media.Inspection;

/// <param name="Png">The grid, RGB, one image.</param>
/// <param name="TileTimestamps">Each tile's source seconds, in grid order (row-major).</param>
/// <param name="CandidateCount">How many moments were sampled before near-duplicates were dropped.</param>
public sealed record Storyboard(
    byte[] Png,
    IReadOnlyList<double> TileTimestamps,
    int Columns,
    int Rows,
    int TileWidth,
    int TileHeight,
    int CandidateCount);

/// <summary>
/// The inspect_media overview (Mac: Agent/Tools/OverviewRenderer.swift): one storyboard of a video's
/// distinct moments. About 120 moments are sampled across the window, a moment is kept only when its
/// 8x8 mean-luma grid differs from the last kept one by more than 12 (Mac: LumaGrid), the survivors
/// are evened down to 36, and they are laid out six to a row with each tile's time burned in.
/// <para>
/// Each moment is one short ffmpeg run that input-seeks and decodes a single keyframe, so the cost
/// does not grow with the source's length. A moment whose keyframe lies further than half an interval
/// away (the Mac generator's tolerance) is decoded exactly instead. The runs go in parallel.
/// </para>
/// </summary>
public static partial class StoryboardRenderer
{
    public const int DefaultTileWidth = 160;
    public const int DefaultTileHeight = 90;
    public const int MaxColumns = 6;
    public const int MaxTiles = 36;
    public const int CandidateTarget = 120;
    public const float PromoteDiff = 12f;

    /// <summary>The Gateway's tool-result image limits (Temno.Gateway AgentImages): bytes and pixels a side.</summary>
    public const int MaxPngBytes = 1_048_576;
    public const int MaxSide = 4096;

    private const int LumaCells = 8;

    // Smaller tile sizes tried, in order, when a busy grid encodes over MaxPngBytes. The last always fits:
    // 36 tiles at 64x36 is under 250 KB even uncompressed.
    private static readonly (int Width, int Height)[] TileSizes =
        [(160, 90), (128, 72), (112, 63), (96, 54), (80, 45), (64, 36)];

    public static async Task<Storyboard> RenderAsync(
        string mediaPath,
        double startSeconds,
        double? endSeconds,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrEmpty(mediaPath)) throw new ArgumentException("Path is required.", nameof(mediaPath));
        if (!File.Exists(mediaPath)) throw new FileNotFoundException("Media file not found.", mediaPath);

        var info = await new FfmpegMediaProbe().ProbeAsync(mediaPath, cancellationToken).ConfigureAwait(false);
        if (!info.HasVideo) throw new InvalidOperationException("No video stream available.");

        var duration = info.DurationSeconds > 0 ? info.DurationSeconds : (double?)null;
        var start = Math.Max(0, startSeconds);
        var end = endSeconds ?? duration ?? start;
        if (duration is { } d)
        {
            start = Math.Min(start, d);
            end = Math.Min(end, d);
        }
        end = Math.Max(start, end);

        var (candidates, tolerance) = Candidates(start, end);
        var (contentWidth, contentHeight) = Fit(info.Width, info.Height, DefaultTileWidth, DefaultTileHeight);

        var grabs = new Grab?[candidates.Count];
        string? firstError = null;
        using (var gate = new SemaphoreSlim(Math.Clamp(Environment.ProcessorCount / 2, 2, 8)))
        {
            var runs = candidates.Select(async (target, index) =>
            {
                await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
                try
                {
                    var earliest = Math.Max(start, target - tolerance);
                    var latest = Math.Min(end, target + tolerance);
                    var grab = await GrabAsync(mediaPath, target, earliest, latest, contentWidth, contentHeight, cancellationToken)
                        .ConfigureAwait(false);
                    if (grab.Pixels is null) Interlocked.CompareExchange(ref firstError, grab.Error, null);
                    else grabs[index] = grab;
                }
                finally
                {
                    gate.Release();
                }
            }).ToList();
            await Task.WhenAll(runs).ConfigureAwait(false);
        }

        var tiles = SelectDistinct(grabs, start, end, contentWidth, contentHeight);
        if (tiles.Count == 0)
            throw new InvalidOperationException("Could not decode frames for overview."
                + (firstError is null ? "" : " " + firstError));
        tiles = EvenlyDownsample(tiles, MaxTiles);

        foreach (var (tileWidth, tileHeight) in TileSizes)
        {
            var sheet = Compose(tiles, contentWidth, contentHeight, tileWidth, tileHeight);
            var png = await EncodePngAsync(sheet.Rgb, sheet.Width, sheet.Height, cancellationToken).ConfigureAwait(false);
            if (png.Length <= MaxPngBytes || tileWidth == TileSizes[^1].Width)
                return new Storyboard(
                    png, tiles.Select(t => t.Seconds).ToList(), sheet.Columns, sheet.Rows,
                    tileWidth, tileHeight, candidates.Count);
        }
        throw new InvalidOperationException("Overview could not be composed.");
    }

    /// <summary>
    /// Mac: interval max(1 s, span/120), moments at the middle of each interval across the window, and a
    /// tolerance of half an interval either side. A window shorter than half a second gets its midpoint.
    /// </summary>
    internal static (List<double> Times, double Tolerance) Candidates(double start, double end)
    {
        var span = Math.Max(end - start, 0.001);
        var interval = Math.Max(1.0, span / CandidateTarget);
        var times = new List<double>();
        for (var i = 0; ; i++)
        {
            var t = start + interval / 2 + i * interval;
            if (t >= end) break;
            times.Add(t);
        }
        if (times.Count == 0) times.Add(start + Math.Max(0, end - start) / 2);
        return (times, interval / 2);
    }

    /// <summary>The source's shown size fitted inside a tile, aspect kept (the rest is letterbox or pillarbox).</summary>
    internal static (int Width, int Height) Fit(int? sourceWidth, int? sourceHeight, int tileWidth, int tileHeight)
    {
        if (sourceWidth is not > 0 || sourceHeight is not > 0) return (tileWidth, tileHeight);
        var sourceAspect = sourceWidth.Value / (double)sourceHeight.Value;
        var tileAspect = tileWidth / (double)tileHeight;
        return sourceAspect >= tileAspect
            ? (tileWidth, Math.Clamp((int)Math.Round(tileWidth / sourceAspect), 1, tileHeight))
            : (Math.Clamp((int)Math.Round(tileHeight * sourceAspect), 1, tileWidth), tileHeight);
    }

    internal sealed record Grab(double Seconds, byte[]? Pixels, string? Error);

    internal sealed record Tile(double Seconds, byte[] Rgb);

    /// <summary>Mac: a moment that is not later than the last kept one, or looks the same, is dropped.</summary>
    internal static List<Tile> SelectDistinct(IReadOnlyList<Grab?> grabs, double start, double end, int width, int height)
    {
        const double slack = 1e-3;
        var tiles = new List<Tile>();
        float[]? lastGrid = null;
        foreach (var grab in grabs)
        {
            if (grab?.Pixels is not { } rgb) continue;
            if (grab.Seconds < start - slack || grab.Seconds > end + slack) continue;
            if (tiles.Count > 0 && grab.Seconds <= tiles[^1].Seconds) continue;
            var grid = LumaGrid(rgb, width, height);
            if (lastGrid is not null && MeanDiff(grid, lastGrid) <= PromoteDiff) continue;
            lastGrid = grid;
            tiles.Add(new Tile(Math.Clamp(grab.Seconds, start, end), rgb));
        }
        return tiles;
    }

    internal static List<T> EvenlyDownsample<T>(List<T> items, int max)
    {
        if (items.Count <= max) return items;
        var step = items.Count / (double)max;
        return Enumerable.Range(0, max).Select(i => items[(int)(i * step)]).ToList();
    }

    /// <summary>Mac LumaGrid: mean luma (0.299/0.587/0.114, 0-255) of each cell of an 8x8 split of an RGB image.</summary>
    internal static float[] LumaGrid(byte[] rgb, int width, int height)
    {
        var grid = new float[LumaCells * LumaCells];
        for (var cy = 0; cy < LumaCells; cy++)
        {
            var y0 = cy * height / LumaCells;
            var y1 = Math.Max(y0 + 1, (cy + 1) * height / LumaCells);
            for (var cx = 0; cx < LumaCells; cx++)
            {
                var x0 = cx * width / LumaCells;
                var x1 = Math.Max(x0 + 1, (cx + 1) * width / LumaCells);
                double sum = 0;
                var count = 0;
                for (var y = y0; y < Math.Min(y1, height); y++)
                {
                    for (var x = x0; x < Math.Min(x1, width); x++)
                    {
                        var p = (y * width + x) * 3;
                        sum += rgb[p] * 0.299 + rgb[p + 1] * 0.587 + rgb[p + 2] * 0.114;
                        count++;
                    }
                }
                grid[cy * LumaCells + cx] = count == 0 ? 0 : (float)(sum / count);
            }
        }
        return grid;
    }

    internal static float MeanDiff(float[] a, float[] b)
    {
        float diff = 0;
        for (var i = 0; i < a.Length; i++) diff += Math.Abs(a[i] - b[i]);
        return diff / a.Length;
    }

    internal sealed record Sheet(byte[] Rgb, int Width, int Height, int Columns, int Rows);

    internal static Sheet Compose(IReadOnlyList<Tile> tiles, int contentWidth, int contentHeight, int tileWidth, int tileHeight)
    {
        var columns = Math.Min(MaxColumns, tiles.Count);
        var rows = (tiles.Count + columns - 1) / columns;
        var width = columns * tileWidth;
        var height = rows * tileHeight;
        var canvas = new byte[checked(width * height * 3)];

        var (fitWidth, fitHeight) = tileWidth == DefaultTileWidth && tileHeight == DefaultTileHeight
            ? (contentWidth, contentHeight)
            : Fit(contentWidth, contentHeight, tileWidth, tileHeight);

        for (var i = 0; i < tiles.Count; i++)
        {
            var cellX = i % columns * tileWidth;
            var cellY = i / columns * tileHeight;
            var pixels = fitWidth == contentWidth && fitHeight == contentHeight
                ? tiles[i].Rgb
                : Downscale(tiles[i].Rgb, contentWidth, contentHeight, fitWidth, fitHeight);
            var left = cellX + (tileWidth - fitWidth) / 2;
            var top = cellY + (tileHeight - fitHeight) / 2;
            for (var y = 0; y < fitHeight; y++)
                Buffer.BlockCopy(pixels, y * fitWidth * 3, canvas, ((top + y) * width + left) * 3, fitWidth * 3);
            TimestampLabel.Draw(canvas, width, height, cellX, cellY, tileWidth, TimestampLabel.Format(tiles[i].Seconds));
        }
        return new Sheet(canvas, width, height, columns, rows);
    }

    /// <summary>Box-filter downscale of an RGB image; each output pixel averages the source pixels it covers.</summary>
    internal static byte[] Downscale(byte[] rgb, int width, int height, int toWidth, int toHeight)
    {
        var output = new byte[toWidth * toHeight * 3];
        for (var y = 0; y < toHeight; y++)
        {
            var y0 = y * height / toHeight;
            var y1 = Math.Max(y0 + 1, (y + 1) * height / toHeight);
            for (var x = 0; x < toWidth; x++)
            {
                var x0 = x * width / toWidth;
                var x1 = Math.Max(x0 + 1, (x + 1) * width / toWidth);
                int r = 0, g = 0, b = 0, n = 0;
                for (var sy = y0; sy < Math.Min(y1, height); sy++)
                {
                    for (var sx = x0; sx < Math.Min(x1, width); sx++)
                    {
                        var p = (sy * width + sx) * 3;
                        r += rgb[p];
                        g += rgb[p + 1];
                        b += rgb[p + 2];
                        n++;
                    }
                }
                var o = (y * toWidth + x) * 3;
                if (n == 0) continue;
                output[o] = (byte)((r + n / 2) / n);
                output[o + 1] = (byte)((g + n / 2) / n);
                output[o + 2] = (byte)((b + n / 2) / n);
            }
        }
        return output;
    }

    /// <summary>The keyframe at or before the target when it lies in [earliest, latest]; otherwise the exact frame.</summary>
    private static async Task<Grab> GrabAsync(
        string path, double target, double earliest, double latest, int width, int height,
        CancellationToken cancellationToken)
    {
        const double slack = 1e-6;
        var keyframe = await DecodeOneAsync(path, target, keyframeOnly: true, width, height, cancellationToken)
            .ConfigureAwait(false);
        if (keyframe.Pixels is not null && keyframe.Seconds >= earliest - slack && keyframe.Seconds <= latest + slack)
            return keyframe;
        return await DecodeOneAsync(path, target, keyframeOnly: false, width, height, cancellationToken)
            .ConfigureAwait(false);
    }

    /// <summary>
    /// One frame at <paramref name="target"/> as RGB composited over black (Mac draws onto black),
    /// scaled to <paramref name="width"/>x<paramref name="height"/>, with the source second it was decoded at.
    /// <paramref name="keyframeOnly"/> takes the keyframe at or before the target without decoding up to it.
    /// Without -copyts a frame's showinfo time is its container-clock time minus the input seek.
    /// </summary>
    private static async Task<Grab> DecodeOneAsync(
        string path, double target, bool keyframeOnly, int width, int height, CancellationToken cancellationToken)
    {
        var psi = new ProcessStartInfo
        {
            FileName = FFmpegResolver.GetFFmpegPath(),
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        var args = psi.ArgumentList;
        foreach (var a in new[] { "-hide_banner", "-nostdin", "-nostats", "-loglevel", "info" })
            args.Add(a);
        if (keyframeOnly)
        {
            // One thread: frame threading would hold the first keyframe back until later ones arrive.
            foreach (var a in new[] { "-threads", "1", "-skip_frame", "nokey", "-noaccurate_seek" })
                args.Add(a);
        }
        var seek = FfmpegPlaybackDecoder.ShouldEmitInputSeek(target, out var ss);
        if (seek)
        {
            args.Add("-ss");
            args.Add(ss);
        }
        args.Add("-i");
        args.Add(path);
        foreach (var a in new[]
                 {
                     "-map", "0:v:0", "-frames:v", "1",
                     "-vf", $"showinfo,scale={width}:{height}:flags=area,setsar=1,format=rgba",
                     "-fps_mode", "passthrough", "-f", "rawvideo", "pipe:1",
                 })
            args.Add(a);

        using var process = Process.Start(psi)
            ?? throw new InvalidOperationException("Failed to start FFmpeg for the overview.");
        using var registration = ProcessCancellation.KillOnCancellation(process, cancellationToken);
        using var output = new MemoryStream();
        var stdoutTask = process.StandardOutput.BaseStream.CopyToAsync(output, cancellationToken);
        var stderrTask = process.StandardError.ReadToEndAsync(cancellationToken);
        await process.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
        await stdoutTask.ConfigureAwait(false);
        var stderr = await stderrTask.ConfigureAwait(false);

        var frameBytes = width * height * 4;
        if (process.ExitCode != 0 || output.Length < frameBytes)
        {
            var reason = process.ExitCode != 0
                ? $"FFmpeg exited {process.ExitCode}: {LastLine(stderr)}"
                : "no frame at that time";
            return new Grab(target, null, reason);
        }

        var match = ShowInfoTime().Match(stderr);
        var offset = match.Success
            && double.TryParse(match.Groups[1].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var pts)
            && double.IsFinite(pts)
                ? pts
                : 0;
        var seconds = (seek ? double.Parse(ss, CultureInfo.InvariantCulture) : 0) + offset;
        return new Grab(seconds, OverBlack(output.GetBuffer(), width * height), null);
    }

    private static byte[] OverBlack(byte[] rgba, int pixelCount)
    {
        var rgb = new byte[pixelCount * 3];
        for (int i = 0, o = 0; i < pixelCount * 4; i += 4, o += 3)
        {
            var alpha = rgba[i + 3];
            if (alpha == 255)
            {
                rgb[o] = rgba[i];
                rgb[o + 1] = rgba[i + 1];
                rgb[o + 2] = rgba[i + 2];
            }
            else
            {
                rgb[o] = (byte)((rgba[i] * alpha + 127) / 255);
                rgb[o + 1] = (byte)((rgba[i + 1] * alpha + 127) / 255);
                rgb[o + 2] = (byte)((rgba[i + 2] * alpha + 127) / 255);
            }
        }
        return rgb;
    }

    private static string LastLine(string stderr)
    {
        var lines = stderr.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var line = lines.Length == 0 ? "" : lines[^1];
        return line.Length <= 200 ? line : line[..200];
    }

    private static async Task<byte[]> EncodePngAsync(byte[] rgb, int width, int height, CancellationToken cancellationToken)
    {
        var psi = new ProcessStartInfo
        {
            FileName = FFmpegResolver.GetFFmpegPath(),
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        foreach (var a in new[]
                 {
                     "-hide_banner", "-loglevel", "error", "-f", "rawvideo", "-pix_fmt", "rgb24",
                     "-s", $"{width}x{height}", "-i", "pipe:0", "-frames:v", "1",
                     "-c:v", "png", "-pred", "mixed", "-f", "image2pipe", "pipe:1",
                 })
            psi.ArgumentList.Add(a);

        using var process = Process.Start(psi)
            ?? throw new InvalidOperationException("Failed to start FFmpeg for PNG encoding.");
        using var registration = ProcessCancellation.KillOnCancellation(process, cancellationToken);
        using var output = new MemoryStream();
        // Drain both pipes while writing, or ffmpeg can block on a full pipe (FfmpegPngEncoder does the same).
        var stdoutTask = process.StandardOutput.BaseStream.CopyToAsync(output, cancellationToken);
        var stderrTask = process.StandardError.ReadToEndAsync(cancellationToken);
        await process.StandardInput.BaseStream.WriteAsync(rgb, cancellationToken).ConfigureAwait(false);
        process.StandardInput.Close();
        await process.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
        await stdoutTask.ConfigureAwait(false);
        var stderr = await stderrTask.ConfigureAwait(false);

        if (process.ExitCode != 0 || output.Length == 0)
            throw new InvalidOperationException($"FFmpeg PNG encode failed (exit {process.ExitCode}): {LastLine(stderr)}");
        return output.ToArray();
    }

    [GeneratedRegex(@"pts_time:\s*(-?[0-9.]+(?:[eE][-+]?[0-9]+)?)")]
    private static partial Regex ShowInfoTime();
}
