using Temno.Core.Models;

namespace Temno.Generation;

/// <summary>
/// The part of a source file a trimmed clip shows, in the source's own seconds. Mac <c>TrimmedSource</c>: with a
/// <c>sourceClipId</c>, only this range is sent to a video or upscale model, not the whole file.
/// </summary>
public sealed record TrimmedSource(double StartSeconds, double DurationSeconds)
{
    public double EndSeconds => StartSeconds + DurationSeconds;

    /// <summary>
    /// The range <paramref name="clip"/> shows of its source, or null when it shows all of it and the file can be
    /// sent as it is. A clip's trim is counted in timeline frames of source, and its speed stretches what it shows.
    /// </summary>
    /// <param name="sourceDurationSeconds">
    /// The source's length when known. A split leaves <see cref="Clip.TrimEndFrame"/> as it was, so the length is
    /// the test for a trimmed tail; without it the stored trims decide, as on the Mac.
    /// </param>
    public static TrimmedSource? ForClip(Clip clip, FrameRate rate, double? sourceDurationSeconds)
    {
        ArgumentNullException.ThrowIfNull(clip);
        var start = Math.Max(0, rate.SecondsForFrames(clip.TrimStartFrame));
        var duration = rate.SecondsForFrames(clip.DurationFrames * Math.Max(clip.Speed, 0.0001));
        if (!(duration > 0) || !double.IsFinite(duration))
            return null;

        var halfFrame = rate.SecondsForFrames(0.5);
        if (sourceDurationSeconds is { } length && length > 0 && double.IsFinite(length))
        {
            duration = Math.Min(duration, Math.Max(0, length - start));
            if (!(duration > 0))
                return null;
            if (start <= halfFrame && start + duration >= length - halfFrame)
                return null;
        }
        else if (clip.TrimStartFrame <= 0 && clip.TrimEndFrame <= 0)
        {
            return null;
        }
        return new TrimmedSource(start, duration);
    }
}
