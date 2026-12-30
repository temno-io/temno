namespace Temno.Core.Ui;

/// <summary>
/// The run of waveform bars one clip's geometry holds. Bars sit on a grid that starts at the clip's own
/// left edge, so a scroll slides the same geometry instead of resampling it. WinUI-free so
/// <c>Temno.Core.Tests</c> can reach it.
/// </summary>
/// <param name="First">Index of the first bar, counted from the clip's left edge.</param>
/// <param name="Count">How many bars the geometry holds.</param>
/// <param name="Pitch">Distance between bars in DIP: the clip's width over a whole number of bars.</param>
public readonly record struct WaveformBars(int First, int Count, double Pitch)
{
    /// <summary>Bars on each side of the visible ones, so a scroll does not redraw on every step.</summary>
    public const int ScrollMargin = 256;

    /// <summary>Upper bound on one geometry, past any timeline a display can show.</summary>
    public const int MaxCount = 4096;

    /// <summary>The run's left and right edge, measured from the clip's left edge.</summary>
    public double Start => First * Pitch;

    public double End => (First + Count) * Pitch;

    /// <summary>
    /// The bars that cover <paramref name="visibleStart"/>..<paramref name="visibleEnd"/> (from the clip's
    /// left edge) plus <paramref name="margin"/> bars on each side, kept inside the clip.
    /// </summary>
    public static WaveformBars Covering(
        double clipWidth, double visibleStart, double visibleEnd, double barPitch, int margin = ScrollMargin)
    {
        if (!double.IsFinite(clipWidth) || clipWidth <= 0 || !double.IsFinite(barPitch) || barPitch <= 0)
            return default;
        var total = (int)Math.Min(int.MaxValue / 2, Math.Max(2, Math.Ceiling(clipWidth / barPitch)));
        var pitch = clipWidth / total;
        var first = Math.Clamp((int)Math.Floor(Math.Clamp(visibleStart, 0, clipWidth) / pitch) - margin, 0, total - 1);
        var last = Math.Clamp((int)Math.Ceiling(Math.Clamp(visibleEnd, 0, clipWidth) / pitch) + margin, first + 1, total);
        return new WaveformBars(first, Math.Min(last - first, MaxCount), pitch);
    }

    /// <summary>True when this run already holds every bar of the visible part of the clip.</summary>
    public bool Covers(double clipWidth, double visibleStart, double visibleEnd)
    {
        const double slack = 0.001;
        return Count > 0
            && Start <= Math.Clamp(visibleStart, 0, clipWidth) + slack
            && End >= Math.Clamp(visibleEnd, 0, clipWidth) - slack;
    }

    /// <summary>Where the run's origin lands: the left edge of the physical pixel its first bar starts in.</summary>
    public double Origin(double rasterScale) => Math.Floor(Start * rasterScale) / rasterScale;

    /// <summary>
    /// Traces every bar as one closed outline: along the top halves left to right, back along the bottom halves.
    /// Between bars the two passes share the centre line, so nothing is filled there. Each bar is centred on a
    /// physical pixel. X is measured from <see cref="Origin"/>, Y from the top of the clip. The outline starts and
    /// closes on the centre line; silent bars are skipped. Returns false when every bar is silent.
    /// </summary>
    public bool TraceOutline(
        ReadOnlySpan<float> peaks, double height, double halfHeight, double barWidth, double rasterScale, List<(double X, double Y)> into)
    {
        ArgumentNullException.ThrowIfNull(into);
        into.Clear();
        var middle = height / 2;
        var origin = Origin(rasterScale);
        var count = Math.Min(Count, peaks.Length);
        for (var i = 0; i < count; i++)
        {
            if (peaks[i] * halfHeight is not (> 0 and var reach)) continue;
            var (left, right) = Edges(i, origin, barWidth, rasterScale);
            into.Add((left, middle));
            into.Add((left, middle - reach));
            into.Add((right, middle - reach));
            into.Add((right, middle));
        }
        if (into.Count == 0) return false;
        for (var i = count - 1; i >= 0; i--)
        {
            if (peaks[i] * halfHeight is not (> 0 and var reach)) continue;
            var (left, right) = Edges(i, origin, barWidth, rasterScale);
            into.Add((right, middle));
            into.Add((right, middle + reach));
            into.Add((left, middle + reach));
            into.Add((left, middle));
        }
        return true;
    }

    private (double Left, double Right) Edges(int i, double origin, double barWidth, double rasterScale)
    {
        var centre = (Math.Floor((First + i + 0.5) * Pitch * rasterScale) + 0.5) / rasterScale - origin;
        return (centre - barWidth / 2, centre + barWidth / 2);
    }
}
