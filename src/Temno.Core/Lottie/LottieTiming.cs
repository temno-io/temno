using Temno.Core.Editing;
using Temno.Core.Models;

namespace Temno.Core.Lottie;

/// <summary>
/// WP-311 D-2: pure frame-timing and vector output-size math for Lottie clips.
/// Maps source time in seconds (from any timeline frame rate, trim, and speed) onto the Lottie's
/// own frame range so a 30 fps animation lasts its exact natural duration on 24 or 60 fps
/// timelines and holds its last visible frame when extended past the end (Mac parity).
/// </summary>
public static class LottieTiming
{
    /// <summary>Upper bound per axis when rasterizing a scaled Lottie to preserve memory stability.</summary>
    public const int MaxRenderDimension = 4096;

    /// <summary>
    /// Converts source-media seconds to a 0-based Lottie animation frame index (relative to <c>ip</c>)
    /// suitable for <c>tvg_animation_set_frame</c>. Clamps negative times to <c>0</c> and holds
    /// the last visible frame (<c>max(0, (op - ip) - 1)</c>) at and past the animation's end.
    /// </summary>
    public static double SourceSecondsToFrame(double sourceSeconds, double lottieFps, double inPoint, double outPoint)
    {
        if (!double.IsFinite(lottieFps) || lottieFps <= 0) return 0;
        var span = outPoint - inPoint;
        if (!double.IsFinite(span) || span <= 1.0) return 0;
        if (!double.IsFinite(sourceSeconds) || sourceSeconds <= 0) return 0;

        var lastVisibleFrame = Math.Max(0.0, Math.Round(span) - 1.0);
        if (lastVisibleFrame <= 0) return 0;

        var raw = sourceSeconds * lottieFps;
        if (raw >= lastVisibleFrame) return lastVisibleFrame;
        return raw;
    }

    /// <summary>
    /// Computes evenly spaced 0-based frame indices across <paramref name="frameCount"/> (or an
    /// optional [startSeconds, endSeconds] window) for <c>inspect_media</c>, matching Mac
    /// <c>LottieVideoGenerator.sampleFrames</c>.
    /// </summary>
    public static IReadOnlyList<(int FrameIndex, double SourceSeconds)> SampleFrameSchedule(
        double lottieFps,
        double inPoint,
        double outPoint,
        int maxFrames,
        double? startSeconds = null,
        double? endSeconds = null)
    {
        var fps = double.IsFinite(lottieFps) && lottieFps > 0 ? lottieFps : 30.0;
        var frameCount = Math.Max(1, (int)Math.Round(Math.Max(1.0, outPoint - inPoint)));
        var duration = frameCount / fps;

        var winStart = Math.Clamp(startSeconds ?? 0.0, 0.0, duration);
        var winEnd = Math.Clamp(endSeconds ?? duration, winStart, duration);
        var firstIdx = Math.Clamp((int)Math.Floor(winStart * fps), 0, frameCount - 1);
        var lastIdx = endSeconds.HasValue
            ? Math.Clamp((int)Math.Ceiling(winEnd * fps) - 1, firstIdx, frameCount - 1)
            : frameCount - 1;

        var available = Math.Max(1, lastIdx - firstIdx + 1);
        var n = Math.Clamp(maxFrames, 1, available);

        var schedule = new List<(int FrameIndex, double SourceSeconds)>(n);
        var seen = new HashSet<int>();
        for (var i = 0; i < n; i++)
        {
            var frac = n == 1 ? 0.0 : i / (double)(n - 1);
            var idx = firstIdx + (int)Math.Round((lastIdx - firstIdx) * frac, MidpointRounding.AwayFromZero);
            idx = Math.Clamp(idx, 0, frameCount - 1);
            if (seen.Add(idx))
                schedule.Add((idx, idx / fps));
        }

        if (schedule.Count == 0)
            schedule.Add((0, 0.0));

        return schedule;
    }

    /// <summary>
    /// Computes the sharp vector rasterization size for a Lottie layer placed on a canvas of
    /// (<paramref name="outputWidth"/>, <paramref name="outputHeight"/>) with <paramref name="transform"/>.
    /// Uses <see cref="ClipPlacement.FitInBox"/> so a scaled-up (e.g. 200%) lower third renders natively
    /// at its final pixel resolution without bilinear enlargement blur, clamped to <see cref="MaxRenderDimension"/>.
    /// </summary>
    public static (int Width, int Height) RenderSizeForPlacement(
        int naturalWidth,
        int naturalHeight,
        Transform transform,
        int outputWidth,
        int outputHeight,
        int maxDimension = MaxRenderDimension)
    {
        var natW = Math.Max(1, naturalWidth);
        var natH = Math.Max(1, naturalHeight);
        var outW = Math.Max(1, outputWidth);
        var outH = Math.Max(1, outputHeight);
        var cap = Math.Max(1, maxDimension);

        var fitted = ClipPlacement.FitInBox(transform, natW, natH, outW, outH);
        var targetW = Math.Max(1.0, Math.Abs(fitted.Width) * outW);
        var targetH = Math.Max(1.0, Math.Abs(fitted.Height) * outH);

        var longest = Math.Max(targetW, targetH);
        if (longest > cap)
        {
            var scale = cap / longest;
            targetW *= scale;
            targetH *= scale;
        }

        var w = Math.Clamp((int)Math.Round(targetW, MidpointRounding.AwayFromZero), 1, cap);
        var h = Math.Clamp((int)Math.Round(targetH, MidpointRounding.AwayFromZero), 1, cap);
        return (w, h);
    }

    /// <summary>Scales natural dimensions to fit within <paramref name="maxDimension"/> without upscaling.</summary>
    public static (int Width, int Height) FitWithin(int naturalWidth, int naturalHeight, int maxDimension)
    {
        var w = Math.Max(1, naturalWidth);
        var h = Math.Max(1, naturalHeight);
        var cap = Math.Max(1, maxDimension);
        var longest = Math.Max(w, h);
        if (longest <= cap) return (w, h);
        var scale = cap / (double)longest;
        return (Math.Max(1, (int)Math.Round(w * scale)), Math.Max(1, (int)Math.Round(h * scale)));
    }
}
