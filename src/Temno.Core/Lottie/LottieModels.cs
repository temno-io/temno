namespace Temno.Core.Lottie;

/// <summary>Kind of customizable template slot discovered in a Lottie file (WP-311 D-4, WP-318 foundation).</summary>
public enum LottieSlotKind
{
    Unknown = 0,
    Color,
    Text,
    Scalar,
    Vector,
    Image,
}

/// <summary>Font reference declared in a Lottie file and its resolution status on this machine (WP-311 D-3).</summary>
public sealed record LottieFontInfo(
    string Name,
    string Family,
    string Style,
    bool HasEmbeddedGlyphs,
    bool IsMissing,
    string? ResolvedPath = null);

/// <summary>
/// Read-only slot descriptor extracted from Lottie v1.0 <c>slots</c> or named text/color layers
/// so the Inspector can display them today and WP-318 can bind them as editable template fields.
/// </summary>
public sealed record LottieSlotInfo(
    string Id,
    LottieSlotKind Kind,
    string Source,
    string? LayerName,
    string? DisplayValue,
    double[]? ColorRgba = null);

/// <summary>Text layer extracted from a Lottie composition or precomposition.</summary>
public sealed record LottieTextLayerInfo(
    string LayerName,
    int LayerIndex,
    string Text,
    string FontName,
    double FontSize,
    string? SlotId);

/// <summary>Parsed, WinUI-free metadata for a Lottie (.json or .lottie) animation.</summary>
public sealed record LottieMetadata(
    int Width,
    int Height,
    double Fps,
    double InPoint,
    double OutPoint,
    int FrameCount,
    double DurationSeconds,
    string? Version,
    string? Name,
    bool IsDotLottie,
    bool HasExpressions,
    IReadOnlyList<LottieFontInfo> Fonts,
    IReadOnlyList<string> MissingFonts,
    IReadOnlyList<LottieSlotInfo> Slots,
    IReadOnlyList<LottieTextLayerInfo> TextLayers);
