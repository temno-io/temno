using System.Diagnostics.CodeAnalysis;
using System.Threading.Tasks;
using Temno.Core.Editing;
using Temno.Core.Models;

namespace Temno.Media.Effects;

/// <summary>
/// Portable RGBA/BGRA reference renderer for the v1 color and spatial effects. It works in
/// straight-alpha pixel space and never mutates the decoded source frame.
/// </summary>
public sealed class CpuEffectsRenderer : IFrameEffectsRenderer
{
    private const double RedLuma = 0.2126;
    private const double GreenLuma = 0.7152;
    private const double BlueLuma = 0.0722;

    /// <summary>
    /// When set, rendered frames are written into a buffer rented from this pool instead
    /// of allocating a fresh full-frame LOH array on every call. Only the preview provider sets
    /// it; export and direct callers allocate unpooled frames as before.
    /// </summary>
    public FrameBufferPool? OutputPool { get; set; }

    public VideoFrame Apply(VideoFrame source, IReadOnlyList<Effect>? effects, int clipRelativeFrame)
        => ApplyCore(source, effects, clipRelativeFrame, OutputPool, maskSpace: null);

    public VideoFrame Apply(VideoFrame source, IReadOnlyList<Effect>? effects, int clipRelativeFrame, MaskSpace maskSpace)
        => ApplyCore(source, effects, clipRelativeFrame, OutputPool, maskSpace);

    internal VideoFrame Apply(
        VideoFrame source,
        IReadOnlyList<Effect>? effects,
        int clipRelativeFrame,
        FrameBufferPool? outputPool,
        MaskSpace? maskSpace = null)
        => ApplyCore(source, effects, clipRelativeFrame, outputPool, maskSpace);

    private static VideoFrame ApplyCore(
        VideoFrame source,
        IReadOnlyList<Effect>? effects,
        int clipRelativeFrame,
        FrameBufferPool? outputPool,
        MaskSpace? maskSpace)
    {
        ArgumentNullException.ThrowIfNull(source);
        if (clipRelativeFrame < 0)
            throw new ArgumentOutOfRangeException(nameof(clipRelativeFrame));

        if (source.Width <= 0) throw new ArgumentOutOfRangeException(nameof(source), "Frame width must be positive.");
        if (source.Height <= 0) throw new ArgumentOutOfRangeException(nameof(source), "Frame height must be positive.");

        var requiredLength = checked(source.Width * source.Height * 4);
        if (source.Data.Length < requiredLength)
            throw new ArgumentException("Frame data is smaller than its declared RGBA/BGRA dimensions.", nameof(source));

        var format = source.PixelFormat.Trim();
        var isRgba = string.Equals(format, "rgba", StringComparison.OrdinalIgnoreCase);
        var isBgra = string.Equals(format, "bgra", StringComparison.OrdinalIgnoreCase);
        if (!isRgba && !isBgra)
            throw new NotSupportedException($"CPU effects require RGBA or BGRA frames, not '{source.PixelFormat}'.");

        // A stack with nothing enabled is a no-op, so hand the source frame straight back.
        // Callers treat returned frames as read-only and dispose the source only when Apply
        // handed back a different instance.
        if (!HasEnabledEffect(effects))
            return source;

        var w = source.Width;
        var h = source.Height;
        var space = maskSpace ?? MaskSpace.Whole(w, h);
        if (space.Width != w || space.Height != h)
            throw new MaskRenderException($"mask window {space.Width}x{space.Height} does not match the {w}x{h} frame");

        if (MaskMath.AnyEffectMasked(effects))
            return ApplyMaskedStack(source, effects, clipRelativeFrame, outputPool, space, isRgba);

        var redIndex = isRgba ? 0 : 2;
        var blueIndex = isRgba ? 2 : 0;

        var outputFrame = outputPool?.Rent(w, h, source.PixelFormat)
            ?? new VideoFrame(w, h, new byte[requiredLength], source.PixelFormat);
        try
        {
            var output = outputFrame.Data;
            Buffer.BlockCopy(source.Data, 0, output, 0, requiredLength);

            // Apply in stack order so spatial and color ops interleave accurately, while fusing
            // contiguous color ops into a single pass (one byte quantization per color run).
            List<ColorOperation>? colorRun = null;

            foreach (var effect in effects)
            {
                if (!effect.Enabled) continue;
                if (IsColorEffectType(effect.Type))
                {
                    if (TryResolveColorOperation(effect, clipRelativeFrame, out var op))
                    {
                        colorRun ??= new List<ColorOperation>(effects.Count);
                        colorRun.Add(op);
                    }
                    continue;
                }

                if (colorRun is { Count: > 0 })
                {
                    ApplyColorRunInPlace(output, requiredLength, redIndex, blueIndex, colorRun);
                    colorRun.Clear();
                }

                ApplySpatialEffect(effect, output, w, h, redIndex, blueIndex, clipRelativeFrame, space);
            }

            if (colorRun is { Count: > 0 })
                ApplyColorRunInPlace(output, requiredLength, redIndex, blueIndex, colorRun);

            return outputFrame;
        }
        catch
        {
            outputFrame.Dispose();
            throw;
        }
    }

    private static void ApplySpatialEffect(
        Effect effect, byte[] output, int w, int h, int redIndex, int blueIndex, int clipRelativeFrame, MaskSpace space)
    {
        switch (effect.Type)
        {
            case "blur.gaussian":
                CpuSpatialEffects.GaussianBlur(output, w, h, redIndex, blueIndex,
                    ResolveParameter(effect, "radius", clipRelativeFrame));
                break;
            case "blur.sharpen":
                CpuSpatialEffects.Sharpen(output, w, h, redIndex, blueIndex,
                    ResolveParameter(effect, "amount", clipRelativeFrame));
                break;
            case "blur.noiseReduction":
                CpuSpatialEffects.NoiseReduction(output, w, h, redIndex, blueIndex,
                    ResolveParameter(effect, "amount", clipRelativeFrame));
                break;
            case "blur.motion":
                CpuSpatialEffects.MotionBlur(output, w, h, redIndex, blueIndex,
                    ResolveParameter(effect, "radius", clipRelativeFrame),
                    ResolveParameter(effect, "angle", clipRelativeFrame));
                break;
            case "blur.mosaic":
                CpuSpatialEffects.Mosaic(output, w, h,
                    ResolveParameter(effect, "size", clipRelativeFrame), space);
                break;
            case "stylize.grain":
                CpuSpatialEffects.Grain(output, w, h, redIndex, blueIndex,
                    ResolveParameter(effect, "amount", clipRelativeFrame),
                    ResolveParameter(effect, "size", clipRelativeFrame),
                    clipRelativeFrame);
                break;
            case "stylize.vignette":
                CpuSpatialEffects.Vignette(output, w, h, redIndex, blueIndex,
                    ResolveParameter(effect, "amount", clipRelativeFrame),
                    ResolveParameter(effect, "midpoint", clipRelativeFrame),
                    ResolveParameter(effect, "roundness", clipRelativeFrame),
                    ResolveParameter(effect, "feather", clipRelativeFrame));
                break;
            case "stylize.glow":
                CpuSpatialEffects.Glow(output, w, h, redIndex, blueIndex,
                    ResolveParameter(effect, "intensity", clipRelativeFrame),
                    ResolveParameter(effect, "radius", clipRelativeFrame),
                    ResolveParameter(effect, "threshold", clipRelativeFrame),
                    ResolveParameter(effect, "warmth", clipRelativeFrame));
                break;
            case "detail.clarity":
                CpuSpatialEffects.Clarity(output, w, h, redIndex, blueIndex,
                    ResolveParameter(effect, "clarity", clipRelativeFrame),
                    ResolveParameter(effect, "dehaze", clipRelativeFrame));
                break;
            case "key.chroma":
                CpuSpatialEffects.ChromaKey(output, w, h, redIndex, blueIndex,
                    ResolveParameter(effect, "keyHue", clipRelativeFrame),
                    ResolveParameter(effect, "tolerance", clipRelativeFrame),
                    ResolveParameter(effect, "softness", clipRelativeFrame),
                    ResolveParameter(effect, "spill", clipRelativeFrame));
                break;
        }
    }

    /// <summary>
    /// A stack with at least one masked effect. Effects run in order; a masked effect blends its
    /// output with its input by its mask's coverage. Where no effect mask covers a pixel, the pixel
    /// is copied from the stack rendered without the masked effects, so it is byte-identical to the
    /// render with those effects off even when unmasked colour effects on both sides of a masked one
    /// would otherwise round once more than the fused single pass.
    /// </summary>
    private static VideoFrame ApplyMaskedStack(
        VideoFrame source,
        IReadOnlyList<Effect> effects,
        int clipRelativeFrame,
        FrameBufferPool? outputPool,
        MaskSpace space,
        bool isRgba)
    {
        var w = source.Width;
        var h = source.Height;
        var requiredLength = checked(w * h * 4);
        var redIndex = isRgba ? 0 : 2;
        var blueIndex = isRgba ? 2 : 0;

        // Rasterise every mask before touching pixels: an invalid mask fails the frame up front.
        var coverages = new Dictionary<Effect, byte[]>(ReferenceEqualityComparer.Instance);
        var union = new byte[w * h];
        var unmasked = new List<Effect>(effects.Count);
        foreach (var effect in effects)
        {
            if (!effect.Enabled) continue;
            if (!MaskMath.HasActive(effect.Masks))
            {
                unmasked.Add(effect);
                continue;
            }

            var coverage = MaskRasterizer.CoverageBytes(effect.Masks, clipRelativeFrame, space)!;
            if (coverage.Length != union.Length)
                throw new MaskRenderException("effect mask coverage does not match the frame");
            coverages[effect] = coverage;
            for (var i = 0; i < union.Length; i++)
            {
                if (coverage[i] > union[i]) union[i] = coverage[i];
            }
        }

        var outputFrame = outputPool?.Rent(w, h, source.PixelFormat)
            ?? new VideoFrame(w, h, new byte[requiredLength], source.PixelFormat);
        VideoFrame? outside = null;
        byte[]? before = null;
        try
        {
            var output = outputFrame.Data;
            Buffer.BlockCopy(source.Data, 0, output, 0, requiredLength);
            List<ColorOperation>? colorRun = null;

            foreach (var effect in effects)
            {
                if (!effect.Enabled) continue;
                var masked = coverages.TryGetValue(effect, out var coverage);
                if (!masked && IsColorEffectType(effect.Type))
                {
                    if (TryResolveColorOperation(effect, clipRelativeFrame, out var op))
                    {
                        colorRun ??= new List<ColorOperation>(effects.Count);
                        colorRun.Add(op);
                    }
                    continue;
                }

                if (colorRun is { Count: > 0 })
                {
                    ApplyColorRunInPlace(output, requiredLength, redIndex, blueIndex, colorRun);
                    colorRun.Clear();
                }

                if (!masked)
                {
                    ApplySpatialEffect(effect, output, w, h, redIndex, blueIndex, clipRelativeFrame, space);
                    continue;
                }

                before ??= new byte[requiredLength];
                Buffer.BlockCopy(output, 0, before, 0, requiredLength);
                if (IsColorEffectType(effect.Type))
                {
                    if (TryResolveColorOperation(effect, clipRelativeFrame, out var single))
                        ApplyColorRunInPlace(output, requiredLength, redIndex, blueIndex, [single]);
                }
                else
                {
                    ApplySpatialEffect(effect, output, w, h, redIndex, blueIndex, clipRelativeFrame, space);
                }
                BlendByCoverage(output, before, coverage!);
            }

            if (colorRun is { Count: > 0 })
                ApplyColorRunInPlace(output, requiredLength, redIndex, blueIndex, colorRun);

            outside = ApplyCore(source, unmasked, clipRelativeFrame, outputPool: null, space);
            var outsideData = outside.Data;
            for (var i = 0; i < union.Length; i++)
            {
                if (union[i] != 0) continue;
                var o = i * 4;
                output[o] = outsideData[o];
                output[o + 1] = outsideData[o + 1];
                output[o + 2] = outsideData[o + 2];
                output[o + 3] = outsideData[o + 3];
            }

            return outputFrame;
        }
        catch
        {
            outputFrame.Dispose();
            throw;
        }
        finally
        {
            if (outside is not null && !ReferenceEquals(outside, source))
                outside.Dispose();
        }
    }

    /// <summary><c>output = before + (output − before) · coverage / 255</c>, exact at 0 and 255.</summary>
    internal static void BlendByCoverage(byte[] output, byte[] before, byte[] coverage)
    {
        for (var i = 0; i < coverage.Length; i++)
        {
            var m = coverage[i];
            var o = i * 4;
            if (m == 255) continue;
            if (m == 0)
            {
                output[o] = before[o];
                output[o + 1] = before[o + 1];
                output[o + 2] = before[o + 2];
                output[o + 3] = before[o + 3];
                continue;
            }

            for (var c = 0; c < 4; c++)
            {
                var b = before[o + c];
                var v = (output[o + c] - b) * m;
                output[o + c] = (byte)(b + (v >= 0 ? (v + 127) / 255 : (v - 127) / 255));
            }
        }
    }

    /// <summary>True when at least one effect in the stack is enabled, i.e. Apply is not identity.</summary>
    public static bool HasEnabledEffect([NotNullWhen(true)] IReadOnlyList<Effect>? effects)
    {
        if (effects is null) return false;
        for (var i = 0; i < effects.Count; i++)
        {
            if (effects[i].Enabled) return true;
        }

        return false;
    }

    internal static bool IsColorEffectType(string? type) => type switch
    {
        "color.exposure" or
        "color.contrast" or
        "color.saturation" or
        "color.temperature" or
        "color.vibrance" or
        "color.highlightsShadows" or
        "color.blacksWhites" or
        "color.curves" or
        "color.wheels" or
        "color.hueCurves" or
        "color.lut" => true,
        _ => false,
    };

    private static void ApplyColorRunInPlace(
        byte[] output,
        int requiredLength,
        int redIndex,
        int blueIndex,
        List<ColorOperation> ops)
    {
        if (ops.Count == 0) return;

        // Fast path: when every op in the run acts independently on R, G, and B (exposure,
        // contrast, temperature, blacks/whites, wheels, curves), evaluate the full double-precision
        // chain once across the 256 possible byte levels per channel. Output is bit-identical to
        // evaluating per pixel while avoiding millions of Math.Pow calls per frame.
        if (AllChannelIndependent(ops))
        {
            Span<byte> lutR = stackalloc byte[256];
            Span<byte> lutG = stackalloc byte[256];
            Span<byte> lutB = stackalloc byte[256];
            for (var i = 0; i < 256; i++)
            {
                var v = i / 255.0;
                double r = v, g = v, b = v;
                ApplyOpsToPixel(ref r, ref g, ref b, ops);
                lutR[i] = ToByte(r);
                lutG[i] = ToByte(g);
                lutB[i] = ToByte(b);
            }

            for (var offset = 0; offset < requiredLength; offset += 4)
            {
                output[offset + redIndex] = lutR[output[offset + redIndex]];
                output[offset + 1] = lutG[output[offset + 1]];
                output[offset + blueIndex] = lutB[output[offset + blueIndex]];
            }
            return;
        }

        var pixelCount = requiredLength / 4;
        // Cross-channel runs containing transcendental/LUT/HSL math (exposure, wheels, hueCurves,
        // 3D LUT) are compute-bound on software fallback; fan out across cores in coarse stripes
        // so large frames stay interactive when D3D11 is unavailable.
        var useParallel = pixelCount >= 65536
            && Environment.ProcessorCount > 1
            && HasComputeHeavyOp(ops);

        if (!useParallel)
        {
            ApplyColorRange(output, 0, requiredLength, redIndex, blueIndex, ops);
            return;
        }

        const int pixelsPerChunk = 16384;
        var chunks = (pixelCount + pixelsPerChunk - 1) / pixelsPerChunk;
        Parallel.For(0, chunks, chunk =>
        {
            var start = chunk * pixelsPerChunk * 4;
            var end = Math.Min(requiredLength, start + pixelsPerChunk * 4);
            ApplyColorRange(output, start, end, redIndex, blueIndex, ops);
        });
    }

    private static void ApplyColorRange(
        byte[] output,
        int startOffset,
        int endOffset,
        int redIndex,
        int blueIndex,
        List<ColorOperation> ops)
    {
        for (var offset = startOffset; offset < endOffset; offset += 4)
        {
            var red = output[offset + redIndex] / 255.0;
            var green = output[offset + 1] / 255.0;
            var blue = output[offset + blueIndex] / 255.0;
            ApplyOpsToPixel(ref red, ref green, ref blue, ops);
            output[offset + redIndex] = ToByte(red);
            output[offset + 1] = ToByte(green);
            output[offset + blueIndex] = ToByte(blue);
        }
    }

    private static bool AllChannelIndependent(List<ColorOperation> ops)
    {
        for (var i = 0; i < ops.Count; i++)
        {
            switch (ops[i].Kind)
            {
                case ColorOperationKind.Exposure:
                case ColorOperationKind.Contrast:
                case ColorOperationKind.Temperature:
                case ColorOperationKind.BlacksWhites:
                case ColorOperationKind.MasterCurve:
                case ColorOperationKind.Wheels:
                    continue;
                default:
                    return false;
            }
        }
        return true;
    }

    private static bool HasComputeHeavyOp(List<ColorOperation> ops)
    {
        for (var i = 0; i < ops.Count; i++)
        {
            if (ops[i].Kind is ColorOperationKind.Exposure
                or ColorOperationKind.Wheels
                or ColorOperationKind.HueCurves
                or ColorOperationKind.Lut)
            {
                return true;
            }
        }
        return ops.Count >= 3;
    }

    private static void ApplyOpsToPixel(ref double red, ref double green, ref double blue, List<ColorOperation> ops)
    {
        for (var i = 0; i < ops.Count; i++)
        {
            var operation = ops[i];
            switch (operation.Kind)
            {
                case ColorOperationKind.Exposure:
                    ApplyExposureMultiplier(ref red, ref green, ref blue, operation.Value);
                    break;
                case ColorOperationKind.Contrast:
                    ApplyContrast(ref red, ref green, ref blue, operation.Value);
                    break;
                case ColorOperationKind.Saturation:
                    ApplySaturation(ref red, ref green, ref blue, operation.Value);
                    break;
                case ColorOperationKind.Temperature:
                    ApplyTemperature(ref red, ref green, ref blue, operation.Value, operation.Value2);
                    break;
                case ColorOperationKind.Vibrance:
                    ApplyVibrance(ref red, ref green, ref blue, operation.Value);
                    break;
                case ColorOperationKind.HighlightsShadows:
                    ApplyHighlightsShadows(ref red, ref green, ref blue, operation.Value, operation.Value2);
                    break;
                case ColorOperationKind.BlacksWhites:
                    ApplyBlacksWhites(ref red, ref green, ref blue, operation.Value, operation.Value2);
                    break;
                case ColorOperationKind.MasterCurve:
                    if (operation.CurveLut is { Length: > 0 } lut)
                        ApplyMasterCurveLut(ref red, ref green, ref blue, lut);
                    break;
                case ColorOperationKind.Wheels:
                    if (operation.Wheels is { } wheels)
                        ColorWheelsMath.Apply(ref red, ref green, ref blue, wheels);
                    break;
                case ColorOperationKind.HueCurves:
                    operation.HueCurves?.Apply(ref red, ref green, ref blue);
                    break;
                case ColorOperationKind.Lut:
                    if (operation.CubeLut is { } cube)
                        cube.Apply(ref red, ref green, ref blue, operation.Value);
                    break;
            }
        }
    }

    private static bool TryResolveColorOperation(Effect effect, int clipRelativeFrame, out ColorOperation op)
    {
        op = default;
        switch (effect.Type)
        {
            case "color.exposure":
            {
                var ev = ResolveParameter(effect, "ev", clipRelativeFrame);
                if (Math.Abs(ev) < 1e-9) return false;
                op = new ColorOperation(ColorOperationKind.Exposure, Math.Pow(2.0, ev));
                return true;
            }
            case "color.contrast":
            {
                var amount = ResolveParameter(effect, "amount", clipRelativeFrame);
                if (Math.Abs(amount - 1.0) < 1e-9) return false;
                op = new ColorOperation(ColorOperationKind.Contrast, amount);
                return true;
            }
            case "color.saturation":
            {
                var amount = ResolveParameter(effect, "amount", clipRelativeFrame);
                if (Math.Abs(amount - 1.0) < 1e-9) return false;
                op = new ColorOperation(ColorOperationKind.Saturation, amount);
                return true;
            }
            case "color.temperature":
            {
                var temp = ResolveParameter(effect, "temperature", clipRelativeFrame);
                var tint = ResolveParameter(effect, "tint", clipRelativeFrame);
                // ColorTemperature.ApplyRgb treats D65Kelvin (6500 K) as identity, NOT NeutralKelvin.
                if (Math.Abs(temp - ColorTemperature.D65Kelvin) < 1e-9 && Math.Abs(tint) < 1e-9)
                    return false;
                op = new ColorOperation(ColorOperationKind.Temperature, temp, tint);
                return true;
            }
            case "color.vibrance":
            {
                var amount = ResolveParameter(effect, "amount", clipRelativeFrame);
                if (Math.Abs(amount) < 1e-9) return false;
                op = new ColorOperation(ColorOperationKind.Vibrance, amount);
                return true;
            }
            case "color.highlightsShadows":
            {
                var highlights = ResolveParameter(effect, "highlights", clipRelativeFrame);
                var shadows = ResolveParameter(effect, "shadows", clipRelativeFrame);
                if (Math.Abs(highlights) < 1e-9 && Math.Abs(shadows) < 1e-9) return false;
                op = new ColorOperation(ColorOperationKind.HighlightsShadows, highlights, shadows);
                return true;
            }
            case "color.blacksWhites":
            {
                var blacks = ResolveParameter(effect, "blacks", clipRelativeFrame);
                var whites = ResolveParameter(effect, "whites", clipRelativeFrame);
                if (Math.Abs(blacks) < 1e-9 && Math.Abs(whites) < 1e-9) return false;
                var blackPoint = blacks * 0.15;
                var whitePoint = 1.0 - whites * 0.15;
                if (Math.Abs(whitePoint - blackPoint) < 1e-4) return false;
                op = new ColorOperation(ColorOperationKind.BlacksWhites, blacks, whites);
                return true;
            }
            case "color.curves":
            {
                if (effect.Params is not null
                    && effect.Params.TryGetValue("curve", out var cv)
                    && cv.String is { Length: > 0 } json)
                {
                    var lut = GradeCurveLutCache.Get(json);
                    if (lut is not null)
                    {
                        op = new ColorOperation(ColorOperationKind.MasterCurve, 0, 0, lut);
                        return true;
                    }
                }
                return false;
            }
            case "color.wheels":
            {
                var lx = ResolveParameter(effect, "lift_x", clipRelativeFrame);
                var ly = ResolveParameter(effect, "lift_y", clipRelativeFrame);
                var lm = ResolveParameter(effect, "lift_m", clipRelativeFrame);
                var gx = ResolveParameter(effect, "gamma_x", clipRelativeFrame);
                var gy = ResolveParameter(effect, "gamma_y", clipRelativeFrame);
                var gm = ResolveParameter(effect, "gamma_m", clipRelativeFrame);
                var hx = ResolveParameter(effect, "gain_x", clipRelativeFrame);
                var hy = ResolveParameter(effect, "gain_y", clipRelativeFrame);
                var hm = ResolveParameter(effect, "gain_m", clipRelativeFrame);
                if (!ColorWheelsMath.IsNeutral(lx, ly, lm, gx, gy, gm, hx, hy, hm))
                {
                    var coef = ColorWheelsMath.FromParams(lx, ly, lm, gx, gy, gm, hx, hy, hm);
                    op = new ColorOperation(ColorOperationKind.Wheels, 0, 0, null, coef);
                    return true;
                }
                return false;
            }
            case "color.hueCurves":
            {
                if (effect.Params is not null
                    && effect.Params.TryGetValue("curves", out var hc)
                    && hc.String is { Length: > 0 } hjson)
                {
                    var cached = HueCurvesCache.Get(hjson);
                    if (cached is not null)
                    {
                        op = new ColorOperation(ColorOperationKind.HueCurves, 0, 0, null, null, cached);
                        return true;
                    }
                }
                return false;
            }
            case "color.lut":
            {
                if (effect.Params is not null
                    && effect.Params.TryGetValue("path", out var pathParam)
                    && pathParam.String is { Length: > 0 } path)
                {
                    var cube = CubeLutCache.Get(path);
                    if (cube is not null)
                    {
                        var intensity = ResolveParameter(effect, "intensity", clipRelativeFrame);
                        if (intensity > 0)
                        {
                            op = new ColorOperation(ColorOperationKind.Lut, intensity, 0, null, null, null, cube);
                            return true;
                        }
                    }
                }
                return false;
            }
            default:
                return false;
        }
    }

    /// <summary>Per-channel 256 LUTs: [0]=R, [1]=G, [2]=B after master then channel curve.</summary>
    internal static float[]? BakeMasterCurveLut(GradeCurve grade)
    {
        if (grade.IsIdentity) return null;

        var lut = new float[256 * 3];
        for (var i = 0; i < 256; i++)
        {
            var x = i / 255.0;
            lut[i] = (float)grade.MapChannel(x, grade.Red);
            lut[256 + i] = (float)grade.MapChannel(x, grade.Green);
            lut[512 + i] = (float)grade.MapChannel(x, grade.Blue);
        }
        return lut;
    }

    private static void ApplyMasterCurveLut(ref double red, ref double green, ref double blue, float[] lut)
    {
        if (lut.Length >= 768)
        {
            red = SampleLutChannel(lut, 0, red);
            green = SampleLutChannel(lut, 1, green);
            blue = SampleLutChannel(lut, 2, blue);
            return;
        }
        red = SampleLut(lut, red);
        green = SampleLut(lut, green);
        blue = SampleLut(lut, blue);
    }

    private static double SampleLutChannel(float[] lut, int channel, double value)
    {
        value = Clamp01(value);
        var baseIdx = channel * 256;
        var scaled = value * 255;
        var i0 = (int)scaled;
        if (i0 >= 255) return lut[baseIdx + 255];
        var t = scaled - i0;
        return lut[baseIdx + i0] * (1 - t) + lut[baseIdx + i0 + 1] * t;
    }

    private static double SampleLut(float[] lut, double value)
    {
        value = Clamp01(value);
        var scaled = value * (lut.Length - 1);
        var i0 = (int)scaled;
        if (i0 >= lut.Length - 1) return lut[^1];
        var t = scaled - i0;
        return lut[i0] * (1 - t) + lut[i0 + 1] * t;
    }

    internal static double ResolveParameter(Effect effect, string key, int clipRelativeFrame)
    {
        var descriptor = EffectRegistry.GetDescriptor(effect.Type)
            ?? throw new InvalidOperationException($"Missing effect descriptor for '{effect.Type}'.");
        var spec = descriptor.Params.Find(candidate => candidate.Key == key)
            ?? throw new InvalidOperationException($"Missing parameter '{key}' for effect '{effect.Type}'.");

        var value = effect.Params is not null && effect.Params.TryGetValue(key, out var parameter)
            ? parameter.Resolved(clipRelativeFrame, spec.DefaultValue)
            : spec.DefaultValue;
        return Math.Clamp(value, spec.Min, spec.Max);
    }

    private static void ApplyExposureMultiplier(ref double red, ref double green, ref double blue, double multiplier)
    {
        red = Clamp01(LinearToSrgb(SrgbToLinear(red) * multiplier));
        green = Clamp01(LinearToSrgb(SrgbToLinear(green) * multiplier));
        blue = Clamp01(LinearToSrgb(SrgbToLinear(blue) * multiplier));
    }

    private static void ApplyContrast(ref double red, ref double green, ref double blue, double amount)
    {
        red = Clamp01((red - 0.5) * amount + 0.5);
        green = Clamp01((green - 0.5) * amount + 0.5);
        blue = Clamp01((blue - 0.5) * amount + 0.5);
    }

    private static void ApplySaturation(ref double red, ref double green, ref double blue, double amount)
    {
        var luma = red * RedLuma + green * GreenLuma + blue * BlueLuma;
        red = Clamp01(luma + (red - luma) * amount);
        green = Clamp01(luma + (green - luma) * amount);
        blue = Clamp01(luma + (blue - luma) * amount);
    }

    /// <summary>Map Kelvin-ish temperature (2000–11000, D65 6500 identity) + tint (−100…100) to RGB bias.</summary>
    private static void ApplyTemperature(ref double red, ref double green, ref double blue, double temperature, double tint)
        => ColorTemperature.ApplyRgb(ref red, ref green, ref blue, temperature, tint);

    /// <summary>Vibrance: boost low-saturation pixels more than already-saturated ones.</summary>
    private static void ApplyVibrance(ref double red, ref double green, ref double blue, double amount)
    {
        var max = Math.Max(red, Math.Max(green, blue));
        var min = Math.Min(red, Math.Min(green, blue));
        var sat = max <= 1e-6 ? 0 : (max - min) / max;
        var strength = 1.0 + amount * (1.0 - sat);
        ApplySaturation(ref red, ref green, ref blue, strength);
    }

    private static void ApplyHighlightsShadows(ref double red, ref double green, ref double blue, double highlights, double shadows)
    {
        var luma = red * RedLuma + green * GreenLuma + blue * BlueLuma;
        var shadowW = 1.0 - Smoothstep(0.0, 0.5, luma);
        var highW = Smoothstep(0.5, 1.0, luma);
        var lift = shadows * 0.25 * shadowW + highlights * 0.25 * highW;
        red = Clamp01(red + lift);
        green = Clamp01(green + lift);
        blue = Clamp01(blue + lift);
    }

    private static void ApplyBlacksWhites(ref double red, ref double green, ref double blue, double blacks, double whites)
    {
        var blackPoint = blacks * 0.15;
        var whitePoint = 1.0 - whites * 0.15;
        if (Math.Abs(whitePoint - blackPoint) < 1e-4) return;
        red = Clamp01((red - blackPoint) / (whitePoint - blackPoint));
        green = Clamp01((green - blackPoint) / (whitePoint - blackPoint));
        blue = Clamp01((blue - blackPoint) / (whitePoint - blackPoint));
    }

    private static double Smoothstep(double edge0, double edge1, double x)
    {
        var t = Clamp01((x - edge0) / (edge1 - edge0));
        return t * t * (3 - 2 * t);
    }

    private static double SrgbToLinear(double value)
    {
        value = Clamp01(value);
        return value <= 0.04045
            ? value / 12.92
            : Math.Pow((value + 0.055) / 1.055, 2.4);
    }

    private static double LinearToSrgb(double value)
    {
        return value <= 0.0031308
            ? value * 12.92
            : 1.055 * Math.Pow(value, 1.0 / 2.4) - 0.055;
    }

    private static byte ToByte(double value)
        => (byte)Math.Clamp(
            (int)Math.Round(Clamp01(value) * 255.0, MidpointRounding.AwayFromZero),
            byte.MinValue,
            byte.MaxValue);

    private static double Clamp01(double value) => Math.Clamp(value, 0.0, 1.0);

    private enum ColorOperationKind
    {
        Exposure,
        Contrast,
        Saturation,
        Temperature,
        Vibrance,
        HighlightsShadows,
        BlacksWhites,
        MasterCurve,
        Wheels,
        HueCurves,
        Lut,
    }

    private readonly record struct ColorOperation(
        ColorOperationKind Kind,
        double Value,
        double Value2 = 0,
        float[]? CurveLut = null,
        ColorWheelsMath.Coefficients? Wheels = null,
        PreparedHueCurves? HueCurves = null,
        CubeLut? CubeLut = null);
}

/// <summary>
/// Pre-sorted immutable representation of <see cref="HueCurves"/> so neither CPU nor GPU re-parses
/// JSON or re-sorts control points per frame or per pixel.
/// </summary>
internal sealed class PreparedHueCurves
{
    public readonly CurvePoint[] HueVsHue;
    public readonly CurvePoint[] HueVsSat;
    public readonly CurvePoint[] HueVsLum;

    public PreparedHueCurves(HueCurves curves)
    {
        HueVsHue = SortPoints(curves.HueVsHue);
        HueVsSat = SortPoints(curves.HueVsSat);
        HueVsLum = SortPoints(curves.HueVsLum);
    }

    public void Apply(ref double red, ref double green, ref double blue)
    {
        RgbToHsl(red, green, blue, out var h, out var s, out var l);

        if (HueVsHue.Length > 0)
        {
            var y = SampleSorted(HueVsHue, h);
            h += (y - HueCurves.NeutralY) * 2.0;
            h -= Math.Floor(h);
        }
        if (HueVsSat.Length > 0)
        {
            var y = SampleSorted(HueVsSat, h);
            s = Math.Clamp(s * (y * 2.0), 0.0, 1.0);
        }
        if (HueVsLum.Length > 0)
        {
            var y = SampleSorted(HueVsLum, h);
            l = Math.Clamp(l + (y - HueCurves.NeutralY), 0.0, 1.0);
        }

        HslToRgb(h, s, l, out red, out green, out blue);
    }

    private static CurvePoint[] SortPoints(List<CurvePoint>? points)
    {
        if (points is null || points.Count == 0) return [];
        var copy = points.ToArray();
        var needsSort = false;
        for (var i = 1; i < copy.Length; i++)
        {
            if (copy[i].X < copy[i - 1].X)
            {
                needsSort = true;
                break;
            }
        }
        if (needsSort)
            Array.Sort(copy, static (a, b) => a.X.CompareTo(b.X));
        return copy;
    }

    private static double SampleSorted(CurvePoint[] sorted, double x)
    {
        x = Math.Clamp(x, 0.0, 1.0);
        if (sorted.Length == 0) return x;
        if (sorted.Length == 1 || x <= sorted[0].X)
            return Math.Clamp(sorted[0].Y, 0.0, 1.0);
        var last = sorted[^1];
        if (x >= last.X)
            return Math.Clamp(last.Y, 0.0, 1.0);

        for (var i = 1; i < sorted.Length; i++)
        {
            var b = sorted[i];
            if (x > b.X) continue;
            var a = sorted[i - 1];
            var span = b.X - a.X;
            if (span < 1e-9)
                return Math.Clamp(b.Y, 0.0, 1.0);
            var t = (x - a.X) / span;
            return Math.Clamp(a.Y + t * (b.Y - a.Y), 0.0, 1.0);
        }
        return x;
    }

    private static void RgbToHsl(double r, double g, double b, out double h, out double s, out double l)
    {
        var max = Math.Max(r, Math.Max(g, b));
        var min = Math.Min(r, Math.Min(g, b));
        l = (max + min) / 2.0;
        if (Math.Abs(max - min) < 1e-9)
        {
            h = 0;
            s = 0;
            return;
        }
        var d = max - min;
        s = l > 0.5 ? d / (2.0 - max - min) : d / (max + min);
        if (max == r) h = ((g - b) / d + (g < b ? 6.0 : 0.0)) / 6.0;
        else if (max == g) h = ((b - r) / d + 2.0) / 6.0;
        else h = ((r - g) / d + 4.0) / 6.0;
    }

    private static void HslToRgb(double h, double s, double l, out double r, out double g, out double b)
    {
        if (s <= 1e-9)
        {
            r = g = b = l;
            return;
        }
        static double Hue2Rgb(double p, double q, double t)
        {
            if (t < 0) t += 1;
            if (t > 1) t -= 1;
            if (t < 1.0 / 6.0) return p + (q - p) * 6.0 * t;
            if (t < 0.5) return q;
            if (t < 2.0 / 3.0) return p + (q - p) * (2.0 / 3.0 - t) * 6.0;
            return p;
        }
        var q = l < 0.5 ? l * (1.0 + s) : l + s - l * s;
        var p = 2.0 * l - q;
        r = Math.Clamp(Hue2Rgb(p, q, h + 1.0 / 3.0), 0.0, 1.0);
        g = Math.Clamp(Hue2Rgb(p, q, h), 0.0, 1.0);
        b = Math.Clamp(Hue2Rgb(p, q, h - 1.0 / 3.0), 0.0, 1.0);
    }
}

/// <summary>Bounded cache of baked 768-float master/RGB curve LUTs keyed by curve JSON.</summary>
internal static class GradeCurveLutCache
{
    private const int MaxEntries = 64;
    private static readonly object Gate = new();
    private static readonly Dictionary<string, LinkedListNode<(string Key, float[]? Lut)>> Map = new(StringComparer.Ordinal);
    private static readonly LinkedList<(string Key, float[]? Lut)> Lru = new();

    public static float[]? Get(string json)
    {
        lock (Gate)
        {
            if (Map.TryGetValue(json, out var hit))
            {
                Lru.Remove(hit);
                Lru.AddFirst(hit);
                return hit.Value.Lut;
            }
        }

        var grade = GradeCurve.Decode(json);
        var lut = grade is not null && !grade.IsIdentity ? CpuEffectsRenderer.BakeMasterCurveLut(grade) : null;

        lock (Gate)
        {
            if (Map.TryGetValue(json, out var existing))
            {
                Lru.Remove(existing);
                Lru.AddFirst(existing);
                return existing.Value.Lut;
            }

            var node = new LinkedListNode<(string, float[]?)>((json, lut));
            Lru.AddFirst(node);
            Map[json] = node;
            while (Map.Count > MaxEntries && Lru.Last is { } oldest)
            {
                Lru.RemoveLast();
                Map.Remove(oldest.Value.Key);
            }
        }

        return lut;
    }
}

/// <summary>Bounded cache of decoded, pre-sorted <see cref="PreparedHueCurves"/> keyed by JSON.</summary>
internal static class HueCurvesCache
{
    private const int MaxEntries = 64;
    private static readonly object Gate = new();
    private static readonly Dictionary<string, LinkedListNode<(string Key, PreparedHueCurves? Curves)>> Map = new(StringComparer.Ordinal);
    private static readonly LinkedList<(string Key, PreparedHueCurves? Curves)> Lru = new();

    public static PreparedHueCurves? Get(string json)
    {
        lock (Gate)
        {
            if (Map.TryGetValue(json, out var hit))
            {
                Lru.Remove(hit);
                Lru.AddFirst(hit);
                return hit.Value.Curves;
            }
        }

        var decoded = HueCurves.Decode(json);
        var prepared = decoded is not null && !decoded.IsIdentity ? new PreparedHueCurves(decoded) : null;

        lock (Gate)
        {
            if (Map.TryGetValue(json, out var existing))
            {
                Lru.Remove(existing);
                Lru.AddFirst(existing);
                return existing.Value.Curves;
            }

            var node = new LinkedListNode<(string, PreparedHueCurves?)>((json, prepared));
            Lru.AddFirst(node);
            Map[json] = node;
            while (Map.Count > MaxEntries && Lru.Last is { } oldest)
            {
                Lru.RemoveLast();
                Map.Remove(oldest.Value.Key);
            }
        }

        return prepared;
    }
}

/// <summary>Process-wide bounded .cube cache keyed by path + last write time.</summary>
internal static class CubeLutCache
{
    private const int MaxEntries = 32;
    private static readonly object Gate = new();
    private static readonly Dictionary<string, (long Mtime, CubeLut Lut)> Map = new(StringComparer.OrdinalIgnoreCase);

    public static CubeLut? Get(string path)
    {
        try
        {
            if (!File.Exists(path)) return null;
            var mtime = File.GetLastWriteTimeUtc(path).Ticks;
            lock (Gate)
            {
                if (Map.TryGetValue(path, out var entry) && entry.Mtime == mtime)
                    return entry.Lut;
            }
            var lut = CubeLut.TryLoadFile(path);
            if (lut is null) return null;
            lock (Gate)
            {
                if (Map.Count >= MaxEntries && !Map.ContainsKey(path))
                    Map.Clear();
                Map[path] = (mtime, lut);
            }
            return lut;
        }
        catch
        {
            return null;
        }
    }
}
