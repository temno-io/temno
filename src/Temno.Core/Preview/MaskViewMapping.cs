using Temno.Core.Editing;
using Temno.Core.Models;

namespace Temno.Core.Preview;

/// <summary>
/// Maps a clip's picture coordinates (masks: 0..1 across the whole uncropped picture) to the
/// Program monitor and back, using the placement the compositors use: fit in the transform box,
/// mirror for flips, then turn clockwise about the box centre (<see cref="ClipPlacement.VisibleRegion"/>).
/// </summary>
public sealed class MaskViewMapping
{
    private readonly double _centerX, _centerY;   // placed centre, canvas pixels
    private readonly double _width, _height;      // placed size, canvas pixels
    private readonly bool _flipH, _flipV;
    private readonly double _cos, _sin;
    private readonly PreviewRect _letterbox;
    private readonly double _viewPerCanvasX, _viewPerCanvasY;

    private MaskViewMapping(Transform placed, int canvasWidth, int canvasHeight, PreviewRect letterbox, double pictureWidth, double pictureHeight)
    {
        _centerX = placed.CenterX * canvasWidth;
        _centerY = placed.CenterY * canvasHeight;
        _width = placed.Width * canvasWidth;
        _height = placed.Height * canvasHeight;
        _flipH = placed.FlipHorizontal;
        _flipV = placed.FlipVertical;
        var radians = placed.Rotation * Math.PI / 180.0;
        _cos = Math.Cos(radians);
        _sin = Math.Sin(radians);
        _letterbox = letterbox;
        _viewPerCanvasX = letterbox.Width / canvasWidth;
        _viewPerCanvasY = letterbox.Height / canvasHeight;
        PictureWidth = pictureWidth;
        PictureHeight = pictureHeight;
    }

    /// <summary>The picture's size in its own pixels; mask rotation and aspect use these.</summary>
    public double PictureWidth { get; }

    public double PictureHeight { get; }

    /// <summary>
    /// Null when the monitor has no room or the clip has no usable box. <paramref name="pictureSize"/>
    /// is the source picture (as <see cref="PreviewHitTester.CreateSourceSizeResolver"/> gives it);
    /// without it the transform box is taken as the picture, which is exact for a fill-fit clip.
    /// An adjustment layer's picture is the canvas.
    /// </summary>
    public static MaskViewMapping? TryCreate(
        Timeline timeline, Clip clip, int frame, double viewWidth, double viewHeight, (int Width, int Height)? pictureSize)
    {
        ArgumentNullException.ThrowIfNull(timeline);
        ArgumentNullException.ThrowIfNull(clip);
        if (timeline.Width <= 0 || timeline.Height <= 0) return null;
        var letterbox = PreviewHitTester.LetterboxRect(viewWidth, viewHeight, timeline.Width, timeline.Height);
        if (letterbox.IsEmpty) return null;

        if (clip.IsAdjustmentLayer)
            return new MaskViewMapping(new Transform(), timeline.Width, timeline.Height, letterbox, timeline.Width, timeline.Height);

        var transform = clip.TransformAt(frame);
        if (!(transform.Width > 0) || !(transform.Height > 0) || !double.IsFinite(transform.CenterX) || !double.IsFinite(transform.CenterY))
            return null;
        if (pictureSize is { Width: > 0, Height: > 0 } size)
        {
            var placed = ClipPlacement.FitInBox(transform, size.Width, size.Height, timeline.Width, timeline.Height);
            return new MaskViewMapping(placed, timeline.Width, timeline.Height, letterbox, size.Width, size.Height);
        }
        return new MaskViewMapping(transform, timeline.Width, timeline.Height, letterbox,
            transform.Width * timeline.Width, transform.Height * timeline.Height);
    }

    public (double X, double Y) PictureToView(double u, double v)
    {
        var lx = (u - 0.5) * _width * (_flipH ? -1 : 1);
        var ly = (v - 0.5) * _height * (_flipV ? -1 : 1);
        var cx = _centerX + lx * _cos - ly * _sin;
        var cy = _centerY + lx * _sin + ly * _cos;
        return (_letterbox.X + cx * _viewPerCanvasX, _letterbox.Y + cy * _viewPerCanvasY);
    }

    public (double U, double V) ViewToPicture(double x, double y)
    {
        var dx = (x - _letterbox.X) / _viewPerCanvasX - _centerX;
        var dy = (y - _letterbox.Y) / _viewPerCanvasY - _centerY;
        var lx = dx * _cos + dy * _sin;
        var ly = -dx * _sin + dy * _cos;
        if (_flipH) lx = -lx;
        if (_flipV) ly = -ly;
        return (_width > 0 ? lx / _width + 0.5 : 0.5, _height > 0 ? ly / _height + 0.5 : 0.5);
    }

    /// <summary>A rectangle or ellipse point at mask-local picture pixels (lx, ly) from its centre, in picture coordinates.</summary>
    public (double U, double V) BoxLocalToPicture(MaskGeometry g, double lx, double ly)
    {
        var radians = g.Rotation * Math.PI / 180.0;
        var px = g.CenterX * PictureWidth + lx * Math.Cos(radians) - ly * Math.Sin(radians);
        var py = g.CenterY * PictureHeight + lx * Math.Sin(radians) + ly * Math.Cos(radians);
        return (px / PictureWidth, py / PictureHeight);
    }

    /// <summary>A picture point in a box mask's local picture pixels (inverse of <see cref="BoxLocalToPicture"/>).</summary>
    public (double X, double Y) PictureToBoxLocal(MaskGeometry g, double u, double v)
    {
        var radians = g.Rotation * Math.PI / 180.0;
        var dx = u * PictureWidth - g.CenterX * PictureWidth;
        var dy = v * PictureHeight - g.CenterY * PictureHeight;
        return (dx * Math.Cos(radians) + dy * Math.Sin(radians), -dx * Math.Sin(radians) + dy * Math.Cos(radians));
    }

    /// <summary>The mask's edge as a closed polyline in view coordinates.</summary>
    public List<(double X, double Y)> Outline(string shape, MaskGeometry g)
    {
        var points = new List<(double X, double Y)>();
        if (shape == Mask.ShapePath)
        {
            var path = g.Points ?? [];
            for (var i = 0; i < path.Count; i++)
            {
                var a = path[i];
                var b = path[(i + 1) % path.Count];
                var steps = a.OutX == 0 && a.OutY == 0 && b.InX == 0 && b.InY == 0 ? 1 : 24;
                for (var k = 0; k < steps; k++)
                {
                    var t = (double)k / steps;
                    var u = 1 - t;
                    var x = u * u * u * a.X + 3 * u * u * t * (a.X + a.OutX) + 3 * u * t * t * (b.X + b.InX) + t * t * t * b.X;
                    var y = u * u * u * a.Y + 3 * u * u * t * (a.Y + a.OutY) + 3 * u * t * t * (b.Y + b.InY) + t * t * t * b.Y;
                    points.Add(PictureToView(x, y));
                }
            }
            return points;
        }

        var hx = g.Width * PictureWidth / 2;
        var hy = g.Height * PictureHeight / 2;
        if (shape == Mask.ShapeEllipse)
        {
            for (var k = 0; k < 96; k++)
            {
                var a = k * 2 * Math.PI / 96;
                var (u, v) = BoxLocalToPicture(g, hx * Math.Cos(a), hy * Math.Sin(a));
                points.Add(PictureToView(u, v));
            }
            return points;
        }

        foreach (var (sx, sy) in new[] { (-1, -1), (1, -1), (1, 1), (-1, 1) })
        {
            var (u, v) = BoxLocalToPicture(g, sx * hx, sy * hy);
            points.Add(PictureToView(u, v));
        }
        return points;
    }
}
