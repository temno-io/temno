using Temno.Core.Models;

namespace Temno.Core.Export;

/// <summary>
/// Half-open timeline frame span <c>[StartFrame, EndFrame)</c> for range export, smart render, and preflight (WP-282).
/// </summary>
public readonly record struct ExportRange(int StartFrame, int EndFrame)
{
    public int FrameCount => EndFrame - StartFrame;

    public bool Overlaps(int startFrame, int endFrame)
        => startFrame < EndFrame && endFrame > StartFrame;

    public bool IsFullTimeline(Timeline timeline)
    {
        ArgumentNullException.ThrowIfNull(timeline);
        return StartFrame == 0 && EndFrame == timeline.TotalFrames;
    }

    public static ExportRange FullTimeline(Timeline timeline)
    {
        ArgumentNullException.ThrowIfNull(timeline);
        if (timeline.TotalFrames <= 0)
            throw new InvalidOperationException("Timeline has no content to export.");
        return new ExportRange(0, timeline.TotalFrames);
    }

    /// <summary>
    /// Resolves <c>[InFrame ?? 0, min(OutFrame ?? TotalFrames, TotalFrames))</c> when at least one mark is set.
    /// </summary>
    public static bool TryFromMarks(Timeline timeline, out ExportRange range, out string? error)
    {
        ArgumentNullException.ThrowIfNull(timeline);
        range = default;
        error = null;

        if (!timeline.HasMarks)
        {
            error = "No In or Out mark is set on this timeline.";
            return false;
        }

        if (timeline.TotalFrames <= 0)
        {
            error = "Timeline has no content to export.";
            return false;
        }

        var start = Math.Max(0, timeline.InFrame ?? 0);
        var rawEnd = timeline.OutFrame ?? timeline.TotalFrames;
        var end = Math.Min(rawEnd, timeline.TotalFrames);
        if (end <= start)
        {
            error = "Marked In/Out range has no content on the timeline.";
            return false;
        }

        range = new ExportRange(start, end);
        return true;
    }

    /// <summary>
    /// Validates an explicit frame span against <paramref name="timeline"/>. Omitted bounds default to
    /// <c>0</c> and <c>timeline.TotalFrames</c>.
    /// </summary>
    public static ExportRange Validate(Timeline timeline, int? startFrame, int? endFrame)
    {
        ArgumentNullException.ThrowIfNull(timeline);
        if (timeline.TotalFrames <= 0)
            throw new InvalidOperationException("Timeline has no content to export.");

        var start = startFrame ?? 0;
        var end = endFrame ?? timeline.TotalFrames;
        if (start < 0)
            throw new ArgumentOutOfRangeException(nameof(startFrame), "Start frame cannot be negative.");
        if (end <= start)
            throw new ArgumentOutOfRangeException(nameof(endFrame), $"End frame ({end}) must be greater than start frame ({start}).");
        if (end > timeline.TotalFrames)
            throw new ArgumentOutOfRangeException(nameof(endFrame), $"End frame ({end}) exceeds timeline length ({timeline.TotalFrames} frames).");

        return new ExportRange(start, end);
    }

    public static ExportRange ResolveOrFull(Timeline timeline, ExportRange? range)
    {
        ArgumentNullException.ThrowIfNull(timeline);
        return range is { } explicitRange
            ? Validate(timeline, explicitRange.StartFrame, explicitRange.EndFrame)
            : FullTimeline(timeline);
    }
}
