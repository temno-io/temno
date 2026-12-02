using System.Globalization;

namespace Temno.Core.Models;

/// <summary>Exact project clock. Frame positions are integral and source time is in seconds.</summary>
public readonly record struct FrameRate
{
    public int Numerator { get; }
    public int Denominator { get; }

    public FrameRate(int numerator, int denominator = 1)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(numerator);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(denominator);
        var gcd = numerator;
        var remainder = denominator;
        while (remainder != 0)
            (gcd, remainder) = (remainder, gcd % remainder);
        Numerator = numerator / gcd;
        Denominator = denominator / gcd;
    }

    public static implicit operator FrameRate(int wholeRate) => new(wholeRate);
    public double FramesPerSecond => (double)Numerator / Denominator;
    public int Nominal => (int)Math.Round(FramesPerSecond, MidpointRounding.AwayFromZero);
    public bool SupportsDropFrame => Denominator == 1001 && Numerator is 30000 or 60000;
    public string Expression => Denominator == 1 ? Numerator.ToString(CultureInfo.InvariantCulture)
        : FormattableString.Invariant($"{Numerator}/{Denominator}");
    public string Label => FramesPerSecond.ToString("0.###", CultureInfo.InvariantCulture);
    public double SecondsForFrames(double frames) => frames * Denominator / Numerator;
    public double FramesForSeconds(double seconds) => seconds * Numerator / Denominator;

    internal static long TimecodeLabelFrame(int frame, int nominal, bool dropFrame)
    {
        long label = Math.Max(0, frame);
        if (!dropFrame || nominal <= 0 || nominal % 30 != 0) return label;
        int skipped = nominal / 15;
        int shortMinute = nominal * 60 - skipped;
        int tenMinutes = nominal * 600 - 9 * skipped;
        long remainder = label % tenMinutes;
        return label + 9L * skipped * (label / tenMinutes)
            + skipped * (Math.Max(0, remainder - skipped) / shortMinute);
    }

    public int ConvertFramesFloor(int frames, FrameRate target)
        => checked((int)((long)frames * Denominator * target.Numerator / ((long)Numerator * target.Denominator)));

    public long SampleOffset(int frame, int sampleRate)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(sampleRate);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(Numerator);
        var scaled = (Int128)frame * sampleRate * Denominator;
        var offset = (Int128.Abs(scaled) + Numerator / 2) / Numerator;
        return checked((long)(scaled < 0 ? -offset : offset));
    }

    public static IReadOnlyList<FrameRate> ProjectPresets { get; } =
        [new(24000, 1001), new(24), new(25), new(30000, 1001), new(30), new(50), new(60000, 1001), new(60)];

    public static bool TryFromProjectFps(double fps, out FrameRate rate)
    {
        rate = default;
        if (!double.IsFinite(fps) || fps is < 1 or > 120) return false;
        if (fps == Math.Truncate(fps)) return TryProjectRate((int)fps, 1, out rate);
        foreach (var preset in ProjectPresets)
        {
            if (preset.Denominator != 1 && (fps == preset.FramesPerSecond || fps == Math.Round(preset.FramesPerSecond, 3)))
            {
                rate = preset;
                return true;
            }
        }
        return false;
    }

    public static FrameRate FromStored(int nominal, int? numerator, int? denominator)
        => numerator is int n && denominator is int d && TryProjectRate(n, d, out var rate) && rate.Nominal == nominal
            ? rate : new FrameRate(Math.Max(1, nominal));

    public static bool TryProjectRate(int numerator, int denominator, out FrameRate rate)
    {
        rate = default;
        if (numerator <= 0 || denominator <= 0) return false;
        var candidate = new FrameRate(numerator, denominator);
        if (!(candidate.Denominator == 1 && candidate.Numerator is >= 1 and <= 120)
            && !(candidate.Denominator == 1001 && candidate.Numerator is 24000 or 30000 or 60000))
            return false;
        rate = candidate;
        return true;
    }
}
