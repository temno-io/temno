namespace Temno.Core.Ui;

/// <summary>
/// WP-459: canonical 8-color NLE label palette mirroring WP-205 <c>MarkerPalette</c>.
/// Stored in <c>media.json</c> as lowercase palette names (<c>green</c>, <c>red</c>, …) and
/// omitted when empty for Mac compatibility.
/// </summary>
public static class MediaLabelPalette
{
    public readonly record struct Swatch(string Id, string Name, string Hex);

    public static IReadOnlyList<Swatch> Swatches { get; } = Array.AsReadOnly(
    [
        new Swatch("green", "Green", "#3FA34D"),
        new Swatch("red", "Red", "#E5484D"),
        new Swatch("orange", "Orange", "#ED8B33"),
        new Swatch("yellow", "Yellow", "#E3B341"),
        new Swatch("blue", "Blue", "#4A90D9"),
        new Swatch("violet", "Violet", "#9B6DDE"),
        new Swatch("pink", "Pink", "#E484B7"),
        new Swatch("white", "White", "#D8D8D8"),
    ]);

    /// <summary>Special filter token matching items with no color label assigned.</summary>
    public const string NoneFilterToken = "none";

    /// <summary>
    /// Normalizes a label name or matching WP-205 hex to its canonical lowercase id, or <c>null</c>
    /// for empty / <c>"none"</c>. Returns false for unrecognized non-empty values.
    /// </summary>
    public static bool TryNormalize(string? raw, out string? canonical)
    {
        canonical = null;
        if (string.IsNullOrWhiteSpace(raw))
            return true;

        var trimmed = raw.Trim();
        if (string.Equals(trimmed, NoneFilterToken, StringComparison.OrdinalIgnoreCase))
            return true;

        foreach (var swatch in Swatches)
        {
            if (string.Equals(trimmed, swatch.Id, StringComparison.OrdinalIgnoreCase)
                || string.Equals(trimmed, swatch.Name, StringComparison.OrdinalIgnoreCase)
                || string.Equals(trimmed, swatch.Hex, StringComparison.OrdinalIgnoreCase))
            {
                canonical = swatch.Id;
                return true;
            }
        }

        return false;
    }

    public static Swatch? Find(string? colorLabel)
    {
        if (string.IsNullOrWhiteSpace(colorLabel))
            return null;
        var trimmed = colorLabel.Trim();
        foreach (var swatch in Swatches)
        {
            if (string.Equals(trimmed, swatch.Id, StringComparison.OrdinalIgnoreCase)
                || string.Equals(trimmed, swatch.Name, StringComparison.OrdinalIgnoreCase)
                || string.Equals(trimmed, swatch.Hex, StringComparison.OrdinalIgnoreCase))
            {
                return swatch;
            }
        }
        return null;
    }

    public static string? HexFor(string? colorLabel) => Find(colorLabel)?.Hex;

    public static string? DisplayNameFor(string? colorLabel) => Find(colorLabel)?.Name;
}
