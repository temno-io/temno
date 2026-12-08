namespace Temno.Media.Audio;

/// <summary>
/// Per-hop EBU R128 / ITU-R BS.1770-4 K-weighted loudness and energy-flux onset curves.
/// </summary>
public sealed record LoudnessSeries(
    double HopSeconds,
    double[] MomentaryLufs,
    double[] ShortTermLufs,
    double[] CenteredShortTermLufs,
    double[] CenteredMomentaryLufs,
    double[] OnsetStrength);

/// <summary>
/// Pure-C# ITU-R BS.1770-4 / EBU R128 K-weighted momentary (0.4 s) and short-term (3.0 s)
/// loudness meter sampled at 100 ms hops, paired with K-weighted energy-flux onset strength.
/// Uses exact BS.1770-4 biquad coefficients at 48 kHz and analytical bilinear-transform
/// coefficients at other sample rates.
/// </summary>
public static class EbuR128LoudnessMeter
{
    public const double DefaultHopSeconds = 0.1;
    public const double MomentaryWindowSeconds = 0.4;
    public const double ShortTermWindowSeconds = 3.0;
    public const double SilenceFloorLufs = -70.0;

    private const int MomentaryHops = 4;   // 4 * 0.1 s = 0.4 s
    private const int ShortTermHops = 30;  // 30 * 0.1 s = 3.0 s
    private const int SubFramesPerHop = 4; // 25 ms sub-frames inside each 100 ms hop

    public static LoudnessSeries Measure(
        ReadOnlySpan<float> interleavedSamples,
        int sampleRate,
        int channelCount,
        CancellationToken cancellationToken = default)
    {
        if (sampleRate <= 0)
            throw new ArgumentOutOfRangeException(nameof(sampleRate), "Sample rate must be positive.");
        if (channelCount <= 0)
            throw new ArgumentOutOfRangeException(nameof(channelCount), "Channel count must be positive.");

        var totalSampleFrames = interleavedSamples.Length / channelCount;
        if (totalSampleFrames == 0)
            return new LoudnessSeries(DefaultHopSeconds, [], [], [], [], []);

        var hopSamples = Math.Max(1, (int)Math.Round(sampleRate * DefaultHopSeconds));
        var hopCount = (totalSampleFrames + hopSamples - 1) / hopSamples;
        var actualHopSeconds = (double)hopSamples / sampleRate;

        var shelf = DesignStage1HighShelf(sampleRate);
        var highPass = DesignStage2HighPass(sampleRate);
        var weights = ChannelWeights(channelCount);

        var stage1States = new BiquadState[channelCount];
        var stage2States = new BiquadState[channelCount];

        var blockPower = new double[hopCount];
        var onsetStrength = new double[hopCount];
        var prevSubEnergy = 0.0;
        var hasPrevSub = false;

        for (var hop = 0; hop < hopCount; hop++)
        {
            if ((hop & 63) == 0)
                cancellationToken.ThrowIfCancellationRequested();

            var frameStart = hop * hopSamples;
            var frameEnd = Math.Min(totalSampleFrames, frameStart + hopSamples);
            var frameLen = frameEnd - frameStart;
            if (frameLen <= 0)
                continue;

            var subLen = Math.Max(1, (frameLen + SubFramesPerHop - 1) / SubFramesPerHop);
            var hopWeightedSqSum = 0.0;
            var maxSubFlux = 0.0;
            var sumSubFlux = 0.0;
            var subCount = 0;

            for (var subStart = frameStart; subStart < frameEnd; subStart += subLen)
            {
                var subEnd = Math.Min(frameEnd, subStart + subLen);
                var subFrames = subEnd - subStart;
                var subWeightedSqSum = 0.0;

                for (var f = subStart; f < subEnd; f++)
                {
                    var sampleBase = f * channelCount;
                    for (var ch = 0; ch < channelCount; ch++)
                    {
                        var g = weights[ch];
                        if (g <= 0.0)
                            continue;

                        double x = interleavedSamples[sampleBase + ch];
                        if (!double.IsFinite(x))
                            x = 0.0;

                        var y1 = shelf.Process(x, ref stage1States[ch]);
                        var y2 = highPass.Process(y1, ref stage2States[ch]);
                        subWeightedSqSum += g * (y2 * y2);
                    }
                }

                hopWeightedSqSum += subWeightedSqSum;

                // K-weighted energy flux across 25 ms sub-frames (combines linear energy rise
                // and log-dB attack slope so both loud impacts and crisp crowd pops register).
                var subMeanPower = subWeightedSqSum / subFrames;
                if (hasPrevSub)
                {
                    var linearFlux = Math.Max(0.0, subMeanPower - prevSubEnergy);
                    var dbCurr = subMeanPower > 1e-10 ? 10.0 * Math.Log10(subMeanPower) : -100.0;
                    var dbPrev = prevSubEnergy > 1e-10 ? 10.0 * Math.Log10(prevSubEnergy) : -100.0;
                    var dbFlux = subMeanPower > 1e-6 ? Math.Max(0.0, dbCurr - dbPrev) : 0.0;
                    var flux = Math.Sqrt(linearFlux) * 8.0 + dbFlux * 0.15;
                    if (flux > maxSubFlux)
                        maxSubFlux = flux;
                    sumSubFlux += flux;
                    subCount++;
                }

                prevSubEnergy = subMeanPower;
                hasPrevSub = true;
            }

            blockPower[hop] = hopWeightedSqSum / frameLen;
            onsetStrength[hop] = subCount > 0 ? 0.65 * maxSubFlux + 0.35 * (sumSubFlux / subCount) : 0.0;
        }

        // Prefix sums for O(N) causal and zero-phase centered windows.
        var prefix = new double[hopCount + 1];
        for (var i = 0; i < hopCount; i++)
            prefix[i + 1] = prefix[i] + blockPower[i];

        var momentary = new double[hopCount];
        var shortTerm = new double[hopCount];
        var centeredMomentary = new double[hopCount];
        var centeredShortTerm = new double[hopCount];

        var halfM = MomentaryHops / 2;
        var halfS = ShortTermHops / 2;

        for (var i = 0; i < hopCount; i++)
        {
            // Causal ITU-R BS.1770-4 windows ending at hop i.
            var mStart = Math.Max(0, i - MomentaryHops + 1);
            var mPower = (prefix[i + 1] - prefix[mStart]) / (i - mStart + 1);
            momentary[i] = PowerToLufs(mPower);

            var sStart = Math.Max(0, i - ShortTermHops + 1);
            var sPower = (prefix[i + 1] - prefix[sStart]) / (i - sStart + 1);
            shortTerm[i] = PowerToLufs(sPower);

            // Zero-phase centered windows for exact event boundary localization.
            var cmStart = Math.Max(0, i - halfM);
            var cmEnd = Math.Min(hopCount, cmStart + MomentaryHops);
            var cmPower = (prefix[cmEnd] - prefix[cmStart]) / Math.Max(1, cmEnd - cmStart);
            centeredMomentary[i] = PowerToLufs(cmPower);

            var csStart = Math.Max(0, i - halfS);
            var csEnd = Math.Min(hopCount, i + halfS);
            if (csEnd <= csStart) csEnd = Math.Min(hopCount, csStart + 1);
            var csPower = (prefix[csEnd] - prefix[csStart]) / (csEnd - csStart);
            centeredShortTerm[i] = PowerToLufs(csPower);
        }

        return new LoudnessSeries(
            actualHopSeconds,
            momentary,
            shortTerm,
            centeredShortTerm,
            centeredMomentary,
            onsetStrength);
    }

    private static double PowerToLufs(double power)
    {
        if (power <= 1e-10)
            return SilenceFloorLufs;
        return Math.Max(SilenceFloorLufs, -0.691 + 10.0 * Math.Log10(power));
    }

    private static double[] ChannelWeights(int channelCount)
    {
        var weights = new double[channelCount];
        for (var ch = 0; ch < channelCount; ch++)
            weights[ch] = 1.0;

        // ITU-R BS.1770-4 channel weighting for 5.1 / 7.1 layouts (exclude LFE, +1.5 dB surround).
        if (channelCount >= 6)
        {
            weights[3] = 0.0; // LFE
            for (var ch = 4; ch < channelCount; ch++)
                weights[ch] = 1.4125375446227544; // 10^(+1.5 / 10)
        }

        return weights;
    }

    private static Biquad DesignStage1HighShelf(int sampleRate)
    {
        if (sampleRate == 48_000)
        {
            // Exact ITU-R BS.1770-4 Table 1 coefficients at 48 kHz.
            return new Biquad(
                B0: 1.53512485958697,
                B1: -2.69169618940638,
                B2: 1.19839281085285,
                A1: -1.69065929318241,
                A2: 0.73248077421585);
        }

        const double db = 3.999843853973347;
        const double f0 = 1681.974450955533;
        const double q = 0.7071752369554196;
        if (f0 >= sampleRate * 0.45)
            return Biquad.Identity;

        var k = Math.Tan(Math.PI * f0 / sampleRate);
        var vh = Math.Pow(10.0, db / 20.0);
        var vb = Math.Pow(vh, 0.4996667741545416);
        var a0 = 1.0 + k / q + k * k;

        return new Biquad(
            B0: (vh + vb * k / q + k * k) / a0,
            B1: 2.0 * (k * k - vh) / a0,
            B2: (vh - vb * k / q + k * k) / a0,
            A1: 2.0 * (k * k - 1.0) / a0,
            A2: (1.0 - k / q + k * k) / a0);
    }

    private static Biquad DesignStage2HighPass(int sampleRate)
    {
        if (sampleRate == 48_000)
        {
            // Exact ITU-R BS.1770-4 Table 2 coefficients at 48 kHz.
            return new Biquad(
                B0: 1.0,
                B1: -2.0,
                B2: 1.0,
                A1: -1.99004745483398,
                A2: 0.99007225036621);
        }

        const double f0 = 38.13547087602444;
        const double q = 0.5003270373238773;
        if (f0 >= sampleRate * 0.45)
            return Biquad.Identity;

        var k = Math.Tan(Math.PI * f0 / sampleRate);
        var a0 = 1.0 + k / q + k * k;

        return new Biquad(
            B0: 1.0 / a0,
            B1: -2.0 / a0,
            B2: 1.0 / a0,
            A1: 2.0 * (k * k - 1.0) / a0,
            A2: (1.0 - k / q + k * k) / a0);
    }

    private readonly record struct Biquad(double B0, double B1, double B2, double A1, double A2)
    {
        public static readonly Biquad Identity = new(1.0, 0.0, 0.0, 0.0, 0.0);

        public double Process(double x, ref BiquadState state)
        {
            // Direct Form II transposed for numerical stability.
            var y = B0 * x + state.Z1;
            state.Z1 = B1 * x - A1 * y + state.Z2;
            state.Z2 = B2 * x - A2 * y;
            return y;
        }
    }

    private struct BiquadState
    {
        public double Z1;
        public double Z2;
    }
}
