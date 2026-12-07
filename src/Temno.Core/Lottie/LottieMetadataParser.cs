using System.Globalization;
using System.Text.Json;

namespace Temno.Core.Lottie;

/// <summary>
/// Pure, WinUI-free parser for Lottie metadata, font/glyph coverage (D-3), and template slots (D-4).
/// </summary>
public static class LottieMetadataParser
{
    /// <summary>
    /// Parses a Lottie file (.json or .lottie) from disk and resolves fonts via
    /// <paramref name="fontResolver"/> (which maps <c>(fName, fFamily, fStyle)</c> to an installed font
    /// path, or null when missing).
    /// </summary>
    public static LottieMetadata ParseFile(
        string sourcePath,
        Func<string, string, string, string?>? fontResolver = null)
    {
        var loaded = LottieArchiveReader.Read(sourcePath);
        return Parse(loaded.AnimationJsonBytes, loaded.IsDotLottie, fontResolver);
    }

    /// <summary>Parses raw Lottie animation JSON bytes.</summary>
    public static LottieMetadata Parse(
        ReadOnlyMemory<byte> animationJsonBytes,
        bool isDotLottie = false,
        Func<string, string, string, string?>? fontResolver = null)
    {
        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(animationJsonBytes);
        }
        catch (JsonException ex)
        {
            throw new InvalidDataException($"media validation failed: invalid Lottie file ({ex.Message})", ex);
        }

        using (document)
        {
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object
                || !root.TryGetProperty("layers", out var layers)
                || layers.ValueKind != JsonValueKind.Array)
            {
                throw new InvalidDataException("media validation failed: Lottie JSON has no layers array");
            }

            var width = RequiredPositiveInt(root, "w");
            var height = RequiredPositiveInt(root, "h");
            var fps = RequiredPositiveDouble(root, "fr");
            var inPoint = RequiredDouble(root, "ip");
            var outPoint = RequiredDouble(root, "op");
            if (outPoint <= inPoint)
                throw new InvalidDataException("media validation failed: Lottie frame range is invalid");

            var frameCount = Math.Max(1, (int)Math.Round(outPoint - inPoint));
            var duration = (outPoint - inPoint) / fps;
            var version = TryGetString(root, "v");
            var name = TryGetString(root, "nm");

            // 1. Collect embedded glyph character sets from chars[].
            // Keyed by normalized family/style and by bare family so both match cleanly.
            var embeddedCharsByFamilyStyle = new Dictionary<string, HashSet<char>>(StringComparer.OrdinalIgnoreCase);
            var embeddedCharsByFamily = new Dictionary<string, HashSet<char>>(StringComparer.OrdinalIgnoreCase);
            if (root.TryGetProperty("chars", out var charsEl) && charsEl.ValueKind == JsonValueKind.Array)
            {
                foreach (var chEl in charsEl.EnumerateArray())
                {
                    if (chEl.ValueKind != JsonValueKind.Object) continue;
                    var chStr = TryGetString(chEl, "ch");
                    if (string.IsNullOrEmpty(chStr)) continue;
                    var ch = chStr[0];
                    var fam = TryGetString(chEl, "fFamily") ?? "";
                    var style = TryGetString(chEl, "style") ?? "";
                    var fsKey = $"{fam}|{style}";
                    if (!embeddedCharsByFamilyStyle.TryGetValue(fsKey, out var fsSet))
                    {
                        fsSet = [];
                        embeddedCharsByFamilyStyle[fsKey] = fsSet;
                    }
                    fsSet.Add(ch);

                    if (!embeddedCharsByFamily.TryGetValue(fam, out var fSet))
                    {
                        fSet = [];
                        embeddedCharsByFamily[fam] = fSet;
                    }
                    fSet.Add(ch);
                }
            }

            // 2. Collect explicit font declarations from fonts.list[].
            var fontDecls = new Dictionary<string, (string Name, string Family, string Style)>(StringComparer.OrdinalIgnoreCase);
            if (root.TryGetProperty("fonts", out var fontsObj)
                && fontsObj.ValueKind == JsonValueKind.Object
                && fontsObj.TryGetProperty("list", out var fontList)
                && fontList.ValueKind == JsonValueKind.Array)
            {
                foreach (var f in fontList.EnumerateArray())
                {
                    if (f.ValueKind != JsonValueKind.Object) continue;
                    var fName = TryGetString(f, "fName") ?? "";
                    var fFamily = TryGetString(f, "fFamily") ?? fName;
                    var fStyle = TryGetString(f, "fStyle") ?? "Regular";
                    if (string.IsNullOrWhiteSpace(fName)) fName = fFamily;
                    if (!string.IsNullOrWhiteSpace(fName))
                        fontDecls[fName] = (fName, fFamily, fStyle);
                }
            }

            // 3. Walk all layers (root + precomp assets) to discover text layers, sid bindings, and expressions.
            var textLayers = new List<LottieTextLayerInfo>();
            var usedCharsByFont = new Dictionary<string, HashSet<char>>(StringComparer.OrdinalIgnoreCase);
            var sidToLayerName = new Dictionary<string, string>(StringComparer.Ordinal);
            var namedColorCandidates = new List<LottieSlotInfo>();
            var hasExpressions = false;

            void ScanElement(JsonElement el, string? currentLayerName)
            {
                if (el.ValueKind == JsonValueKind.Object)
                {
                    if (el.TryGetProperty("x", out var xProp)
                        && xProp.ValueKind == JsonValueKind.String
                        && !string.IsNullOrWhiteSpace(xProp.GetString()))
                    {
                        hasExpressions = true;
                    }

                    if (el.TryGetProperty("sid", out var sidProp)
                        && sidProp.ValueKind == JsonValueKind.String
                        && !string.IsNullOrWhiteSpace(sidProp.GetString())
                        && !string.IsNullOrWhiteSpace(currentLayerName))
                    {
                        sidToLayerName.TryAdd(sidProp.GetString()!, currentLayerName);
                    }

                    foreach (var prop in el.EnumerateObject())
                        ScanElement(prop.Value, currentLayerName);
                }
                else if (el.ValueKind == JsonValueKind.Array)
                {
                    foreach (var item in el.EnumerateArray())
                        ScanElement(item, currentLayerName);
                }
            }

            void ScanLayers(JsonElement layersArray)
            {
                if (layersArray.ValueKind != JsonValueKind.Array) return;
                foreach (var layer in layersArray.EnumerateArray())
                {
                    if (layer.ValueKind != JsonValueKind.Object) continue;
                    var layerName = TryGetString(layer, "nm") ?? "Layer";
                    var layerIndex = layer.TryGetProperty("ind", out var indEl) && indEl.TryGetInt32(out var ind) ? ind : 0;
                    var ty = layer.TryGetProperty("ty", out var tyEl) && tyEl.TryGetInt32(out var tVal) ? tVal : -1;

                    ScanElement(layer, layerName);

                    if (ty == 5 && layer.TryGetProperty("t", out var tObj) && tObj.ValueKind == JsonValueKind.Object)
                    {
                        ExtractTextLayer(tObj, layerName, layerIndex, textLayers, fontDecls, usedCharsByFont);
                    }
                    else if (ty == 4 && layer.TryGetProperty("shapes", out var shapesEl) && shapesEl.ValueKind == JsonValueKind.Array)
                    {
                        ExtractNamedColorCandidates(shapesEl, layerName, namedColorCandidates);
                    }
                }
            }

            ScanLayers(layers);
            if (root.TryGetProperty("assets", out var assetsEl) && assetsEl.ValueKind == JsonValueKind.Array)
            {
                foreach (var asset in assetsEl.EnumerateArray())
                {
                    if (asset.ValueKind == JsonValueKind.Object
                        && asset.TryGetProperty("layers", out var assetLayers))
                    {
                        ScanLayers(assetLayers);
                    }
                }
            }

            // 4. Parse explicit Lottie v1.0 slots (and supplement with text/color slots for template controls).
            var slots = new List<LottieSlotInfo>();
            var explicitSlotIds = new HashSet<string>(StringComparer.Ordinal);
            if (root.TryGetProperty("slots", out var slotsEl) && slotsEl.ValueKind == JsonValueKind.Object)
            {
                foreach (var prop in slotsEl.EnumerateObject())
                {
                    var slotId = prop.Name;
                    explicitSlotIds.Add(slotId);
                    sidToLayerName.TryGetValue(slotId, out var boundLayer);
                    var parsed = ParseExplicitSlot(slotId, prop.Value, boundLayer, fontDecls, usedCharsByFont);
                    slots.Add(parsed);
                }
            }

            // Also surface text layers that do not already carry an explicit slot ID so the editor
            // can expose every text layer as a template field.
            foreach (var tl in textLayers)
            {
                if (!string.IsNullOrEmpty(tl.SlotId) && explicitSlotIds.Contains(tl.SlotId))
                    continue;
                slots.Add(new LottieSlotInfo(
                    Id: tl.LayerName,
                    Kind: LottieSlotKind.Text,
                    Source: "text-layer",
                    LayerName: tl.LayerName,
                    DisplayValue: tl.Text));
            }

            // Include named color slots only when no explicit color slots are declared, or for
            // distinctly named fill/stroke layers that aren't already bound to a slot ID.
            foreach (var candidate in namedColorCandidates)
            {
                if (slots.Count >= 32) break;
                if (slots.Any(s => s.Kind == LottieSlotKind.Color
                    && string.Equals(s.LayerName, candidate.LayerName, StringComparison.OrdinalIgnoreCase)
                    && string.Equals(s.DisplayValue, candidate.DisplayValue, StringComparison.OrdinalIgnoreCase)))
                {
                    continue;
                }
                slots.Add(candidate);
            }

            // 5. Resolve fonts and identify missing fonts (D-3).
            var fonts = new List<LottieFontInfo>(fontDecls.Count);
            var missingFonts = new List<string>();
            foreach (var decl in fontDecls.Values.OrderBy(d => d.Name, StringComparer.OrdinalIgnoreCase))
            {
                var usedChars = usedCharsByFont.TryGetValue(decl.Name, out var uc) ? uc : null;
                var hasEmbedded = HasEmbeddedGlyphCoverage(
                    decl.Family, decl.Style, usedChars, embeddedCharsByFamilyStyle, embeddedCharsByFamily);

                string? resolvedPath = null;
                var isMissing = false;
                if (!hasEmbedded)
                {
                    resolvedPath = fontResolver?.Invoke(decl.Name, decl.Family, decl.Style);
                    // Only mark missing if a fontResolver was provided and returned null;
                    // if no resolver was supplied (pure structural parse), treat unresolved non-embedded fonts as unknown/not missing.
                    isMissing = fontResolver is not null && string.IsNullOrEmpty(resolvedPath);
                }

                fonts.Add(new LottieFontInfo(decl.Name, decl.Family, decl.Style, hasEmbedded, isMissing, resolvedPath));
                if (isMissing)
                {
                    var display = string.IsNullOrWhiteSpace(decl.Family) ? decl.Name : $"{decl.Family} ({decl.Style})";
                    if (!missingFonts.Contains(display, StringComparer.OrdinalIgnoreCase))
                        missingFonts.Add(display);
                }
            }

            return new LottieMetadata(
                Width: width,
                Height: height,
                Fps: fps,
                InPoint: inPoint,
                OutPoint: outPoint,
                FrameCount: frameCount,
                DurationSeconds: duration,
                Version: version,
                Name: name,
                IsDotLottie: isDotLottie,
                HasExpressions: hasExpressions,
                Fonts: fonts,
                MissingFonts: missingFonts,
                Slots: slots,
                TextLayers: textLayers);
        }
    }

    private static bool HasEmbeddedGlyphCoverage(
        string family,
        string style,
        HashSet<char>? usedChars,
        Dictionary<string, HashSet<char>> byFamilyStyle,
        Dictionary<string, HashSet<char>> byFamily)
    {
        HashSet<char>? glyphSet = null;
        if (byFamilyStyle.TryGetValue($"{family}|{style}", out var exact))
            glyphSet = exact;
        else if (byFamily.TryGetValue(family, out var famOnly))
            glyphSet = famOnly;

        if (glyphSet is null || glyphSet.Count == 0) return false;
        if (usedChars is null || usedChars.Count == 0) return true;

        foreach (var ch in usedChars)
        {
            if (char.IsWhiteSpace(ch)) continue;
            if (!glyphSet.Contains(ch)) return false;
        }
        return true;
    }

    private static void ExtractTextLayer(
        JsonElement tObj,
        string layerName,
        int layerIndex,
        List<LottieTextLayerInfo> textLayers,
        Dictionary<string, (string Name, string Family, string Style)> fontDecls,
        Dictionary<string, HashSet<char>> usedCharsByFont)
    {
        if (!tObj.TryGetProperty("d", out var dObj) || dObj.ValueKind != JsonValueKind.Object) return;
        var slotId = TryGetString(dObj, "sid");
        if (!dObj.TryGetProperty("k", out var kArr) || kArr.ValueKind != JsonValueKind.Array) return;

        string? firstText = null;
        string? firstFont = null;
        double firstSize = 0;

        foreach (var kf in kArr.EnumerateArray())
        {
            if (kf.ValueKind != JsonValueKind.Object
                || !kf.TryGetProperty("s", out var sObj)
                || sObj.ValueKind != JsonValueKind.Object)
            {
                continue;
            }

            var text = TryGetString(sObj, "t") ?? "";
            var font = TryGetString(sObj, "f") ?? "";
            var size = sObj.TryGetProperty("s", out var sizeEl) && sizeEl.TryGetDouble(out var sz) ? sz : 0;

            firstText ??= text;
            firstFont ??= font;
            if (firstSize <= 0) firstSize = size;

            if (!string.IsNullOrWhiteSpace(font))
            {
                if (!fontDecls.ContainsKey(font))
                    fontDecls[font] = (font, font, "Regular");
                RecordUsedChars(font, text, usedCharsByFont);
            }
        }

        textLayers.Add(new LottieTextLayerInfo(
            LayerName: layerName,
            LayerIndex: layerIndex,
            Text: firstText ?? "",
            FontName: firstFont ?? "",
            FontSize: firstSize,
            SlotId: slotId));
    }

    private static void ExtractNamedColorCandidates(
        JsonElement shapesArr,
        string layerName,
        List<LottieSlotInfo> candidates)
    {
        foreach (var item in shapesArr.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object) continue;
            var ty = TryGetString(item, "ty");
            if (ty is "gr" && item.TryGetProperty("it", out var inner) && inner.ValueKind == JsonValueKind.Array)
            {
                ExtractNamedColorCandidates(inner, layerName, candidates);
                continue;
            }

            if (ty is "fl" or "st"
                && item.TryGetProperty("c", out var colorObj)
                && colorObj.ValueKind == JsonValueKind.Object
                && TryGetString(colorObj, "sid") is null
                && TryReadStaticColor(colorObj, out var rgba))
            {
                var propName = TryGetString(item, "nm") ?? (ty == "fl" ? "Fill" : "Stroke");
                var id = $"{layerName}.{propName}";
                candidates.Add(new LottieSlotInfo(
                    Id: id,
                    Kind: LottieSlotKind.Color,
                    Source: "color-layer",
                    LayerName: layerName,
                    DisplayValue: FormatHexColor(rgba),
                    ColorRgba: rgba));
            }
        }
    }

    private static LottieSlotInfo ParseExplicitSlot(
        string slotId,
        JsonElement slotVal,
        string? boundLayer,
        Dictionary<string, (string Name, string Family, string Style)> fontDecls,
        Dictionary<string, HashSet<char>> usedCharsByFont)
    {
        if (slotVal.ValueKind != JsonValueKind.Object || !slotVal.TryGetProperty("p", out var pObj) || pObj.ValueKind != JsonValueKind.Object)
            return new LottieSlotInfo(slotId, LottieSlotKind.Unknown, "slot", boundLayer, null);

        // Text slot: p.k is an array of keyframes with { s: { t: "...", f: "..." } } or p.k is an object with "t".
        if (pObj.TryGetProperty("k", out var kEl))
        {
            if (kEl.ValueKind == JsonValueKind.Object && kEl.TryGetProperty("t", out var tDirect) && tDirect.ValueKind == JsonValueKind.String)
            {
                var font = TryGetString(kEl, "f");
                if (!string.IsNullOrWhiteSpace(font))
                {
                    if (!fontDecls.ContainsKey(font)) fontDecls[font] = (font, font, "Regular");
                    RecordUsedChars(font, tDirect.GetString() ?? "", usedCharsByFont);
                }
                return new LottieSlotInfo(slotId, LottieSlotKind.Text, "slot", boundLayer, tDirect.GetString());
            }

            if (kEl.ValueKind == JsonValueKind.Array && kEl.GetArrayLength() > 0)
            {
                var first = kEl[0];
                if (first.ValueKind == JsonValueKind.Object
                    && first.TryGetProperty("s", out var sObj)
                    && sObj.ValueKind == JsonValueKind.Object
                    && sObj.TryGetProperty("t", out var tVal)
                    && tVal.ValueKind == JsonValueKind.String)
                {
                    var font = TryGetString(sObj, "f");
                    if (!string.IsNullOrWhiteSpace(font))
                    {
                        if (!fontDecls.ContainsKey(font)) fontDecls[font] = (font, font, "Regular");
                        RecordUsedChars(font, tVal.GetString() ?? "", usedCharsByFont);
                    }
                    return new LottieSlotInfo(slotId, LottieSlotKind.Text, "slot", boundLayer, tVal.GetString());
                }

                if (TryReadStaticColor(pObj, out var rgba))
                {
                    return new LottieSlotInfo(slotId, LottieSlotKind.Color, "slot", boundLayer, FormatHexColor(rgba), rgba);
                }

                // Vector/2D position slot
                if (kEl.GetArrayLength() == 2 && kEl[0].ValueKind == JsonValueKind.Number && kEl[1].ValueKind == JsonValueKind.Number)
                {
                    var vec = string.Create(CultureInfo.InvariantCulture, $"[{kEl[0].GetDouble():0.##}, {kEl[1].GetDouble():0.##}]");
                    return new LottieSlotInfo(slotId, LottieSlotKind.Vector, "slot", boundLayer, vec);
                }
            }

            if (kEl.ValueKind == JsonValueKind.Number)
            {
                return new LottieSlotInfo(slotId, LottieSlotKind.Scalar, "slot", boundLayer, kEl.GetDouble().ToString("0.###", CultureInfo.InvariantCulture));
            }
        }

        if (pObj.TryGetProperty("id", out var imgId) && imgId.ValueKind == JsonValueKind.String)
            return new LottieSlotInfo(slotId, LottieSlotKind.Image, "slot", boundLayer, imgId.GetString());

        return new LottieSlotInfo(slotId, LottieSlotKind.Unknown, "slot", boundLayer, null);
    }

    private static bool TryReadStaticColor(JsonElement propObj, out double[] rgba)
    {
        rgba = [];
        if (!propObj.TryGetProperty("k", out var kEl) || kEl.ValueKind != JsonValueKind.Array)
            return false;

        var len = kEl.GetArrayLength();
        if (len is not (3 or 4)) return false;

        var vals = new double[4];
        vals[3] = 1.0;
        for (var i = 0; i < len; i++)
        {
            if (kEl[i].ValueKind != JsonValueKind.Number || !kEl[i].TryGetDouble(out var v) || !double.IsFinite(v))
                return false;
            vals[i] = v;
        }

        // Normalize 0..255 legacy colors if any channel > 1.0
        var scale = vals[0] > 1.0 || vals[1] > 1.0 || vals[2] > 1.0 ? 255.0 : 1.0;
        for (var i = 0; i < 3; i++) vals[i] = Math.Clamp(vals[i] / scale, 0.0, 1.0);
        vals[3] = vals[3] > 1.0 ? Math.Clamp(vals[3] / 255.0, 0.0, 1.0) : Math.Clamp(vals[3], 0.0, 1.0);
        rgba = vals;
        return true;
    }

    public static string FormatHexColor(double[] rgba)
    {
        if (rgba.Length < 3) return "#000000";
        var r = (byte)Math.Clamp(Math.Round(rgba[0] * 255.0), 0, 255);
        var g = (byte)Math.Clamp(Math.Round(rgba[1] * 255.0), 0, 255);
        var b = (byte)Math.Clamp(Math.Round(rgba[2] * 255.0), 0, 255);
        if (rgba.Length >= 4 && rgba[3] < 0.999)
        {
            var a = (byte)Math.Clamp(Math.Round(rgba[3] * 255.0), 0, 255);
            return $"#{r:X2}{g:X2}{b:X2}{a:X2}";
        }
        return $"#{r:X2}{g:X2}{b:X2}";
    }

    private static void RecordUsedChars(string fontName, string text, Dictionary<string, HashSet<char>> map)
    {
        if (!map.TryGetValue(fontName, out var set))
        {
            set = [];
            map[fontName] = set;
        }
        foreach (var ch in text)
        {
            if (!char.IsWhiteSpace(ch))
                set.Add(ch);
        }
    }

    private static string? TryGetString(JsonElement obj, string name)
        => obj.TryGetProperty(name, out var prop) && prop.ValueKind == JsonValueKind.String ? prop.GetString() : null;

    private static int RequiredPositiveInt(JsonElement root, string name)
    {
        if (!root.TryGetProperty(name, out var property)
            || !property.TryGetInt32(out var value)
            || value <= 0)
            throw new InvalidDataException($"media validation failed: Lottie '{name}' must be a positive integer");
        return value;
    }

    private static double RequiredPositiveDouble(JsonElement root, string name)
    {
        var value = RequiredDouble(root, name);
        if (!double.IsFinite(value) || value <= 0)
            throw new InvalidDataException($"media validation failed: Lottie '{name}' must be positive");
        return value;
    }

    private static double RequiredDouble(JsonElement root, string name)
    {
        if (!root.TryGetProperty(name, out var property) || !property.TryGetDouble(out var value))
            throw new InvalidDataException($"media validation failed: Lottie '{name}' is required");
        return value;
    }
}
