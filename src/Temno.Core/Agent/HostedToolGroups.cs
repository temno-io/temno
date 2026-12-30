using System.Text.Json;
using System.Text.Json.Nodes;

namespace Temno.Core.Agent;

/// <summary>
/// Hosted chat sends the core group's schemas with every model call and the other groups only once the model
/// loads them with <see cref="Loader"/>, so a short question no longer pays a hold for every schema. This map is the
/// source of <c>src/Temno.Gateway/Agent/approved-tools.json</c>'s <c>group</c> fields (HostedToolSchemaParityTests
/// exports it); the Gateway decides what each call carries, and publishes the groups in its catalog. A tool added to
/// the registry fails that test until it is placed here.
/// </summary>
public static class HostedToolGroups
{
    public const string Loader = "load_tools";
    public const string CoreGroup = "core";
    public const string LoaderGroup = "loader";

    /// <summary>Group, what it is for (shown to the model), and its tools in the order they are listed.</summary>
    public static readonly IReadOnlyList<(string Group, string Purpose, string[] Tools)> Map =
    [
        (CoreGroup, "reading the project and basic clip edits",
            ["get_timeline", "get_media", "search_media", "inspect_timeline", "inspect_media", "validate_timeline",
             "add_clips", "insert_clips", "trim_clips", "split_clips", "move_clips", "remove_clips", "ripple_delete_ranges",
             "set_clip_properties", "undo", "redo", "read_skill", "get_credit_balance", "send_feedback"]),
        ("text", "titles, captions, transcripts and text styles",
            ["add_texts", "update_text", "apply_style", "list_fonts", "list_text_styles", "save_text_style",
             "remove_text_style", "add_captions", "get_transcript", "remove_words"]),
        ("audio", "audio analysis, cleanup, ducking, beats, sync and linked audio",
            ["inspect_audio", "denoise_audio", "duck_audio", "detect_beats", "detect_audio_moments", "remove_silence", "sync_clips",
             "split_av_trim", "restore_linked_audio", "link_clips", "unlink_clips"]),
        ("look", "color, effects, masks, keyframes and copying clip attributes",
            ["add_adjustment_layer", "apply_color", "inspect_color", "apply_effect", "apply_mask", "list_effects", "copy_clip_attributes", "set_keyframes"]),
        ("transitions", "transitions between clips",
            ["add_transition", "update_transition", "remove_transition", "list_transitions"]),
        ("framing", "multi-video layouts, reframing and multicam",
            ["apply_layout", "suggest_crop", "get_multicam", "manage_multicam", "change_cam"]),
        ("markers", "markers, moment detection and the timeline's In and Out marks",
            ["add_marker", "list_markers", "update_marker", "remove_marker", "set_timeline_marks",
             "detect_shot_cuts", "find_similar_frames"]),
        ("timeline", "timelines, tracks, project settings and project templates",
            ["create_timeline", "set_active_timeline", "manage_tracks", "set_project_settings", "list_project_templates",
             "save_project_template", "remove_project_template"]),
        ("media", "importing, organizing and relinking library media",
            ["import_media", "organize_media", "relink_media"]),
        ("generation", "AI image, video and audio generation, quotes and upscaling",
            ["list_models", "quote_image", "quote_media", "generate_image", "edit_image", "generate_video", "generate_audio",
             "generate_google", "upscale_media", "cancel_generation", "resume_generation"]),
        ("export", "exports, export presets and export jobs",
            ["export_project", "export_frame", "list_export_presets", "save_export_preset", "remove_export_preset",
             "manage_exports"]),
        // Never offered in-app (AgentToolGate.ProjectTools); grouped so the export is complete.
        ("projects", "opening, creating and closing projects",
            ["get_projects", "open_project", "new_project", "close_project", "manage_project"]),
    ];

    private static readonly Dictionary<string, string> ByTool = Map
        .SelectMany(g => g.Tools.Select(t => (Tool: t, g.Group)))
        .ToDictionary(x => x.Tool, x => x.Group, StringComparer.Ordinal);

    /// <summary>The group a tool belongs to, or null when the map does not place it.</summary>
    public static string? GroupOf(string tool) => ByTool.GetValueOrDefault(tool);

    /// <summary>
    /// The loader's schema in the Gateway's function form. Its description names every on-demand group's tools among
    /// <paramref name="exported"/>, so the model can find a tool by name before its schema is attached.
    /// </summary>
    public static JsonObject LoaderFunction(IReadOnlyCollection<string> exported)
    {
        // Hosted chat runs in the app, which never offers project switching, so the loader never names those tools.
        var present = new HashSet<string>(exported.Where(t => !AgentToolGate.ProjectTools.Contains(t)), StringComparer.Ordinal);
        var groups = Map.Where(g => g.Group != CoreGroup)
            .Select(g => (g.Group, g.Purpose, Tools: g.Tools.Where(present.Contains).ToArray()))
            .Where(g => g.Tools.Length > 0).ToArray();
        var lines = string.Join("\n", groups.Select(g => $"- {g.Group} ({g.Purpose}): {string.Join(", ", g.Tools)}"));
        return new JsonObject
        {
            ["name"] = Loader,
            ["description"] = "Attach the full schemas of one or more tool groups. Only the core group's tools are attached "
                + "at first; before you call any tool below, load its group, and call the tool from your next step. A loaded "
                + "group stays attached for the rest of the chat. Loading changes nothing in the project. Groups:\n" + lines,
            ["parameters"] = new JsonObject
            {
                ["type"] = "object",
                ["properties"] = new JsonObject
                {
                    ["groups"] = new JsonObject
                    {
                        ["type"] = "array",
                        ["description"] = "The groups to attach.",
                        ["items"] = new JsonObject
                        {
                            ["type"] = "string",
                            ["enum"] = new JsonArray(groups.Select(g => (JsonNode)JsonValue.Create(g.Group)!).ToArray()),
                        },
                    },
                },
                ["required"] = new JsonArray("groups"),
            },
        };
    }

    /// <summary>
    /// The tools a hosted call attaches, mirroring the Gateway: with no groups, or a turn that does not offer the loader,
    /// every offered tool; otherwise the core group, the loader, each group a loader call in the history named, and the
    /// group of every other tool the history called. Only offered tools are counted.
    /// </summary>
    public static IReadOnlyCollection<string> Attached(HostedToolGroupSet? groups, IReadOnlyCollection<string> offered,
        IEnumerable<AgentMessage> history)
    {
        if (groups is null || string.IsNullOrEmpty(groups.Loader) || !offered.Contains(groups.Loader))
            return offered;
        var active = new HashSet<string>(groups.Core ?? [], StringComparer.Ordinal) { groups.Loader };
        var byTool = (groups.Groups ?? []).SelectMany(g => (g.Value ?? []).Select(t => (Tool: t, Group: g.Key)))
            .GroupBy(x => x.Tool, StringComparer.Ordinal).ToDictionary(x => x.Key, x => x.First().Group, StringComparer.Ordinal);
        void Load(string group)
        {
            if (groups.Groups?.TryGetValue(group, out var tools) == true)
                active.UnionWith(tools ?? []);
        }
        // Only what reaches the Gateway as history counts: HostedHistory.ToQuoteMessages drops system and Temno-written
        // messages, and tool calls without an id.
        foreach (var block in history.Where(m => m.Role != AgentMessageRole.system && m.Origin is null).SelectMany(m => m.Blocks)
                     .Where(b => b.Kind == AgentContentBlock.KindToolUse && !string.IsNullOrWhiteSpace(b.Id)))
        {
            if (block.Name == groups.Loader)
                foreach (var group in RequestedGroups(block.Input)) Load(group);
            else if (block.Name is { } name && byTool.TryGetValue(name, out var group))
                Load(group);
        }
        return offered.Where(active.Contains).ToArray();
    }

    /// <summary>
    /// The <c>groups</c> a loader call asked for; malformed arguments ask for none. Chat files are untrusted, and a repeated
    /// key throws ArgumentException only when the object is read, so that is caught too.
    /// </summary>
    public static IReadOnlyList<string> RequestedGroups(string? arguments)
    {
        try
        {
            return JsonNode.Parse(string.IsNullOrWhiteSpace(arguments) ? "{}" : arguments) is JsonObject call && call["groups"] is JsonArray list
                ? list.OfType<JsonValue>().Select(v => v.TryGetValue<string>(out var s) ? s : null).OfType<string>().ToArray()
                : [];
        }
        catch (Exception ex) when (ex is JsonException or ArgumentException or InvalidOperationException)
        {
            return [];
        }
    }

    /// <summary>
    /// What Temno answers a loader call with, from the turn's frozen groups alone, so a resubmission is identical. An
    /// unknown group is named, with the groups there are.
    /// </summary>
    public static AgentToolExecutionResult Answer(HostedToolGroupSet groups, string? arguments)
    {
        var requested = RequestedGroups(arguments).Distinct(StringComparer.Ordinal).ToArray();
        var known = requested.Where(g => groups.Groups?.ContainsKey(g) == true).ToArray();
        var unknown = requested.Except(known, StringComparer.Ordinal).ToArray();
        var lines = known.Select(g => $"Loaded {g}: {string.Join(", ", groups.Groups![g] ?? [])}.").ToList();
        if (known.Length > 0)
            lines.Add("Their schemas are attached from your next step.");
        if (unknown.Length > 0 || requested.Length == 0)
            lines.Add((requested.Length == 0 ? "No group was named." : $"Unknown group{(unknown.Length == 1 ? "" : "s")}: {string.Join(", ", unknown)}.")
                + $" Groups: {string.Join(", ", (groups.Groups ?? []).Keys.Order(StringComparer.Ordinal))}.");
        var text = string.Join("\n", lines);
        return known.Length > 0 ? AgentToolExecutionResult.Ok(text) : AgentToolExecutionResult.Error(text);
    }
}

/// <summary>The catalog's <c>toolGroups</c>: the loader's name, the core tools, and each on-demand group's tools.</summary>
public sealed class HostedToolGroupSet
{
    public string Loader { get; set; } = "";
    public string[] Core { get; set; } = [];
    public Dictionary<string, string[]> Groups { get; set; } = new(StringComparer.Ordinal);

    /// <summary>The same groups limited to <paramref name="offered"/>, as a turn freezes them.</summary>
    public HostedToolGroupSet For(IReadOnlyCollection<string> offered)
    {
        var set = new HashSet<string>(offered, StringComparer.Ordinal);
        return new HostedToolGroupSet
        {
            Loader = Loader,
            Core = [.. (Core ?? []).Where(set.Contains)],
            Groups = (Groups ?? []).Select(g => (g.Key, Tools: (g.Value ?? []).Where(set.Contains).ToArray()))
                .Where(g => g.Tools.Length > 0).ToDictionary(g => g.Key, g => g.Tools, StringComparer.Ordinal),
        };
    }
}
