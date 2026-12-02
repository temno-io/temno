using System;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Temno.Core.Models;

[JsonConverter(typeof(VideoCodecConverter))]
public enum VideoCodec
{
    H264,
    H265,
    ProRes,
    /// <summary>HEVC Main10 BT.2020 HLG (Mac VideoCodec.hdr / ExportFormat.hevcHDR).</summary>
    HevcHdr,
}

public class VideoCodecConverter : JsonConverter<VideoCodec>
{
    public override VideoCodec Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        var val = reader.GetString();
        return val switch
        {
            "H.264" => VideoCodec.H264,
            "H.265" => VideoCodec.H265,
            "ProRes" => VideoCodec.ProRes,
            "HEVC 10-bit HDR" or "HEVC HDR" or "HDR" => VideoCodec.HevcHdr,
            _ => throw new JsonException($"Unknown codec: {val}")
        };
    }

    public override void Write(Utf8JsonWriter writer, VideoCodec value, JsonSerializerOptions options)
    {
        writer.WriteStringValue(value switch
        {
            VideoCodec.H264 => "H.264",
            VideoCodec.H265 => "H.265",
            VideoCodec.ProRes => "ProRes",
            VideoCodec.HevcHdr => "HEVC 10-bit HDR",
            _ => throw new ArgumentOutOfRangeException(nameof(value))
        });
    }
}

[JsonConverter(typeof(ExportResolutionConverter))]
public enum ExportResolution
{
    R720p,
    R1080p,
    R1440p,
    R4k,
    MatchTimeline
}

public class ExportResolutionConverter : JsonConverter<ExportResolution>
{
    public override ExportResolution Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        var val = reader.GetString();
        return val switch
        {
            "720p" => ExportResolution.R720p,
            "1080p" => ExportResolution.R1080p,
            "2K" => ExportResolution.R1440p,
            "4K" => ExportResolution.R4k,
            "Match Timeline" => ExportResolution.MatchTimeline,
            _ => throw new JsonException($"Unknown resolution: {val}")
        };
    }

    public override void Write(Utf8JsonWriter writer, ExportResolution value, JsonSerializerOptions options)
    {
        writer.WriteStringValue(value switch
        {
            ExportResolution.R720p => "720p",
            ExportResolution.R1080p => "1080p",
            ExportResolution.R1440p => "2K",
            ExportResolution.R4k => "4K",
            ExportResolution.MatchTimeline => "Match Timeline",
            _ => throw new ArgumentOutOfRangeException(nameof(value))
        });
    }
}

public sealed record ExportAudioSettings
{
    [JsonPropertyName("codec")] public string Codec { get; init; } = "aac";
    [JsonPropertyName("bitrateKbps")] public int BitrateKbps { get; init; } = 256;
    [JsonPropertyName("sampleRate")] public int SampleRate { get; init; } = 48000;
    [JsonPropertyName("channels")] public int Channels { get; init; } = 2;
    [JsonPropertyName("limiter")] public bool Limiter { get; init; } = true;
    [JsonPropertyName("targetLufs")] public double? TargetLufs { get; init; }

    public const double MinTarget = -70;
    public const double MaxTarget = -5;

    public void Validate(string? outputPath = null)
    {
        if (Codec is not ("aac" or "pcm_s24le"))
            throw new ArgumentException("Audio codec must be aac or pcm_s24le.");
        if (Codec == "pcm_s24le" && outputPath != null
            && !outputPath.EndsWith(".mov", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("24-bit PCM audio requires a MOV destination.");
        if (BitrateKbps is not (128 or 192 or 256 or 320))
            throw new ArgumentException("AAC bitrate must be 128, 192, 256 or 320 kbps.");
        if (Codec == "aac" && Channels == 1 && BitrateKbps == 320)
            throw new ArgumentException("320 kbps AAC requires stereo at these sample rates. Choose up to 256 kbps for mono.");
        if (SampleRate is not (44100 or 48000) || Channels is not (1 or 2))
            throw new ArgumentException("Choose 44100 or 48000 Hz and one or two channels.");
        if (TargetLufs is double target && (!double.IsFinite(target) || target < MinTarget || target > MaxTarget))
            throw new ArgumentException($"Loudness target must be between {MinTarget} and {MaxTarget} LUFS.");
    }
}

[JsonConverter(typeof(ExportQualityConverter))]
public enum ExportQuality
{
    Standard,
    High,
    Maximum,
}

public sealed class ExportQualityConverter : JsonConverter<ExportQuality>
{
    public override ExportQuality Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        var raw = reader.GetString();
        if (ExportQualityParsing.TryParse(raw, out var value))
            return value;
        throw new JsonException($"Unknown export quality: {raw}");
    }

    public override void Write(Utf8JsonWriter writer, ExportQuality value, JsonSerializerOptions options)
        => writer.WriteStringValue(ExportQualityParsing.ToWireValue(value));
}

public static class ExportQualityParsing
{
    public static bool TryParse(string? raw, out ExportQuality quality)
    {
        switch (raw?.Trim().ToLowerInvariant())
        {
            case "standard":
                quality = ExportQuality.Standard;
                return true;
            case "high":
                quality = ExportQuality.High;
                return true;
            case "maximum":
                quality = ExportQuality.Maximum;
                return true;
            default:
                quality = ExportQuality.Standard;
                return false;
        }
    }

    public static ExportQuality Parse(string? raw, ExportQuality defaultValue = ExportQuality.Standard)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return defaultValue;
        if (TryParse(raw, out var value))
            return value;
        throw new InvalidOperationException($"Unknown quality '{raw}'. Use standard, high, or maximum.");
    }

    public static string ToWireValue(ExportQuality quality) => quality switch
    {
        ExportQuality.Standard => "standard",
        ExportQuality.High => "high",
        ExportQuality.Maximum => "maximum",
        _ => throw new ArgumentOutOfRangeException(nameof(quality)),
    };

    public static string DisplayLabel(ExportQuality quality) => quality switch
    {
        ExportQuality.Standard => "Standard",
        ExportQuality.High => "High",
        ExportQuality.Maximum => "Maximum",
        _ => throw new ArgumentOutOfRangeException(nameof(quality)),
    };
}

[JsonConverter(typeof(ProResProfileConverter))]
public enum ProResProfile
{
    Proxy = 0,
    Lt = 1,
    Standard = 2,
    Hq = 3,
    Profile4444 = 4,
}

public sealed class ProResProfileConverter : JsonConverter<ProResProfile>
{
    public override ProResProfile Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        var raw = reader.GetString();
        if (ProResProfileParsing.TryParse(raw, out var value))
            return value;
        throw new JsonException($"Unknown ProRes profile: {raw}");
    }

    public override void Write(Utf8JsonWriter writer, ProResProfile value, JsonSerializerOptions options)
        => writer.WriteStringValue(ProResProfileParsing.ToWireValue(value));
}

public static class ProResProfileParsing
{
    public static bool TryParse(string? raw, out ProResProfile profile)
    {
        switch (raw?.Trim().ToLowerInvariant())
        {
            case "proxy" or "422 proxy" or "422_proxy" or "prores 422 proxy":
                profile = ProResProfile.Proxy;
                return true;
            case "lt" or "422 lt" or "422_lt" or "prores 422 lt":
                profile = ProResProfile.Lt;
                return true;
            case "422" or "standard" or "prores 422":
                profile = ProResProfile.Standard;
                return true;
            case "hq" or "422 hq" or "422_hq" or "422hq" or "prores 422 hq":
                profile = ProResProfile.Hq;
                return true;
            case "4444" or "prores 4444":
                profile = ProResProfile.Profile4444;
                return true;
            default:
                profile = ProResProfile.Hq;
                return false;
        }
    }

    public static ProResProfile Parse(string? raw, ProResProfile defaultValue = ProResProfile.Hq)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return defaultValue;
        if (TryParse(raw, out var value))
            return value;
        throw new InvalidOperationException($"Unknown ProRes profile '{raw}'. Use proxy, lt, 422, hq, or 4444.");
    }

    public static string ToWireValue(ProResProfile profile) => profile switch
    {
        ProResProfile.Proxy => "proxy",
        ProResProfile.Lt => "lt",
        ProResProfile.Standard => "422",
        ProResProfile.Hq => "hq",
        ProResProfile.Profile4444 => "4444",
        _ => throw new ArgumentOutOfRangeException(nameof(profile)),
    };

    public static string DisplayLabel(ProResProfile profile) => profile switch
    {
        ProResProfile.Proxy => "Proxy",
        ProResProfile.Lt => "LT",
        ProResProfile.Standard => "422",
        ProResProfile.Hq => "HQ",
        ProResProfile.Profile4444 => "4444",
        _ => throw new ArgumentOutOfRangeException(nameof(profile)),
    };
}

public sealed class ExportPreset
{
    public const double MinBitrateMbps = 0.1;
    public const double MaxBitrateMbps = 1000.0;

    private ExportQuality _quality = ExportQuality.Standard;
    private bool _qualityExplicitlySet;
    private bool _legacyMaxRenderQuality;

    [JsonPropertyName("id")]
    public string Id { get; set; } = "";

    [JsonPropertyName("name")]
    public string Name { get; set; } = "";

    [JsonPropertyName("codec")]
    public VideoCodec Codec { get; set; } = VideoCodec.H264;

    [JsonPropertyName("resolution")]
    public ExportResolution Resolution { get; set; } = ExportResolution.MatchTimeline;

    [JsonPropertyName("quality")]
    public ExportQuality Quality
    {
        get => _quality;
        set
        {
            _quality = value;
            _qualityExplicitlySet = true;
        }
    }

    [JsonPropertyName("proresProfile")]
    public ProResProfile ProResProfile { get; set; } = ProResProfile.Hq;

    [JsonPropertyName("bitrateMbps")]
    public double? BitrateMbps { get; set; }

    /// <summary>
    /// Deprecated Premiere-named alias retained for loading stored presets (WP-280).
    /// When a legacy preset sets this true without a <see cref="Quality"/> field, it loads as
    /// <see cref="ExportQuality.Maximum"/>. Omitted from JSON when false.
    /// </summary>
    [JsonPropertyName("maxRenderQuality")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool MaxRenderQuality
    {
        get => _legacyMaxRenderQuality;
        set
        {
            _legacyMaxRenderQuality = value;
            if (value && !_qualityExplicitlySet)
                _quality = ExportQuality.Maximum;
        }
    }

    /// <summary>
    /// Deprecated Premiere-named flag retained only so older preset files deserialize cleanly (WP-280).
    /// No longer promotes the codec silently; choose <see cref="VideoCodec.HevcHdr"/> explicitly.
    /// </summary>
    [JsonPropertyName("maxBitDepth")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool MaxBitDepth { get; set; }

    /// <summary>
    /// WP-167. When both are set, the exporter uses this raster instead of
    /// <see cref="Resolution"/>. Null keeps today's preset ladder (JSON omits the keys).
    /// </summary>
    [JsonPropertyName("customWidth")]
    public int? CustomWidth { get; set; }

    [JsonPropertyName("customHeight")]
    public int? CustomHeight { get; set; }

    /// <summary>
    /// Optional output frame rate override (1–120 fps, including NTSC broadcast rates like 23.976 /
    /// 29.97 / 59.94). Null matches the timeline's own frame rate.
    /// </summary>
    [JsonPropertyName("customFps")]
    public double? CustomFps { get; set; }

    private ExportAudioSettings _audio = new();

    [JsonPropertyName("audio")]
    public ExportAudioSettings Audio
    {
        get => _audio;
        set => _audio = value ?? new();
    }

    public static void ValidateBitrateMbps(double? bitrateMbps)
    {
        if (bitrateMbps is not double value)
            return;
        if (!double.IsFinite(value) || value < MinBitrateMbps || value > MaxBitrateMbps)
            throw new ArgumentOutOfRangeException(nameof(bitrateMbps),
                $"Target bitrate must be between {MinBitrateMbps:0.#} and {MaxBitrateMbps:0.#} Mbps.");
    }

    public ExportPreset()
    {
        Id = Guid.NewGuid().ToString();
    }

    public ExportPreset(
        string name,
        VideoCodec codec = VideoCodec.H264,
        ExportResolution resolution = ExportResolution.MatchTimeline,
        double? bitrateMbps = null,
        bool maxRenderQuality = false,
        bool maxBitDepth = false,
        ExportQuality? quality = null,
        ProResProfile proresProfile = ProResProfile.Hq)
    {
        Id = Guid.NewGuid().ToString();
        Name = name;
        Codec = codec;
        Resolution = resolution;
        BitrateMbps = bitrateMbps;
        ProResProfile = proresProfile;
        if (quality is { } explicitQuality)
        {
            Quality = explicitQuality;
        }
        else if (maxRenderQuality)
        {
            Quality = ExportQuality.Maximum;
        }
        MaxBitDepth = maxBitDepth;
    }
}
