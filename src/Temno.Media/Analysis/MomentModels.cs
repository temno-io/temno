using System.Text.Json;
using System.Text.Json.Serialization;

namespace Temno.Media.Analysis;

/// <summary>
/// Canonical moment categories produced detectors and mapped onto timeline markers.
/// Serializes on the wire as <c>shot_cut</c>, <c>audio_moment</c>, and <c>visual_match</c>.
/// </summary>
[JsonConverter(typeof(MomentKindJsonConverter))]
public enum MomentKind
{
    ShotCut,
    AudioMoment,
    VisualMatch,
}

/// <summary>Wire string mapping for <see cref="MomentKind"/>.</summary>
public static class MomentKindWire
{
    public const string ShotCut = "shot_cut";
    public const string AudioMoment = "audio_moment";
    public const string VisualMatch = "visual_match";

    public static string ToWireString(this MomentKind kind) => kind switch
    {
        MomentKind.ShotCut => ShotCut,
        MomentKind.AudioMoment => AudioMoment,
        MomentKind.VisualMatch => VisualMatch,
        _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, "Unsupported moment kind."),
    };

    public static bool TryParse(string? wire, out MomentKind kind)
    {
        if (string.IsNullOrWhiteSpace(wire))
        {
            kind = default;
            return false;
        }

        switch (wire.Trim().ToLowerInvariant())
        {
            case ShotCut:
            case "shotcut":
                kind = MomentKind.ShotCut;
                return true;
            case AudioMoment:
            case "audiomoment":
                kind = MomentKind.AudioMoment;
                return true;
            case VisualMatch:
            case "visualmatch":
                kind = MomentKind.VisualMatch;
                return true;
            default:
                kind = default;
                return false;
        }
    }

    public static MomentKind Parse(string wire)
    {
        if (TryParse(wire, out var kind))
            return kind;

        throw new ArgumentException($"Unknown moment kind wire string '{wire}'.", nameof(wire));
    }
}

/// <summary>Canonical sub-kind identifiers used on <see cref="DetectedMoment.SubKind"/>.</summary>
public static class MomentSubKinds
{
    public const string HardCut = "hard_cut";
    public const string Fade = "fade";
    public const string FadeIn = "fade_in";
    public const string FadeOut = "fade_out";
    public const string Dissolve = "dissolve";
    public const string LoudnessJump = "loudness_jump";
    public const string VisualMatch = "visual_match";

    public static bool IsFade(string? subKind) =>
        string.Equals(subKind, Fade, StringComparison.OrdinalIgnoreCase)
        || string.Equals(subKind, FadeIn, StringComparison.OrdinalIgnoreCase)
        || string.Equals(subKind, FadeOut, StringComparison.OrdinalIgnoreCase)
        || string.Equals(subKind, Dissolve, StringComparison.OrdinalIgnoreCase);
}

/// <summary>JSON converter emitting canonical snake_case wire strings for <see cref="MomentKind"/>.</summary>
public sealed class MomentKindJsonConverter : JsonConverter<MomentKind>
{
    public override MomentKind Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType != JsonTokenType.String)
            throw new JsonException($"Expected string token for {nameof(MomentKind)}, got {reader.TokenType}.");

        var text = reader.GetString();
        if (MomentKindWire.TryParse(text, out var kind))
            return kind;

        throw new JsonException($"Unrecognized {nameof(MomentKind)} value '{text}'.");
    }

    public override void Write(Utf8JsonWriter writer, MomentKind value, JsonSerializerOptions options)
        => writer.WriteStringValue(value.ToWireString());
}

/// <summary>
/// One detected moment span or point (when <see cref="StartSeconds"/> == <see cref="EndSeconds"/>).
/// All timestamps are in seconds on the analyzed clock (source media seconds or timeline seconds).
/// </summary>
public sealed record DetectedMoment(
    [property: JsonPropertyName("startSeconds")] double StartSeconds,
    [property: JsonPropertyName("endSeconds")] double EndSeconds,
    [property: JsonPropertyName("peakSeconds")] double PeakSeconds,
    [property: JsonPropertyName("score")] double Score,
    [property: JsonPropertyName("kind")] MomentKind Kind,
    [property: JsonPropertyName("subKind")] string SubKind,
    [property: JsonPropertyName("trackIndex"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? TrackIndex = null,
    [property: JsonPropertyName("label"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Label = null);

/// <summary>Result returned by any moment detector.</summary>
public sealed record MomentDetectionResult(
    [property: JsonPropertyName("mediaRef")] string MediaRef,
    [property: JsonPropertyName("kind")] MomentKind Kind,
    [property: JsonPropertyName("fromCache")] bool FromCache,
    [property: JsonPropertyName("moments")] IReadOnlyList<DetectedMoment> Moments,
    [property: JsonPropertyName("detectorVersion")] string DetectorVersion,
    [property: JsonPropertyName("elapsedMs")] long ElapsedMs,
    [property: JsonPropertyName("notes"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Notes = null);
