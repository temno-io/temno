using System.IO.Compression;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Temno.Core.Models;

namespace Temno.Core.Lottie;

/// <summary>Loaded animation JSON plus any embedded image assets extracted from a .lottie ZIP archive.</summary>
public sealed record LottieLoadedSource(
    byte[] AnimationJsonBytes,
    bool IsDotLottie,
    IReadOnlyDictionary<string, byte[]> EmbeddedAssets);

/// <summary>
/// Reads plain Bodymovin <c>.json</c> files and zipped dotLottie <c>.lottie</c> (v1 &amp; v2) archives
/// with strict byte caps matching MCP import safety.
/// </summary>
public static partial class LottieArchiveReader
{
    public const long MaxAnimationJsonBytes = 100L * 1024 * 1024;
    public const long MaxEmbeddedAssetBytes = 32L * 1024 * 1024;
    public const long MaxTotalEmbeddedAssetsBytes = 100L * 1024 * 1024;
    private const int JsonSniffByteLimit = 256 * 1024;

    private static readonly string[] SignatureKeys = ["layers", "w", "h", "op", "fr"];

    /// <summary>
    /// Fast file sniff mirroring Mac <c>LottieVideoGenerator.isLottie</c>: <c>.lottie</c> must begin
    /// with the ZIP signature (<c>PK\x03\x04</c>); <c>.json</c> must begin with <c>{</c> and carry
    /// the Bodymovin comp keys. Never reads more than 256 KiB.
    /// </summary>
    public static bool LooksLikeLottie(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path)) return false;
        var ext = Path.GetExtension(path);
        if (!ext.Equals(".json", StringComparison.OrdinalIgnoreCase)
            && !ext.Equals(".lottie", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        try
        {
            using var stream = File.OpenRead(path);
            if (ext.Equals(".lottie", StringComparison.OrdinalIgnoreCase))
            {
                Span<byte> magic = stackalloc byte[4];
                return stream.Read(magic) == 4
                    && magic[0] == 0x50 && magic[1] == 0x4B && magic[2] == 0x03 && magic[3] == 0x04;
            }

            var toRead = (int)Math.Min(JsonSniffByteLimit, stream.Length);
            if (toRead < 2) return false;
            var buffer = new byte[toRead];
            var read = stream.Read(buffer, 0, toRead);
            var span = buffer.AsSpan(0, read);
            if (span.Length >= 3 && span[0] == 0xEF && span[1] == 0xBB && span[2] == 0xBF)
                span = span[3..];
            var idx = 0;
            while (idx < span.Length && (span[idx] is 0x20 or 0x09 or 0x0A or 0x0D)) idx++;
            if (idx >= span.Length || span[idx] != (byte)'{') return false;

            var text = Encoding.UTF8.GetString(span[idx..]);
            foreach (var key in SignatureKeys)
            {
                if (!Regex.IsMatch(text, $"\"{Regex.Escape(key)}\"\\s*:"))
                    return false;
            }
            return true;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// Loads the primary animation JSON (and any embedded images from a <c>.lottie</c> archive).
    /// Throws <see cref="InvalidDataException"/> on malformed, oversized, or non-Lottie files.
    /// </summary>
    public static LottieLoadedSource Read(string sourcePath)
    {
        if (string.IsNullOrWhiteSpace(sourcePath))
            throw new InvalidDataException("media validation failed: Lottie path is empty");

        try
        {
            var isDotLottie = string.Equals(Path.GetExtension(sourcePath), ".lottie", StringComparison.OrdinalIgnoreCase);
            if (!isDotLottie)
            {
                var info = new FileInfo(sourcePath);
                if (!info.Exists)
                    throw new FileNotFoundException("Lottie file not found.", sourcePath);
                if (info.Length > MaxAnimationJsonBytes)
                    throw new InvalidDataException("media validation failed: Lottie JSON exceeds the 100 MiB limit");

                var raw = File.ReadAllBytes(sourcePath);
                var clean = JsonOptions.StripUtf8BomMemory(raw).ToArray();
                return new LottieLoadedSource(clean, IsDotLottie: false, new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase));
            }

            using var archive = ZipFile.OpenRead(sourcePath);
            var animationEntry = FindPrimaryAnimationEntry(archive)
                ?? throw new InvalidDataException("media validation failed: .lottie archive has no animation JSON");

            var animBytes = ReadEntryBounded(animationEntry, MaxAnimationJsonBytes, "Lottie animation JSON exceeds the 100 MiB limit");
            var cleanAnimBytes = JsonOptions.StripUtf8BomMemory(animBytes).ToArray();

            var assets = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);
            long totalAssetBytes = 0;
            foreach (var entry in archive.Entries)
            {
                var norm = NormalizeZipPath(entry.FullName);
                if (string.IsNullOrEmpty(norm) || norm.EndsWith('/')) continue;
                if (ReferenceEquals(entry, animationEntry)) continue;
                if (norm.Equals("manifest.json", StringComparison.OrdinalIgnoreCase)) continue;
                if (!IsImageEntry(norm)) continue;
                if (entry.Length > MaxEmbeddedAssetBytes || totalAssetBytes + entry.Length > MaxTotalEmbeddedAssetsBytes)
                    continue;

                var data = ReadEntryBounded(entry, MaxEmbeddedAssetBytes, "Embedded Lottie image exceeds size limit");
                totalAssetBytes += data.Length;
                if (totalAssetBytes > MaxTotalEmbeddedAssetsBytes) break;

                assets[norm] = data;
                var fileName = Path.GetFileName(norm);
                if (!string.IsNullOrEmpty(fileName))
                    assets.TryAdd(fileName, data);
            }

            return new LottieLoadedSource(cleanAnimBytes, IsDotLottie: true, assets);
        }
        catch (InvalidDataException)
        {
            throw;
        }
        catch (FileNotFoundException)
        {
            throw;
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            throw new InvalidDataException($"media validation failed: invalid Lottie file ({ex.Message})", ex);
        }
    }

    private static ZipArchiveEntry? FindPrimaryAnimationEntry(ZipArchive archive)
    {
        // Try manifest.json first (supports dotLottie v1 animations/<id>.json and v2 a/<id>.json).
        var manifest = archive.Entries.FirstOrDefault(e =>
            NormalizeZipPath(e.FullName).Equals("manifest.json", StringComparison.OrdinalIgnoreCase));
        if (manifest is not null && manifest.Length <= 1024 * 1024)
        {
            try
            {
                var bytes = ReadEntryBounded(manifest, 1024 * 1024, "manifest too large");
                using var doc = JsonDocument.Parse(JsonOptions.StripUtf8BomMemory(bytes));
                if (doc.RootElement.TryGetProperty("animations", out var anims)
                    && anims.ValueKind == JsonValueKind.Array
                    && anims.GetArrayLength() > 0)
                {
                    var first = anims[0];
                    if (first.ValueKind == JsonValueKind.Object
                        && first.TryGetProperty("id", out var idProp)
                        && idProp.ValueKind == JsonValueKind.String
                        && !string.IsNullOrWhiteSpace(idProp.GetString()))
                    {
                        var id = idProp.GetString()!;
                        var candidates = new[]
                        {
                            $"animations/{id}.json",
                            $"a/{id}.json",
                            $"{id}.json",
                            id,
                        };
                        foreach (var cand in candidates)
                        {
                            var found = archive.Entries.FirstOrDefault(e =>
                                NormalizeZipPath(e.FullName).Equals(cand, StringComparison.OrdinalIgnoreCase));
                            if (found is not null) return found;
                        }
                    }
                }
            }
            catch
            {
                // Fall back to path scan if manifest is non-standard.
            }
        }

        return archive.Entries.FirstOrDefault(e =>
        {
            var n = NormalizeZipPath(e.FullName);
            return (n.StartsWith("animations/", StringComparison.OrdinalIgnoreCase)
                    || n.StartsWith("a/", StringComparison.OrdinalIgnoreCase))
                && n.EndsWith(".json", StringComparison.OrdinalIgnoreCase);
        }) ?? archive.Entries.FirstOrDefault(e =>
        {
            var n = NormalizeZipPath(e.FullName);
            return n.EndsWith(".json", StringComparison.OrdinalIgnoreCase)
                && !n.Equals("manifest.json", StringComparison.OrdinalIgnoreCase);
        });
    }

    private static byte[] ReadEntryBounded(ZipArchiveEntry entry, long maxBytes, string tooLargeMessage)
    {
        if (entry.Length > maxBytes)
            throw new InvalidDataException($"media validation failed: {tooLargeMessage}");

        using var stream = entry.Open();
        using var ms = new MemoryStream((int)Math.Min(entry.Length > 0 ? entry.Length : 4096, maxBytes));
        var buffer = new byte[81920];
        long total = 0;
        int read;
        while ((read = stream.Read(buffer, 0, buffer.Length)) > 0)
        {
            total += read;
            if (total > maxBytes)
                throw new InvalidDataException($"media validation failed: {tooLargeMessage}");
            ms.Write(buffer, 0, read);
        }
        return ms.ToArray();
    }

    private static string NormalizeZipPath(string fullName)
        => fullName.Replace('\\', '/').TrimStart('/');

    private static bool IsImageEntry(string normalized)
    {
        var ext = Path.GetExtension(normalized);
        return ext.Equals(".png", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".jpg", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".jpeg", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".webp", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".gif", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".svg", StringComparison.OrdinalIgnoreCase);
    }
}
