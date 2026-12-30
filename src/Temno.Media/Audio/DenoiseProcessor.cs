namespace Temno.Media.Audio;

/// <summary>
/// Deterministic Windows denoise reference path. It estimates a broadband noise floor from the
/// lower active 10 ms RMS blocks, applies a block gain to that wet signal, and dry/wet blends it.
/// This is deliberately not a claim to run macOS's optional SpeechEnhancement model.
/// </summary>
public static class DenoiseProcessor
{
    private const float ActiveFloor = 0.0005f;
    // Above this level a lower-percentile block is program material, not a trustworthy noise profile.
    private const float MaximumProfileFloor = 0.04f;

    public static DenoiseProcessResult Apply(
        ReadOnlySpan<float> drySamples,
        int sampleRate,
        int channelCount,
        double strength)
        => Apply(drySamples, sampleRate, channelCount, strength, profile: null);

    internal static DenoiseProcessResult Apply(
        ReadOnlySpan<float> drySamples,
        int sampleRate,
        int channelCount,
        double strength,
        float? profile)
    {
        if (sampleRate <= 0) throw new ArgumentOutOfRangeException(nameof(sampleRate));
        if (channelCount <= 0) throw new ArgumentOutOfRangeException(nameof(channelCount));
        if (drySamples.Length % channelCount != 0)
            throw new ArgumentException("Interleaved samples do not match channel count.", nameof(drySamples));
        if (!double.IsFinite(strength) || strength < 0 || strength > 1)
            throw new ArgumentOutOfRangeException(nameof(strength), "Strength must be in [0, 1].");

        var output = drySamples.ToArray();
        if (output.Length == 0 || strength == 0)
            return new DenoiseProcessResult(output, Applied: false, "Strength is 0 or audio is empty.");

        var sampleFrames = output.Length / channelCount;
        var blockFrames = BlockFrames(sampleRate);
        var rms = MeasureBlocks(drySamples, blockFrames, channelCount);
        var blockCount = rms.Length;
        var noiseFloor = profile ?? EstimateFloor(rms);
        if (noiseFloor == 0)
            return new DenoiseProcessResult(output, Applied: true, "Silence profile; no audible samples changed.");

        if (noiseFloor >= MaximumProfileFloor)
            return new DenoiseProcessResult(output, Applied: true, "No low-level noise profile; audio retained.");

        var wetGains = new float[blockCount];
        for (var block = 0; block < blockCount; block++)
        {
            var level = rms[block];
            wetGains[block] = level <= noiseFloor
                ? 0f
                : Math.Clamp((level - noiseFloor) / Math.Max(level, ActiveFloor), 0f, 1f);
        }

        var dryMix = 1f - (float)strength;
        for (var frame = 0; frame < sampleFrames; frame++)
        {
            var block = Math.Min(frame / blockFrames, wetGains.Length - 1);
            var gain = dryMix + (float)strength * wetGains[block];
            for (var channel = 0; channel < channelCount; channel++)
                output[frame * channelCount + channel] *= gain;
        }

        return new DenoiseProcessResult(output, Applied: true, $"Applied deterministic noise-floor reduction ({noiseFloor:0.####}).");
    }

    internal static int BlockFrames(int sampleRate) => Math.Max(1, sampleRate / 100);

    internal static float[] MeasureBlocks(ReadOnlySpan<float> samples, int blockFrames, int channelCount)
    {
        var sampleFrames = samples.Length / channelCount;
        var rms = new float[(sampleFrames + blockFrames - 1) / blockFrames];
        for (var block = 0; block < rms.Length; block++)
        {
            var start = block * blockFrames;
            var end = Math.Min(start + blockFrames, sampleFrames);
            double sumSquares = 0;
            for (var frame = start; frame < end; frame++)
            {
                for (var channel = 0; channel < channelCount; channel++)
                {
                    var sample = samples[frame * channelCount + channel];
                    sumSquares += sample * sample;
                }
            }
            rms[block] = (float)Math.Sqrt(sumSquares / Math.Max(1, (end - start) * channelCount));
        }
        return rms;
    }

    internal static float EstimateFloor(IEnumerable<float> rms)
    {
        var active = rms.Where(value => value >= ActiveFloor).ToArray();
        Array.Sort(active);
        return active.Length == 0 ? 0 : active[(active.Length - 1) / 5];
    }
}

public sealed record DenoiseProcessResult(float[] Samples, bool Applied, string Detail);
