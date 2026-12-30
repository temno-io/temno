namespace Temno.Media.Audio;

/// <summary>
/// User-facing policy for silence detection. Values are source seconds;
/// the Windows Audio tab displays them in milliseconds.
/// </summary>
public sealed record SilenceDetectionOptions
{
    public const double DefaultMinimumPauseSeconds = 0.5;
    public const double DefaultSpeechPaddingSeconds = 0.15;

    /// <summary>
    /// The level, in dBFS, at or under which a cell counts as quiet. Leave it unset to take the level
    /// from the recording: 12 dB under its own speech (see <see cref="SilenceDetector.QuietFloorDb"/>).
    /// </summary>
    public double? ThresholdDb { get; init; }

    /// <summary>Quiet runs shorter than this are preserved.</summary>
    public double MinimumPauseSeconds { get; init; } = DefaultMinimumPauseSeconds;

    /// <summary>Speech-side material retained at each interior edge of a detected quiet run.</summary>
    public double SpeechPaddingSeconds { get; init; } = DefaultSpeechPaddingSeconds;

    public void Validate()
    {
        if (ThresholdDb is { } threshold && !double.IsFinite(threshold))
            throw new ArgumentOutOfRangeException(nameof(ThresholdDb), "Threshold must be finite.");
        if (!double.IsFinite(MinimumPauseSeconds) || MinimumPauseSeconds < 0)
            throw new ArgumentOutOfRangeException(
                nameof(MinimumPauseSeconds), "Minimum pause must be finite and non-negative.");
        if (!double.IsFinite(SpeechPaddingSeconds) || SpeechPaddingSeconds < 0)
            throw new ArgumentOutOfRangeException(
                nameof(SpeechPaddingSeconds), "Speech padding must be finite and non-negative.");
    }
}
