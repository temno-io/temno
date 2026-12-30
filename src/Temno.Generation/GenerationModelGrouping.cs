namespace Temno.Generation;

/// <summary>A selectable model row in the generation composer picker.</summary>
public sealed record GenerationModelChoice(string Id, string Name, bool RequiresReferences, string MarkKey = "");

/// <summary>A titled (or untitled single-group) section in the generation model picker.</summary>
public sealed record GenerationModelSection(string? Title, IReadOnlyList<GenerationModelChoice> Models);

/// <summary>
/// Pure classification and sectioning rules for generation models so models that can generate
/// without reference media stay separated from models that require source references.
/// </summary>
public static class GenerationModelGrouping
{
    public const string NoReferencesTitle = "No references required";
    public const string RequiresReferencesTitle = "Requires references";

    /// <summary>
    /// True when the operation cannot be quoted or submitted without at least one source/reference input.
    /// Covers both slots with <c>Min &gt; 0</c> and multi-slot alternative operations where at least one
    /// input must be supplied (reference-to-video, dubbing, audio isolation).
    /// </summary>
    public static bool OperationRequiresReferences(HostedMediaOperationProfile operation)
    {
        ArgumentNullException.ThrowIfNull(operation);
        if (operation.Inputs.Any(slot => slot.Min > 0))
            return true;
        return operation.Operation is HostedMediaOperations.ReferenceToVideo
            or HostedMediaOperations.Dubbing
            or HostedMediaOperations.AudioIsolation;
    }

    public static bool RequiresReferences(HostedMediaCatalog catalog, HostedMediaProfile profile)
    {
        ArgumentNullException.ThrowIfNull(catalog);
        ArgumentNullException.ThrowIfNull(profile);
        var operations = profile.Operations
            .Where(o => catalog.IsAvailable(profile, o.Operation))
            .ToList();
        if (operations.Count == 0)
            operations = profile.Operations;
        return operations.Count > 0 && operations.All(OperationRequiresReferences);
    }

    public static bool RequiresReferences(HostedImageCatalog catalog, HostedImageProfile profile)
    {
        ArgumentNullException.ThrowIfNull(catalog);
        ArgumentNullException.ThrowIfNull(profile);
        var operations = profile.Operations
            .Where(o => catalog.IsAvailable(profile, o.Operation))
            .ToList();
        if (operations.Count == 0)
            operations = profile.Operations;
        return operations.Count > 0 && operations.All(o => o.MinInputs > 0);
    }

    public static bool RequiresReferences(CatalogEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        if (entry.Kind == GenerationKind.Upscale)
            return true;
        if (entry.AllowedEndpoints is not { Count: > 0 } endpoints || entry.Inputs is not { Count: > 0 } inputs)
            return false;
        return endpoints.All(op =>
            op is HostedMediaOperations.ReferenceToVideo or HostedMediaOperations.Dubbing or HostedMediaOperations.AudioIsolation
            || (inputs.TryGetValue(op, out var slots) && slots.Any(s => s.Min > 0)));
    }

    /// <summary>
    /// Splits models into "No references required" and "Requires references" sections whenever the
    /// category contains both kinds of models; otherwise returns a single untitled section.
    /// </summary>
    public static IReadOnlyList<GenerationModelSection> Partition(
        IReadOnlyList<GenerationModelChoice> allModels,
        string? search = null)
    {
        ArgumentNullException.ThrowIfNull(allModels);
        var query = search?.Trim() ?? "";
        var filtered = query.Length == 0
            ? allModels
            : allModels.Where(m => m.Name.Contains(query, StringComparison.OrdinalIgnoreCase)).ToList();
        if (filtered.Count == 0)
            return [];

        bool hasReferenceFree = allModels.Any(m => !m.RequiresReferences);
        bool hasReferenceRequired = allModels.Any(m => m.RequiresReferences);
        if (!hasReferenceFree || !hasReferenceRequired)
            return [new GenerationModelSection(null, filtered)];

        var sections = new List<GenerationModelSection>(2);
        var referenceFree = filtered.Where(m => !m.RequiresReferences).ToList();
        if (referenceFree.Count > 0)
            sections.Add(new GenerationModelSection(NoReferencesTitle, referenceFree));
        var referenceRequired = filtered.Where(m => m.RequiresReferences).ToList();
        if (referenceRequired.Count > 0)
            sections.Add(new GenerationModelSection(RequiresReferencesTitle, referenceRequired));
        return sections;
    }

    /// <summary>
    /// Chooses the default model for a hosted media tab when no source media is pre-attached,
    /// preferring an available model that does not require references.
    /// </summary>
    public static string? PreferredDefaultModelId(HostedMediaCatalog catalog, GenerationKind kind)
    {
        ArgumentNullException.ThrowIfNull(catalog);
        var category = kind.ToString().ToLowerInvariant();
        var inCategory = catalog.Models
            .Where(m => string.Equals(m.Category, category, StringComparison.OrdinalIgnoreCase))
            .ToList();
        var available = inCategory
            .Where(m => m.Operations.Any(o => catalog.IsAvailable(m, o.Operation)))
            .ToList();
        return available.FirstOrDefault(m => !RequiresReferences(catalog, m))?.Id
            ?? available.FirstOrDefault()?.Id
            ?? inCategory.FirstOrDefault()?.Id;
    }

    /// <summary>
    /// Resolves which operation a newly selected media model should land on. When no references are
    /// attached and the user switched models (not explicitly picking an operation), prefer an available
    /// operation that does not require references so switching from an image-to-video-only model to a
    /// text-to-video model lands ready to prompt.
    /// </summary>
    public static HostedMediaOperationProfile? PreferredOperation(
        HostedMediaCatalog catalog,
        HostedMediaProfile profile,
        string? currentOperation,
        bool hasAttachedReferences,
        bool preserveOperation = false)
    {
        ArgumentNullException.ThrowIfNull(catalog);
        ArgumentNullException.ThrowIfNull(profile);
        var matching = string.IsNullOrEmpty(currentOperation)
            ? null
            : profile.Operations.FirstOrDefault(o => string.Equals(o.Operation, currentOperation, StringComparison.Ordinal));
        if (preserveOperation && matching is not null)
            return matching;

        var available = profile.Operations
            .Where(o => catalog.IsAvailable(profile, o.Operation))
            .ToList();

        if (!hasAttachedReferences)
        {
            if (matching is not null && catalog.IsAvailable(profile, matching.Operation) && !OperationRequiresReferences(matching))
                return matching;
            if (available.FirstOrDefault(o => !OperationRequiresReferences(o)) is { } referenceFree)
                return referenceFree;
        }

        if (matching is not null && catalog.IsAvailable(profile, matching.Operation))
            return matching;
        return available.FirstOrDefault() ?? matching ?? profile.Operations.FirstOrDefault();
    }

    /// <summary>
    /// Canonical lowercase brand-mark key for a hosted image profile (or <c>""</c> when unmapped).
    /// </summary>
    public static string MarkKeyFor(HostedImageProfile? profile) =>
        profile is null ? "" : MarkKeyFor(profile.Id, profile.Family);

    /// <summary>
    /// Canonical lowercase brand-mark key for a hosted media profile (or <c>""</c> when unmapped).
    /// </summary>
    public static string MarkKeyFor(HostedMediaProfile? profile) =>
        profile is null ? "" : MarkKeyFor(profile.Id, profile.Family);

    /// <summary>
    /// Canonical lowercase brand-mark key for a legacy catalog entry (or <c>""</c> when unmapped).
    /// </summary>
    public static string MarkKeyFor(CatalogEntry? entry) =>
        entry is null ? "" : MarkKeyFor(entry.Id, entry.ImageProfile?.Family);

    /// <summary>
    /// Canonical lowercase creator or model-family brand-mark key for a generation model ID and optional
    /// catalog family, or <c>""</c> for deferred or unknown future models (which fall back to a neutral glyph).
    /// </summary>
    public static string MarkKeyFor(string? modelId, string? family = null)
    {
        var byFamily = MatchMarkFamily(family);
        if (byFamily.Length > 0)
            return byFamily;
        return MatchMarkModelId(modelId);
    }

    private static string MatchMarkFamily(string? family)
    {
        if (string.IsNullOrWhiteSpace(family))
            return "";
        return family.Trim().ToLowerInvariant() switch
        {
            "gpt image" or "openai" => "openai",
            "nano banana" or "veo" or "gemini" or "gemini omni" or "lyria" or "google" => "google",
            "grok" or "grok imagine" => "x-ai",
            "mai image" or "microsoft" => "microsoft",
            "muse image" or "muse video" or "meta" => "meta",
            "krea" => "krea",
            "ideogram" => "ideogram",
            "seedream" or "seedance" or "seed" or "bytedance" or "seedvr" => "bytedance",
            "recraft" => "recraft",
            "flux" => "flux",
            "wan" => "wan",
            "happy horse" => "happyhorse",
            "kling" => "kling",
            "ltx" or "lightricks" => "ltx",
            "veed" => "veed",
            "luma" => "luma",
            "elevenlabs" => "elevenlabs",
            "minimax" => "minimax",
            "sonilo" => "sonilo",
            "mirelo" => "mirelo",
            "topaz" => "topaz",
            "flashvsr" => "flashvsr",
            _ => "",
        };
    }

    private static string MatchMarkModelId(string? modelId)
    {
        if (string.IsNullOrWhiteSpace(modelId))
            return "";
        var lower = modelId.Trim().ToLowerInvariant();
        if (lower.StartsWith("gpt-image-", StringComparison.Ordinal) || lower.StartsWith("openai/", StringComparison.Ordinal))
            return "openai";
        if (lower.StartsWith("nano-banana-", StringComparison.Ordinal)
            || lower.StartsWith("veo-", StringComparison.Ordinal)
            || lower.StartsWith("gemini-", StringComparison.Ordinal)
            || lower.StartsWith("lyria-", StringComparison.Ordinal)
            || lower.StartsWith("google/", StringComparison.Ordinal))
            return "google";
        if (lower.StartsWith("grok-", StringComparison.Ordinal)
            || lower.StartsWith("xai/", StringComparison.Ordinal)
            || lower.StartsWith("x-ai/", StringComparison.Ordinal))
            return "x-ai";
        if (lower.StartsWith("mai-", StringComparison.Ordinal) || lower.StartsWith("microsoft/", StringComparison.Ordinal))
            return "microsoft";
        if (lower.StartsWith("muse-", StringComparison.Ordinal) || lower.StartsWith("meta/", StringComparison.Ordinal))
            return "meta";
        if (lower.StartsWith("krea-", StringComparison.Ordinal) || lower.StartsWith("krea/", StringComparison.Ordinal))
            return "krea";
        if (lower.StartsWith("ideogram-", StringComparison.Ordinal) || lower.StartsWith("ideogram/", StringComparison.Ordinal))
            return "ideogram";
        if (lower.StartsWith("seedream-", StringComparison.Ordinal)
            || lower.StartsWith("seedance-", StringComparison.Ordinal)
            || lower.StartsWith("seed-audio-", StringComparison.Ordinal)
            || lower.StartsWith("bytedance-", StringComparison.Ordinal)
            || lower.StartsWith("seedvr", StringComparison.Ordinal)
            || lower.StartsWith("bytedance/", StringComparison.Ordinal))
            return "bytedance";
        if (lower.StartsWith("recraft-", StringComparison.Ordinal) || lower.StartsWith("recraft/", StringComparison.Ordinal))
            return "recraft";
        if (lower.StartsWith("flux-", StringComparison.Ordinal) || lower.StartsWith("blackforestlabs/", StringComparison.Ordinal))
            return "flux";
        if (lower.StartsWith("wan-", StringComparison.Ordinal) || lower.StartsWith("alibaba/wan", StringComparison.Ordinal))
            return "wan";
        if (lower.StartsWith("happy-horse", StringComparison.Ordinal) || lower.StartsWith("alibaba/happy-horse", StringComparison.Ordinal))
            return "happyhorse";
        if (lower.StartsWith("kling-", StringComparison.Ordinal) || lower.StartsWith("kling/", StringComparison.Ordinal))
            return "kling";
        if (lower.StartsWith("ltx-", StringComparison.Ordinal) || lower.StartsWith("lightricks/", StringComparison.Ordinal))
            return "ltx";
        if (lower.StartsWith("veed-", StringComparison.Ordinal) || lower.StartsWith("veed/", StringComparison.Ordinal))
            return "veed";
        if (lower.StartsWith("luma-", StringComparison.Ordinal) || lower.StartsWith("luma/", StringComparison.Ordinal))
            return "luma";
        if (lower.StartsWith("elevenlabs-", StringComparison.Ordinal) || lower.StartsWith("elevenlabs/", StringComparison.Ordinal))
            return "elevenlabs";
        if (lower.StartsWith("minimax-", StringComparison.Ordinal) || lower.StartsWith("minimax/", StringComparison.Ordinal))
            return "minimax";
        if (lower.StartsWith("sonilo-", StringComparison.Ordinal) || lower.StartsWith("sonilo/", StringComparison.Ordinal))
            return "sonilo";
        if (lower.StartsWith("mirelo-", StringComparison.Ordinal) || lower.StartsWith("mirelo-ai/", StringComparison.Ordinal))
            return "mirelo";
        if (lower.StartsWith("topaz-", StringComparison.Ordinal) || lower.StartsWith("topaz/", StringComparison.Ordinal))
            return "topaz";
        if (lower.StartsWith("flashvsr", StringComparison.Ordinal) || lower.StartsWith("openimaginglab/flashvsr", StringComparison.Ordinal))
            return "flashvsr";
        return "";
    }
}
