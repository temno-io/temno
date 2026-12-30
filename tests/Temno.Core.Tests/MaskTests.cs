using System.Text;
using System.Text.Json;
using Temno.Core.Editing;
using Temno.Core.IO;
using Temno.Core.Models;
using Temno.Core.Session;
using Temno.Media;
using Temno.Media.Compositing;
using Temno.Media.Effects;
using Temno.Media.Hardware;
using Temno.Media.Playback;
using Xunit;
using Xunit.Abstractions;

namespace Temno.Core.Tests;

/// <summary>
/// Masks: the rasteriser against analytic shapes, the model on disk, effect masks, clip masks on
/// both compositors, and the fail-closed rules.
/// </summary>
public sealed class MaskTests(ITestOutputHelper output)
{
    // ------------------------------------------------------------------ rasteriser

    private static Mask Shape(string shape, double cx, double cy, double w, double h, double rotation = 0) => new()
    {
        Shape = shape,
        Geometry = new MaskGeometry { CenterX = cx, CenterY = cy, Width = w, Height = h, Rotation = rotation },
    };

    private static double Sum(float[] coverage) => coverage.Sum(c => (double)c);

    [Theory]
    [InlineData(0)]
    [InlineData(30)]
    [InlineData(-71.5)]
    public void Rectangle_CoverageMatchesAnalyticArea(double rotation)
    {
        var space = MaskSpace.Whole(640, 480);
        var mask = Shape(Mask.ShapeRectangle, 0.5, 0.52, 0.4, 0.3, rotation);
        var area = 0.4 * 640 * 0.3 * 480;
        var measured = Sum(MaskRasterizer.RasterizeMask(mask, 0, space));
        output.WriteLine($"rect rot={rotation}: {measured:F1} vs {area:F1} ({(measured - area) / area:P4})");
        Assert.InRange(Math.Abs(measured - area) / area, 0, 0.005);
    }

    [Theory]
    [InlineData(0.5, 0.5, 0)]
    [InlineData(0.6, 0.3, 0)]
    [InlineData(0.6, 0.3, 45)]
    [InlineData(0.1, 0.12, 12)]
    public void Ellipse_CoverageMatchesAnalyticArea(double w, double h, double rotation)
    {
        var space = MaskSpace.Whole(640, 480);
        var mask = Shape(Mask.ShapeEllipse, 0.48, 0.5, w, h, rotation);
        var area = Math.PI * (w * 640 / 2) * (h * 480 / 2);
        var measured = Sum(MaskRasterizer.RasterizeMask(mask, 0, space));
        output.WriteLine($"ellipse {w}x{h} rot={rotation}: {measured:F1} vs {area:F1} ({(measured - area) / area:P4})");
        Assert.InRange(Math.Abs(measured - area) / area, 0, 0.005);
    }

    [Fact]
    public void BezierCircle_AndSquarePath_MatchTheirAreas()
    {
        var space = MaskSpace.Whole(400, 400);
        var square = new Mask
        {
            Shape = Mask.ShapePath,
            Geometry = new MaskGeometry
            {
                Points = [new(0.25, 0.25), new(0.75, 0.25), new(0.75, 0.75), new(0.25, 0.75)],
            },
        };
        var squareArea = 200.0 * 200.0;
        Assert.InRange(Math.Abs(Sum(MaskRasterizer.RasterizeMask(square, 0, space)) - squareArea) / squareArea, 0, 0.005);

        // Four-arc bezier circle, radius 0.3 (k = 0.5523 is the standard quarter-arc handle).
        const double r = 0.3, k = 0.5523 * r;
        var circle = new Mask
        {
            Shape = Mask.ShapePath,
            Geometry = new MaskGeometry
            {
                Points =
                [
                    new MaskPoint { X = 0.5, Y = 0.5 - r, InX = -k, OutX = k },
                    new MaskPoint { X = 0.5 + r, Y = 0.5, InY = -k, OutY = k },
                    new MaskPoint { X = 0.5, Y = 0.5 + r, InX = k, OutX = -k },
                    new MaskPoint { X = 0.5 - r, Y = 0.5, InY = k, OutY = -k },
                ],
            },
        };
        var circleArea = Math.PI * 120 * 120;
        var measured = Sum(MaskRasterizer.RasterizeMask(circle, 0, space));
        output.WriteLine($"bezier circle: {measured:F1} vs {circleArea:F1}");
        Assert.InRange(Math.Abs(measured - circleArea) / circleArea, 0, 0.005);
    }

    [Theory]
    [InlineData(Mask.ShapeRectangle)]
    [InlineData(Mask.ShapeEllipse)]
    [InlineData(Mask.ShapePath)]
    public void Feather_FallsOffMonotonically_AndWidensTheEdge(string shape)
    {
        var space = MaskSpace.Whole(400, 300);
        var mask = shape == Mask.ShapePath
            ? new Mask { Shape = shape, Geometry = new MaskGeometry { Points = [new(0.3, 0.3), new(0.7, 0.3), new(0.7, 0.7), new(0.3, 0.7)] } }
            : Shape(shape, 0.5, 0.5, 0.4, 0.4);
        mask.Feather = 0.1; // 30 px at a 300 px shorter side

        var c = MaskRasterizer.RasterizeMask(mask, 0, space);
        foreach (var row in new[] { 150, 120, 175 })
        {
            // Outward from the centre along the row, coverage never rises.
            for (var x = 201; x < 400; x++)
                Assert.True(c[row * 400 + x] <= c[row * 400 + x - 1] + 1e-6f, $"{shape} row {row} rises at x={x}");
            for (var x = 199; x >= 0; x--)
                Assert.True(c[row * 400 + x] <= c[row * 400 + x + 1] + 1e-6f, $"{shape} row {row} rises at x={x}");
        }

        var soft = c.Count(v => v > 0.01f && v < 0.99f);
        mask.Feather = 0;
        var hard = MaskRasterizer.RasterizeMask(mask, 0, space).Count(v => v > 0.01f && v < 0.99f);
        Assert.True(soft > hard * 10, $"feathered edge {soft} px vs hard edge {hard} px");
    }

    [Theory]
    [InlineData(200, 10)]
    [InlineData(10, 200)]
    [InlineData(300, 299)]
    [InlineData(960, 540)]
    [InlineData(0.5, 300)]
    public void EllipseDistance_IsTheEuclideanDistance_AndTheBoundNeverOvershoots(double a, double b)
    {
        // Brute force over a dense sampling of the quadrant arc; the arc step bounds its own error.
        static double Brute(double px, double py, double a, double b)
        {
            var x = Math.Abs(px);
            var y = Math.Abs(py);
            var best = double.MaxValue;
            const int n = 40000;
            for (var i = 0; i <= n; i++)
            {
                var t = i * (Math.PI / 2) / n;
                best = Math.Min(best, Math.Sqrt(Math.Pow(x - a * Math.Cos(t), 2) + Math.Pow(y - b * Math.Sin(t), 2)));
            }
            return x * x / (a * a) + y * y / (b * b) < 1 ? -best : best;
        }

        var random = new Random(296);
        var worst = 0.0;
        for (var i = 0; i < 120; i++)
        {
            var px = (random.NextDouble() * 2.6 - 1.3) * a + (random.NextDouble() * 40 - 20);
            var py = (random.NextDouble() * 2.6 - 1.3) * b + (random.NextDouble() * 40 - 20);
            var exact = MaskRasterizer.EllipseDistance(px, py, a, b);
            worst = Math.Max(worst, Math.Abs(exact - Brute(px, py, a, b)));
            var bound = MaskRasterizer.EllipseDistanceBound(px, py, a, b);
            Assert.True(Math.Sign(bound) == Math.Sign(exact) || Math.Abs(bound) < 1e-9, $"bound side at ({px}, {py})");
            Assert.True(Math.Abs(bound) <= Math.Abs(exact) + 1e-9, $"bound {bound} overshoots {exact} at ({px}, {py})");
        }
        output.WriteLine($"ellipse {a}x{b}: worst distance error {worst:F5} px");
        Assert.InRange(worst, 0, 0.01);
    }

    [Fact]
    public void EccentricEllipse_FeatherFallsOffAwayFromTheTip_WithoutASeam()
    {
        // Regression: 400 x 20 px ellipse, 20 px feather. Moving away from the tip, coverage must not rise,
        // and the cull box must not cut a ramp that is still above zero.
        var space = MaskSpace.Whole(1000, 1000);
        var mask = Shape(Mask.ShapeEllipse, 0.5, 0.5, 0.4, 0.02);
        mask.Feather = 0.02;
        var c = MaskRasterizer.RasterizeMask(mask, 0, space);
        for (var x = 700; x < 730; x++)
        {
            for (var y = 501; y < 540; y++)
                Assert.True(c[y * 1000 + x] <= c[(y - 1) * 1000 + x] + 1e-6f, $"column {x} rises at y={y}");
        }
        for (var y = 490; y < 540; y++)
        {
            for (var x = 701; x < 740; x++)
                Assert.True(c[y * 1000 + x] <= c[y * 1000 + x - 1] + 1e-6f, $"row {y} rises at x={x}");
        }
        // Past the tip by more than half the feather (10 px) plus a pixel, nothing is covered.
        Assert.Equal(0f, c[504 * 1000 + 712]);
        Assert.True(c[500 * 1000 + 705] > 0f);
    }

    [Fact]
    public void Expansion_GrowsAndShrinksTheShape()
    {
        var space = MaskSpace.Whole(400, 300);
        var mask = Shape(Mask.ShapeRectangle, 0.5, 0.5, 0.4, 0.4);
        var baseArea = Sum(MaskRasterizer.RasterizeMask(mask, 0, space));
        mask.Expansion = 0.05; // 15 px each way
        Assert.InRange(Sum(MaskRasterizer.RasterizeMask(mask, 0, space)), baseArea + 5000, double.MaxValue);
        mask.Expansion = -0.05;
        Assert.InRange(Sum(MaskRasterizer.RasterizeMask(mask, 0, space)), 0, baseArea - 5000);
    }

    [Fact]
    public void Invert_IsExactlyOneMinusTheMask()
    {
        var space = MaskSpace.Whole(320, 240);
        var mask = Shape(Mask.ShapeEllipse, 0.4, 0.6, 0.5, 0.35, 20);
        mask.Feather = 0.05;
        var normal = MaskRasterizer.RasterizeMask(mask, 0, space);
        mask.Inverted = true;
        var inverted = MaskRasterizer.RasterizeMask(mask, 0, space);
        for (var i = 0; i < normal.Length; i++)
            Assert.Equal(1f - normal[i], inverted[i]);
    }

    [Fact]
    public void Modes_CombineInOrder()
    {
        var space = MaskSpace.Whole(100, 100);
        var left = Shape(Mask.ShapeRectangle, 0.3, 0.5, 0.4, 1.2);
        var right = Shape(Mask.ShapeRectangle, 0.6, 0.5, 0.4, 1.2);
        float At(IReadOnlyList<Mask> masks, int x) => MaskRasterizer.RasterizeCombined(masks, 0, space)![50 * 100 + x];

        right.Mode = Mask.ModeAdd;
        Assert.Equal((1f, 1f, 1f), (At([left, right], 15), At([left, right], 45), At([left, right], 75)));
        right.Mode = Mask.ModeSubtract;
        Assert.Equal((1f, 0f, 0f), (At([left, right], 15), At([left, right], 45), At([left, right], 75)));
        right.Mode = Mask.ModeIntersect;
        Assert.Equal((0f, 1f, 0f), (At([left, right], 15), At([left, right], 45), At([left, right], 75)));

        // A list that starts by subtracting starts from the whole picture.
        right.Mode = Mask.ModeSubtract;
        Assert.Equal((1f, 0f), (At([right], 15), At([right], 75)));

        // Disabled masks do not count; no enabled mask means no masking at all.
        left.Enabled = false;
        right.Enabled = false;
        Assert.Null(MaskRasterizer.RasterizeCombined([left, right], 0, space));
    }

    [Fact]
    public void CroppedWindow_IsTheSameCoverageAsTheWholePicture()
    {
        var mask = Shape(Mask.ShapeEllipse, 0.45, 0.55, 0.5, 0.4, 15);
        mask.Feather = 0.03;
        var whole = MaskRasterizer.RasterizeMask(mask, 0, MaskSpace.Whole(320, 240));
        var window = new MaskSpace(320, 240, 40, 30, 200, 150);
        var part = MaskRasterizer.RasterizeMask(mask, 0, window);
        for (var y = 0; y < 150; y++)
        for (var x = 0; x < 200; x++)
            Assert.Equal(whole[(y + 30) * 320 + x + 40], part[y * 200 + x]);
    }

    [Fact]
    public void KeyframedMask_IsWhereItsKeysSay()
    {
        var space = MaskSpace.Whole(400, 100);
        var mask = Shape(Mask.ShapeRectangle, 0.25, 0.5, 0.1, 0.5);
        mask.GeometryTrack = new KeyframeTrack<MaskGeometry>
        {
            Keyframes =
            [
                new() { Frame = 0, Value = new MaskGeometry { CenterX = 0.25, CenterY = 0.5, Width = 0.1, Height = 0.5 }, InterpolationOut = Interpolation.linear },
                new() { Frame = 20, Value = new MaskGeometry { CenterX = 0.75, CenterY = 0.5, Width = 0.1, Height = 0.5 }, InterpolationOut = Interpolation.hold },
                new() { Frame = 30, Value = new MaskGeometry { CenterX = 0.1, CenterY = 0.5, Width = 0.1, Height = 0.5 } },
            ],
        };

        foreach (var (frame, expected) in new[] { (0, 0.25), (5, 0.375), (10, 0.5), (20, 0.75), (25, 0.75), (30, 0.1), (40, 0.1) })
        {
            var c = MaskRasterizer.RasterizeMask(mask, frame, space);
            double sum = 0, moment = 0;
            for (var i = 0; i < c.Length; i++)
            {
                sum += c[i];
                moment += c[i] * (i % 400 + 0.5);
            }
            Assert.InRange(moment / sum / 400, expected - 0.002, expected + 0.002);
        }
    }

    [Fact]
    public void PathKeys_WithDifferentPointCounts_HoldTheEarlierKey()
    {
        var a = new MaskGeometry { Points = [new(0.1, 0.1), new(0.2, 0.1), new(0.2, 0.2)] };
        var b = new MaskGeometry { Points = [new(0.5, 0.5), new(0.6, 0.5), new(0.6, 0.6), new(0.5, 0.6)] };
        var mid = MaskGeometry.Lerp(a, b, 0.5);
        Assert.Equal(3, mid.Points!.Count);
        Assert.Equal(0.1, mid.Points[0].X);
        var c = new MaskGeometry { Points = [new(0.3, 0.3), new(0.4, 0.3), new(0.4, 0.4)] };
        Assert.Equal(0.2, MaskGeometry.Lerp(a, c, 0.5).Points![0].X, 12);
    }

    [Theory]
    [InlineData("star", "add", "unknown mask shape")]
    [InlineData("ellipse", "xor", "unknown mask mode")]
    public void UnknownShapeOrMode_FailsClosed(string shape, string mode, string reason)
    {
        var mask = Shape(shape, 0.5, 0.5, 0.2, 0.2);
        mask.Mode = mode;
        var error = Assert.Throws<MaskRenderException>(() => MaskRasterizer.CoverageBytes([mask], 0, MaskSpace.Whole(10, 10)));
        Assert.Contains(reason, error.Message);
    }

    [Fact]
    public void InvalidGeometry_FailsClosed()
    {
        var space = MaskSpace.Whole(10, 10);
        var path = new Mask { Shape = Mask.ShapePath, Geometry = new MaskGeometry { Points = [new(0, 0), new(1, 1)] } };
        Assert.Throws<MaskRenderException>(() => MaskRasterizer.RasterizeCombined([path], 0, space));
        var nan = Shape(Mask.ShapeEllipse, double.NaN, 0.5, 0.2, 0.2);
        Assert.Throws<MaskRenderException>(() => MaskRasterizer.RasterizeCombined([nan], 0, space));
        var flat = Shape(Mask.ShapeRectangle, 0.5, 0.5, 0, 0.2);
        Assert.Throws<MaskRenderException>(() => MaskRasterizer.RasterizeCombined([flat], 0, space));
        var badKey = Shape(Mask.ShapeRectangle, 0.5, 0.5, 0.2, 0.2);
        badKey.GeometryTrack = new() { Keyframes = [new() { Frame = 4, Value = new MaskGeometry { Width = -1, Height = 1 } }] };
        Assert.Throws<MaskRenderException>(() => MaskRasterizer.RasterizeCombined([badKey], 0, space));
    }

    // ------------------------------------------------------------------ package format

    [Fact]
    public void ClipWithoutMasks_WritesNoMasksKey()
    {
        var clip = new Clip { Effects = [new Effect { Type = "blur.gaussian" }] };
        var json = JsonSerializer.Serialize(clip, JsonOptions.ForProject);
        Assert.DoesNotContain("\"masks\"", json);
        Assert.DoesNotContain("geometry", json);
    }

    [Fact]
    public void OldProjectWithEffects_KeepsItsBytes()
    {
        var picture = new Clip
        {
            Id = "picture", MediaRef = "media-1", MediaType = ClipType.video, SourceClipType = ClipType.video,
            StartFrame = 12, DurationFrames = 90, TrimStartFrame = 3,
            Transform = new Transform { CenterX = 0.4, CenterY = 0.6, Width = 0.5, Height = 0.5, Rotation = 10 },
            Crop = new Crop { Left = 0.1 },
            Effects =
            [
                new Effect { Id = "fx-exposure", Type = "color.exposure", Params = new() { ["ev"] = new EffectParam { Value = 0.7 } } },
                new Effect { Id = "fx-blur", Type = "blur.gaussian", Enabled = false, Params = new() { ["radius"] = new EffectParam { Value = 4 } } },
            ],
            OpacityTrack = new KeyframeTrack<double> { Keyframes = [new() { Frame = 0, Value = 1 }, new() { Frame = 30, Value = 0.5 }] },
        };
        var title = new Clip { Id = "title", MediaType = ClipType.text, SourceClipType = ClipType.text, TextContent = "Hello", StartFrame = 0, DurationFrames = 40 };
        var project = new ProjectFile
        {
            Timelines = [new Timeline { Id = "sequence", Name = "Main", Tracks = [new Track { Id = "v2", Clips = [title] }, new Track { Id = "v1", Clips = [picture] }] }],
        };

        // Captured from the writer before masks existed (6234ddc9) on the same project, newlines normalised.
        var bytes = project.Encode();
        var lf = Encoding.UTF8.GetBytes(Encoding.UTF8.GetString(bytes).Replace("\r\n", "\n"));
        Assert.Equal("24296B04FC939E7DDCF154FAF163CE895EBDE25C5577E1A69D6139F308D6195F", Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(lf)));
        Assert.Equal(bytes, ProjectFile.Decode(bytes).Encode());
    }

    [Fact]
    public void Masks_RoundTripExactly()
    {
        var ellipse = Shape(Mask.ShapeEllipse, 0.31, 0.4, 0.2, 0.25, 12.5);
        ellipse.Name = "Face";
        ellipse.Feather = 0.02;
        ellipse.Expansion = -0.01;
        ellipse.Opacity = 0.8;
        ellipse.Inverted = true;
        ellipse.GeometryTrack = new() { Keyframes = [new() { Frame = 3, Value = ellipse.Geometry.Clone(), InterpolationOut = Interpolation.linear }] };
        var path = new Mask
        {
            Shape = Mask.ShapePath,
            Mode = Mask.ModeSubtract,
            Enabled = false,
            Geometry = new MaskGeometry { Points = [new(0.1, 0.1), new MaskPoint { X = 0.5, Y = 0.1, OutX = 0.05 }, new(0.3, 0.4)] },
        };
        var clip = new Clip
        {
            Masks = [ellipse, path],
            Effects = [new Effect { Type = "blur.mosaic", Params = new() { ["size"] = new() { Value = 6 } }, Masks = [Shape(Mask.ShapeRectangle, 0.8, 0.1, 0.3, 0.1)] }],
        };

        var first = JsonSerializer.Serialize(clip, JsonOptions.ForProject);
        var back = JsonSerializer.Deserialize<Clip>(first, JsonOptions.ForProject)!;
        Assert.Equal(first, JsonSerializer.Serialize(back, JsonOptions.ForProject));
        Assert.False(back.Masks![1].Enabled);
        Assert.Contains("\"enabled\": false", first);
        Assert.Equal(MaskMath.Signature(clip.Masks!, 7), MaskMath.Signature(back.Masks, 7));

        // A clip copy owns its masks.
        var copy = ClipSplitPreservation.DeepCopy(clip);
        copy.Masks![0].Geometry.CenterX = 0.9;
        copy.Effects![0].Masks![0].Geometry.CenterX = 0.9;
        Assert.Equal(0.31, clip.Masks[0].Geometry.CenterX);
        Assert.Equal(0.8, clip.Effects[0].Masks![0].Geometry.CenterX);
    }

    [Fact]
    public void NewerShape_StillLoads_AndFailsClosedOnRender()
    {
        const string json = "{\"mediaRef\":\"a\",\"startFrame\":0,\"durationFrames\":5,\"masks\":[{\"id\":\"M\",\"shape\":\"star\",\"mode\":\"add\",\"feather\":0,\"expansion\":0,\"opacity\":1,\"geometry\":{\"centerX\":0.5,\"centerY\":0.5,\"width\":0.2,\"height\":0.2},\"points\":7}]}";
        var clip = JsonSerializer.Deserialize<Clip>(json, JsonOptions.ForProject)!;
        Assert.Equal("star", clip.Masks![0].Shape);
        Assert.NotNull(MaskMath.Validate(clip.Masks[0]));
        Assert.True(MaskMath.ClipHasAnyMask(clip));
    }

    [Fact]
    public void Split_ShiftsMaskKeysWithTheTail()
    {
        var timeline = new Timeline { Tracks = [new Track { Clips = [new Clip { Id = "c", MediaRef = "m", StartFrame = 0, DurationFrames = 40 }] }] };
        var clip = timeline.Tracks[0].Clips[0];
        var mask = Shape(Mask.ShapeRectangle, 0.2, 0.5, 0.1, 0.1);
        mask.GeometryTrack = new() { Keyframes = [new() { Frame = 30, Value = mask.Geometry.Clone() }] };
        clip.Masks = [mask];
        var right = ClipSplitPreservation.SplitOffRight(clip, 10);
        Assert.Equal(30, clip.Masks[0].GeometryTrack!.Keyframes[0].Frame);
        Assert.Equal(20, right.Masks![0].GeometryTrack!.Keyframes[0].Frame);
    }

    // ------------------------------------------------------------------ effect masks

    private static VideoFrame Noise(int w, int h, int seed, string format = "rgba", bool opaque = true)
    {
        var rng = new Random(seed);
        var data = new byte[w * h * 4];
        rng.NextBytes(data);
        if (opaque)
            for (var i = 3; i < data.Length; i += 4) data[i] = 255;
        return new VideoFrame(w, h, data, format);
    }

    private static Effect Fx(string type, params (string Key, double Value)[] values) => new()
    {
        Type = type,
        Params = values.ToDictionary(v => v.Key, v => new EffectParam { Value = v.Value }),
    };

    [Theory]
    [InlineData("rgba")]
    [InlineData("bgra")]
    public void OutsideAnEffectMask_PixelsAreTheRenderWithoutThatEffect(string format)
    {
        using var source = Noise(96, 64, 7, format);
        var space = MaskSpace.Whole(96, 64);
        var masked = Fx("color.contrast", ("amount", 1.4));
        masked.Masks = [Shape(Mask.ShapeEllipse, 0.5, 0.5, 0.5, 0.6)];
        masked.Masks[0].Feather = 0.1;
        var exposure = Fx("color.exposure", ("ev", 0.7));
        var saturation = Fx("color.saturation", ("amount", 1.3));
        var renderer = new CpuEffectsRenderer();

        // Colour effects on both sides of the masked one would fuse into a single pass without it.
        using var withMask = renderer.Apply(source, [exposure, masked, saturation], 0, space);
        using var without = renderer.Apply(source, [exposure, saturation], 0, space);
        masked.Masks = null;
        using var everywhere = renderer.Apply(source, [exposure, masked, saturation], 0, space);
        masked.Masks = [Shape(Mask.ShapeEllipse, 0.5, 0.5, 0.5, 0.6)];
        masked.Masks[0].Feather = 0.1;

        var coverage = MaskRasterizer.CoverageBytes(masked.Masks, 0, space)!;
        int outside = 0, inside = 0, changedInside = 0;
        for (var i = 0; i < coverage.Length; i++)
        {
            var o = i * 4;
            if (coverage[i] == 0)
            {
                outside++;
                for (var c = 0; c < 4; c++) Assert.Equal(without.Data[o + c], withMask.Data[o + c]);
            }
            else if (coverage[i] == 255)
            {
                inside++;
                if (!withMask.Data.AsSpan(o, 4).SequenceEqual(without.Data.AsSpan(o, 4))) changedInside++;
                // Inside, the split stack rounds after each step where the fused one rounds once;
                // contrast 1.4 and saturation 1.3 amplify that by up to 3 levels.
                for (var c = 0; c < 4; c++) Assert.InRange(Math.Abs(withMask.Data[o + c] - everywhere.Data[o + c]), 0, 3);
            }
        }
        Assert.True(outside > 1000 && inside > 500 && changedInside > inside / 2, $"outside {outside}, inside {inside}, changed {changedInside}");
        Assert.Equal(source.Data, Noise(96, 64, 7, format).Data);
    }

    [Fact]
    public void MaskedMosaic_ChangesOnlyItsRegion_AndGpuMatchesCpu()
    {
        using var source = Noise(160, 120, 11);
        var space = MaskSpace.Whole(160, 120);
        var mosaic = Fx("blur.mosaic", ("size", 10));
        mosaic.Masks = [Shape(Mask.ShapeRectangle, 0.5, 0.25, 0.5, 0.2)];
        var cpu = new CpuEffectsRenderer();
        using var redacted = cpu.Apply(source, [mosaic], 0, space);

        var coverage = MaskRasterizer.CoverageBytes(mosaic.Masks, 0, space)!;
        for (var i = 0; i < coverage.Length; i++)
        {
            var same = redacted.Data.AsSpan(i * 4, 4).SequenceEqual(source.Data.AsSpan(i * 4, 4));
            if (coverage[i] == 0) Assert.True(same, $"pixel {i} outside the mask changed");
            if (coverage[i] == 255) Assert.False(same, $"pixel {i} inside the mask kept its source value");
        }

        var caps = HardwareCapabilities.Probe();
        using var gpu = new GpuEffectsRenderer(new CpuEffectsRenderer(), caps);
        using var accelerated = ((IFrameEffectsRenderer)gpu).Apply(source, [Fx("color.exposure", ("ev", 0.5)), mosaic], 0, space);
        using var reference = cpu.Apply(source, [Fx("color.exposure", ("ev", 0.5)), mosaic], 0, space);
        Assert.Equal(reference.Data, accelerated.Data);
    }

    [Fact]
    public void Mosaic_CellsAreUniform_AndAnchoredToThePicture()
    {
        using var source = Noise(100, 80, 3);
        var data = (byte[])source.Data.Clone();
        CpuSpatialEffects.Mosaic(data, 100, 80, 10, MaskSpace.Whole(100, 80)); // 8 px cells
        for (var y = 0; y < 80; y++)
        for (var x = 0; x < 100; x++)
        {
            var cell = ((y / 8) * 8 * 100 + (x / 8) * 8) * 4;
            Assert.True(data.AsSpan((y * 100 + x) * 4, 4).SequenceEqual(data.AsSpan(cell, 4)));
        }

        // A crop that starts at x=3 keeps the picture's grid: its first full cell begins at x=5.
        var window = new byte[90 * 80 * 4];
        for (var y = 0; y < 80; y++) Buffer.BlockCopy(source.Data, (y * 100 + 3) * 4, window, y * 90 * 4, 90 * 4);
        CpuSpatialEffects.Mosaic(window, 90, 80, 10, new MaskSpace(100, 80, 3, 0, 90, 80));
        Assert.True(window.AsSpan((5 + 0) * 4, 4).SequenceEqual(data.AsSpan(8 * 4, 4)));
    }

    [Fact]
    public void RendererWithoutMaskSupport_RefusesAMaskedStack()
    {
        IFrameEffectsRenderer plain = new UnmaskedOnlyRenderer();
        using var source = Noise(8, 8, 1);
        var effect = Fx("color.contrast", ("amount", 1.2));
        effect.Masks = [Shape(Mask.ShapeEllipse, 0.5, 0.5, 0.5, 0.5)];
        Assert.Throws<MaskRenderException>(() => plain.Apply(source, [effect], 0, MaskSpace.Whole(8, 8)));
        effect.Masks[0].Enabled = false;
        using var _ = plain.Apply(source, [effect], 0, MaskSpace.Whole(8, 8));
    }

    private sealed class UnmaskedOnlyRenderer : IFrameEffectsRenderer
    {
        public VideoFrame Apply(VideoFrame source, IReadOnlyList<Effect>? effects, int clipRelativeFrame) => source;
    }

    // ------------------------------------------------------------------ clip masks through both compositors

    private const int W = 64, H = 48;

    private static readonly MediaManifest Manifest = new()
    {
        Entries = new[] { "picture", "under" }.Select(id => new MediaManifestEntry { Id = id, Source = MediaSource.External($"/media/{id}.mp4") }).ToList(),
    };

    private static readonly MediaResolver Resolver = new(() => Manifest, () => null);

    private sealed class Pictures : IFrameSource
    {
        public Task<VideoFrame> GetFrameAsync(string path, double seconds, CancellationToken cancellationToken = default)
            => Task.FromResult(Path.GetFileNameWithoutExtension(path) switch
            {
                "picture" => Noise(W, H, 42),
                "under" => new VideoFrame(W, H, Enumerable.Repeat(new byte[] { 20, 90, 200, 255 }, W * H).SelectMany(p => p).ToArray(), "rgba"),
                _ => throw new InvalidOperationException(path),
            });
    }

    private static Clip PictureClip(string id, int start = 0, int duration = 30) => new()
    {
        Id = id, MediaRef = id, MediaType = ClipType.video, SourceClipType = ClipType.video,
        StartFrame = start, DurationFrames = duration,
    };

    private IEnumerable<(string Name, ICompositor Compositor, int Tolerance)> Compositors()
    {
        yield return ("cpu", new CpuCompositor(), 0);
        var caps = HardwareCapabilities.Probe();
        var gpu = new GpuCompositor(new CpuCompositor(), caps);
        output.WriteLine($"gpu ready={gpu.IsGpuReady} ({caps.D3D11AdapterDescription})");
        if (gpu.IsGpuReady) yield return ("gpu", gpu, 1);
        else gpu.Dispose();
    }

    [Fact]
    public async Task ClipMask_CutsThePictureOnBothCompositors()
    {
        var clip = PictureClip("picture");
        clip.Masks = [Shape(Mask.ShapeEllipse, 0.5, 0.5, 0.6, 0.7)];
        clip.Masks[0].Feather = 0.05;
        var timeline = new Timeline { Width = W, Height = H, Tracks = [new Track { Clips = [clip] }] };
        var coverage = MaskRasterizer.CoverageBytes(clip.Masks, 0, MaskSpace.Whole(W, H))!;
        using var picture = Noise(W, H, 42);

        foreach (var (name, compositor, tolerance) in Compositors())
        {
            using var renderer = new TimelineFrameRenderer(new Pictures(), Resolver, compositor);
            using var frame = (await renderer.RenderAsync(timeline, 3, W, H))!;
            for (var i = 0; i < coverage.Length; i++)
            {
                var o = i * 4;
                for (var c = 0; c < 3; c++)
                {
                    var expected = picture.Data[o + c] * coverage[i] / 255.0;
                    var allowed = coverage[i] is 0 or 255 ? 0 : 1 + tolerance;
                    Assert.True(Math.Abs(frame.Data[o + c] - expected) <= allowed + 0.5,
                        $"{name}: pixel {i} channel {c} = {frame.Data[o + c]}, expected {expected:F1} at coverage {coverage[i]}");
                }
                Assert.Equal(255, frame.Data[o + 3]);
            }
            output.WriteLine($"{name}: clip mask matched at {coverage.Length} pixels");
        }
    }

    [Fact]
    public async Task MaskedMosaic_RedactsTheRegionOnBothCompositors_InEveryFrame()
    {
        var clip = PictureClip("picture");
        var mosaic = Fx("blur.mosaic", ("size", 12));
        mosaic.Masks = [Shape(Mask.ShapeRectangle, 0.3, 0.3, 0.4, 0.3)];
        clip.Effects = [mosaic];
        var under = PictureClip("under");
        var timeline = new Timeline { Width = W, Height = H, Tracks = [new Track { Clips = [clip] }, new Track { Clips = [under] }] };
        var coverage = MaskRasterizer.CoverageBytes(mosaic.Masks, 0, MaskSpace.Whole(W, H))!;
        using var picture = Noise(W, H, 42);

        foreach (var (name, compositor, _) in Compositors())
        {
            using var renderer = new TimelineFrameRenderer(new Pictures(), Resolver, compositor);
            for (var frameIndex = 0; frameIndex < 30; frameIndex += 7)
            {
                using var frame = (await renderer.RenderAsync(timeline, frameIndex, W, H))!;
                int inside = 0, revealed = 0;
                for (var i = 0; i < coverage.Length; i++)
                {
                    var same = frame.Data.AsSpan(i * 4, 3).SequenceEqual(picture.Data.AsSpan(i * 4, 3));
                    if (coverage[i] == 0) Assert.True(same, $"{name} frame {frameIndex}: pixel {i} outside the redaction changed");
                    if (coverage[i] != 255) continue;
                    inside++;
                    if (same) revealed++;
                }
                Assert.True(inside > 200, $"{name}: {inside} redacted pixels");
                Assert.True(revealed <= inside / 50, $"{name} frame {frameIndex}: {revealed} of {inside} redacted pixels kept their source value");
            }
        }
    }

    [Fact]
    public async Task CroppedClip_KeepsItsMaskOnTheContent()
    {
        var clip = PictureClip("picture");
        clip.Crop = new Crop { Left = 0.25, Top = 0.125 };
        clip.Masks = [Shape(Mask.ShapeRectangle, 0.5, 0.5, 0.25, 0.25)];
        var timeline = new Timeline { Width = W, Height = H, Tracks = [new Track { Clips = [clip] }] };
        using var renderer = new TimelineFrameRenderer(new Pictures(), Resolver, new CpuCompositor());
        using var frame = (await renderer.RenderAsync(timeline, 0, W, H))!;
        using var picture = Noise(W, H, 42);

        // The crop draws the kept region where it sat; the mask stays on picture pixels 24..39 x 18..29.
        for (var y = 0; y < H; y++)
        for (var x = 0; x < W; x++)
        {
            var o = (y * W + x) * 4;
            var visible = x >= 24 && x < 40 && y >= 18 && y < 30;
            if (visible) Assert.True(frame.Data.AsSpan(o, 3).SequenceEqual(picture.Data.AsSpan(o, 3)), $"({x},{y}) should show the picture");
            else Assert.True(frame.Data[o] == 0 && frame.Data[o + 1] == 0 && frame.Data[o + 2] == 0, $"({x},{y}) should be masked out");
        }
    }

    [Fact]
    public async Task KeyframedClipMask_FollowsItsKeysInTheRender()
    {
        var clip = PictureClip("picture");
        var mask = Shape(Mask.ShapeRectangle, 0.25, 0.5, 0.125, 1.2);
        mask.GeometryTrack = new()
        {
            Keyframes =
            [
                new() { Frame = 0, Value = new MaskGeometry { CenterX = 0.25, CenterY = 0.5, Width = 0.125, Height = 1.2 }, InterpolationOut = Interpolation.linear },
                new() { Frame = 20, Value = new MaskGeometry { CenterX = 0.75, CenterY = 0.5, Width = 0.125, Height = 1.2 } },
            ],
        };
        clip.Masks = [mask];
        var timeline = new Timeline { Width = W, Height = H, Tracks = [new Track { Clips = [clip] }] };
        using var renderer = new TimelineFrameRenderer(new Pictures(), Resolver, new CpuCompositor());
        foreach (var (frameIndex, centre) in new[] { (0, 16), (10, 32), (20, 48), (25, 48) })
        {
            using var frame = (await renderer.RenderAsync(timeline, frameIndex, W, H))!;
            var lit = Enumerable.Range(0, W).Where(x => Enumerable.Range(0, H).Any(y => frame.Data[(y * W + x) * 4] + frame.Data[(y * W + x) * 4 + 1] + frame.Data[(y * W + x) * 4 + 2] > 0)).ToArray();
            Assert.Equal(centre - 4, lit.First());
            Assert.Equal(centre + 3, lit.Last());
        }
    }

    [Fact]
    public async Task AdjustmentLayerMask_LimitsTheGrade()
    {
        var under = PictureClip("under");
        var adjustment = new Clip
        {
            MediaRef = Clip.AdjustmentMediaRef, MediaType = ClipType.image, SourceClipType = ClipType.image,
            StartFrame = 0, DurationFrames = 30,
            Effects = [Fx("color.exposure", ("ev", 1))],
            Masks = [Shape(Mask.ShapeRectangle, 0.25, 0.5, 0.5, 1.2)],
        };
        var timeline = new Timeline { Width = W, Height = H, Tracks = [new Track { Clips = [adjustment] }, new Track { Clips = [under] }] };
        using var renderer = new TimelineFrameRenderer(new Pictures(), Resolver, new CpuCompositor());
        using var frame = (await renderer.RenderAsync(timeline, 5, W, H))!;
        Assert.True(frame.Data[(10 * W + 5) * 4 + 1] > 90, "left half is graded");
        Assert.Equal(new byte[] { 20, 90, 200, 255 }, frame.Data.AsSpan((10 * W + 50) * 4, 4).ToArray());
    }

    [Fact]
    public async Task InvalidMaskOrMaskedText_FailsTheFrame()
    {
        var clip = PictureClip("picture");
        clip.Masks = [Shape("star", 0.5, 0.5, 0.2, 0.2)];
        var timeline = new Timeline { Width = W, Height = H, Tracks = [new Track { Clips = [clip] }] };
        using var renderer = new TimelineFrameRenderer(new Pictures(), Resolver, new CpuCompositor());
        await Assert.ThrowsAsync<MaskRenderException>(() => renderer.RenderAsync(timeline, 0, W, H));

        var text = new Clip { MediaType = ClipType.text, TextContent = "player_one", StartFrame = 0, DurationFrames = 30 };
        text.Masks = [Shape(Mask.ShapeRectangle, 0.5, 0.5, 0.2, 0.2)];
        var textTimeline = new Timeline { Width = W, Height = H, Tracks = [new Track { Clips = [text] }] };
        await Assert.ThrowsAsync<MaskRenderException>(() => renderer.RenderAsync(textTimeline, 0, W, H));
    }

    [Fact]
    public async Task MaskedEffectOnText_OrABadMaskOnASkippedAdjustment_FailsTheFrame()
    {
        // Regression: text checked only its clip masks; an adjustment with nothing to draw skipped its masks.
        using var renderer = new TimelineFrameRenderer(new Pictures(), Resolver, new CpuCompositor());
        var mosaic = Fx("blur.mosaic", ("size", 10));
        mosaic.Masks = [Shape(Mask.ShapeRectangle, 0.5, 0.5, 0.2, 0.2)];
        var text = new Clip { MediaType = ClipType.text, TextContent = "player_one", StartFrame = 0, DurationFrames = 30, Effects = [mosaic] };
        await Assert.ThrowsAsync<MaskRenderException>(() =>
            renderer.RenderAsync(new Timeline { Width = W, Height = H, Tracks = [new Track { Clips = [text] }] }, 0, W, H));

        var under = PictureClip("under");
        foreach (var adjustment in new[]
                 {
                     // No enabled effect and a normal blend: skipped before any mask is drawn.
                     new Clip { MediaRef = Clip.AdjustmentMediaRef, MediaType = ClipType.image, SourceClipType = ClipType.image,
                         StartFrame = 0, DurationFrames = 30, Masks = [Shape("star", 0.5, 0.5, 0.2, 0.2)] },
                     // An effect, but nothing beneath it at this frame: pruned before it renders.
                     new Clip { MediaRef = Clip.AdjustmentMediaRef, MediaType = ClipType.image, SourceClipType = ClipType.image,
                         StartFrame = 0, DurationFrames = 30, Effects = [Fx("color.exposure", ("ev", 1))],
                         Masks = [Shape(Mask.ShapeEllipse, double.NaN, 0.5, 0.2, 0.2)] },
                 })
        {
            var withUnder = new Timeline { Width = W, Height = H, Tracks = [new Track { Clips = [adjustment] }, new Track { Clips = [under] }] };
            await Assert.ThrowsAsync<MaskRenderException>(() => renderer.RenderAsync(withUnder, 5, W, H));
            var alone = new Timeline { Width = W, Height = H, Tracks = [new Track { Clips = [adjustment] }] };
            await Assert.ThrowsAsync<MaskRenderException>(() => renderer.RenderAsync(alone, 5, W, H));
        }
    }

    [Fact]
    public void GpuRenderer_ThreeArgumentApply_SendsAMaskedStackToTheCpuReference()
    {
        using var source = Noise(80, 60, 13);
        var masked = Fx("color.exposure", ("ev", 0.8));
        masked.Masks = [Shape(Mask.ShapeEllipse, 0.4, 0.5, 0.5, 0.5)];
        var stack = new List<Effect> { masked, Fx("blur.gaussian", ("radius", 2)) };
        var caps = HardwareCapabilities.Probe();
        using var gpu = new GpuEffectsRenderer(new CpuEffectsRenderer(), caps);
        using var accelerated = gpu.Apply(source, stack, 0);
        using var reference = new CpuEffectsRenderer().Apply(source, stack, 0);
        Assert.Equal(reference.Data, accelerated.Data);

        masked.Masks[0].Shape = "star";
        Assert.Throws<MaskRenderException>(() => gpu.Apply(source, stack, 0));
    }

    [Fact]
    public void GpuCompositor_PassesAMaskFailureThrough_AndKeepsItsDevice()
    {
        var caps = HardwareCapabilities.Probe();
        using var gpu = new GpuCompositor(new CpuCompositor(), caps);
        if (!gpu.IsGpuReady)
        {
            output.WriteLine("no D3D11 device: the compositor's catch is not reachable here");
            return;
        }
        using var picture = Noise(W, H, 42);
        var layers = new List<CompositorLayer>
        {
            new(picture, 1, 1.0, new Transform(), null, false),
            new(0, 1.0, null, _ => throw new MaskRenderException("bad mask")),
        };
        Assert.Throws<MaskRenderException>(() => gpu.Render(layers, W, H));
        Assert.True(gpu.IsGpuReady, "a mask failure must not take the D3D11 device down");
    }

    [Fact]
    public void ClipMask_NeverWritesIntoTheDecodedPicture()
    {
        using var picture = Noise(16, 16, 5, opaque: false);
        var before = (byte[])picture.Data.Clone();
        var masks = new List<Mask> { Shape(Mask.ShapeEllipse, 0.5, 0.5, 0.5, 0.5) };
        using var masked = MaskedPicture.Render(new CpuEffectsRenderer(), picture, null, masks, 0, MaskSpace.Whole(16, 16));
        Assert.NotSame(picture, masked);
        Assert.Equal(before, picture.Data);
        var coverage = MaskRasterizer.CoverageBytes(masks, 0, MaskSpace.Whole(16, 16))!;
        for (var i = 0; i < coverage.Length; i++)
        {
            Assert.Equal((byte)((before[i * 4 + 3] * coverage[i] + 127) / 255), masked.Data[i * 4 + 3]);
            Assert.Equal(before[i * 4], masked.Data[i * 4]);
        }
    }

    [Fact]
    public void Mosaic_IsRegisteredForRedaction()
    {
        var descriptor = EffectRegistry.GetDescriptor("blur.mosaic");
        Assert.NotNull(descriptor);
        Assert.Equal("Mosaic", EffectRegistry.GetDisplayName("blur.mosaic"));
        Assert.Equal("Blur & sharpen", EffectRegistry.GetCategory("blur.mosaic"));
        Assert.DoesNotContain("blur.mosaic", GpuEffectsRenderer.GpuSupportedTypes);
    }
}
