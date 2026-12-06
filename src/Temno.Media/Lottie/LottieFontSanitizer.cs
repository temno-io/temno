using System.Text.Json;
using System.Text.Json.Nodes;
using Temno.Core.Lottie;

namespace Temno.Media.Lottie;

/// <summary>
/// WP-311 D-3: prevents ThorVG's process-wide font cache from silently substituting an unrelated
/// loaded font into text layers whose declared font is neither embedded in <c>chars[]</c> nor
/// installed on the machine. Layers with embedded glyphs or resolved system fonts pass through
/// untouched; missing fonts remain reported in <see cref="LottieMetadata.MissingFonts"/> and never
/// swap silently.
/// </summary>
internal static class LottieFontSanitizer
{
    public static byte[] SuppressMissingFontText(byte[] animationJsonBytes, LottieMetadata metadata)
    {
        ArgumentNullException.ThrowIfNull(animationJsonBytes);
        ArgumentNullException.ThrowIfNull(metadata);

        var resolvedNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var resolvedFamilies = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var font in metadata.Fonts)
        {
            if (!font.IsMissing)
            {
                if (!string.IsNullOrWhiteSpace(font.Name)) resolvedNames.Add(font.Name);
                if (!string.IsNullOrWhiteSpace(font.Family)) resolvedFamilies.Add(font.Family);
            }
        }

        var missingNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var font in metadata.Fonts)
        {
            if (!font.IsMissing) continue;
            if (!string.IsNullOrWhiteSpace(font.Name) && !resolvedNames.Contains(font.Name))
                missingNames.Add(font.Name);
            // Only suppress bare family references when no sibling style in that family resolved.
            if (!string.IsNullOrWhiteSpace(font.Family)
                && !resolvedNames.Contains(font.Family)
                && !resolvedFamilies.Contains(font.Family))
            {
                missingNames.Add(font.Family);
            }
        }

        if (missingNames.Count == 0)
            return animationJsonBytes;

        try
        {
            var node = JsonNode.Parse(animationJsonBytes);
            if (node is not JsonObject root) return animationJsonBytes;

            var changed = false;
            if (root["layers"] is JsonArray layers)
                changed |= SuppressInLayers(layers, missingNames);

            if (root["assets"] is JsonArray assets)
            {
                foreach (var asset in assets)
                {
                    if (asset is JsonObject assetObj && assetObj["layers"] is JsonArray precompLayers)
                        changed |= SuppressInLayers(precompLayers, missingNames);
                }
            }

            if (root["slots"] is JsonObject slots)
            {
                foreach (var kv in slots)
                {
                    if (kv.Value is JsonObject slotObj && slotObj["p"] is JsonObject pObj)
                        changed |= SuppressInTextDocumentProp(pObj, missingNames);
                }
            }

            if (!changed) return animationJsonBytes;

            using var ms = new MemoryStream(animationJsonBytes.Length);
            using (var writer = new Utf8JsonWriter(ms))
            {
                root.WriteTo(writer);
            }
            return ms.ToArray();
        }
        catch
        {
            return animationJsonBytes;
        }
    }

    private static bool SuppressInLayers(JsonArray layers, HashSet<string> missingNames)
    {
        var changed = false;
        foreach (var item in layers)
        {
            if (item is not JsonObject layer) continue;
            if (layer["ty"] is JsonValue tyVal && tyVal.TryGetValue<int>(out var ty) && ty == 5
                && layer["t"] is JsonObject tObj
                && tObj["d"] is JsonObject dObj)
            {
                changed |= SuppressInTextDocumentProp(dObj, missingNames);
            }
        }
        return changed;
    }

    private static bool SuppressInTextDocumentProp(JsonObject docProp, HashSet<string> missingNames)
    {
        var changed = false;
        if (docProp["k"] is JsonArray keyframes)
        {
            foreach (var kf in keyframes)
            {
                if (kf is JsonObject kfObj && kfObj["s"] is JsonObject sObj)
                    changed |= BlankIfMissingFont(sObj, missingNames);
            }
        }
        else if (docProp["k"] is JsonObject directDoc)
        {
            changed |= BlankIfMissingFont(directDoc, missingNames);
        }
        return changed;
    }

    private static bool BlankIfMissingFont(JsonObject docObj, HashSet<string> missingNames)
    {
        if (docObj["f"] is not JsonValue fVal || !fVal.TryGetValue<string>(out var fontName))
            return false;
        if (!missingNames.Contains(fontName))
            return false;
        docObj["t"] = "";
        return true;
    }
}
