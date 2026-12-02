using System.Text.Json;
using System.Text.Json.Serialization;

namespace Temno.Core.Models;

public static class JsonOptions
{
    private static ReadOnlySpan<byte> Utf8Bom => [0xEF, 0xBB, 0xBF];

    public static JsonSerializerOptions ForProject { get; } = Create();

    /// <summary>
    /// Strips a leading UTF-8 BOM (EF BB BF) if present. System.Text.Json's byte-based overloads
    /// reject a BOM even though Windows editors and PowerShell 5.1 routinely write one.
    /// </summary>
    public static ReadOnlySpan<byte> StripUtf8Bom(ReadOnlySpan<byte> utf8Json) =>
        utf8Json.StartsWith(Utf8Bom) ? utf8Json[3..] : utf8Json;

    public static ReadOnlyMemory<byte> StripUtf8BomMemory(byte[] utf8Json)
    {
        ArgumentNullException.ThrowIfNull(utf8Json);
        return utf8Json.AsSpan().StartsWith(Utf8Bom)
            ? new ReadOnlyMemory<byte>(utf8Json, 3, utf8Json.Length - 3)
            : utf8Json;
    }

    public static JsonSerializerOptions Create()
    {
        var o = new JsonSerializerOptions
        {
            PropertyNamingPolicy = null,
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
            WriteIndented = true,
            PropertyNameCaseInsensitive = false,
            ReadCommentHandling = JsonCommentHandling.Skip,
            AllowTrailingCommas = true,
            Converters =
            {
                // Specialized enum converters must precede the catch-all JsonStringEnumConverter.
                new TransitionTypeJsonConverter(),
                new JsonStringEnumConverter(namingPolicy: null, allowIntegerValues: false),
                new MediaSourceJsonConverter(),
            },
        };
        return o;
    }
}
