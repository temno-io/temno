namespace Temno.Mcp;

/// <summary>
/// WP-460: what an external MCP client (Claude Code, Codex, Grok Build, Muse Code…) may do in this editor. The in-app
/// chat has its own gate (<see cref="Temno.Core.Agent.AgentToolGate"/>) and is not governed by this setting.
/// </summary>
public enum McpExternalAccess
{
    /// <summary>
    /// The default. Edits run; an export, a file outside the project, a download or a paid generation runs only after
    /// the user allows that exact call in Temno, the same consent the in-app chat asks for.
    /// </summary>
    Ask,

    /// <summary>Every tool runs without asking. For local automation the user trusts.</summary>
    Trusted,

    /// <summary>Only tools that change nothing run, and only those are listed.</summary>
    ReadOnly,
}

public static class McpExternalAccessPolicy
{
    /// <summary>The persisted value of each mode in <c>mcp-preferences.json</c>.</summary>
    public static string ToWire(McpExternalAccess mode) => mode switch
    {
        McpExternalAccess.Trusted => "trusted",
        McpExternalAccess.ReadOnly => "readOnly",
        _ => "ask",
    };

    /// <summary>Unknown or missing values read as <see cref="McpExternalAccess.Ask"/>, the safe default.</summary>
    public static McpExternalAccess FromWire(string? value) => value?.Trim() switch
    {
        { } v when v.Equals("trusted", StringComparison.OrdinalIgnoreCase) => McpExternalAccess.Trusted,
        { } v when v.Equals("readOnly", StringComparison.OrdinalIgnoreCase) => McpExternalAccess.ReadOnly,
        _ => McpExternalAccess.Ask,
    };

    /// <summary>The label Settings → MCP shows for each mode.</summary>
    public static string Label(McpExternalAccess mode) => mode switch
    {
        McpExternalAccess.Trusted => "Trusted local automation",
        McpExternalAccess.ReadOnly => "Read-only inspection",
        _ => "Ask in Temno before spend, exports and outside files",
    };

    /// <summary>One sentence on what each mode lets a connected agent do.</summary>
    public static string Explanation(McpExternalAccess mode) => mode switch
    {
        McpExternalAccess.Trusted =>
            "Connected agents run every tool without asking, including exports, imports from outside the project and paid generations.",
        McpExternalAccess.ReadOnly =>
            "Connected agents can read the project, its media and its timeline, but cannot change, export, import or generate anything.",
        _ =>
            "Connected agents edit freely. Exports, files outside the project, downloads and paid generations wait for you to allow them here.",
    };

    /// <summary>
    /// Tools that change nothing: not the project, not the editor's open project or timeline, not files, the export
    /// queue or anything off this machine. Quotes are left out because a quote uploads the media it prices.
    /// </summary>
    public static readonly IReadOnlySet<string> ReadOnlyTools = new HashSet<string>(StringComparer.Ordinal)
    {
        "get_projects", "get_timeline", "inspect_timeline",
        "get_media", "inspect_media", "search_media",
        "list_markers", "list_transitions",
        "get_transcript", "inspect_color", "inspect_audio", "detect_beats",
        "list_models", "validate_timeline",
        "list_text_styles", "list_export_presets", "list_project_templates",
        "read_skill", "get_multicam",
        // WP-461: read-only credit balance & discovery catalogs.
        "get_credit_balance", "list_effects", "list_fonts",
    };

    public static bool IsReadOnlyTool(string? name) => name is not null && ReadOnlyTools.Contains(name);
}
