using System.Numerics;
using System.Runtime.InteropServices;
using Temno.Core.Models;

namespace Temno.Core.Editing;

/// <summary>
/// The pixel window a mask is rasterised over. Masks are defined on the clip's full source picture
/// (<see cref="PictureWidth"/> x <see cref="PictureHeight"/> pixels at the decoded resolution); the
/// frame actually drawn may be a cropped part of it starting at (<see cref="OffsetX"/>,
/// <see cref="OffsetY"/>) and <see cref="Width"/> x <see cref="Height"/> pixels in size.
/// </summary>
public readonly record struct MaskSpace(int PictureWidth, int PictureHeight, int OffsetX, int OffsetY, int Width, int Height)
{
    /// <summary>A frame that is the whole picture.</summary>
    public static MaskSpace Whole(int width, int height) => new(width, height, 0, 0, width, height);

    public double ShorterSide => Math.Min(PictureWidth, PictureHeight);

    public bool IsValid => PictureWidth > 0 && PictureHeight > 0 && Width > 0 && Height > 0;
}

/// <summary>Raised when a mask cannot be rasterised. Callers fail the frame; they never draw it unmasked.</summary>
public sealed class MaskRenderException : Exception
{
    public MaskRenderException(string message) : base(message) { }
}

/// <summary>
/// CPU reference rasteriser for <see cref="Mask"/>. Coverage comes from a signed distance to the
/// shape's edge (negative inside), so one formula gives the antialiased hard edge, the feather and
/// the expansion:
/// <c>coverage = clamp(0.5 − (d − expansion) / max(feather, 1 px), 0, 1)</c>.
/// A 1 px ramp on an exact distance is the pixel's area fraction for a straight edge, which is
/// why rectangles and ellipses match their analytic area. Then invert (<c>1 − c</c>), then opacity.
/// Masks combine in list order: add is max, subtract is min(acc, 1 − m), intersect is min(acc, m),
/// starting from empty when the first enabled mask adds and from full otherwise.
/// </summary>
public static class MaskRasterizer
{
    private const int ParallelPixelThreshold = 1 << 16;
    private const int MaxCacheEntries = 8;
    private static readonly object CacheGate = new();
    private static readonly LinkedList<(string Key, byte[] Coverage)> CacheLru = new();

    /// <summary>
    /// Combined coverage of the enabled masks in <paramref name="masks"/> over <paramref name="space"/>,
    /// one value per pixel in 0..1, row-major. Null when no mask is enabled (no masking).
    /// </summary>
    /// <exception cref="MaskRenderException">A mask is invalid; the frame must not be drawn without it.</exception>
    public static float[]? RasterizeCombined(IReadOnlyList<Mask>? masks, int clipRelativeFrame, MaskSpace space)
    {
        if (!MaskMath.HasActive(masks)) return null;
        RequireSpace(space);

        float[]? acc = null;
        foreach (var mask in masks!)
        {
            if (mask is not { Enabled: true }) continue;
            var coverage = RasterizeMask(mask, clipRelativeFrame, space);
            if (acc is null)
            {
                acc = new float[coverage.Length];
                if (mask.Mode != Mask.ModeAdd) Array.Fill(acc, 1f);
            }

            switch (mask.Mode)
            {
                case Mask.ModeAdd:
                    for (var i = 0; i < acc.Length; i++) acc[i] = Math.Max(acc[i], coverage[i]);
                    break;
                case Mask.ModeSubtract:
                    for (var i = 0; i < acc.Length; i++) acc[i] = Math.Min(acc[i], 1f - coverage[i]);
                    break;
                case Mask.ModeIntersect:
                    for (var i = 0; i < acc.Length; i++) acc[i] = Math.Min(acc[i], coverage[i]);
                    break;
                default:
                    throw new MaskRenderException($"unknown mask mode '{mask.Mode}'");
            }
        }

        return acc;
    }

    /// <summary>
    /// <see cref="RasterizeCombined"/> quantised to 0..255 and cached by every input that changes it,
    /// so a still mask during playback is rasterised once. Callers must not modify the returned array.
    /// </summary>
    public static byte[]? CoverageBytes(IReadOnlyList<Mask>? masks, int clipRelativeFrame, MaskSpace space)
    {
        if (!MaskMath.HasActive(masks)) return null;
        RequireSpace(space);
        foreach (var mask in masks!)
        {
            if (mask is { Enabled: true } && MaskMath.Validate(mask) is { } error)
                throw new MaskRenderException(error);
        }

        var key = string.Concat(
            space.PictureWidth.ToString(System.Globalization.CultureInfo.InvariantCulture), "x",
            space.PictureHeight.ToString(System.Globalization.CultureInfo.InvariantCulture), "@",
            space.OffsetX.ToString(System.Globalization.CultureInfo.InvariantCulture), ",",
            space.OffsetY.ToString(System.Globalization.CultureInfo.InvariantCulture), ":",
            space.Width.ToString(System.Globalization.CultureInfo.InvariantCulture), "x",
            space.Height.ToString(System.Globalization.CultureInfo.InvariantCulture), "|",
            MaskMath.Signature(masks, clipRelativeFrame));

        lock (CacheGate)
        {
            for (var node = CacheLru.First; node is not null; node = node.Next)
            {
                if (!string.Equals(node.Value.Key, key, StringComparison.Ordinal)) continue;
                CacheLru.Remove(node);
                CacheLru.AddFirst(node);
                return node.Value.Coverage;
            }
        }

        var combined = RasterizeCombined(masks, clipRelativeFrame, space)!;
        var bytes = new byte[combined.Length];
        for (var i = 0; i < combined.Length; i++)
            bytes[i] = (byte)Math.Round(Math.Clamp(combined[i], 0f, 1f) * 255.0, MidpointRounding.AwayFromZero);

        lock (CacheGate)
        {
            CacheLru.AddFirst((key, bytes));
            while (CacheLru.Count > MaxCacheEntries) CacheLru.RemoveLast();
        }
        return bytes;
    }

    /// <summary>Coverage of one mask with its feather, expansion, invert and opacity, ignoring <see cref="Mask.Enabled"/>.</summary>
    public static float[] RasterizeMask(Mask mask, int clipRelativeFrame, MaskSpace space)
    {
        ArgumentNullException.ThrowIfNull(mask);
        RequireSpace(space);
        if (MaskMath.Validate(mask) is { } error) throw new MaskRenderException(error);
        var geometry = mask.GeometryAt(clipRelativeFrame);
        if (MaskMath.ValidateGeometry(mask.Shape, geometry) is { } geometryError)
            throw new MaskRenderException(geometryError);

        var coverage = new float[checked(space.Width * space.Height)];
        var edge = new EdgeRamp(mask.Expansion * space.ShorterSide, mask.Feather * space.ShorterSide);
        switch (mask.Shape)
        {
            case Mask.ShapeRectangle:
            case Mask.ShapeEllipse:
                RasterizeBox(coverage, space, geometry, mask.Shape == Mask.ShapeEllipse, edge);
                break;
            case Mask.ShapePath:
                RasterizePath(coverage, space, geometry.Points!, edge);
                break;
            default:
                throw new MaskRenderException($"unknown mask shape '{mask.Shape}'");
        }

        var opacity = (float)mask.Opacity;
        if (mask.Inverted || opacity < 1f)
        {
            for (var i = 0; i < coverage.Length; i++)
            {
                var c = mask.Inverted ? 1f - coverage[i] : coverage[i];
                coverage[i] = c * opacity;
            }
        }
        return coverage;
    }

    /// <summary>
    /// Throws <see cref="MaskRenderException"/> for any enabled mask that could not be rasterised at this frame:
    /// for render paths that may skip a layer before rasterising it, so a bad mask fails there too.
    /// </summary>
    public static void ValidateActive(IReadOnlyList<Mask>? masks, int clipRelativeFrame)
    {
        if (masks is null) return;
        foreach (var mask in masks)
        {
            if (mask is not { Enabled: true }) continue;
            if (MaskMath.Validate(mask) is { } error) throw new MaskRenderException(error);
            if (MaskMath.ValidateGeometry(mask.Shape, mask.GeometryAt(clipRelativeFrame)) is { } geometryError)
                throw new MaskRenderException(geometryError);
        }
    }

    private static void RequireSpace(MaskSpace space)
    {
        if (!space.IsValid)
            throw new MaskRenderException($"mask window {space.Width}x{space.Height} of a {space.PictureWidth}x{space.PictureHeight} picture is empty");
    }

    /// <summary>The distance-to-coverage ramp, in pixels.</summary>
    private readonly struct EdgeRamp
    {
        public EdgeRamp(double expansion, double feather)
        {
            Expansion = expansion;
            Width = Math.Max(feather, 1.0);
            Band = Math.Abs(expansion) + Width / 2 + 1;
        }

        public double Expansion { get; }
        public double Width { get; }

        /// <summary>Beyond this distance from the edge a pixel is fully in or fully out.</summary>
        public double Band { get; }

        public float Coverage(double signedDistance)
            => (float)Math.Clamp(0.5 - (signedDistance - Expansion) / Width, 0.0, 1.0);
    }

    private static void RasterizeBox(float[] coverage, MaskSpace space, MaskGeometry g, bool ellipse, EdgeRamp edge)
    {
        var cx = g.CenterX * space.PictureWidth - space.OffsetX;
        var cy = g.CenterY * space.PictureHeight - space.OffsetY;
        var hx = g.Width * space.PictureWidth / 2;
        var hy = g.Height * space.PictureHeight / 2;
        var theta = g.Rotation * Math.PI / 180.0;
        var cos = Math.Cos(theta);
        var sin = Math.Sin(theta);

        // Rows and columns farther than the band from the rotated box hold no coverage.
        var extentX = Math.Abs(hx * cos) + Math.Abs(hy * sin) + edge.Band;
        var extentY = Math.Abs(hx * sin) + Math.Abs(hy * cos) + edge.Band;
        var x0 = Math.Max(0, (int)Math.Floor(cx - extentX));
        var x1 = Math.Min(space.Width - 1, (int)Math.Ceiling(cx + extentX));
        var y0 = Math.Max(0, (int)Math.Floor(cy - extentY));
        var y1 = Math.Min(space.Height - 1, (int)Math.Ceiling(cy + extentY));
        if (x1 < x0 || y1 < y0) return;

        var width = space.Width;
        void Row(int y)
        {
            var py = y + 0.5 - cy;
            var rowStart = y * width;
            for (var x = x0; x <= x1; x++)
            {
                var px = x + 0.5 - cx;
                // World = centre + R(θ)·local with Y down, so local = R(−θ)·(world − centre).
                var lx = px * cos + py * sin;
                var ly = -px * sin + py * cos;
                double d;
                if (!ellipse)
                    d = BoxDistance(lx, ly, hx, hy);
                else if (EllipseDistanceBound(lx, ly, hx, hy) is var bound && Math.Abs(bound) >= edge.Band)
                    d = bound;    // farther from the edge than the ramp reaches: fully in or fully out
                else
                    d = EllipseDistance(lx, ly, hx, hy);
                coverage[rowStart + x] = edge.Coverage(d);
            }
        }

        if ((long)(x1 - x0 + 1) * (y1 - y0 + 1) >= ParallelPixelThreshold)
            Parallel.For(y0, y1 + 1, Row);
        else
            for (var y = y0; y <= y1; y++) Row(y);
    }

    /// <summary>
    /// The common animated reveal can go straight to the alpha byte of a writable RGBA/BGRA
    /// picture. Avoid building a full float mask, a float accumulator and a cached byte mask
    /// on every frame. Other shapes and combinations retain the general rasterizer.
    /// </summary>
    public static bool TryApplyBoxAlpha(byte[] data, IReadOnlyList<Mask> masks, int frame, MaskSpace space)
    {
        if (masks is not [{ Enabled: true, Inverted: false, Opacity: 1, Mode: Mask.ModeAdd,
                Shape: Mask.ShapeEllipse or Mask.ShapeRectangle } mask]) return false;
        RequireSpace(space);
        if (MaskMath.Validate(mask) is { } error) throw new MaskRenderException(error);
        var g = mask.GeometryAt(frame);
        if (MaskMath.ValidateGeometry(mask.Shape, g) is { } geometryError)
            throw new MaskRenderException(geometryError);
        if (g.Rotation != 0) return false;
        if (data.Length < checked(space.Width * space.Height * 4))
            throw new MaskRenderException("mask window exceeds picture data");

        var ellipse = mask.Shape == Mask.ShapeEllipse;
        var cx = g.CenterX * space.PictureWidth - space.OffsetX;
        var cy = g.CenterY * space.PictureHeight - space.OffsetY;
        var hx = g.Width * space.PictureWidth / 2;
        var hy = g.Height * space.PictureHeight / 2;
        var edge = new EdgeRamp(mask.Expansion * space.ShorterSide, mask.Feather * space.ShorterSide);
        var x0 = Math.Clamp((int)Math.Floor(cx - (hx + edge.Band)), 0, space.Width);
        var x1 = Math.Clamp((int)Math.Ceiling(cx + (hx + edge.Band)) + 1, x0, space.Width);
        var innerWidth = hx - edge.Band;
        var left = Math.Clamp((int)Math.Ceiling(cx - innerWidth), x0, x1);
        var right = Math.Clamp((int)Math.Floor(cx + innerWidth), left, x1);

        void Row(int y)
        {
            var row = y * space.Width;
            var py = y + .5 - cy;
            if (Math.Abs(py) > hy + edge.Band)
            {
                ClearAlpha(data, row, space.Width);
                return;
            }
            ClearAlpha(data, row, x0);
            ClearAlpha(data, row + x1, space.Width - x1);
            if (ellipse)
            {
                EllipseAlpha(data, row, x0, x1, py, cx, hx, hy, edge);
                return;
            }
            // When this row crosses the opaque core only the two edges need arithmetic.
            var opaque = Math.Abs(py) <= hy - edge.Band;
            for (var x = x0; x < (opaque ? left : x1); x++)
                ScaleAlpha(data, row + x, edge.Coverage(BoxDistance(x + .5 - cx, py, hx, hy)));
            if (opaque)
                for (var x = right; x < x1; x++)
                    ScaleAlpha(data, row + x, edge.Coverage(BoxDistance(x + .5 - cx, py, hx, hy)));
        }

        if ((long)space.Width * space.Height >= ParallelPixelThreshold)
            Parallel.For(0, space.Height, Row);
        else
            for (var y = 0; y < space.Height; y++) Row(y);
        return true;
    }

    private static void ScaleAlpha(byte[] data, int pixel, float coverage)
    {
        var alpha = pixel * 4 + 3;
        var level = (byte)Math.Round(coverage * 255.0, MidpointRounding.AwayFromZero);
        data[alpha] = (byte)((data[alpha] * level + 127) / 255);
    }

    private static void ClearAlpha(byte[] data, int pixel, int count)
    {
        var pixels = MemoryMarshal.Cast<byte, uint>(data.AsSpan(pixel * 4, count * 4));
        var mask = BitConverter.IsLittleEndian ? 0x00ffffffu : 0xffffff00u;
        var keep = new Vector<uint>(mask);
        var i = 0;
        for (; i <= count - Vector<uint>.Count; i += Vector<uint>.Count)
            (new Vector<uint>(pixels[i..]) & keep).CopyTo(pixels[i..]);
        for (; i < count; i++) pixels[i] &= mask;
    }

    private static void EllipseAlpha(byte[] data, int row, int first, int end, double py,
        double cx, double a, double b, EdgeRamp edge)
    {
        var i = first;
        if (Vector.IsHardwareAccelerated)
        {
            var y = new Vector<double>(Math.Abs(py));
            var uy = y / b;
            var min = Math.Min(a, b);
            for (; i <= end - Vector<double>.Count; i += Vector<double>.Count)
            {
                var x = Vector.Abs(new Vector<double>(i + .5) + Vector<double>.Indices - new Vector<double>(cx));
                var ux = x / a;
                var bound = (Vector.SquareRoot(ux * ux + uy * uy) - Vector<double>.One) * min;
                if (Vector.LessThanOrEqualAll(bound, new Vector<double>(-edge.Band))) continue;
                if (Vector.GreaterThanOrEqualAll(bound, new Vector<double>(edge.Band)))
                {
                    ClearAlpha(data, row + i, Vector<double>.Count);
                    continue;
                }

                // Same six iterations, division order and float coverage as EllipseDistance.
                var inside = Vector.LessThan(x * x / (a * a) + y * y / (b * b), Vector<double>.One);
                var tx = new Vector<double>(.70710678118654752);
                var ty = tx;
                for (var iteration = 0; iteration < 6; iteration++)
                {
                    var ex = (a * a - b * b) * tx * tx * tx / a;
                    var ey = (b * b - a * a) * ty * ty * ty / b;
                    var rx = a * tx - ex;
                    var ry = b * ty - ey;
                    var qx = x - ex;
                    var qy = y - ey;
                    var r = Vector.SquareRoot(rx * rx + ry * ry);
                    var q = Vector.SquareRoot(qx * qx + qy * qy);
                    if (Vector.LessThanAny(q, new Vector<double>(1e-12))) goto scalar;
                    tx = Vector.Clamp((qx * r / q + ex) / a, Vector<double>.Zero, Vector<double>.One);
                    ty = Vector.Clamp((qy * r / q + ey) / b, Vector<double>.Zero, Vector<double>.One);
                    var t = Vector.SquareRoot(tx * tx + ty * ty);
                    tx /= t;
                    ty /= t;
                }
                var dx = x - a * tx;
                var dy = y - b * ty;
                var distance = Vector.SquareRoot(dx * dx + dy * dy);
                var signed = Vector.ConditionalSelect(inside, -distance, distance);
                for (var j = 0; j < Vector<double>.Count; j++)
                {
                    var d = Math.Abs(bound[j]) >= edge.Band ? bound[j] : signed[j];
                    ScaleAlpha(data, row + i + j, edge.Coverage(d));
                }
            }
        }
        scalar:
        for (; i < end; i++)
        {
            var px = i + .5 - cx;
            var bound = EllipseDistanceBound(px, py, a, b);
            var d = Math.Abs(bound) >= edge.Band ? bound : EllipseDistance(px, py, a, b);
            ScaleAlpha(data, row + i, edge.Coverage(d));
        }
    }

    /// <summary>Exact signed distance to an axis-aligned box of half-size (hx, hy).</summary>
    internal static double BoxDistance(double px, double py, double hx, double hy)
    {
        var qx = Math.Abs(px) - hx;
        var qy = Math.Abs(py) - hy;
        var ox = Math.Max(qx, 0);
        var oy = Math.Max(qy, 0);
        return Math.Sqrt(ox * ox + oy * oy) + Math.Min(Math.Max(qx, qy), 0);
    }

    /// <summary>
    /// Signed Euclidean distance to an ellipse of radii (a, b), negative inside: the distance to the closest
    /// point, found by the trig-free fixed-point iteration on the quadrant arc (the evolute method). Six
    /// iterations come within about 0.002 px of a brute-force search at aspect ratios up to 600:1, so feather
    /// falls off monotonically with true distance in every direction.
    /// </summary>
    public static double EllipseDistance(double px, double py, double a, double b)
    {
        var x = Math.Abs(px);
        var y = Math.Abs(py);
        var inside = (x * x) / (a * a) + (y * y) / (b * b) < 1;
        var tx = 0.70710678118654752;
        var ty = 0.70710678118654752;
        for (var i = 0; i < 6; i++)
        {
            var ex = (a * a - b * b) * tx * tx * tx / a;
            var ey = (b * b - a * a) * ty * ty * ty / b;
            var rx = a * tx - ex;
            var ry = b * ty - ey;
            var qx = x - ex;
            var qy = y - ey;
            var r = Math.Sqrt(rx * rx + ry * ry);
            var q = Math.Sqrt(qx * qx + qy * qy);
            if (q < 1e-12) break;
            tx = Math.Clamp((qx * r / q + ex) / a, 0.0, 1.0);
            ty = Math.Clamp((qy * r / q + ey) / b, 0.0, 1.0);
            var t = Math.Sqrt(tx * tx + ty * ty);
            tx /= t;
            ty /= t;
        }
        var dx = x - a * tx;
        var dy = y - b * ty;
        var distance = Math.Sqrt(dx * dx + dy * dy);
        return inside ? -distance : distance;
    }

    /// <summary>
    /// A cheap bound on <see cref="EllipseDistance"/> that is never closer to the edge than the true distance:
    /// with the ellipse's gauge <c>k = |p/r|</c>, the triangle inequality gives
    /// <c>|distance| ≥ |k − 1| · min(a, b)</c>. Returned with the sign of the side the point is on.
    /// </summary>
    public static double EllipseDistanceBound(double px, double py, double a, double b)
    {
        var ux = px / a;
        var uy = py / b;
        var k = Math.Sqrt(ux * ux + uy * uy);
        return (k - 1) * Math.Min(a, b);
    }

    private readonly record struct Segment(double X0, double Y0, double X1, double Y1)
    {
        public double MinX => Math.Min(X0, X1);
        public double MaxX => Math.Max(X0, X1);
        public double MinY => Math.Min(Y0, Y1);
        public double MaxY => Math.Max(Y0, Y1);
    }

    private static void RasterizePath(float[] coverage, MaskSpace space, List<MaskPoint> points, EdgeRamp edge)
    {
        var segments = Flatten(points, space);
        if (segments.Count == 0) return;

        var minY = segments.Min(s => s.MinY);
        var maxY = segments.Max(s => s.MaxY);
        var y0 = Math.Max(0, (int)Math.Floor(minY - edge.Band));
        var y1 = Math.Min(space.Height - 1, (int)Math.Ceiling(maxY + edge.Band));
        if (y1 < y0) return;

        var width = space.Width;
        var band = edge.Band;
        var segs = segments.ToArray();

        void Row(int y, double[] rowDistance, List<(double X, int Dir)> crossings)
        {
            var yc = y + 0.5;

            // Nonzero winding along the scanline through the pixel centres.
            crossings.Clear();
            foreach (var s in segs)
            {
                var up = s.Y0 <= yc && yc < s.Y1;
                var down = s.Y1 <= yc && yc < s.Y0;
                if (!up && !down) continue;
                var x = s.X0 + (yc - s.Y0) * (s.X1 - s.X0) / (s.Y1 - s.Y0);
                crossings.Add((x, up ? 1 : -1));
            }
            crossings.Sort(static (a, b) => a.X.CompareTo(b.X));

            // Exact distance only where a pixel can be within the band of an edge.
            Array.Fill(rowDistance, double.PositiveInfinity);
            foreach (var s in segs)
            {
                if (s.MaxY < yc - band || s.MinY > yc + band) continue;
                var xa = Math.Max(0, (int)Math.Floor(s.MinX - band));
                var xb = Math.Min(width - 1, (int)Math.Ceiling(s.MaxX + band));
                for (var x = xa; x <= xb; x++)
                {
                    var d = SegmentDistance(x + 0.5, yc, s);
                    if (d < rowDistance[x]) rowDistance[x] = d;
                }
            }

            var winding = 0;
            var ci = 0;
            var rowStart = y * width;
            for (var x = 0; x < width; x++)
            {
                var xc = x + 0.5;
                while (ci < crossings.Count && crossings[ci].X <= xc)
                {
                    winding += crossings[ci].Dir;
                    ci++;
                }

                var inside = winding != 0;
                var distance = rowDistance[x];
                coverage[rowStart + x] = distance >= band
                    ? (inside ? 1f : 0f)
                    : edge.Coverage(inside ? -distance : distance);
            }
        }

        if ((long)width * (y1 - y0 + 1) >= ParallelPixelThreshold)
        {
            Parallel.For(y0, y1 + 1,
                () => (new double[width], new List<(double, int)>()),
                (y, _, buffers) =>
                {
                    Row(y, buffers.Item1, buffers.Item2);
                    return buffers;
                },
                _ => { });
        }
        else
        {
            var rowDistance = new double[width];
            var crossings = new List<(double X, int Dir)>();
            for (var y = y0; y <= y1; y++) Row(y, rowDistance, crossings);
        }
    }

    private static double SegmentDistance(double px, double py, Segment s)
    {
        var dx = s.X1 - s.X0;
        var dy = s.Y1 - s.Y0;
        var len2 = dx * dx + dy * dy;
        var t = len2 <= 1e-18 ? 0 : Math.Clamp(((px - s.X0) * dx + (py - s.Y0) * dy) / len2, 0, 1);
        var ex = s.X0 + t * dx - px;
        var ey = s.Y0 + t * dy - py;
        return Math.Sqrt(ex * ex + ey * ey);
    }

    /// <summary>The closed path as line segments in window pixels; curves split into chords of about 2 px.</summary>
    private static List<Segment> Flatten(List<MaskPoint> points, MaskSpace space)
    {
        var segments = new List<Segment>(points.Count * 4);
        double Px(double x) => x * space.PictureWidth - space.OffsetX;
        double Py(double y) => y * space.PictureHeight - space.OffsetY;

        for (var i = 0; i < points.Count; i++)
        {
            var a = points[i];
            var b = points[(i + 1) % points.Count];
            var p0x = Px(a.X); var p0y = Py(a.Y);
            var p3x = Px(b.X); var p3y = Py(b.Y);
            if (a.OutX == 0 && a.OutY == 0 && b.InX == 0 && b.InY == 0)
            {
                segments.Add(new Segment(p0x, p0y, p3x, p3y));
                continue;
            }

            var p1x = Px(a.X + a.OutX); var p1y = Py(a.Y + a.OutY);
            var p2x = Px(b.X + b.InX); var p2y = Py(b.Y + b.InY);
            var hull = Hypot(p1x - p0x, p1y - p0y) + Hypot(p2x - p1x, p2y - p1y) + Hypot(p3x - p2x, p3y - p2y);
            var steps = Math.Clamp((int)Math.Ceiling(hull / 2.0), 1, 512);
            double lx = p0x, ly = p0y;
            for (var k = 1; k <= steps; k++)
            {
                var t = (double)k / steps;
                var u = 1 - t;
                var x = u * u * u * p0x + 3 * u * u * t * p1x + 3 * u * t * t * p2x + t * t * t * p3x;
                var y = u * u * u * p0y + 3 * u * u * t * p1y + 3 * u * t * t * p2y + t * t * t * p3y;
                segments.Add(new Segment(lx, ly, x, y));
                lx = x;
                ly = y;
            }
        }

        return segments;

        static double Hypot(double x, double y) => Math.Sqrt(x * x + y * y);
    }
}
