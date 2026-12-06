using Temno.Core.Generation;
using Temno.Core.Models;

namespace Temno.Core.Ui;

public enum MediaGenerationState
{
    None,
    Generating,
    Failed,
}

/// <summary>
/// Single source of truth for media generation and queued-import UI state across Media Library,
/// Inspector, Preview, and Timeline (WP-473, DESIGN.md §8).
/// </summary>
public static class MediaGenerationPresentation
{
    /// <summary>Duration over which asymptotic progress eases from 0 toward <see cref="ProgressTarget"/>.</summary>
    public const double ProgressDurationSeconds = 45.0;

    /// <summary>Maximum asymptotic progress reached before the asset actually lands (90%).</summary>
    public const double ProgressTarget = 0.9;

    public static bool IsActiveStatus(string? generationStatus)
    {
        if (string.IsNullOrWhiteSpace(generationStatus))
            return false;

        return generationStatus is "preparing"
            or "generating"
            or "pending"
            or "rendering"
            or "recovering"
            or "downloading"
            or HostedJobPhases.CantCancelStatus;
    }

    public static bool IsFailedStatus(string? generationStatus)
    {
        if (string.IsNullOrWhiteSpace(generationStatus))
            return false;

        return generationStatus.StartsWith("failed:", StringComparison.Ordinal)
            || string.Equals(generationStatus, HostedJobPhases.SuspendedMessage, StringComparison.Ordinal);
    }

    /// <summary>
    /// True when the backing file is not expected on disk yet because the entry is actively
    /// generating/importing or failed before any output file was written.
    /// Shared by <see cref="MediaLibraryQuery"/> and <see cref="InspectorProjectSummary"/>.
    /// </summary>
    public static bool IsFileNotExpectedYet(string? generationStatus)
        => IsActiveStatus(generationStatus) || IsFailedStatus(generationStatus);

    public static bool HasGenerationOrImportContext(MediaManifestEntry? entry)
        => entry is not null && (entry.GenerationInput is not null || entry.ImportInput is not null);

    public static MediaGenerationState ClassifyStatus(string? generationStatus, bool hasGenerationContext = true)
    {
        if (!hasGenerationContext)
            return MediaGenerationState.None;
        if (IsActiveStatus(generationStatus))
            return MediaGenerationState.Generating;
        if (IsFailedStatus(generationStatus))
            return MediaGenerationState.Failed;
        return MediaGenerationState.None;
    }

    public static MediaGenerationState Classify(MediaManifestEntry? entry)
        => entry is null
            ? MediaGenerationState.None
            : ClassifyStatus(entry.GenerationStatus, HasGenerationOrImportContext(entry));

    public static bool IsGenerating(MediaManifestEntry? entry)
        => Classify(entry) == MediaGenerationState.Generating;

    public static bool IsFailed(MediaManifestEntry? entry)
        => Classify(entry) == MediaGenerationState.Failed;

    /// <summary>User-facing phase copy for an active generation or queued import, or null when inactive.</summary>
    public static string? PhaseLabel(string? generationStatus)
        => generationStatus switch
        {
            "preparing" => "Preparing…",
            "generating" or "pending" => "Generating…",
            "rendering" or HostedJobPhases.CantCancelStatus => "Rendering…",
            "downloading" or "recovering" => "Downloading…",
            _ => null,
        };

    /// <summary>Plain-language failure reason extracted from a failed status, or null when not failed.</summary>
    public static string? FailureReason(string? generationStatus)
    {
        if (string.IsNullOrWhiteSpace(generationStatus))
            return null;
        if (generationStatus.StartsWith("failed:", StringComparison.Ordinal))
        {
            var reason = generationStatus[7..].Trim();
            return reason.Length > 0 ? reason : "Generation failed";
        }
        if (string.Equals(generationStatus, HostedJobPhases.SuspendedMessage, StringComparison.Ordinal))
            return HostedJobPhases.SuspendedMessage;
        return null;
    }

    /// <summary>Short single-line failed status label (e.g. "Failed: Insufficient credits."), or null when not failed.</summary>
    public static string? FormatFailedLabel(string? generationStatus)
    {
        if (!IsFailedStatus(generationStatus))
            return null;
        if (generationStatus!.StartsWith("failed:", StringComparison.Ordinal))
        {
            var reason = generationStatus[7..].Trim();
            return reason.Length > 0 ? "Failed: " + reason : "Failed";
        }
        return "Failed: " + generationStatus.Trim();
    }

    /// <summary>
    /// Deterministic asymptotic progress in [0, <see cref="ProgressTarget"/>] anchored to
    /// <paramref name="startedAt"/> so repeated workspace and timeline rebuilds stay monotonic.
    /// Returns <see cref="ProgressTarget"/> immediately when <paramref name="reduceMotion"/> is true.
    /// </summary>
    public static double ComputeAsymptoticProgress(
        DateTimeOffset? startedAt,
        DateTimeOffset now,
        bool reduceMotion = false)
    {
        if (reduceMotion)
            return ProgressTarget;
        if (startedAt is null)
            return 0.0;

        var elapsedSeconds = (now - startedAt.Value).TotalSeconds;
        if (double.IsNaN(elapsedSeconds) || elapsedSeconds <= 0)
            return 0.0;
        if (elapsedSeconds >= ProgressDurationSeconds)
            return ProgressTarget;

        var u = elapsedSeconds / ProgressDurationSeconds;
        var inv = 1.0 - u;
        return ProgressTarget * (1.0 - inv * inv * inv);
    }

    /// <summary>
    /// Remaining ease-out animation duration toward <see cref="ProgressTarget"/> from <paramref name="now"/>.
    /// </summary>
    public static TimeSpan ComputeRemainingProgressDuration(
        DateTimeOffset? startedAt,
        DateTimeOffset now,
        bool reduceMotion = false)
    {
        if (reduceMotion)
            return TimeSpan.Zero;
        if (startedAt is null)
            return TimeSpan.FromSeconds(ProgressDurationSeconds);

        var elapsedSeconds = (now - startedAt.Value).TotalSeconds;
        if (double.IsNaN(elapsedSeconds) || elapsedSeconds <= 0)
            return TimeSpan.FromSeconds(ProgressDurationSeconds);
        if (elapsedSeconds >= ProgressDurationSeconds)
            return TimeSpan.Zero;

        return TimeSpan.FromSeconds(ProgressDurationSeconds - elapsedSeconds);
    }

    public static DateTimeOffset? AnchorTimestamp(MediaManifestEntry? entry)
        => entry?.GenerationInput?.CreatedAt ?? entry?.ImportInput?.CreatedAt;

    /// <summary>
    /// Candidate reference-image asset IDs in priority order (ImageUrlAssetIds, ReferenceImageAssetIds,
    /// SourceAssetIds), deduplicated for blurred generating backdrops.
    /// </summary>
    public static IReadOnlyList<string> ReferenceImageAssetIds(MediaManifestEntry? entry)
    {
        var input = entry?.GenerationInput;
        if (input is null)
            return [];

        List<string>? ids = null;
        HashSet<string>? seen = null;
        void Append(List<string>? source)
        {
            if (source is not { Count: > 0 }) return;
            foreach (var raw in source)
            {
                if (string.IsNullOrWhiteSpace(raw)) continue;
                seen ??= new HashSet<string>(StringComparer.Ordinal);
                if (seen.Add(raw))
                {
                    ids ??= [];
                    ids.Add(raw);
                }
            }
        }

        Append(input.ImageUrlAssetIds);
        Append(input.ReferenceImageAssetIds);
        Append(input.SourceAssetIds);
        return ids is null ? [] : ids;
    }
}
