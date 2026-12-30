using System.Globalization;
using System.Text;
using System.Text.Json.Serialization;

namespace Temno.Core.Models;

/// <summary>
/// One mask shape on a clip (limits where the clip is visible) or on an effect (limits where the
/// effect applies). Temno-only: the Mac app ignores the <c>masks</c> key, so it plays a masked clip
/// unmasked (docs/contracts/project-package.md § Masks).
/// <para>Geometry is in the clip's own picture: x and y are fractions of the full, uncropped source
/// picture (0..1 across it), so a mask follows the content through crop, scale, position and rotation.
/// Feather and expansion are fractions of the picture's shorter side.</para>
/// <para>Shape and mode stay strings: a project written by a newer Temno with a shape this build does
/// not know still opens, and rendering it fails closed (<see cref="MaskMath.Validate"/>).</para>
/// </summary>
public sealed class Mask
{
    public const string ShapeRectangle = "rectangle";
    public const string ShapeEllipse = "ellipse";
    public const string ShapePath = "path";

    public const string ModeAdd = "add";
    public const string ModeSubtract = "subtract";
    public const string ModeIntersect = "intersect";

    public const double MaxFeather = 0.5;
    public const double MaxExpansion = 0.5;
    public const int MinPathPoints = 3;
    public const int MaxPathPoints = 256;

    [JsonPropertyName("id")]
    public string Id { get; set; } = Timeline.NewId();

    [JsonPropertyName("name"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Name { get; set; }

    [JsonPropertyName("shape")]
    public string Shape { get; set; } = ShapeEllipse;

    [JsonPropertyName("mode")]
    public string Mode { get; set; } = ModeAdd;

    private bool _enabled = true;

    [JsonIgnore]
    public bool Enabled
    {
        get => _enabled;
        set => _enabled = value;
    }

    /// <summary>Written only as <c>"enabled": false</c>, like <see cref="Clip.StoredEnabled"/>.</summary>
    [JsonInclude, JsonPropertyName("enabled"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [System.ComponentModel.EditorBrowsable(System.ComponentModel.EditorBrowsableState.Never)]
    public bool? StoredEnabled
    {
        get => _enabled ? null : false;
        private set => _enabled = value ?? true;
    }

    [JsonPropertyName("inverted"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool Inverted { get; set; }

    /// <summary>Width of the soft edge, centred on the boundary, as a fraction of the picture's shorter side.</summary>
    [JsonPropertyName("feather")]
    public double Feather { get; set; }

    /// <summary>Grows (positive) or shrinks (negative) the shape, as a fraction of the picture's shorter side.</summary>
    [JsonPropertyName("expansion")]
    public double Expansion { get; set; }

    /// <summary>0..1, applied after <see cref="Inverted"/>.</summary>
    [JsonPropertyName("opacity")]
    public double Opacity { get; set; } = 1.0;

    [JsonPropertyName("geometry")]
    public MaskGeometry Geometry { get; set; } = new();

    /// <summary>Keyframed geometry; frames are clip-relative, like every other clip track.</summary>
    [JsonPropertyName("geometryTrack"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public KeyframeTrack<MaskGeometry>? GeometryTrack { get; set; }

    /// <summary>The geometry at a clip-relative frame offset.</summary>
    public MaskGeometry GeometryAt(int clipRelativeFrame)
    {
        if (GeometryTrack is not { IsActive: true } track) return Geometry;
        return KeyframeMath.Sample(track, clipRelativeFrame, Geometry, MaskGeometry.Lerp);
    }

    public Mask Clone() => new()
    {
        Id = Id,
        Name = Name,
        Shape = Shape,
        Mode = Mode,
        Enabled = Enabled,
        Inverted = Inverted,
        Feather = Feather,
        Expansion = Expansion,
        Opacity = Opacity,
        Geometry = Geometry.Clone(),
        GeometryTrack = GeometryTrack?.Clone(g => g.Clone()),
    };
}

/// <summary>
/// Rectangle and ellipse use the centre, size and rotation (degrees, clockwise, turned in picture
/// pixels so a circle stays round). A path uses <see cref="Points"/> and ignores the rest.
/// </summary>
public sealed class MaskGeometry
{
    [JsonPropertyName("centerX")]
    public double CenterX { get; set; } = 0.5;

    [JsonPropertyName("centerY")]
    public double CenterY { get; set; } = 0.5;

    [JsonPropertyName("width")]
    public double Width { get; set; } = 0.5;

    [JsonPropertyName("height")]
    public double Height { get; set; } = 0.5;

    [JsonPropertyName("rotation"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public double Rotation { get; set; }

    [JsonPropertyName("points"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<MaskPoint>? Points { get; set; }

    public MaskGeometry Clone() => new()
    {
        CenterX = CenterX,
        CenterY = CenterY,
        Width = Width,
        Height = Height,
        Rotation = Rotation,
        Points = Points?.Select(p => p.Clone()).ToList(),
    };

    /// <summary>
    /// Linear blend of two keys. Paths blend point by point when both keys have the same number
    /// of points; otherwise the earlier key holds, because there is no honest pairing.
    /// </summary>
    public static MaskGeometry Lerp(MaskGeometry a, MaskGeometry b, double t)
    {
        List<MaskPoint>? points;
        if (a.Points is null && b.Points is null)
            points = null;
        else if (a.Points is { } pa && b.Points is { } pb && pa.Count == pb.Count)
            points = pa.Select((p, i) => MaskPoint.Lerp(p, pb[i], t)).ToList();
        else
            points = a.Points?.Select(p => p.Clone()).ToList();

        return new MaskGeometry
        {
            CenterX = KeyframeMath.Lerp(a.CenterX, b.CenterX, t),
            CenterY = KeyframeMath.Lerp(a.CenterY, b.CenterY, t),
            Width = KeyframeMath.Lerp(a.Width, b.Width, t),
            Height = KeyframeMath.Lerp(a.Height, b.Height, t),
            Rotation = KeyframeMath.Lerp(a.Rotation, b.Rotation, t),
            Points = points,
        };
    }
}

/// <summary>
/// A path vertex. <see cref="InX"/>/<see cref="InY"/> and <see cref="OutX"/>/<see cref="OutY"/> are
/// bezier handles relative to the vertex; all four zero is a sharp corner.
/// </summary>
public sealed class MaskPoint
{
    [JsonPropertyName("x")]
    public double X { get; set; }

    [JsonPropertyName("y")]
    public double Y { get; set; }

    [JsonPropertyName("inX"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public double InX { get; set; }

    [JsonPropertyName("inY"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public double InY { get; set; }

    [JsonPropertyName("outX"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public double OutX { get; set; }

    [JsonPropertyName("outY"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public double OutY { get; set; }

    public MaskPoint() { }

    public MaskPoint(double x, double y)
    {
        X = x;
        Y = y;
    }

    [JsonIgnore]
    public bool IsCorner => InX == 0 && InY == 0 && OutX == 0 && OutY == 0;

    public MaskPoint Clone() => new() { X = X, Y = Y, InX = InX, InY = InY, OutX = OutX, OutY = OutY };

    public static MaskPoint Lerp(MaskPoint a, MaskPoint b, double t) => new()
    {
        X = KeyframeMath.Lerp(a.X, b.X, t),
        Y = KeyframeMath.Lerp(a.Y, b.Y, t),
        InX = KeyframeMath.Lerp(a.InX, b.InX, t),
        InY = KeyframeMath.Lerp(a.InY, b.InY, t),
        OutX = KeyframeMath.Lerp(a.OutX, b.OutX, t),
        OutY = KeyframeMath.Lerp(a.OutY, b.OutY, t),
    };
}

/// <summary>Validation and queries shared by the renderer, smart render, the editor and MCP.</summary>
public static class MaskMath
{
    public static bool IsKnownShape(string? shape)
        => shape is Mask.ShapeRectangle or Mask.ShapeEllipse or Mask.ShapePath;

    public static bool IsKnownMode(string? mode)
        => mode is Mask.ModeAdd or Mask.ModeSubtract or Mask.ModeIntersect;

    /// <summary>True when at least one mask in the list is enabled, i.e. the list changes pixels.</summary>
    public static bool HasActive(IReadOnlyList<Mask>? masks)
    {
        if (masks is null) return false;
        for (var i = 0; i < masks.Count; i++)
        {
            if (masks[i] is { Enabled: true }) return true;
        }
        return false;
    }

    /// <summary>True when any enabled effect in the stack carries an enabled mask.</summary>
    public static bool AnyEffectMasked(IReadOnlyList<Effect>? effects)
    {
        if (effects is null) return false;
        for (var i = 0; i < effects.Count; i++)
        {
            if (effects[i] is { Enabled: true } e && HasActive(e.Masks)) return true;
        }
        return false;
    }

    /// <summary>True when the clip or any of its effects holds a mask, enabled or not.</summary>
    public static bool ClipHasAnyMask(Clip clip)
    {
        ArgumentNullException.ThrowIfNull(clip);
        if (clip.Masks is { Count: > 0 }) return true;
        if (clip.Effects is null) return false;
        foreach (var effect in clip.Effects)
        {
            if (effect.Masks is { Count: > 0 }) return true;
        }
        return false;
    }

    /// <summary>
    /// Null when <paramref name="mask"/> can be rasterised at every frame; otherwise the reason it
    /// cannot. The renderer refuses (throws) rather than drawing an unmasked picture.
    /// </summary>
    public static string? Validate(Mask? mask)
    {
        if (mask is null) return "mask is null";
        if (!IsKnownShape(mask.Shape)) return $"unknown mask shape '{mask.Shape}'";
        if (!IsKnownMode(mask.Mode)) return $"unknown mask mode '{mask.Mode}'";
        if (!double.IsFinite(mask.Feather) || mask.Feather < 0 || mask.Feather > Mask.MaxFeather)
            return $"feather must be between 0 and {Mask.MaxFeather.ToString(CultureInfo.InvariantCulture)}";
        if (!double.IsFinite(mask.Expansion) || Math.Abs(mask.Expansion) > Mask.MaxExpansion)
            return $"expansion must be between -{Mask.MaxExpansion.ToString(CultureInfo.InvariantCulture)} and {Mask.MaxExpansion.ToString(CultureInfo.InvariantCulture)}";
        if (!double.IsFinite(mask.Opacity) || mask.Opacity < 0 || mask.Opacity > 1)
            return "opacity must be between 0 and 1";
        if (ValidateGeometry(mask.Shape, mask.Geometry) is { } geometryError)
            return geometryError;
        if (mask.GeometryTrack is { } track)
        {
            foreach (var key in track.Keyframes)
            {
                if (ValidateGeometry(mask.Shape, key?.Value) is { } keyError)
                    return $"keyframe at {key?.Frame ?? 0}: {keyError}";
            }
        }
        return null;
    }

    public static string? ValidateGeometry(string shape, MaskGeometry? geometry)
    {
        if (geometry is null) return "geometry is missing";
        if (!double.IsFinite(geometry.CenterX) || !double.IsFinite(geometry.CenterY)
            || !double.IsFinite(geometry.Width) || !double.IsFinite(geometry.Height)
            || !double.IsFinite(geometry.Rotation))
            return "geometry values must be finite numbers";
        if (shape == Mask.ShapePath)
        {
            if (geometry.Points is not { } points || points.Count < Mask.MinPathPoints)
                return $"a path needs at least {Mask.MinPathPoints} points";
            if (points.Count > Mask.MaxPathPoints)
                return $"a path holds at most {Mask.MaxPathPoints} points";
            foreach (var p in points)
            {
                if (p is null || !double.IsFinite(p.X) || !double.IsFinite(p.Y)
                    || !double.IsFinite(p.InX) || !double.IsFinite(p.InY)
                    || !double.IsFinite(p.OutX) || !double.IsFinite(p.OutY))
                    return "path points must be finite numbers";
            }
            return null;
        }
        if (!(geometry.Width > 0) || !(geometry.Height > 0))
            return "width and height must be greater than 0";
        return null;
    }

    /// <summary>
    /// A stable text key for everything that changes the combined coverage of
    /// <paramref name="masks"/> at <paramref name="clipRelativeFrame"/>. Used to cache rasters.
    /// </summary>
    public static string Signature(IReadOnlyList<Mask> masks, int clipRelativeFrame)
    {
        var sb = new StringBuilder(64 * masks.Count);
        foreach (var mask in masks)
        {
            if (mask is not { Enabled: true }) continue;
            var g = mask.GeometryAt(clipRelativeFrame);
            sb.Append(mask.Shape).Append('|').Append(mask.Mode).Append('|').Append(mask.Inverted ? 'i' : 'n').Append('|');
            Append(sb, mask.Feather);
            Append(sb, mask.Expansion);
            Append(sb, mask.Opacity).Append('|');
            Append(sb, g.CenterX); Append(sb, g.CenterY); Append(sb, g.Width); Append(sb, g.Height); Append(sb, g.Rotation);
            if (mask.Shape == Mask.ShapePath && g.Points is { } points)
            {
                foreach (var p in points)
                {
                    sb.Append(';');
                    Append(sb, p.X); Append(sb, p.Y); Append(sb, p.InX); Append(sb, p.InY); Append(sb, p.OutX); Append(sb, p.OutY);
                }
            }
            sb.Append('#');
        }
        return sb.ToString();

        static StringBuilder Append(StringBuilder b, double v)
            => b.Append(v.ToString("R", CultureInfo.InvariantCulture)).Append(',');
    }
}
