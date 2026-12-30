namespace Temno.Core.Agent;

/// <summary>Where a saved Settings choice stands against the Gateway's catalog.</summary>
public enum HostedChoiceState
{
    /// <summary>No choice is saved: new projects start on the default model.</summary>
    Default,
    /// <summary>The Gateway serves the saved model qualified.</summary>
    Available,
    /// <summary>A catalog is loaded and does not serve the saved model, or serves it unqualified.</summary>
    NotAvailable,
    /// <summary>Signed out or no catalog yet: the saved choice is shown by name until one loads.</summary>
    CatalogUnknown,
}

/// <summary>
/// How the hosted chat picker names the Gateway's models and groups them under the company that makes each one.
/// The creator comes from the OpenRouter model ID's author, which is not always the company hosting the endpoint.
/// </summary>
public static class HostedModelNames
{
    // Picker order of creators; an author not listed follows them, alphabetically.
    private static readonly (string Author, string Creator)[] Creators =
    [
        ("anthropic", "Anthropic"),
        ("openai", "OpenAI"),
        ("google", "Google"),
        ("meta", "Meta"),
        ("moonshotai", "MoonshotAI"),
        ("x-ai", "SpaceXAI"),
        ("z-ai", "Z.ai"),
    ];

    // Strongest first inside each creator; a model not listed follows them, by ID.
    private static readonly string[] Order =
    [
        "claude-fable-5.2", "claude-opus-5.6", "claude-opus-5.5", "claude-opus-4.6", "claude-opus-5", "claude-sonnet-5.6", "claude-sonnet-5.5", "claude-sonnet-5", "claude-haiku-5.5",
        "gpt-6.3-astra", "gpt-6.2-astra", "gpt-6.2-sol", "gpt-6.1-sol", "gpt-6.1-terra", "gpt-6-luna",
        "gemini-4-carbon", "gemini-4-neon", "gemini-helium", "gemini-4-hydrogen", "gemini-4-argon", "gemini-3.8-flash",
        "muse-spark-1.3", "muse-ember-1.1", "muse-ember",
        "kimi-k3.1-pro",
        "grok-4.7",
        "glm-5.4",
    ];

    public static string Label(HostedAgentProfile profile) =>
        KnownLabel(profile.Id) ?? (string.IsNullOrWhiteSpace(profile.Model) ? profile.Id : profile.Model);

    /// <summary>
    /// A model ID's picker name when no catalog entry is at hand, as Settings shows a saved choice before the catalog
    /// loads. An ID this build does not name comes back as it is.
    /// </summary>
    public static string LabelFor(string modelId) => KnownLabel(modelId) ?? modelId;

    // Owner, 2026-11-06: every row names its model family, as the other creators' rows do (GPT-6.1 Sol, Gemini Argon, Grok 4.7),
    // so Anthropic's say "Claude" too. The creator's own name is the group heading.
    private static string? KnownLabel(string id) => id switch
    {
        "claude-fable-5.2" => "Claude Fable 5.2",
        "claude-opus-5.6" => "Claude Opus 5.6",
        "claude-opus-5.5" => "Claude Opus 5.5",
        "claude-opus-4.6" => "Claude Opus 4.6",
        "claude-opus-5" => "Claude Opus 5",
        "claude-sonnet-5.6" => "Claude Sonnet 5.6",
        "claude-sonnet-5.5" => "Claude Sonnet 5.5",
        "claude-sonnet-5" => "Claude Sonnet 5",
        "claude-haiku-5.5" => "Claude Haiku 5.5",
        "gpt-6.3-astra" => "GPT-6.3 Astra",
        "gpt-6.2-astra" => "GPT-6.2 Astra",
        "gpt-6.2-sol" => "GPT-6.2 Sol",
        "gpt-6.1-sol" => "GPT-6.1 Sol",
        "gpt-6.1-terra" => "GPT-6.1 Terra",
        "gpt-6-luna" => "GPT-6 Luna",
        "gemini-4-carbon" => "Gemini Carbon",
        "gemini-4-neon" => "Gemini Neon",
        "gemini-helium" => "Gemini Helium",
        "gemini-4-hydrogen" => "Gemini Hydrogen",
        "gemini-4-argon" => "Gemini Argon",
        "gemini-3.8-flash" => "Gemini 3.8 Flash",
        "muse-spark-1.3" => "Muse Spark 1.3",
        "muse-ember-1.1" => "Muse Ember 1.1",
        "muse-ember" => "Muse Ember",
        "kimi-k3.1-pro" => "Kimi K3.1 Pro",
        "grok-4.7" => "Grok 4.7",
        "glm-5.4" => "GLM-5.4",
        _ => null,
    };

    public static string Creator(HostedAgentProfile profile)
    {
        var author = Author(profile);
        foreach (var (key, creator) in Creators)
            if (string.Equals(author, key, StringComparison.Ordinal))
                return creator;
        return author.Length > 0 ? author : "Other";
    }

    /// <summary>
    /// Lowercase OpenRouter author slug for a hosted profile (e.g. <c>anthropic</c>, <c>openai</c>,
    /// <c>google</c>, <c>meta</c>, <c>moonshotai</c>, <c>x-ai</c>, <c>z-ai</c>), or <c>""</c> when unknown.
    /// Keys off the model's author prefix first, then falls back to known profile IDs so saved choices
    /// still resolve before the catalog loads.
    /// </summary>
    public static string AuthorFor(HostedAgentProfile? profile)
    {
        if (profile is null)
            return "";
        var fromModel = AuthorFor(profile.Model);
        return fromModel.Length > 0 ? fromModel : AuthorFor(profile.Id);
    }

    /// <summary>
    /// Lowercase OpenRouter author slug for a full model string (<c>author/model</c>) or bare catalog ID
    /// (including legacy aliases and <c>z-ai</c> models), or <c>""</c> when unknown.
    /// </summary>
    public static string AuthorFor(string? modelId)
    {
        if (string.IsNullOrWhiteSpace(modelId))
            return "";
        var trimmed = modelId.Trim();
        var slash = trimmed.IndexOf('/');
        if (slash > 0)
            return trimmed[..slash].ToLowerInvariant();

        var lower = trimmed.ToLowerInvariant();
        if (lower.StartsWith("claude-", StringComparison.Ordinal)) return "anthropic";
        if (lower.StartsWith("gpt-", StringComparison.Ordinal)) return "openai";
        if (lower.StartsWith("gemini-", StringComparison.Ordinal)) return "google";
        if (lower.StartsWith("muse-", StringComparison.Ordinal)) return "meta";
        if (lower.StartsWith("kimi-", StringComparison.Ordinal) || lower.StartsWith("moonshot-", StringComparison.Ordinal)) return "moonshotai";
        if (lower.StartsWith("grok-", StringComparison.Ordinal)) return "x-ai";
        if (lower.StartsWith("glm-", StringComparison.Ordinal)) return "z-ai";
        return "";
    }

    /// <summary>Creators in picker order, each with its models strongest first.</summary>
    public static IReadOnlyList<(string Creator, IReadOnlyList<HostedAgentProfile> Models)> Grouped(IEnumerable<HostedAgentProfile> models) =>
        models
            .GroupBy(Creator, StringComparer.Ordinal)
            .OrderBy(group => CreatorRank(group.First()))
            .ThenBy(group => group.Key, StringComparer.Ordinal)
            .Select(group => (group.Key, (IReadOnlyList<HostedAgentProfile>)group
                .OrderBy(ModelRank)
                .ThenBy(model => model.Id, StringComparer.Ordinal)
                .ToList()))
            .ToList();

    /// <summary>Every model in the order the picker lists it.</summary>
    public static IEnumerable<HostedAgentProfile> InPickerOrder(IEnumerable<HostedAgentProfile> models) =>
        Grouped(models).SelectMany(group => group.Models);

    // Brand-new downloads start new projects on Gemini Helium, whose first-turn minimum hold fits inside
    // the 250-credit signup grant. Pre-existing installs keep their previous default (Claude Haiku 5.5)
    // via startup cohort pinning, and chats always preserve the model and effort they were saved with.
    public const string DefaultModelId = "gemini-helium";

    /// <summary>Previous default model kept for pre-existing installs and older Gateways without Gemini Helium.</summary>
    public const string PreviousDefaultModelId = "claude-haiku-5.5";

    /// <summary>
    /// A chat with no saved effort starts at High, or at the model's own default when it offers no High.
    /// </summary>
    public static string StartingEffort(HostedAgentProfile profile) =>
        profile.Efforts.FirstOrDefault(e => string.Equals(e, "high", StringComparison.OrdinalIgnoreCase)) ?? profile.DefaultEffort;

    /// <summary>
    /// The model a chat with no saved model starts on: Gemini Helium when the Gateway serves it qualified,
    /// falling back to Claude Haiku 5.5 against an older Gateway, then the first qualified model in picker order.
    /// </summary>
    public static HostedAgentProfile? DefaultFor(IEnumerable<HostedAgentProfile> models)
    {
        var ordered = InPickerOrder(models).ToList();
        return ordered.FirstOrDefault(m => m.Qualified && string.Equals(m.Id, DefaultModelId, StringComparison.Ordinal))
            ?? ordered.FirstOrDefault(m => m.Qualified && string.Equals(m.Id, PreviousDefaultModelId, StringComparison.Ordinal))
            ?? ordered.FirstOrDefault(m => m.Qualified)
            ?? ordered.FirstOrDefault();
    }

    /// <summary>
    /// The effort a chat shows and sends. Its saved effort when the model offers it. Otherwise, for a chat that names no
    /// model (a new project's first chat, <paramref name="chatNamesModel"/> false), the Settings effort when the model
    /// offers it, else <see cref="StartingEffort"/>. A chat that names its model never takes the Settings effort: it
    /// keeps what was last used.
    /// </summary>
    public static string EffortFor(HostedAgentProfile profile, string? savedEffort, bool chatNamesModel, string? choiceEffort)
    {
        if (savedEffort is { Length: > 0 } && profile.Efforts.Contains(savedEffort, StringComparer.OrdinalIgnoreCase))
            return savedEffort;
        if (!chatNamesModel && !string.IsNullOrWhiteSpace(choiceEffort)
            && profile.Efforts.FirstOrDefault(e => string.Equals(e, choiceEffort.Trim(), StringComparison.OrdinalIgnoreCase)) is { } chosen)
            return chosen;
        return StartingEffort(profile);
    }

    /// <summary>A model's row in Settings' picker when it is the default one: "Gemini Helium (default)".</summary>
    public static string WithDefaultMark(string label) => label + " (default)";

    /// <summary>
    /// The profile a chat runs on. A chat's saved model wins (found by ID, by the Gateway's model string, or
    /// through the retired replacement aliases) and is never replaced by the Settings choice, even when
    /// the catalog no longer lists it: that returns null, as before. A chat with no saved model takes
    /// <see cref="ForChoice"/>.
    /// </summary>
    public static HostedAgentProfile? Pick(IEnumerable<HostedAgentProfile> models, string? savedModelId, string? choiceId)
    {
        var list = models as IReadOnlyCollection<HostedAgentProfile> ?? models.ToList();
        if (savedModelId is not { Length: > 0 } id)
            return ForChoice(list, choiceId);
        return list.FirstOrDefault(m => string.Equals(m.Id, id, StringComparison.Ordinal))
            ?? list.FirstOrDefault(m => string.Equals(m.Model, id, StringComparison.Ordinal))
            ?? (id switch
            {
                "claude-opus-5" or "anthropic/claude-opus-5" => list.FirstOrDefault(m => m.Id == "claude-opus-5.5"),
                "claude-sonnet-5" or "anthropic/claude-sonnet-5" => list.FirstOrDefault(m => m.Id == "claude-sonnet-5.5"),
                "gpt-6.1-sol" or "openai/gpt-6.1-sol" => list.FirstOrDefault(m => m.Id == "gpt-6.2-sol"),
                "muse-ember" or "meta/muse-ember" => list.FirstOrDefault(m => m.Id == "muse-ember-1.1"),
                _ => null,
            });
    }

    /// <summary>
    /// The model a chat with no saved model starts on, a new project's first chat. The Settings choice when the
    /// Gateway serves it qualified (including 1:1 upgraded aliases such as <c>muse-ember</c> → <c>muse-ember-1.1</c>);
    /// otherwise <see cref="DefaultFor"/>, so an empty, unqualified or no longer served choice never leaves a chat
    /// without a model.
    /// </summary>
    public static HostedAgentProfile? ForChoice(IEnumerable<HostedAgentProfile> models, string? choiceId)
    {
        var list = models as IReadOnlyCollection<HostedAgentProfile> ?? models.ToList();
        if (FindQualifiedChoice(list, choiceId) is { } chosen)
            return chosen;
        return DefaultFor(list);
    }

    /// <summary>What Settings can say about a saved choice: <c>null</c> or an empty list is a catalog that has not loaded.</summary>
    public static HostedChoiceState ChoiceState(IEnumerable<HostedAgentProfile>? models, string? choiceId)
    {
        if (string.IsNullOrWhiteSpace(choiceId)) return HostedChoiceState.Default;
        var list = models?.ToList();
        if (list is null || list.Count == 0) return HostedChoiceState.CatalogUnknown;
        return FindQualifiedChoice(list, choiceId) is not null
            ? HostedChoiceState.Available
            : HostedChoiceState.NotAvailable;
    }

    /// <summary>Canonicalizes 1:1 upgraded model choice aliases (e.g. <c>muse-ember</c> → <c>muse-ember-1.1</c>).</summary>
    public static string ResolveChoiceId(string? choiceId)
    {
        var trimmed = choiceId?.Trim() ?? "";
        return trimmed is "muse-ember" or "meta/muse-ember" ? "muse-ember-1.1" : trimmed;
    }

    /// <summary>
    /// Returns <paramref name="effortChoice"/> only when <paramref name="modelChoice"/> is empty or resolves to
    /// <paramref name="profile"/> (including 1:1 upgraded aliases), so an effort picked for a different model is
    /// never carried over on fallback.
    /// </summary>
    public static string EffortChoiceFor(HostedAgentProfile profile, string? modelChoice, string? effortChoice)
    {
        var resolved = ResolveChoiceId(modelChoice);
        return resolved.Length == 0 || string.Equals(profile.Id, resolved, StringComparison.Ordinal)
            ? (effortChoice ?? "")
            : "";
    }

    private static HostedAgentProfile? FindQualifiedChoice(IReadOnlyCollection<HostedAgentProfile> list, string? choiceId)
    {
        var trimmed = choiceId?.Trim();
        if (string.IsNullOrEmpty(trimmed))
            return null;
        var resolved = ResolveChoiceId(trimmed);
        return list.FirstOrDefault(m => m.Qualified && string.Equals(m.Id, trimmed, StringComparison.Ordinal))
            ?? (!string.Equals(resolved, trimmed, StringComparison.Ordinal)
                ? list.FirstOrDefault(m => m.Qualified && string.Equals(m.Id, resolved, StringComparison.Ordinal))
                : null);
    }

    private static string Author(HostedAgentProfile profile)
    {
        var slash = profile.Model.IndexOf('/');
        return slash > 0 ? profile.Model[..slash] : "";
    }

    private static int CreatorRank(HostedAgentProfile profile)
    {
        var author = Author(profile);
        var index = Array.FindIndex(Creators, c => string.Equals(c.Author, author, StringComparison.Ordinal));
        return index < 0 ? Creators.Length : index;
    }

    private static int ModelRank(HostedAgentProfile profile)
    {
        var index = Array.IndexOf(Order, profile.Id);
        return index < 0 ? Order.Length : index;
    }
}
