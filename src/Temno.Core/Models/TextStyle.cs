using System;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Temno.Core.Models;

public enum TextAlignment
{
    Left,
    Center,
    Right
}

/// <summary>
/// Mac raw values are lowercase ("left"/"center"/"right"); [JsonPropertyName]
/// on enum members is ignored by JsonStringEnumConverter, so a camelCase
/// naming policy is required for parity. Reads stay case-insensitive.
/// </summary>
public sealed class TextAlignmentJsonConverter : JsonStringEnumConverter<TextAlignment>
{
    public TextAlignmentJsonConverter() : base(JsonNamingPolicy.CamelCase) { }
}

public sealed class TextStyle
{
    [JsonExtensionData]
    public Dictionary<string, JsonElement>? ExtensionData { get; set; }

    [JsonPropertyName("fontName")]
    public string FontName { get; set; } = "Helvetica-Bold";

    [JsonPropertyName("fontSize")]
    public double FontSize { get; set; } = 96;

    [JsonPropertyName("fontScale")]
    public double FontScale { get; set; } = 1.0;

    [JsonPropertyName("isBold")]
    public bool IsBold { get; set; } = true;

    [JsonPropertyName("isItalic")]
    public bool IsItalic { get; set; } = false;

    [JsonPropertyName("color")]
    public RGBA Color { get; set; } = new RGBA();

    [JsonPropertyName("alignment")]
    [JsonConverter(typeof(TextAlignmentJsonConverter))]
    public TextAlignment Alignment { get; set; } = TextAlignment.Center;

    [JsonPropertyName("shadow")]
    public ShadowStyle Shadow { get; set; } = new ShadowStyle();

    [JsonPropertyName("background")]
    public FillStyle Background { get; set; } = new FillStyle { Enabled = false, Color = new RGBA { R = 0, G = 0, B = 0, A = 0.6 } };

    [JsonPropertyName("border")]
    public FillStyle Border { get; set; } = new FillStyle { Enabled = false, Color = new RGBA { R = 0, G = 0, B = 0, A = 1 } };

    /// <summary>
    /// Windows-only shape and material of the caption background pill. Null keeps the default
    /// solid rounded box. Mac ignores the key and draws its own background.
    /// </summary>
    [JsonPropertyName("backgroundLook")]
    public BoxLook? BackgroundLook { get; set; }

    /// <summary>
    /// Windows-only visible outline thickness outside the glyph, as a fraction of the font size.
    /// Null uses <see cref="DefaultOutlineWidth"/>.
    /// </summary>
    [JsonPropertyName("outlineWidth")]
    public double? OutlineWidth { get; set; }

    public const double DefaultOutlineWidth = 0.04;
    public const double MaxOutlineWidth = 0.25;

    /// <summary>Effective outline width, clamped.</summary>
    [JsonIgnore]
    public double EffectiveOutlineWidth
        => Math.Clamp(OutlineWidth is { } w && double.IsFinite(w) ? w : DefaultOutlineWidth, 0, MaxOutlineWidth);

    public sealed class RGBA
    {
        [JsonPropertyName("r")]
        public double R { get; set; } = 1.0;

        [JsonPropertyName("g")]
        public double G { get; set; } = 1.0;

        [JsonPropertyName("b")]
        public double B { get; set; } = 1.0;

        [JsonPropertyName("a")]
        public double A { get; set; } = 1.0;
    }

    public sealed class ShadowStyle
    {
        [JsonExtensionData]
        public Dictionary<string, JsonElement>? ExtensionData { get; set; }

        [JsonPropertyName("enabled")]
        public bool Enabled { get; set; } = true;

        [JsonPropertyName("color")]
        public RGBA Color { get; set; } = new RGBA { R = 0, G = 0, B = 0, A = 0.6 };

        [JsonPropertyName("offsetX")]
        public double OffsetX { get; set; } = 0;

        [JsonPropertyName("offsetY")]
        public double OffsetY { get; set; } = -2;

        [JsonPropertyName("blur")]
        public double Blur { get; set; } = 6;
    }

    public sealed class FillStyle
    {
        [JsonExtensionData]
        public Dictionary<string, JsonElement>? ExtensionData { get; set; }

        [JsonPropertyName("enabled")]
        public bool Enabled { get; set; } = false;

        [JsonPropertyName("color")]
        public RGBA Color { get; set; } = new RGBA();
    }
}

/// <summary>
/// Shape and material of a box drawn behind text: the caption background pill or the Highlight
/// Block. Every field is optional; null means the renderer's default for that box.
/// </summary>
public sealed class BoxLook
{
    public const string Solid = "solid";
    public const string Gradient = "gradient";
    public const string Glass = "glass";
    public const string Glow = "glow";
    public const string Underline = "underline";

    /// <summary>Materials in UI order.</summary>
    public static readonly string[] Materials = [Solid, Gradient, Glass, Glow, Underline];

    [JsonExtensionData]
    public Dictionary<string, JsonElement>? ExtensionData { get; set; }

    /// <summary>One of <see cref="Materials"/>; unknown or null values render as solid.</summary>
    [JsonPropertyName("material")]
    public string? Material { get; set; }

    /// <summary>Corner roundness, 0 (square) to 1 (full pill: radius = half the shorter side).</summary>
    [JsonPropertyName("roundness")]
    public double? Roundness { get; set; }

    /// <summary>Vertical padding around the text ink, as a fraction of the font size.</summary>
    [JsonPropertyName("padding")]
    public double? Padding { get; set; }

    public static string NormalizeMaterial(string? material)
        => material is not null && Materials.Contains(material, StringComparer.OrdinalIgnoreCase)
            ? material.ToLowerInvariant()
            : Solid;

    [JsonIgnore]
    public string EffectiveMaterial => NormalizeMaterial(Material);

    /// <summary>True when every field is unset and no unknown keys are carried, so the box renders as default.</summary>
    [JsonIgnore]
    public bool IsDefault =>
        (Material is null || NormalizeMaterial(Material) == Solid)
        && Roundness is null
        && Padding is null
        && (ExtensionData is null || ExtensionData.Count == 0);

    public BoxLook Clone() => new()
    {
        Material = Material,
        Roundness = Roundness,
        Padding = Padding,
        ExtensionData = ExtensionData is null ? null : new Dictionary<string, JsonElement>(ExtensionData),
    };

    /// <summary>
    /// Applies <paramref name="patch"/> onto <paramref name="existing"/> while preserving any unknown
    /// JSON extension keys already present on <paramref name="existing"/>. Returns null when the result
    /// is completely default (no known overrides and no extension data).
    /// </summary>
    public static BoxLook? MergeWith(BoxLook? existing, BoxLook patch)
    {
        var merged = patch.Clone();
        if (existing?.ExtensionData is { Count: > 0 } prior)
        {
            merged.ExtensionData ??= new Dictionary<string, JsonElement>(StringComparer.Ordinal);
            foreach (var (key, value) in prior)
                merged.ExtensionData.TryAdd(key, value);
        }
        return merged.IsDefault ? null : merged;
    }

    /// <summary>Stable text form for raster cache keys.</summary>
    public static string Signature(BoxLook? look)
        => look is null
            ? "-"
            : $"{NormalizeMaterial(look.Material)}|{look.Roundness?.ToString("R", System.Globalization.CultureInfo.InvariantCulture) ?? "-"}|{look.Padding?.ToString("R", System.Globalization.CultureInfo.InvariantCulture) ?? "-"}";
}

public sealed class TextStylePreset
{
    [JsonPropertyName("id")]
    public string Id { get; set; } = "";

    [JsonPropertyName("name")]
    public string Name { get; set; } = "";

    [JsonPropertyName("style")]
    public TextStyle Style { get; set; } = new TextStyle();

    public TextStylePreset()
    {
        Id = Guid.NewGuid().ToString();
    }

    public TextStylePreset(string name, TextStyle style)
    {
        Id = Guid.NewGuid().ToString();
        Name = name;
        Style = style;
    }
}
