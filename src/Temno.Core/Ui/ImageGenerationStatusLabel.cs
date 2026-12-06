namespace Temno.Core.Ui;

public static class ImageGenerationStatusLabel
{
    /// <param name="blocked">
    /// WP-399: a linked file this project may not use until the user allows it.
    /// </param>
    /// <param name="offline">
    /// WP-459: true when the file is provably missing on disk (distinct from pending/failed generation).
    /// </param>
    /// <param name="hasGenerationContext">
    /// WP-473: true when the manifest entry has a <c>GenerationInput</c> or <c>ImportInput</c>,
    /// covering BYOK/demo generations whose <c>GenerationInput.Operation</c> is null alongside hosted jobs.
    /// </param>
    public static string Format(
        string kind,
        bool linked,
        string? operation,
        string? status,
        bool blocked = false,
        bool offline = false,
        bool hasGenerationContext = false)
    {
        var ordinary = blocked
            ? $"{kind} · linked · not allowed"
            : offline
                ? (linked ? $"{kind} · linked · offline" : $"{kind} · offline")
                : linked ? $"{kind} · linked" : kind;
        // Ordinary non-generation media (both operation and generation/import context absent) stays ordinary.
        if (!hasGenerationContext && string.IsNullOrWhiteSpace(operation))
            return ordinary;

        if (MediaGenerationPresentation.PhaseLabel(status) is { } phaseLabel)
            return phaseLabel;
        if (MediaGenerationPresentation.FormatFailedLabel(status) is { } failedLabel)
            return failedLabel;
        return ordinary;
    }
}
