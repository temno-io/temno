using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Temno.Core.IO;
using Temno.Media.Cache;
using Temno.Media.Search;

namespace Temno.Media.Analysis;

/// <summary>
/// Persistent per-user disk cache for moment detection results (shot cuts, audio moments,
/// and visual matches). Entries are keyed by source fingerprint + moment kind + detector
/// version + canonical options hash so repeated runs return immediately without re-decoding,
/// while any file edit, detector upgrade, or option change cleanly invalidates the entry.
/// </summary>
public sealed class MomentAnalysisCache
{
    public const string SubdirectoryName = "moments";
    public const string EnvironmentOverrideVariable = "TEMNO_MOMENT_CACHE_DIR";
    public const int FormatVersion = 1;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = false,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    public MomentAnalysisCache(string? rootDirectory = null)
    {
        if (!string.IsNullOrWhiteSpace(rootDirectory))
        {
            RootDirectory = rootDirectory;
            return;
        }

        var overrideDir = EnvCompat.Get(EnvironmentOverrideVariable);
        RootDirectory = !string.IsNullOrWhiteSpace(overrideDir)
            ? overrideDir
            : Path.Combine(MediaCachePaths.Default.Root, SubdirectoryName);
    }

    public string RootDirectory { get; }

    /// <summary>
    /// Computes a deterministic fingerprint for a local media file using
    /// <see cref="VisualSourceFingerprint"/> (path hash, byte length, UTC last-write ticks,
    /// head/tail SHA-256) combined with <see cref="MediaIdentity"/>'s interior byte sample.
    /// </summary>
    public static string ComputeFileFingerprint(string sourcePath)
    {
        if (string.IsNullOrWhiteSpace(sourcePath))
            throw new ArgumentException("Source path cannot be null or empty.", nameof(sourcePath));

        var visual = VisualSourceFingerprint.FromFile(sourcePath);
        var identity = MediaIdentity.ForFile(sourcePath);
        var payload = string.Create(
            CultureInfo.InvariantCulture,
            $"file-v1|{visual.PathIdentity}|{visual.Length}|{visual.LastWriteTimeUtcTicks}|{visual.ContentHash}|{identity.ContentTag}");
        return Sha256Hex(payload);
    }

    /// <summary>
    /// Computes a deterministic fingerprint for composite inputs such as a multi-clip timeline.
    /// </summary>
    public static string ComputeCompositeFingerprint(IEnumerable<string> components)
    {
        ArgumentNullException.ThrowIfNull(components);
        var builder = new StringBuilder("composite-v1");
        foreach (var component in components)
        {
            builder.Append('\n');
            builder.Append(component ?? string.Empty);
        }

        return Sha256Hex(builder.ToString());
    }

    /// <summary>Hashes a canonical detector-options string into a short stable hex tag.</summary>
    public static string ComputeOptionsHash(string canonicalOptions)
    {
        ArgumentNullException.ThrowIfNull(canonicalOptions);
        return Sha256Hex(canonicalOptions)[..24];
    }

    public string GetCacheKey(
        string sourceFingerprint,
        MomentKind kind,
        string detectorVersion,
        string optionsHash)
    {
        ValidateKeyParts(sourceFingerprint, detectorVersion, optionsHash);
        var seed = $"v{FormatVersion}|{kind.ToWireString()}|{detectorVersion.Trim()}|{optionsHash.Trim()}|{sourceFingerprint.Trim()}";
        return Sha256Hex(seed)[..32];
    }

    public string GetCachePath(
        string sourceFingerprint,
        MomentKind kind,
        string detectorVersion,
        string optionsHash)
    {
        var key = GetCacheKey(sourceFingerprint, kind, detectorVersion, optionsHash);
        var versionTag = SanitizeFileToken(detectorVersion);
        return Path.Combine(RootDirectory, $"{kind.ToWireString()}-{versionTag}-{key}.json");
    }

    public bool TryLoad(
        string sourceFingerprint,
        MomentKind kind,
        string detectorVersion,
        string optionsHash,
        out MomentDetectionResult? result)
    {
        result = null;
        ValidateKeyParts(sourceFingerprint, detectorVersion, optionsHash);

        var expectedKey = GetCacheKey(sourceFingerprint, kind, detectorVersion, optionsHash);
        var path = GetCachePath(sourceFingerprint, kind, detectorVersion, optionsHash);
        if (!File.Exists(path))
            return false;

        try
        {
            var json = File.ReadAllText(path);
            var envelope = JsonSerializer.Deserialize<MomentCacheEnvelope>(json, JsonOptions);
            if (envelope is null
                || envelope.Version != FormatVersion
                || !string.Equals(envelope.CacheKey, expectedKey, StringComparison.Ordinal)
                || !string.Equals(envelope.SourceFingerprint, sourceFingerprint.Trim(), StringComparison.Ordinal)
                || envelope.Kind != kind
                || !string.Equals(envelope.DetectorVersion, detectorVersion.Trim(), StringComparison.Ordinal)
                || !string.Equals(envelope.OptionsHash, optionsHash.Trim(), StringComparison.Ordinal)
                || envelope.Result is null)
            {
                return false;
            }

            result = envelope.Result with
            {
                FromCache = true,
                Moments = envelope.Result.Moments ?? [],
            };
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
        catch (IOException)
        {
            return false;
        }
        catch (UnauthorizedAccessException)
        {
            return false;
        }
    }

    public void Save(
        string sourceFingerprint,
        MomentKind kind,
        string detectorVersion,
        string optionsHash,
        MomentDetectionResult result)
    {
        ValidateKeyParts(sourceFingerprint, detectorVersion, optionsHash);
        ArgumentNullException.ThrowIfNull(result);

        var cacheKey = GetCacheKey(sourceFingerprint, kind, detectorVersion, optionsHash);
        var path = GetCachePath(sourceFingerprint, kind, detectorVersion, optionsHash);
        var envelope = new MomentCacheEnvelope
        {
            Version = FormatVersion,
            CacheKey = cacheKey,
            SourceFingerprint = sourceFingerprint.Trim(),
            Kind = kind,
            DetectorVersion = detectorVersion.Trim(),
            OptionsHash = optionsHash.Trim(),
            SavedAtUtc = DateTimeOffset.UtcNow,
            Result = result with { FromCache = false },
        };

        var tempPath = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            Directory.CreateDirectory(RootDirectory);
            File.WriteAllText(tempPath, JsonSerializer.Serialize(envelope, JsonOptions));
            File.Move(tempPath, path, overwrite: true);
        }
        catch (IOException)
        {
            // Cache persistence is best-effort and must never fail analysis.
        }
        catch (UnauthorizedAccessException)
        {
            // Cache persistence is best-effort and must never fail analysis.
        }
        finally
        {
            if (File.Exists(tempPath))
            {
                try { File.Delete(tempPath); } catch { /* best-effort cleanup */ }
            }
        }
    }

    public bool Invalidate(
        string sourceFingerprint,
        MomentKind kind,
        string detectorVersion,
        string optionsHash)
    {
        ValidateKeyParts(sourceFingerprint, detectorVersion, optionsHash);
        var path = GetCachePath(sourceFingerprint, kind, detectorVersion, optionsHash);
        if (!File.Exists(path))
            return false;

        try
        {
            File.Delete(path);
            return true;
        }
        catch (IOException)
        {
            return false;
        }
        catch (UnauthorizedAccessException)
        {
            return false;
        }
    }

    public void Clear()
    {
        if (!Directory.Exists(RootDirectory))
            return;

        try
        {
            foreach (var file in Directory.EnumerateFiles(RootDirectory, "*.json", SearchOption.TopDirectoryOnly))
            {
                try { File.Delete(file); }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    public long MeasureBytes()
    {
        if (!Directory.Exists(RootDirectory))
            return 0;

        long total = 0;
        try
        {
            var enumOptions = new EnumerationOptions
            {
                RecurseSubdirectories = true,
                IgnoreInaccessible = true,
                AttributesToSkip = FileAttributes.ReparsePoint,
            };
            foreach (var file in new DirectoryInfo(RootDirectory).EnumerateFiles("*", enumOptions))
            {
                try { total += file.Length; }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }

        return total;
    }

    private static void ValidateKeyParts(string sourceFingerprint, string detectorVersion, string optionsHash)
    {
        if (string.IsNullOrWhiteSpace(sourceFingerprint))
            throw new ArgumentException("Source fingerprint cannot be null or empty.", nameof(sourceFingerprint));
        if (string.IsNullOrWhiteSpace(detectorVersion))
            throw new ArgumentException("Detector version cannot be null or empty.", nameof(detectorVersion));
        if (string.IsNullOrWhiteSpace(optionsHash))
            throw new ArgumentException("Options hash cannot be null or empty.", nameof(optionsHash));
    }

    private static string Sha256Hex(string text)
        => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text))).ToLowerInvariant();

    private static string SanitizeFileToken(string token)
    {
        var chars = token.Trim().ToCharArray();
        for (var i = 0; i < chars.Length; i++)
        {
            if (!char.IsAsciiLetterOrDigit(chars[i]) && chars[i] is not '-' and not '_')
                chars[i] = '-';
        }

        var cleaned = new string(chars).Trim('-');
        return string.IsNullOrEmpty(cleaned) ? "v1" : cleaned;
    }

    private sealed class MomentCacheEnvelope
    {
        [JsonPropertyName("version")]
        public int Version { get; set; }

        [JsonPropertyName("cacheKey")]
        public string CacheKey { get; set; } = "";

        [JsonPropertyName("sourceFingerprint")]
        public string SourceFingerprint { get; set; } = "";

        [JsonPropertyName("kind")]
        public MomentKind Kind { get; set; }

        [JsonPropertyName("detectorVersion")]
        public string DetectorVersion { get; set; } = "";

        [JsonPropertyName("optionsHash")]
        public string OptionsHash { get; set; } = "";

        [JsonPropertyName("savedAtUtc")]
        public DateTimeOffset SavedAtUtc { get; set; }

        [JsonPropertyName("result")]
        public MomentDetectionResult? Result { get; set; }
    }
}
