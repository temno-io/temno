using System.Buffers.Binary;
using System.Text;

namespace Temno.Media.Lottie;

/// <summary>
/// Indexes installed Windows fonts (plus Temno's bundled <c>Assets/Fonts</c>) by reading OpenType /
/// TrueType <c>name</c> tables directly: PostScript name (ID 6), Full Name (ID 4), and Family +
/// Subfamily (IDs 1/2 and 16/17). Guarantees D-3: installed fonts resolve accurately without ever
/// silently substituting an unrelated fallback font for a missing one.
/// </summary>
public sealed class SystemFontIndex
{
    public static SystemFontIndex Default { get; } = new(DefaultFontDirectories());

    private readonly string[] _directories;
    private readonly Lazy<FontLookup> _lookup;

    public SystemFontIndex(IEnumerable<string> directories)
    {
        ArgumentNullException.ThrowIfNull(directories);
        _directories = directories.Where(d => !string.IsNullOrWhiteSpace(d)).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        _lookup = new Lazy<FontLookup>(BuildLookup, LazyThreadSafetyMode.ExecutionAndPublication);
    }

    /// <summary>
    /// Resolves a Lottie font declaration (<paramref name="fontName"/> PostScript name,
    /// <paramref name="family"/>, <paramref name="style"/>) to an installed <c>.ttf</c>/<c>.otf</c>
    /// file path, or <c>null</c> when the font is not installed. Never substitutes another family.
    /// </summary>
    public string? Resolve(string? fontName, string? family, string? style)
    {
        var table = _lookup.Value;

        var fName = (fontName ?? "").Trim();
        var fFamily = (family ?? "").Trim();
        var fStyle = NormalizeStyle(style);

        // 1. Exact PostScript name match (After Effects exports fName as PostScript name, e.g. SegoeUI-Bold, Arial-BoldMT).
        if (fName.Length > 0)
        {
            if (table.ByPostScript.TryGetValue(fName, out var psHit)) return psHit;
            var compact = CompactKey(fName);
            if (table.ByCompactPostScript.TryGetValue(compact, out var psCompactHit)) return psCompactHit;
            if (table.ByFullName.TryGetValue(fName, out var fullHit)) return fullHit;
        }

        // 2. Exact Family + Style match.
        if (fFamily.Length > 0)
        {
            if (table.ByFamilyAndStyle.TryGetValue($"{fFamily}|{fStyle}", out var fsHit))
                return fsHit;

            var compactFs = $"{CompactKey(fFamily)}|{CompactKey(fStyle)}";
            if (table.ByCompactFamilyAndStyle.TryGetValue(compactFs, out var cfsHit))
                return cfsHit;

            if (fStyle.Length > 0 && table.ByFullName.TryGetValue($"{fFamily} {fStyle}", out var combinedHit))
                return combinedHit;

            // Regular style also matches the bare family full name (e.g. "Segoe UI" / "Arial").
            if (IsRegularStyle(fStyle))
            {
                if (table.ByFamilyAndStyle.TryGetValue($"{fFamily}|Regular", out var regHit))
                    return regHit;
                if (table.ByFullName.TryGetValue(fFamily, out var bareHit))
                    return bareHit;
                if (table.ByFamilyDefault.TryGetValue(fFamily, out var defHit))
                    return defHit;
            }
        }

        // 3. Bare fName as family when fFamily was omitted (e.g. text layer without fonts.list entry).
        if (fName.Length > 0 && string.Equals(fName, fFamily, StringComparison.OrdinalIgnoreCase))
        {
            if (table.ByFamilyDefault.TryGetValue(fName, out var defHit))
                return defHit;
        }

        return null;
    }

    private static IEnumerable<string> DefaultFontDirectories()
    {
        var baseDir = AppContext.BaseDirectory;
        if (!string.IsNullOrEmpty(baseDir))
        {
            var bundled = Path.Combine(baseDir, "Assets", "Fonts");
            if (Directory.Exists(bundled)) yield return bundled;
        }

        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (!string.IsNullOrEmpty(localAppData))
        {
            var userFonts = Path.Combine(localAppData, "Microsoft", "Windows", "Fonts");
            if (Directory.Exists(userFonts)) yield return userFonts;
        }

        var systemFonts = Environment.GetFolderPath(Environment.SpecialFolder.Fonts);
        if (!string.IsNullOrEmpty(systemFonts) && Directory.Exists(systemFonts))
            yield return systemFonts;
    }

    private FontLookup BuildLookup()
    {
        var byPostScript = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var byCompactPostScript = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var byFullName = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var byFamilyAndStyle = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var byCompactFamilyAndStyle = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var byFamilyDefault = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        foreach (var dir in _directories)
        {
            if (!Directory.Exists(dir)) continue;
            IEnumerable<string> files;
            try
            {
                files = Directory.EnumerateFiles(dir, "*.*", SearchOption.TopDirectoryOnly);
            }
            catch
            {
                continue;
            }

            foreach (var file in files)
            {
                var ext = Path.GetExtension(file);
                // ThorVG's bundled FreeType/TTF loader consumes standalone .ttf and .otf font streams.
                if (!ext.Equals(".ttf", StringComparison.OrdinalIgnoreCase)
                    && !ext.Equals(".otf", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                if (!TryReadOpenTypeNames(file, out var names))
                    continue;

                if (!string.IsNullOrWhiteSpace(names.PostScript))
                {
                    byPostScript.TryAdd(names.PostScript, file);
                    byCompactPostScript.TryAdd(CompactKey(names.PostScript), file);
                }

                if (!string.IsNullOrWhiteSpace(names.FullName))
                {
                    byFullName.TryAdd(names.FullName, file);
                }

                var style = NormalizeStyle(names.TypographicSubfamily ?? names.Subfamily);
                foreach (var fam in new[] { names.TypographicFamily, names.Family })
                {
                    if (string.IsNullOrWhiteSpace(fam)) continue;
                    byFamilyAndStyle.TryAdd($"{fam}|{style}", file);
                    byCompactFamilyAndStyle.TryAdd($"{CompactKey(fam)}|{CompactKey(style)}", file);
                    if (IsRegularStyle(style))
                        byFamilyDefault.TryAdd(fam, file);
                }

                // Also index the raw Subfamily if distinct from TypographicSubfamily.
                if (!string.IsNullOrWhiteSpace(names.Family) && !string.IsNullOrWhiteSpace(names.Subfamily))
                {
                    var rawStyle = NormalizeStyle(names.Subfamily);
                    byFamilyAndStyle.TryAdd($"{names.Family}|{rawStyle}", file);
                    byCompactFamilyAndStyle.TryAdd($"{CompactKey(names.Family)}|{CompactKey(rawStyle)}", file);
                }
            }
        }

        return new FontLookup(
            byPostScript, byCompactPostScript, byFullName,
            byFamilyAndStyle, byCompactFamilyAndStyle, byFamilyDefault);
    }

    private static string NormalizeStyle(string? style)
    {
        var s = (style ?? "").Trim();
        return s.Length == 0 ? "Regular" : s;
    }

    private static bool IsRegularStyle(string style)
        => style.Length == 0
            || style.Equals("Regular", StringComparison.OrdinalIgnoreCase)
            || style.Equals("Normal", StringComparison.OrdinalIgnoreCase)
            || style.Equals("Roman", StringComparison.OrdinalIgnoreCase)
            || style.Equals("Book", StringComparison.OrdinalIgnoreCase);

    private static string CompactKey(string value)
    {
        var sb = new StringBuilder(value.Length);
        foreach (var ch in value)
        {
            if (char.IsLetterOrDigit(ch))
                sb.Append(char.ToLowerInvariant(ch));
        }
        return sb.ToString();
    }

    internal readonly record struct OpenTypeNames(
        string? Family,
        string? Subfamily,
        string? FullName,
        string? PostScript,
        string? TypographicFamily,
        string? TypographicSubfamily);

    /// <summary>
    /// Reads the OpenType/TrueType <c>name</c> table from a standalone <c>.ttf</c> or <c>.otf</c> file.
    /// Zero allocations outside the <c>name</c> table slice itself.
    /// </summary>
    internal static bool TryReadOpenTypeNames(string filePath, out OpenTypeNames result)
    {
        result = default;
        try
        {
            using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            if (fs.Length < 12) return false;

            Span<byte> header = stackalloc byte[12];
            if (fs.Read(header) != 12) return false;

            var sfnt = BinaryPrimitives.ReadUInt32BigEndian(header[0..4]);
            // 0x00010000 = TrueType, 0x4F54544F = 'OTTO' (CFF OpenType), 0x74727565 = 'true'
            if (sfnt is not (0x00010000u or 0x4F54544Fu or 0x74727565u))
                return false;

            var numTables = BinaryPrimitives.ReadUInt16BigEndian(header[4..6]);
            if (numTables == 0 || numTables > 256) return false;

            var dirBytes = new byte[numTables * 16];
            if (fs.Read(dirBytes) != dirBytes.Length) return false;

            uint nameOffset = 0;
            uint nameLength = 0;
            for (var i = 0; i < numTables; i++)
            {
                var off = i * 16;
                // 'name' = 0x6E616D65
                if (BinaryPrimitives.ReadUInt32BigEndian(dirBytes.AsSpan(off, 4)) == 0x6E616D65u)
                {
                    nameOffset = BinaryPrimitives.ReadUInt32BigEndian(dirBytes.AsSpan(off + 8, 4));
                    nameLength = BinaryPrimitives.ReadUInt32BigEndian(dirBytes.AsSpan(off + 12, 4));
                    break;
                }
            }

            if (nameOffset == 0 || nameLength < 6 || nameLength > 2 * 1024 * 1024 || nameOffset + nameLength > fs.Length)
                return false;

            fs.Seek(nameOffset, SeekOrigin.Begin);
            var table = new byte[nameLength];
            if (fs.Read(table) != table.Length) return false;

            var count = BinaryPrimitives.ReadUInt16BigEndian(table.AsSpan(2, 2));
            var stringOffset = BinaryPrimitives.ReadUInt16BigEndian(table.AsSpan(4, 2));
            if (6 + count * 12 > table.Length || stringOffset > table.Length)
                return false;

            string? family = null, subfamily = null, fullName = null, postScript = null, typoFamily = null, typoSubfamily = null;
            var bestPrio = new int[18];

            for (var i = 0; i < count; i++)
            {
                var recOff = 6 + i * 12;
                var platformId = BinaryPrimitives.ReadUInt16BigEndian(table.AsSpan(recOff, 2));
                var encodingId = BinaryPrimitives.ReadUInt16BigEndian(table.AsSpan(recOff + 2, 2));
                var languageId = BinaryPrimitives.ReadUInt16BigEndian(table.AsSpan(recOff + 4, 2));
                var nameId = BinaryPrimitives.ReadUInt16BigEndian(table.AsSpan(recOff + 6, 2));
                var len = BinaryPrimitives.ReadUInt16BigEndian(table.AsSpan(recOff + 8, 2));
                var strOff = BinaryPrimitives.ReadUInt16BigEndian(table.AsSpan(recOff + 10, 2));

                if (nameId is not (1 or 2 or 4 or 6 or 16 or 17)) continue;
                var start = stringOffset + strOff;
                if (start + len > table.Length || len == 0) continue;

                // Prefer Windows Unicode BMP (3,1) en-US (0x0409) > Windows Unicode > Unicode (0) > Mac Roman (1,0)
                var prio = (platformId, encodingId, languageId) switch
                {
                    (3, 1, 0x0409) or (3, 10, 0x0409) => 5,
                    (3, 1, _) or (3, 10, _) => 4,
                    (0, _, _) => 3,
                    (1, 0, 0) => 2,
                    (1, 0, _) => 1,
                    _ => 0,
                };
                if (prio == 0 || prio <= bestPrio[nameId]) continue;

                var decoded = platformId is 3 or 0
                    ? Encoding.BigEndianUnicode.GetString(table, start, len).Trim('\0', ' ')
                    : Encoding.Latin1.GetString(table, start, len).Trim('\0', ' ');

                if (string.IsNullOrWhiteSpace(decoded)) continue;
                bestPrio[nameId] = prio;

                switch (nameId)
                {
                    case 1: family = decoded; break;
                    case 2: subfamily = decoded; break;
                    case 4: fullName = decoded; break;
                    case 6: postScript = decoded; break;
                    case 16: typoFamily = decoded; break;
                    case 17: typoSubfamily = decoded; break;
                }
            }

            result = new OpenTypeNames(family, subfamily, fullName, postScript, typoFamily, typoSubfamily);
            return family is not null || fullName is not null || postScript is not null;
        }
        catch
        {
            return false;
        }
    }

    private sealed record FontLookup(
        Dictionary<string, string> ByPostScript,
        Dictionary<string, string> ByCompactPostScript,
        Dictionary<string, string> ByFullName,
        Dictionary<string, string> ByFamilyAndStyle,
        Dictionary<string, string> ByCompactFamilyAndStyle,
        Dictionary<string, string> ByFamilyDefault);
}
