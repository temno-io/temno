using System.Security.Cryptography;
using System.Text;
using Temno.Core.Models;

namespace Temno.Media.Search;

public interface IVisualSearchService
{
    Task<VisualSearchResponse> SearchAsync(VisualSearchRequest request, CancellationToken cancellationToken = default);
}

/// <summary>One local media source eligible for visual indexing.</summary>
public sealed record VisualSearchAsset(
    string MediaRef,
    string Name,
    ClipType Type,
    string? SourcePath,
    double DurationSeconds)
{
    public bool IsVisual => Type is ClipType.video or ClipType.image;
}

public sealed record VisualSearchRequest(
    string CacheScope,
    IReadOnlyList<VisualSearchAsset> Assets,
    string Query,
    string? MediaRef = null,
    int Limit = 20,
    int SampleFrameCount = 5);

public enum VisualQueryKind
{
    Visual,
    Similar,
    Semantic,
}

public sealed class VisualSearchQuery
{
    public VisualQueryKind Kind { get; init; }
    public VisualColor? TargetColor { get; init; }
    public double? TargetLuminance { get; init; }
    public double? TargetContrast { get; init; }
    public string? ReferenceMediaRef { get; init; }
    /// <summary>Free-text Moments query.</summary>
    public string? TextQuery { get; init; }
}

public sealed class VisualSearchResponse
{
    public string Status { get; set; } = "ok";
    public string Message { get; set; } = "";
    public string QueryKind { get; set; } = "visual";
    public IReadOnlyList<VisualSearchHit> Results { get; set; } = [];
    public int IndexedAssets { get; set; }
    public int CachedAssets { get; set; }
    public int InvalidatedAssets { get; set; }
    public int SkippedOffline { get; set; }
    public int SkippedNonVisual { get; set; }
    public int SkippedUnreadable { get; set; }
    public bool CachePersisted { get; set; }
    /// <summary>Mac visual index status, plus mode via fallback | model | modelNotInstalled.</summary>
    public string? IndexStatus { get; set; }

    /// <summary>model | fallback | unavailable — also copied onto <see cref="IndexStatus"/> for MCP.</summary>
    public string? IndexMode { get; set; }

    public string? EmbedderModelId { get; set; }
}

public sealed record VisualSearchHit(
    string MediaRef,
    string Name,
    double TimestampSeconds,
    double Score,
    string MeanColorHex,
    double? ShotStartSeconds = null,
    double? ShotEndSeconds = null)
{
    public double StartSeconds => ShotStartSeconds ?? TimestampSeconds;
    public double EndSeconds => ShotEndSeconds ?? TimestampSeconds;
}

/// <summary>
/// A local fingerprint intentionally stores hashes rather than a raw source path.
/// It detects moved/replaced files as well as content and metadata changes.
/// </summary>
public sealed class VisualSourceFingerprint
{
    public string PathIdentity { get; set; } = "";
    public long Length { get; set; }
    public long LastWriteTimeUtcTicks { get; set; }
    public string ContentHash { get; set; } = "";

    public static VisualSourceFingerprint FromFile(string sourcePath)
    {
        var fullPath = Path.GetFullPath(sourcePath);
        var info = new FileInfo(fullPath);
        if (!info.Exists) throw new FileNotFoundException("Visual search source is offline.", fullPath);

        return new VisualSourceFingerprint
        {
            PathIdentity = HashText(fullPath),
            Length = info.Length,
            LastWriteTimeUtcTicks = info.LastWriteTimeUtc.Ticks,
            ContentHash = HashFileEdges(fullPath, info.Length),
        };
    }

    public bool Matches(VisualSourceFingerprint? other)
        => other is not null
            && Length == other.Length
            && LastWriteTimeUtcTicks == other.LastWriteTimeUtcTicks
            && string.Equals(PathIdentity, other.PathIdentity, StringComparison.Ordinal)
            && string.Equals(ContentHash, other.ContentHash, StringComparison.Ordinal);

    private static string HashText(string text)
        => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)));

    private static string HashFileEdges(string path, long length)
    {
        const int edgeLength = 64 * 1024;
        var firstLength = (int)Math.Min(edgeLength, length);
        var lastLength = length > edgeLength ? (int)Math.Min(edgeLength, length - firstLength) : 0;
        var buffer = new byte[firstLength + lastLength + sizeof(long)];

        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        if (firstLength > 0)
            stream.ReadExactly(buffer.AsSpan(0, firstLength));
        if (lastLength > 0)
        {
            stream.Position = Math.Max(0, length - lastLength);
            stream.ReadExactly(buffer.AsSpan(firstLength, lastLength));
        }

        BitConverter.TryWriteBytes(buffer.AsSpan(firstLength + lastLength), length);
        return Convert.ToHexString(SHA256.HashData(buffer));
    }
}

public sealed class VisualSearchIndex
{
    public int Version { get; set; } = 3;

    /// <summary>
    /// Active embedder id. Concept-space and SigLIP caches must not share JSON.
    /// </summary>
    public string ModelId { get; set; } = SemanticConceptEmbedder.ModelIdValue;

    public Dictionary<string, VisualMediaIndexEntry> Entries { get; set; } = new(StringComparer.Ordinal);
}

public sealed class VisualMediaIndexEntry
{
    public string MediaRef { get; set; } = "";
    public VisualSourceFingerprint Fingerprint { get; set; } = new();
    public List<VisualIndexedFrame> Frames { get; set; } = [];
}

public sealed class VisualIndexedFrame
{
    public double TimestampSeconds { get; set; }
    public double? ShotStartSeconds { get; set; }
    public double? ShotEndSeconds { get; set; }
    public VisualSignature Signature { get; set; } = new();

    /// <summary>SigLIP pixel embedding only. Heuristic frames leave this null.</summary>
    public float[]? Embedding { get; set; }

    /// <summary>
    /// Optional int8-quantized unit embeddings (Base64: 4-byte LE float scale + sbyte[dim])
    /// for overlapping sub-frame tiles (TL, TR, BL, BR) so small or off-center objects in
    /// widescreen video retain full SigLIP 2 detail.
    /// </summary>
    public List<string>? TileEmbeddingsBase64 { get; set; }

    public static string EncodeUnitInt8Base64(ReadOnlySpan<float> unit)
    {
        var maxAbs = 0f;
        for (var i = 0; i < unit.Length; i++)
        {
            var a = Math.Abs(unit[i]);
            if (a > maxAbs) maxAbs = a;
        }

        var scale = maxAbs > 1e-8f ? maxAbs / 127f : 1f / 127f;
        var invScale = 1f / scale;
        var raw = new byte[4 + unit.Length];
        BitConverter.TryWriteBytes(raw.AsSpan(0, 4), scale);
        for (var i = 0; i < unit.Length; i++)
            raw[4 + i] = unchecked((byte)(sbyte)Math.Clamp((int)Math.Round(unit[i] * invScale), -127, 127));
        return Convert.ToBase64String(raw);
    }

    public static double DotUnitInt8Base64(ReadOnlySpan<float> query, string? base64)
    {
        if (string.IsNullOrEmpty(base64) || query.Length == 0)
            return double.NegativeInfinity;

        var expectedBytes = 4 + query.Length;
        Span<byte> stackBuf = expectedBytes <= 2048 ? stackalloc byte[expectedBytes] : new byte[expectedBytes];
        if (!Convert.TryFromBase64String(base64, stackBuf, out var written) || written != expectedBytes)
            return double.NegativeInfinity;

        var scale = BitConverter.ToSingle(stackBuf[..4]);
        if (!float.IsFinite(scale) || scale <= 0f)
            return double.NegativeInfinity;

        double dot = 0.0;
        for (var i = 0; i < query.Length; i++)
            dot += query[i] * (sbyte)stackBuf[4 + i];
        return dot * scale;
    }
}
