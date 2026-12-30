using Temno.Core.Models;
using Temno.Core.Ui;

namespace Temno.Media.Audio;

/// <summary>
/// Source-time-correct waveform sampling for the timeline. The old renderer stretched
/// the whole-file envelope across the clipped viewport rectangle; every column here maps its
/// visible timeline interval back to source seconds through the canonical clip timing math
/// (timeline frames, source seconds, trim + speed — the same convention as
/// <see cref="TimelineAudioDecoder"/> and <see cref="Clip.TimelineFrameFromSourceSeconds"/>)
/// and aggregates envelope peaks over that interval.
/// </summary>
public static class WaveformSampler
{
    /// <summary>
    /// Source seconds for a (possibly fractional) timeline frame on <paramref name="clip"/>.
    /// Inverse of <see cref="Clip.TimelineFrameFromSourceSeconds"/>: the decoder consumes
    /// <c>DurationFrames * Speed</c> source frames starting at <c>TrimStartFrame</c>.
    /// Returns NaN when the mapping is undefined (bad fps/speed/duration).
    /// </summary>
    public static double SourceSecondsForTimelineFrame(Clip clip, double timelineFrame, double fps)
    {
        ArgumentNullException.ThrowIfNull(clip);
        if (fps <= 0) return double.NaN;
        if (clip.DurationFrames <= 0) return double.NaN;
        if (!double.IsFinite(clip.Speed) || clip.Speed <= 0) return double.NaN;
        if (!double.IsFinite(timelineFrame)) return double.NaN;

        return SourceSeconds(clip, timelineFrame - clip.StartFrame, fps);
    }

    private static double SourceSeconds(Clip clip, double clipFrame, double fps)
        => (Math.Max(0, clip.TrimStartFrame) + clipFrame * clip.Speed) / fps;

    /// <summary>
    /// One peak per bar of <paramref name="bars"/>. Each bar is measured from the clip's own left edge, so its peak
    /// does not depend on where the clip sits or on which other bars the run holds.
    /// </summary>
    public static float[] SampleBars(Clip clip, double fps, WaveformEnvelope envelope, double pixelsPerFrame, WaveformBars bars)
        => Sample(clip, fps, envelope.PeakForRange, pixelsPerFrame, bars.Count, i => (bars.First + i) * bars.Pitch);

    /// <summary>Sample the same bar grid as a full envelope. NaN is a pending bar, never measured silence.</summary>
    public static float[] SampleTiledBars(
        Clip clip, double fps, Func<long, WaveformEnvelope?> getTile, double pixelsPerFrame, WaveformBars bars)
        => Sample(clip, fps, (start, end) => PeakOverTiles(start, end, getTile),
            pixelsPerFrame, bars.Count, i => (bars.First + i) * bars.Pitch);

    /// <summary>Locate a loading note in the visible part of the retained geometry only.</summary>
    public static WaveformBars LargestPendingRun(float[]? partialPeaks, WaveformBars retained, WaveformBars visible)
    {
        if (partialPeaks is null) return default;
        var longest = default(WaveformBars);
        var pending = 0;
        for (var i = visible.First; i < visible.First + visible.Count; i++)
        {
            var index = i - retained.First;
            pending = (uint)index >= partialPeaks.Length || float.IsNaN(partialPeaks[index]) ? pending + 1 : 0;
            if (pending > longest.Count) longest = new WaveformBars(i - pending + 1, pending, visible.Pitch);
        }
        return longest;
    }

    private static float PeakOverTiles(double start, double end, Func<long, WaveformEnvelope?> getTile)
    {
        // Round on the global grid before subtracting the tile origin. Subtracting seconds
        // first can move an edge by a bucket when a bar ends exactly on a distant transient.
        var first = (long)Math.Floor(start * WaveformEnvelope.DefaultPeaksPerSecond);
        var limit = (long)Math.Ceiling(end * WaveformEnvelope.DefaultPeaksPerSecond);
        var peak = 0f;
        while (first < limit)
        {
            var index = first / WaveformTileCache.PeaksPerTile;
            if (getTile(index) is not { } tile) return float.NaN;
            var offset = (int)(first % WaveformTileCache.PeaksPerTile);
            var count = (int)Math.Min(limit - first, WaveformTileCache.PeaksPerTile - offset);
            peak = Math.Max(peak, tile.PeakForBuckets(offset, offset + count));
            first += count;
        }
        return peak;
    }

    /// <summary>
    /// One aggregated peak per visible column. Content X maps to timeline frames via
    /// <paramref name="pixelsPerFrame"/> (header width 0, matching the timeline control's
    /// geometry); each column's frame interval becomes a source-seconds interval whose
    /// envelope max is the column peak. Time outside the clip or envelope reads as silence.
    /// Returns all zeros when the mapping is undefined.
    /// </summary>
    public static float[] SampleVisibleColumns(
        Clip clip,
        double fps,
        WaveformEnvelope envelope,
        double pixelsPerFrame,
        double visibleStartContentX,
        double visibleEndContentX,
        int columnCount)
    {
        ArgumentNullException.ThrowIfNull(clip);
        if (columnCount <= 0) return [];
        if (!double.IsFinite(visibleStartContentX) || !double.IsFinite(visibleEndContentX)
            || visibleEndContentX <= visibleStartContentX)
        {
            return new float[columnCount];
        }

        var start = visibleStartContentX - clip.StartFrame * pixelsPerFrame;
        var columnWidth = (visibleEndContentX - visibleStartContentX) / columnCount;
        return Sample(clip, fps, envelope.PeakForRange, pixelsPerFrame, columnCount, i => start + i * columnWidth);
    }

    /// <summary>Peaks for columns whose left edges, from the clip's left edge, come from <paramref name="edgeX"/>.</summary>
    private static float[] Sample(
        Clip clip, double fps, Func<double, double, float> peak, double pixelsPerFrame, int columnCount, Func<int, double> edgeX)
    {
        ArgumentNullException.ThrowIfNull(clip);
        if (columnCount <= 0) return [];
        var peaks = new float[columnCount];
        if (fps <= 0 || pixelsPerFrame <= 0 || !double.IsFinite(pixelsPerFrame)) return peaks;
        if (clip.DurationFrames <= 0) return peaks;
        if (!double.IsFinite(clip.Speed) || clip.Speed <= 0) return peaks;

        for (var i = 0; i < columnCount; i++)
        {
            // Clamp the column to the clip body so neighbouring audio cannot bleed in.
            var frameStart = Math.Max(edgeX(i) / pixelsPerFrame, 0);
            var frameEnd = Math.Min(edgeX(i + 1) / pixelsPerFrame, clip.DurationFrames);
            if (frameEnd <= frameStart) continue;
            peaks[i] = peak(SourceSeconds(clip, frameStart, fps), SourceSeconds(clip, frameEnd, fps));
        }

        return peaks;
    }

    public static WaveformTileSpan? VisibleTiles(Clip clip, double fps, double pixelsPerFrame, WaveformBars bars)
    {
        if (fps <= 0 || pixelsPerFrame <= 0 || clip.Speed <= 0 || bars.Count <= 0) return null;
        var start = Math.Max(0, bars.Start / pixelsPerFrame);
        var end = Math.Min(clip.DurationFrames, bars.End / pixelsPerFrame);
        var first = Math.Floor(SourceSeconds(clip, start, fps) * WaveformEnvelope.DefaultPeaksPerSecond);
        var limit = Math.Ceiling(SourceSeconds(clip, end, fps) * WaveformEnvelope.DefaultPeaksPerSecond);
        if (!(limit > first && first >= 0 && limit < long.MaxValue)) return null;
        return new WaveformTileSpan((long)first / WaveformTileCache.PeaksPerTile,
            ((long)limit - 1) / WaveformTileCache.PeaksPerTile,
            clip.StartFrame + start, clip.StartFrame + end,
            clip.StartFrame - Math.Max(0, clip.TrimStartFrame) / clip.Speed,
            WaveformExtractor.EnvelopeChunkSeconds * fps / clip.Speed);
    }
}

/// <summary>Source tile numbers (inclusive), ordered for decoding by the frames that use them.</summary>
public readonly record struct WaveformTileSpan(
    long First, long Last, double StartFrame, double EndFrame, double SourceZeroFrame, double TileFrames)
{
    public long Nearest(int frame) => Math.Clamp((long)Math.Floor((frame - SourceZeroFrame) / TileFrames), First, Last);

    public double Distance(long index, int frame)
    {
        var start = Math.Max(StartFrame, SourceZeroFrame + index * TileFrames);
        var end = Math.Min(EndFrame, SourceZeroFrame + (index + 1) * TileFrames);
        return Math.Max(0, Math.Max(start - frame, frame - end));
    }
}
