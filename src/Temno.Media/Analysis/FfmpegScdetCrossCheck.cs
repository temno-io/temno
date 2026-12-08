using System.Diagnostics;
using System.Globalization;
using System.Text.RegularExpressions;

namespace Temno.Media.Analysis;

/// <summary>One scene change reported by FFmpeg's <c>scdet</c> filter.</summary>
public sealed record ScdetCut(double TimeSeconds, double Score);

/// <summary>One matched pair between a detector cut and an FFmpeg <c>scdet</c> reference cut.</summary>
public sealed record ScdetMatchedCut(
    double DetectedSeconds,
    double ReferenceSeconds,
    double DeltaSeconds,
    double DetectedScore,
    double ReferenceScore);

/// <summary>Precision/recall cross-check summary against FFmpeg <c>scdet</c>.</summary>
public sealed record ScdetComparisonReport(
    int ReferenceCount,
    int DetectedCount,
    int MatchedCount,
    double Precision,
    double Recall,
    double F1,
    IReadOnlyList<ScdetMatchedCut> Matches,
    IReadOnlyList<double> MissedReferenceTimes,
    IReadOnlyList<double> ExtraDetectedTimes);

/// <summary>
/// Cross-check utility running FFmpeg's built-in <c>scdet</c> scene-change filter via
/// <see cref="FFmpegResolver"/> and comparing its timestamps against <see cref="ShotCutDetector"/>.
/// </summary>
public static partial class FfmpegScdetCrossCheck
{
    [GeneratedRegex(@"lavfi\.scd\.score:\s*(?<score>[0-9]+(?:\.[0-9]+)?)\s*,\s*lavfi\.scd\.time:\s*(?<time>[0-9]+(?:\.[0-9]+)?)", RegexOptions.CultureInvariant)]
    private static partial Regex ScdetLineRegex();

    public static async Task<IReadOnlyList<ScdetCut>> DetectAsync(
        string mediaPath,
        double scdetThreshold = 10.0,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(mediaPath))
            throw new ArgumentException("Media path cannot be null or empty.", nameof(mediaPath));
        if (!File.Exists(mediaPath))
            throw new FileNotFoundException("Media file not found.", mediaPath);
        if (!double.IsFinite(scdetThreshold) || scdetThreshold < 0.0 || scdetThreshold > 100.0)
            throw new ArgumentOutOfRangeException(nameof(scdetThreshold), "scdet threshold must be within [0, 100].");

        cancellationToken.ThrowIfCancellationRequested();

        var ffmpegPath = FFmpegResolver.GetFFmpegPath();
        var startInfo = new ProcessStartInfo(ffmpegPath)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = false,
            RedirectStandardError = true,
        };

        var args = startInfo.ArgumentList;
        args.Add("-hide_banner");
        args.Add("-nostats");
        args.Add("-i");
        args.Add(mediaPath);
        args.Add("-an");
        args.Add("-vf");
        args.Add(string.Create(CultureInfo.InvariantCulture, $"scdet=t={scdetThreshold:0.###}"));
        args.Add("-f");
        args.Add("null");
        args.Add("-");

        using var process = Process.Start(startInfo)
            ?? throw new InvalidOperationException($"Failed to start ffmpeg process: '{ffmpegPath}'");
        using var registration = ProcessCancellation.KillOnCancellation(process, cancellationToken);

        var stderrTask = process.StandardError.ReadToEndAsync(cancellationToken);
        await process.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
        var stderr = await stderrTask.ConfigureAwait(false);

        if (process.ExitCode != 0)
            throw new InvalidOperationException($"FFmpeg scdet exited with code {process.ExitCode}. {stderr.Trim()}");

        return ParseOutput(stderr);
    }

    public static IReadOnlyList<ScdetCut> ParseOutput(string ffmpegStderr)
    {
        if (string.IsNullOrEmpty(ffmpegStderr))
            return [];

        var cuts = new List<ScdetCut>();
        foreach (Match match in ScdetLineRegex().Matches(ffmpegStderr))
        {
            if (double.TryParse(match.Groups["score"].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var score)
                && double.TryParse(match.Groups["time"].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var time))
            {
                cuts.Add(new ScdetCut(time, score));
            }
        }

        cuts.Sort((a, b) => a.TimeSeconds.CompareTo(b.TimeSeconds));
        return cuts;
    }

    /// <summary>
    /// Computes greedy closest-pair precision, recall, and F1 between detected shot cuts and
    /// FFmpeg <c>scdet</c> reference timestamps within <paramref name="toleranceSeconds"/>.
    /// </summary>
    public static ScdetComparisonReport Compare(
        IReadOnlyList<DetectedMoment> detected,
        IReadOnlyList<ScdetCut> reference,
        double toleranceSeconds = 0.5,
        bool hardCutsOnly = true)
    {
        ArgumentNullException.ThrowIfNull(detected);
        ArgumentNullException.ThrowIfNull(reference);
        if (!double.IsFinite(toleranceSeconds) || toleranceSeconds < 0.0)
            throw new ArgumentOutOfRangeException(nameof(toleranceSeconds), "Tolerance must be non-negative.");

        var filteredDetected = hardCutsOnly
            ? detected.Where(m => string.Equals(m.SubKind, MomentSubKinds.HardCut, StringComparison.OrdinalIgnoreCase)).ToList()
            : detected.ToList();

        var pairs = new List<(int DetIdx, int RefIdx, double Delta)>();
        for (var d = 0; d < filteredDetected.Count; d++)
        {
            for (var r = 0; r < reference.Count; r++)
            {
                var delta = Math.Abs(filteredDetected[d].PeakSeconds - reference[r].TimeSeconds);
                if (delta <= toleranceSeconds)
                    pairs.Add((d, r, delta));
            }
        }

        pairs.Sort((a, b) => a.Delta.CompareTo(b.Delta));

        var usedDet = new bool[filteredDetected.Count];
        var usedRef = new bool[reference.Count];
        var matches = new List<ScdetMatchedCut>();

        foreach (var (d, r, delta) in pairs)
        {
            if (usedDet[d] || usedRef[r])
                continue;
            usedDet[d] = true;
            usedRef[r] = true;
            matches.Add(new ScdetMatchedCut(
                filteredDetected[d].PeakSeconds,
                reference[r].TimeSeconds,
                delta,
                filteredDetected[d].Score,
                reference[r].Score));
        }

        matches.Sort((a, b) => a.ReferenceSeconds.CompareTo(b.ReferenceSeconds));

        var missed = new List<double>();
        for (var r = 0; r < reference.Count; r++)
        {
            if (!usedRef[r])
                missed.Add(reference[r].TimeSeconds);
        }

        var extra = new List<double>();
        for (var d = 0; d < filteredDetected.Count; d++)
        {
            if (!usedDet[d])
                extra.Add(filteredDetected[d].PeakSeconds);
        }

        var matchedCount = matches.Count;
        var precision = filteredDetected.Count == 0
            ? (reference.Count == 0 ? 1.0 : 0.0)
            : (double)matchedCount / filteredDetected.Count;
        var recall = reference.Count == 0
            ? 1.0
            : (double)matchedCount / reference.Count;
        var f1 = (precision + recall) > 0.0
            ? 2.0 * precision * recall / (precision + recall)
            : 0.0;

        return new ScdetComparisonReport(
            reference.Count,
            filteredDetected.Count,
            matchedCount,
            precision,
            recall,
            f1,
            matches,
            missed,
            extra);
    }
}
