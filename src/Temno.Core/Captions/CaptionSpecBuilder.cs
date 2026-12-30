using Temno.Core.Models;

namespace Temno.Core.Captions;

/// <summary>
/// Frame-domain timing policy shared by caption generation and subtitle import: settle which of two
/// neighbouring captions owns a contested frame, then close short gaps so captions do not flicker
/// off between phrases.
///
/// Mac: MediaPanel/CaptionsTab/CaptionSpecBuilder.swift adjustedCaptionTiming + CaptionGapSettings,
/// ported from the last GPL source (tag last-gpl-source):
///   * maximum gap default 0.5 s, accepted range 0…2 s, counted in whole frames rounded down;
///   * a gap at or under the maximum is closed by extending the earlier caption;
///   * the final caption is held for the maximum gap, or to the given end frame if that comes sooner;
///   * captions that start on the same frame keep their order: the earlier one keeps a single
///     frame and the later one starts on the next;
///   * an overlap of exactly one frame goes to whichever caption was originally shorter;
///   * a wider overlap ends the earlier caption at the later one's start;
///   * word timings follow their caption: shifted with a moved start, clipped to a new length.
/// </summary>
public static class CaptionSpecBuilder
{
    /// <summary>Mac CaptionGapSettings default.</summary>
    public const double DefaultMaximumGapSeconds = 0.5;

    /// <summary>Mac CaptionGapSettings accepted range upper bound.</summary>
    public const double MaximumGapSecondsLimit = 2.0;

    /// <summary>Subtitle import places cues exactly as authored (Mac forces gap = 0).</summary>
    public const double SubtitleImportGapSeconds = 0.0;

    public static bool IsValidGapSeconds(double seconds)
        => double.IsFinite(seconds) && seconds >= 0 && seconds <= MaximumGapSecondsLimit;

    public static double ClampGapSeconds(double seconds)
        => !double.IsFinite(seconds) ? DefaultMaximumGapSeconds : Math.Clamp(seconds, 0, MaximumGapSecondsLimit);

    /// <summary>
    /// Applies overlap ownership then gap closing to <paramref name="clips"/> in place. The list is
    /// sorted by start frame first. No caption is dropped.
    /// </summary>
    /// <param name="timelineEndFrame">
    /// Exclusive frame the last caption's hold may not pass. The Mac passes the timeline's total
    /// frames; caption generation here passes the end of the last clip that produced captions. Null
    /// leaves the final caption at its transcribed length.
    /// </param>
    public static void Apply(
        List<Clip> clips,
        double fps,
        double maximumGapSeconds = DefaultMaximumGapSeconds,
        int? timelineEndFrame = null)
    {
        ArgumentNullException.ThrowIfNull(clips);
        if (fps <= 0) throw new ArgumentOutOfRangeException(nameof(fps), "fps must be positive");
        if (clips.Count == 0) return;

        // OrderBy is stable; List.Sort is not. Captions that share a start frame must keep their
        // authored order, which the same-frame rule below then preserves on the timeline.
        var ordered = clips.OrderBy(c => c.StartFrame).ToList();
        clips.Clear();
        clips.AddRange(ordered);

        // The Mac builds every caption at least one frame long. A caller's shorter one is given that frame here,
        // and its word timings are held inside it, so no rule below has to allow for an empty caption.
        foreach (var clip in clips)
        {
            if (clip.DurationFrames < 1)
                Resize(clip, 1);
        }

        // The lengths the captions were transcribed with, so "the shorter original" is not skewed
        // by an earlier trim in the same pass.
        var original = clips.Select(c => c.DurationFrames).ToArray();
        var maxGapFrames = GapFrames(ClampGapSeconds(maximumGapSeconds), fps);

        // Resolve each collision before extending that pair across an eligible gap.
        for (var next = 1; next < clips.Count; next++)
        {
            var previous = next - 1;
            ResolveOverlap(clips[previous], original[previous], clips[next], original[next]);

            var gap = clips[next].StartFrame - clips[previous].EndFrame;
            var duration = clips[next].StartFrame - clips[previous].StartFrame;
            if (maxGapFrames > 0 && gap > 0 && gap <= maxGapFrames && duration > 0)
                Resize(clips[previous], duration);
        }

        if (maxGapFrames > 0 && timelineEndFrame is { } end)
        {
            var last = clips[^1];
            var hold = Math.Min(maxGapFrames, Math.Max(0, end - last.EndFrame));
            if (hold > 0)
                Resize(last, last.DurationFrames + hold);
        }

        FlattenToOverwrite(clips);
    }

    /// <summary>Mac CaptionGapSettings.maximumGapFrames: whole frames, rounded down (0.5 s at 30 fps = 15).</summary>
    public static int GapFrames(double seconds, double fps)
        => seconds > 0 && fps > 0 ? (int)Math.Floor(seconds * fps) : 0;

    /// <summary>Mac resolveOverlap.</summary>
    private static void ResolveOverlap(Clip previous, int previousOriginal, Clip next, int nextOriginal)
    {
        var previousEnd = previous.EndFrame;
        if (next.StartFrame >= previousEnd) return;

        if (next.StartFrame <= previous.StartFrame)
        {
            // Preserve transcript order when starts quantize to the same frame.
            Resize(previous, 1);
            ShiftStartPreservingEnd(next, previous.EndFrame);
            return;
        }

        if (previousEnd - next.StartFrame == 1 && previousOriginal < nextOriginal)
        {
            // The shorter caption owns a one-frame rounding collision.
            ShiftStartPreservingEnd(next, previousEnd);
            return;
        }

        // Wider overlaps end at the next caption's authoritative start.
        Resize(previous, next.StartFrame - previous.StartFrame);
    }

    private static void ShiftStartPreservingEnd(Clip clip, int startFrame)
    {
        var wordOffsetFrames = Math.Max(0, startFrame - clip.StartFrame);
        var originalEnd = clip.EndFrame;
        clip.StartFrame = startFrame;
        Resize(clip, originalEnd > startFrame ? originalEnd - startFrame : 1, wordOffsetFrames);
    }

    /// <summary>Mac resized: word timings are clip-relative, so they shift and clip with the caption.</summary>
    private static void Resize(Clip clip, int durationFrames, int wordOffsetFrames = 0)
    {
        clip.DurationFrames = durationFrames;
        if (clip.WordTimings is not { } words) return;

        var kept = new List<WordTiming>(words.Count);
        foreach (var word in words)
        {
            var start = Math.Min(Math.Max(0, word.StartFrame - wordOffsetFrames), durationFrames);
            var end = Math.Min(Math.Max(start, word.EndFrame - wordOffsetFrames), durationFrames);
            if (end > start)
                kept.Add(new WordTiming { Text = word.Text, StartFrame = start, EndFrame = end });
        }
        clip.WordTimings = kept.Count == 0 ? null : kept;
    }

    /// <summary>
    /// The pass above leaves neighbours end to start. This keeps the single-track invariant if a
    /// caller hands in something it cannot settle: a later caption wins any frame still contested.
    /// </summary>
    private static void FlattenToOverwrite(List<Clip> clips)
    {
        for (var i = clips.Count - 2; i >= 0; i--)
        {
            var prev = clips[i];
            var next = clips[i + 1];
            if (prev.EndFrame <= next.StartFrame) continue;

            if (next.StartFrame <= prev.StartFrame)
            {
                clips.RemoveAt(i);
                continue;
            }
            Resize(prev, next.StartFrame - prev.StartFrame);
        }
    }
}
