using System.Collections.Generic;
using System.Globalization;
using System.Text.Json.Nodes;
using Temno.Core.Editing;

namespace Temno.Mcp;

public static class McpToolRegistry
{
    private static readonly List<McpTool> _tools = [];

    public static IReadOnlyList<McpTool> Tools => _tools;

    // Every tool that spends says so where an MCP client reads it, since a client may keep only the start of
    // the server instructions.
    private const string SpendsMoney =
        "It costs the user real money with a real provider (Temno credits when hosted, their own provider's bill on their key), so call it only after the user says yes to your proposal.";

    static McpToolRegistry()
    {
        InitializeTools();
    }

    private static McpToolAnnotations Annotate(
        string title,
        bool readOnly = false,
        bool destructive = false,
        bool idempotent = false,
        bool openWorld = false) => new()
    {
        Title = title,
        ReadOnlyHint = readOnly,
        DestructiveHint = destructive,
        IdempotentHint = idempotent,
        OpenWorldHint = openWorld,
    };

    private static void Register(string name, McpToolAnnotations annotations, string description, JsonObject inputSchema)
    {
        _tools.Add(new McpTool
        {
            Name = name,
            Title = annotations.Title,
            Description = description,
            InputSchema = inputSchema,
            Annotations = annotations,
        });
    }

    private static JsonObject Obj(params (string Key, JsonNode? Value)[] properties)
    {
        var obj = new JsonObject();
        foreach (var p in properties)
        {
            obj[p.Key] = p.Value;
        }
        return obj;
    }

    private static JsonArray Arr(params string[] items)
    {
        var arr = new JsonArray();
        foreach (var item in items)
        {
            arr.Add(item);
        }
        return arr;
    }

    private static JsonObject Prop(string type, string description)
    {
        return Obj(
            ("type", (JsonNode)type),
            ("description", (JsonNode)description)
        );
    }

    private static JsonObject Prop(string type, string description, string[] enums)
    {
        var enumArr = new JsonArray();
        foreach (var e in enums) enumArr.Add(e);
        return Obj(
            ("type", (JsonNode)type),
            ("description", (JsonNode)description),
            ("enum", enumArr)
        );
    }

    private static JsonObject ObjectSchema(JsonObject? properties = null, string[]? required = null)
    {
        var schema = new JsonObject { ["type"] = "object" };
        if (properties != null)
        {
            schema["properties"] = properties;
        }
        if (required != null && required.Length > 0)
        {
            schema["required"] = Arr(required);
        }
        return schema;
    }

    private static JsonObject ExportAudioSchema() => Merge(
        Obj(("description", (JsonNode)"Optional audio export overrides (codec, bitrate, sample rate, channels, limiter, loudness normalization).")),
        ObjectSchema(Obj(
            ("codec", Prop("string", "Audio codec. PCM requires MOV.", ["aac", "pcm_s24le"])),
            ("bitrateKbps", Prop("integer", "AAC bitrate: 128, 192, 256 (default), or 320 kbps (stereo only).")),
            ("sampleRate", Prop("integer", "Output sample rate: 44100 or 48000 Hz (default).")),
            ("channels", Prop("integer", "Output channels: 1 (mono) or 2 (stereo, default).")),
            ("limiter", Prop("boolean", "Limit true peak to -1 dBTP. Default true.")),
            ("targetLufs", Prop("number", "Integrated loudness target from -70 to -5 LUFS. Omit to leave normalization off.")))));

    private static JsonObject TextBoxTransformProperties()
    {
        return Obj(
            ("centerX", Prop("number", "0-1 horizontal center.")),
            ("centerY", Prop("number", "0-1 vertical center.")),
            ("width", Prop("number", "0-1 width.")),
            ("height", Prop("number", "0-1 height."))
        );
    }

    private static JsonObject BoxLookProperty(string description) => Obj(
        ("type", (JsonNode)"object"),
        ("description", (JsonNode)description),
        ("properties", Obj(
            ("material", Prop("string", "Box style (default 'solid').", ["solid", "gradient", "glass", "glow", "underline"])),
            ("roundness", Prop("number", "Corner roundness from 0 (square) to 1 (full pill).")),
            ("padding", Prop("number", "Vertical padding around text ink as a fraction of font size (0-0.8)."))
        ))
    );

    private static JsonObject TextStyleProperties()
    {
        return Obj(
            ("fontName", Prop("string", "Font name.")),
            ("fontSize", Prop("number", "Canvas points.")),
            ("isBold", Prop("boolean", "Bold.")),
            ("isItalic", Prop("boolean", "Italic.")),
            ("color", Prop("string", "Text color hex.")),
            ("alignment", Prop("string", "Text alignment.", ["left", "center", "right"])),
            ("borderColor", Prop("string", "Text outline hex; enables outline.")),
            ("borderEnabled", Prop("boolean", "Enable or disable text outline.")),
            ("outlineWidth", Prop("number", "Visible outline thickness outside glyphs as a fraction of font size (0-0.25, default 0.04).")),
            ("backgroundColor", Prop("string", "Text box fill hex; enables fill.")),
            ("backgroundEnabled", Prop("boolean", "Enable or disable the text background box.")),
            ("backgroundLook", BoxLookProperty("Caption background box style, roundness, and padding (Windows-only; pass {} to reset to default).")),
            ("shadowEnabled", Prop("boolean", "Enable or disable drop shadow.")),
            ("shadowColor", Prop("string", "Drop shadow color hex; enables shadow.")),
            ("shadowBlur", Prop("number", "Gaussian shadow blur in 1080p points (>= 0; 0 = hard shadow, default 6).")),
            ("shadowOffsetX", Prop("number", "Horizontal shadow offset in 1080p points (default 0).")),
            ("shadowOffsetY", Prop("number", "Vertical shadow offset in 1080p points, positive up (default -2)."))
        );
    }

    private static JsonObject TextAnimationProperties() => Obj(
        ("animation", Prop("string", "Optional entrance/word animation preset; 'off' clears.", ["off", "fadeIn", "popIn", "slideUp", "typewriter", "wordReveal", "wordSlide", "wordPop", "wordCycle", "highlightPop", "highlightBlock"])),
        ("perWordFrames", Prop("integer", "Animation duration per word (or entrance duration) in project frames (>= 1, default 6).")),
        ("highlightColor", Prop("string", "Highlight color hex for word highlight animations (e.g. '#5160FE').")),
        ("highlightMotion", Prop("string", "Highlight Block motion between words (Windows-only; default 'fade'; 'slide' glides one pill with a per-letter colour wipe).", ["fade", "slide"])),
        ("highlightLook", BoxLookProperty("Highlight Block style, roundness, and padding (Windows-only; pass {} to reset to default).")),
        ("activeText", Prop("string", "Spoken-word text color mode inside Highlight Block (Windows-only; 'auto' picks contrasting dark/white, 'custom' uses activeTextColor, 'base' keeps caption color).", ["base", "auto", "custom"])),
        ("activeTextColor", Prop("string", "Custom spoken-word text color hex inside Highlight Block; implies activeText='custom' unless activeText is set."))
    );

    private static JsonObject Merge(params JsonObject[] objects)
    {
        var merged = new JsonObject();
        foreach (var obj in objects)
        {
            foreach (var kvp in obj)
            {
                if (kvp.Value != null)
                {
                    merged[kvp.Key] = kvp.Value.DeepClone();
                }
            }
        }
        return merged;
    }

    private static JsonObject CurvePoints() => Obj(
        ("type", (JsonNode)"array"),
        ("items", Obj(("type", (JsonNode)"array"), ("items", Obj(("type", (JsonNode)"number")))))
    );

    private static JsonObject MediaInputs(string description) => Obj(
        ("type", (JsonNode)"array"),
        ("description", (JsonNode)description),
        ("items", Obj(
            ("type", (JsonNode)"object"),
            ("properties", Obj(
                ("role", Prop("string", "Input role.")),
                ("mediaRef", Prop("string", "Asset ID."))
            )),
            ("required", Arr("role", "mediaRef"))
        ))
    );

    private static string Number(double value) => value.ToString("0.###", CultureInfo.InvariantCulture);

    /// <summary>A registry param's range as "min..max", so a knob's description follows <see cref="EffectRegistry"/>.</summary>
    private static string EffectRange(string effectId, string key)
    {
        var spec = EffectRegistry.GetDescriptor(effectId)?.Params.Find(p => p.Key == key)
            ?? throw new InvalidOperationException($"EffectRegistry has no {effectId}.{key}.");
        return $"{Number(spec.Min)}..{Number(spec.Max)}";
    }

    /// <summary>
    /// The apply_effect catalog from <see cref="EffectRegistry"/>, color.* excluded (Mac ToolDefinitions.effectCatalog).
    /// Only ids, ranges and defaults that are the same on every machine, since approved-tools.json is this text.
    /// </summary>
    private static string EffectCatalog() => string.Join("; ", EffectRegistry.CanonicalOrder
        .Where(id => !id.StartsWith("color.", StringComparison.Ordinal))
        .Select(id => (Id: id, Descriptor: EffectRegistry.GetDescriptor(id)))
        .Where(e => e.Descriptor is not null)
        .Select(e => $"{e.Id} ({EffectRegistry.GetDisplayName(e.Id)}): " + string.Join(", ", e.Descriptor!.Params
            .Select(p => $"{p.Key} {Number(p.Min)}..{Number(p.Max)} ({Number(p.DefaultValue)})"))));

    private static JsonObject MaskSchema(bool requireId)
    {
        // JSON nodes have one parent each, so every use gets its own copy.
        static JsonObject point() => Obj(
            ("type", (JsonNode)"array"),
            ("description", (JsonNode)"[x, y] for a corner, or [x, y, inX, inY, outX, outY] with bezier handles relative to the point."),
            ("items", Obj(("type", (JsonNode)"number"))));
        var key = ObjectSchema(Obj(
            ("frame", Prop("integer", "Clip-relative frame (0 = the clip's first frame).")),
            ("centerX", Prop("number", "Centre x at this key.")),
            ("centerY", Prop("number", "Centre y at this key.")),
            ("width", Prop("number", "Width at this key.")),
            ("height", Prop("number", "Height at this key.")),
            ("rotation", Prop("number", "Degrees clockwise at this key.")),
            ("points", Obj(("type", (JsonNode)"array"), ("items", point()), ("description", (JsonNode)"Path points at this key; the same count as the mask's to animate smoothly."))),
            ("interpolation", Prop("string", "Toward the next key (default linear).", ["linear", "hold", "smooth"]))
        ), ["frame"]);
        return ObjectSchema(Obj(
            ("id", Prop("string", requireId ? "Mask ID from get_timeline or addedMasks." : "Omit; a new id is assigned.")),
            ("shape", Prop("string", "Default ellipse. Rectangle and ellipse use center, size and rotation; a path uses points.", ["rectangle", "ellipse", "path"])),
            ("mode", Prop("string", "How it combines with the masks before it (default add).", ["add", "subtract", "intersect"])),
            ("name", Prop("string", "Optional label shown in the Inspector.")),
            ("enabled", Prop("boolean", "Default true.")),
            ("inverted", Prop("boolean", "Keep the outside instead of the inside.")),
            ("feather", Prop("number", "Soft edge width, 0..0.5 of the picture's shorter side (default 0).")),
            ("expansion", Prop("number", "Grow (+) or shrink (-) the shape, -0.5..0.5 of the picture's shorter side.")),
            ("opacity", Prop("number", "0..1 (default 1).")),
            ("centerX", Prop("number", "Centre x, 0-1 across the clip's picture.")),
            ("centerY", Prop("number", "Centre y, 0-1 down the clip's picture.")),
            ("width", Prop("number", "Width as a fraction of the picture's width.")),
            ("height", Prop("number", "Height as a fraction of the picture's height.")),
            ("rotation", Prop("number", "Degrees clockwise.")),
            ("points", Obj(("type", (JsonNode)"array"), ("items", point()), ("description", (JsonNode)"Path points in order, 3 to 256; the path closes itself."))),
            ("keyframes", Obj(("type", (JsonNode)"array"), ("items", key), ("description", (JsonNode)"Replaces the mask's geometry keyframes; an empty array clears them.")))
        ), requireId ? ["id"] : null);
    }

    private static void InitializeTools()
    {
        // --- Projects ---
        Register("get_projects",
            Annotate("List Projects", readOnly: true, idempotent: true),
            "List known Temno projects, most recently opened first. Read-only; shortcut equivalent to manage_project with action='list' (use open_project, new_project, or close_project to change projects). Returns openCount, projects (id, name, path), and the active project.",
            ObjectSchema());

        Register("open_project",
            Annotate("Open Project", idempotent: true, openWorld: true),
            "Open an existing Temno project and make it active for this MCP session. Identify the project by id, name, or path (shortcut for manage_project action='open'; use new_project to create one). Replaces the session's active project handle without deleting files (in the desktop app, binding a project with an unfinished hosted generation may auto-resume and download its remote result); fails if not found. Returns the active project snapshot.",
            ObjectSchema(Obj(
                ("name", Prop("string", "Project name, matched case-insensitively.")),
                ("id", Prop("string", "Project id from get_projects.")),
                ("path", Prop("string", "Filesystem path to a .temno or .palmier package."))
            )));

        Register("new_project",
            Annotate("Create Project"),
            "Create a new project inside the user's configured Temno projects folder and make it active. Shortcut for manage_project action='create' (use open_project for existing projects). Supply a single folder name (no path separators); fails if an invalid name or unknown template is given. Passing template copies that template's initial state; fpsNumerator/fpsDenominator override fps when both are set. Returns the new active project snapshot.",
            ObjectSchema(Obj(
                ("name", Prop("string", "Project name (single folder name under the projects directory). Defaults to 'Untitled Project'.")),
                ("template", Prop("string", "Optional saved project template name from list_project_templates. Fails without creating a project if unknown.")),
                ("fps", Prop("number", "Whole rate (1-120) or 23.976, 29.97, 59.94. With an exact pair, fps may be the rounded integer.")),
                ("fpsNumerator", Prop("integer", "Exact project frame rate numerator. Supply with fpsDenominator.")),
                ("fpsDenominator", Prop("integer", "Exact project frame rate denominator. Use 1001 for NTSC.")),
                ("dropFrame", Prop("boolean", "Use drop-frame timecode at 29.97 or 59.94 (default true for these rates).")),
                ("aspectRatio", Prop("string", "Optional canvas aspect ratio.", ["16:9", "9:16", "1:1", "4:3", "2.4:1", "9:14"])),
                ("quality", Prop("string", "Optional resolution preset.", ["720p", "1080p", "2K", "4K"]))
            )));

        Register("close_project",
            Annotate("Close Project"),
            "Save and close an open project without deleting any files. Shortcut for manage_project action='close' (use open_project or new_project to switch projects). Omit all arguments to close the active project, or target it by id, name, or path; fails if no matching project is open. Always saves before closing and returns {status, name, openCount}.",
            ObjectSchema(Obj(
                ("name", Prop("string", "Project name, matched case-insensitively.")),
                ("id", Prop("string", "Project id from get_projects.")),
                ("path", Prop("string", "Filesystem path to a .temno or .palmier package."))
            )));

        Register("manage_project",
            Annotate("Manage Projects", openWorld: true),
            "Combined router to list, open, create, or close Temno projects for this MCP session (single-action shortcuts: get_projects, open_project, new_project, close_project). Set action to 'list', 'open' (by id/name/path; in the desktop app, opening a project with an unfinished hosted generation may auto-resume/download it), 'create' (optional name, template, fps/aspectRatio/quality), or 'close' (saves first). Never deletes projects or files. Returns the project list or updated session snapshot.",
            ObjectSchema(Obj(
                ("action", Prop("string", "Project operation.", ["list", "open", "create", "close"])),
                ("name", Prop("string", "Project name. For open/close, matched case-insensitively; for create, defaults to 'Untitled Project'.")),
                ("id", Prop("string", "Project id returned by action='list'. Used by open or close.")),
                ("path", Prop("string", "Filesystem path to a .temno or .palmier package. Used by open or close.")),
                ("fps", Prop("number", "Whole rate (1-120) or 23.976, 29.97, 59.94. With an exact pair, fps may be the rounded integer.")),
                ("fpsNumerator", Prop("integer", "Exact project frame rate numerator. Supply with fpsDenominator.")),
                ("fpsDenominator", Prop("integer", "Exact project frame rate denominator. Use 1001 for NTSC.")),
                ("dropFrame", Prop("boolean", "Use drop-frame timecode at 29.97 or 59.94 (default true for these rates).")),
                ("aspectRatio", Prop("string", "Create only. Optional canvas aspect ratio.", ["16:9", "9:16", "1:1", "4:3", "2.4:1", "9:14"])),
                ("quality", Prop("string", "Create only. Optional resolution preset applied to the aspect ratio.", ["720p", "1080p", "2K", "4K"])),
                ("template", Prop("string", "Create only. Optional saved project template name. A name that is not a saved template fails without creating a project."))
            ), ["action"]));

        // --- Timelines ---
        Register("get_timeline",
            Annotate("Get Timeline", readOnly: true, idempotent: true),
            "Read the active timeline's structured state as JSON: project settings, inFrame/outFrame range marks, tracks, clips, gaps, and captionGroups. Read-only; use inspect_timeline to view rendered preview images or validate_timeline for pre-export health checks.",
            ObjectSchema(Obj(
                ("startFrame", Prop("integer", "Optional window start frame (inclusive).")),
                ("endFrame", Prop("integer", "Optional window end frame (exclusive).")),
                ("captionDetail", Prop("boolean", "Optional. True expands captionGroups into per-clip rows."))
            )));

        Register("inspect_timeline",
            Annotate("Inspect Timeline Preview", readOnly: true, idempotent: true),
            "Render composited preview PNG frame(s) showing what the viewer displays on the active timeline. Read-only and free of credits; use get_timeline for structured clip/track data or export_frame to save a full-resolution still to disk. Omit startFrame and endFrame to render the current playhead frame, or supply endFrame and maxFrames to sample a range. Returns PNG image content blocks with frame timestamps.",
            ObjectSchema(Obj(
                ("startFrame", Prop("integer", "Project frame to render. Omit it and endFrame to render the playhead frame, what the user sees now.")),
                ("endFrame", Prop("integer", "Optional sample end frame.")),
                ("maxFrames", Prop("integer", "Frames to sample when endFrame is set."))
            )));

        Register("validate_timeline",
            Annotate("Validate Timeline", readOnly: true, idempotent: true),
            "Run a read-only pre-export diagnostic scan of the active timeline (offline media, audio/video issues, preset compatibility). Use get_timeline for raw structure or inspect_timeline for visual preview frames. Returns structured warnings and blocking errors without modifying the project.",
            ObjectSchema(Obj(
                ("exportPresetId", Prop("string", "Optional saved export preset id or name."))
            )));

        Register("create_timeline",
            Annotate("Create Timeline"),
            "Create a new empty timeline (inheriting active project fps and resolution) or duplicate an existing timeline via `from`, and switch to it in one undoable step. Use set_active_timeline to switch between existing timelines without creating one. Duplicated timelines receive fresh clip and track IDs; re-read with get_timeline before editing. Returns {timelineId, name, active, note}.",
            ObjectSchema(Obj(
                ("name", Prop("string", "Optional display name. Auto-generated when omitted.")),
                ("from", Prop("string", "Optional timelineId to duplicate (copies its tracks, clips, marks, and settings with fresh IDs)."))
            )));

        Register("set_active_timeline",
            Annotate("Set Active Timeline", idempotent: true),
            "Switch which existing timeline in the open project receives subsequent timeline reads and edits. Use create_timeline to add a new timeline or get_media to list available timeline IDs. Keeps all other timelines untouched; fails if timelineId is unknown. Returns {timelineId, name, active}.",
            ObjectSchema(Obj(
                ("timelineId", Prop("string", "Timeline id from get_media's timelines list."))
            ), ["timelineId"]));

        Register("set_project_settings",
            Annotate("Set Project Settings", idempotent: true),
            "Update frame rate, canvas resolution, or aspect ratio across every timeline in the open project in one undoable step. Use set_clip_properties for per-clip framing instead. Canvas size changes automatically refit existing clip transforms; quality scales the short edge (720p-4K) preserving aspect ratio and overrides explicit width/height. Returns {fps, fpsNumerator, fpsDenominator, dropFrame, resolution, note}.",
            ObjectSchema(Obj(
                ("fps", Prop("number", "Whole rate (1-120) or 23.976, 29.97, 59.94. With an exact pair, fps may be the rounded integer.")),
                ("fpsNumerator", Prop("integer", "Exact project frame rate numerator. Supply with fpsDenominator.")),
                ("fpsDenominator", Prop("integer", "Exact project frame rate denominator. Use 1001 for NTSC.")),
                ("dropFrame", Prop("boolean", "Use drop-frame timecode at 29.97 or 59.94 (default true for these rates).")),
                ("width", Prop("integer", "Canvas width in pixels (>= 2). Ignored when quality is set.")),
                ("height", Prop("integer", "Canvas height in pixels (>= 2). Ignored when quality is set.")),
                ("aspectRatio", Prop("string", "Preset aspect ratio.", ["16:9", "9:16", "1:1", "4:3", "2.4:1", "9:14"])),
                ("quality", Prop("string", "Resolution quality preset (overrides width/height).", ["720p", "1080p", "2K", "4K"]))
            )));

        Register("set_timeline_marks",
            Annotate("Set Timeline In/Out Marks", idempotent: true),
            "Set or clear the active timeline's In and Out range marks [inFrame, outFrame) in one undoable step; used by export_project with range='inToOut'. Use add_marker for named point/span annotations instead. Returns updated inFrame/outFrame marks.",
            ObjectSchema(Obj(
                ("inFrame", Prop("integer", "Optional inclusive In mark frame (>= 0).")),
                ("outFrame", Prop("integer", "Optional exclusive Out mark frame (> 0, and > inFrame when both are set).")),
                ("clipId", Prop("string", "Optional clip id to mark [clip.startFrame, clip.endFrame). Mutually exclusive with inFrame, outFrame, and clear.")),
                ("clear", Prop("string", "Clear existing marks ('in', 'out', or 'both'). Mutually exclusive with clipId.", ["in", "out", "both"])),
                ("timelineId", Prop("string", "Optional timeline id. Defaults to the active timeline."))
            )));

        Register("export_project",
            Annotate("Export Project", destructive: true),
            "Export the current timeline to disk as video (H.264, H.265, ProRes, HEVC 10-bit HDR), FCPXML, XMEML (xml), or a self-contained .temno package (mode 'palmier' writes .temno). Use export_frame for a single PNG/JPEG still or save_export_preset to save reusable settings. Requires user approval in Ask mode; refuses offline media unless allowOfflineMedia=true and overwrites existing destinations unless overwrite=false. Pass background=true to queue and poll with manage_exports. Returns output path/metrics or queued jobId.",
            ObjectSchema(Obj(
                ("mode", Prop("string", "Export mode.", ["video", "xml", "fcpxml", "palmier"])),
                ("audio", ExportAudioSchema()),
                ("codec", Prop("string", "video mode codec.", ["H.264", "H.265", "ProRes", "HEVC 10-bit HDR"])),
                ("quality", Prop("string", "video mode only. Target visual quality across all non-ProRes encoders (x264, x265, NVENC, AMF, QSV, OpenH264). Default 'standard'. Ignored when bitrateMbps is set; for ProRes use proresProfile.", ["standard", "high", "maximum"])),
                ("proresProfile", Prop("string", "video mode with ProRes codec only. ProRes profile ('proxy', 'lt', '422', 'hq', '4444'). Default 'hq'. ProRes determines bitrate from the profile.", ["proxy", "lt", "422", "hq", "4444"])),
                ("bitrateMbps", Prop("number", "video mode only (non-ProRes). Optional target average video bitrate in Mbps (0.1-1000). Overrides quality.")),
                ("resolution", Prop("string", "Resolution.", ["720p", "1080p", "2K", "4K", "Match Timeline"])),
                ("customWidth", Prop("integer", "video mode only. Custom output width in pixels (even, 2-7680). Supply together with customHeight; overrides resolution and fits the timeline inside the box.")),
                ("customHeight", Prop("integer", "video mode only. Custom output height in pixels (even, 2-7680). Supply together with customWidth; overrides resolution and fits the timeline inside the box.")),
                ("range", Prop("string", "video mode only. 'entire' exports the whole timeline (default when startFrame/endFrame are omitted); 'inToOut' exports the timeline's marked [inFrame, outFrame) range. Cannot be combined with startFrame or endFrame.", ["entire", "inToOut"])),
                ("startFrame", Prop("integer", "video mode only. Optional half-open range start frame (>= 0). Defaults to 0 when only endFrame is given. Cannot be combined with range.")),
                ("endFrame", Prop("integer", "video mode only. Optional half-open range end frame (exclusive, <= totalFrames). Defaults to totalFrames when only startFrame is given. Cannot be combined with range.")),
                ("outputPath", Prop("string", "Optional destination. When omitted, a name not yet taken in ~/Downloads (<project>.<ext>, then <project> 2.<ext>, …). palmier mode adds .temno to a new package's path (a .palmier suffix becomes .temno) and replaces only an existing .temno or .palmier package that holds project.json: any other folder, a file or a link is refused. The other modes refuse a folder or a link. No mode writes inside a .temno or .palmier folder or the open project.")),
                ("overwrite", Prop("boolean", "Default true. false refuses when the destination already exists, judged after palmier mode adds .temno.")),
                ("fcpxmlTarget", Prop("string", "fcpxml mode only.", ["resolve", "fcp"])),
                ("timelineId", Prop("string", "Timeline to export (video/xml/fcpxml).")),
                ("preset", Prop("string", "Export preset id or name.")),
                ("maxRenderQuality", Prop("boolean", "video mode only. Deprecated alias for quality='maximum'; ignored when quality is specified. Prefer quality ('standard', 'high', 'maximum').")),
                ("maxBitDepth", Prop("boolean", "video mode only. Deprecated compatibility flag; no longer switches the codec. Pass codec='HEVC 10-bit HDR' explicitly for 10-bit HLG output (converted from the 8-bit SDR render).")),
                ("preferHardware", Prop("boolean", "video mode only. Overrides the saved prefer-hardware-encode preference; NVENC/QSV/AMF when true, software encoders when false.")),
                ("background", Prop("boolean", "video mode only. When true, queues the render and returns a jobId immediately; poll with manage_exports.")),
                ("allowOfflineMedia", Prop("boolean", "video mode only. Default false: a timeline whose picture would be missing clips because their media is offline is refused, and the error names them. true exports anyway, like the editor's Export anyway: those parts of the picture are left blank, offlineMedia lists each offline file with the frame ranges (end exclusive) that use it, and missingPicture lists the clips the render dropped. A timeline with no picture left is still refused."))
            )));

        Register("export_frame",
            Annotate("Export Still Frame", destructive: true),
            "Export a single composited timeline frame to disk as PNG or JPEG through the full-resolution export pipeline, matching exported video color. Use inspect_timeline for in-chat visual inspection without writing a file, or export_project for video/XML exports. Defaults to the current playhead frame at timeline size in ~/Downloads; overwrites existing paths unless overwrite=false. Returns the written file path and dimensions.",
            ObjectSchema(Obj(
                ("frame", Prop("integer", "Optional project frame to export (>= 0). Omit to export the current playhead frame.")),
                ("format", Prop("string", "Image format: 'png' (default, or inferred from outputPath extension) or 'jpeg'.", ["png", "jpeg"])),
                ("width", Prop("integer", "Optional custom output width in pixels (2-7680). Supply together with height; fits the timeline inside the box with black padding when aspects differ (e.g. 1280x720 for a thumbnail).")),
                ("height", Prop("integer", "Optional custom output height in pixels (2-7680). Supply together with width.")),
                ("outputPath", Prop("string", "Optional destination file path. When omitted, writes a free <project>_<timecode>.<ext> file in ~/Downloads. Never writes into a .temno or .palmier folder, over a folder, or through a symbolic link.")),
                ("overwrite", Prop("boolean", "Default true. false refuses when the destination already exists.")),
                ("timelineId", Prop("string", "Optional timeline id to export from. Defaults to the active timeline.")),
                ("allowOfflineMedia", Prop("boolean", "Default false: refuses when a visible clip at that frame is offline. true exports partial picture when at least one layer draws and lists dropped clips in missingPicture."))
            )));

        Register("manage_exports",
            Annotate("Manage Export Jobs", destructive: true),
            "List queued or running background exports and their progress, or cancel one by jobId. Use export_project with background=true to queue a render. action='list' is read-only; action='cancel' aborts the target job. Returns job records with jobId, status, progress, path, warnings, and missingPicture.",
            ObjectSchema(Obj(
                ("action", Prop("string", "list or cancel.", ["list", "cancel"])),
                ("jobId", Prop("string", "Required for cancel. A jobId from export_project (background) or manage_exports list."))
            ), ["action"]));

        // --- Markers ---
        Register("add_marker",
            Annotate("Add Marker"),
            "Add a timeline marker at a given frame on the active timeline in one undoable step (name is optional). Use update_marker to edit an existing marker, remove_marker to delete markers, or set_timeline_marks for export In/Out ranges. Optional kind, score (0-1), and endFrame support detector moment markers; multiple markers may share a frame. Returns {status, markerId, frame, name, color}.",
            ObjectSchema(Obj(
                ("frame", Prop("integer", "Project frame to place the marker at (>= 0).")),
                ("name", Prop("string", "Optional display label.")),
                ("color", Prop("string", "Optional marker color (default blue).", ["red", "orange", "yellow", "green", "blue", "purple"])),
                ("comment", Prop("string", "Optional longer note.")),
                ("kind", Prop("string", "Optional detector marker kind. Omit for a manual user marker.", ["shot_cut", "audio_moment", "visual_match"])),
                ("score", Prop("number", "Optional normalized confidence or intensity score (0-1).")),
                ("endFrame", Prop("integer", "Optional range end frame (> frame) for span markers."))
            ), ["frame"]));

        Register("list_markers",
            Annotate("List Markers", readOnly: true, idempotent: true),
            "List markers on the active timeline, sorted by frame. Read-only; use add_marker, update_marker, or remove_marker to modify markers, or get_timeline for clips. Optional kind and minScore filter manual or detected moment markers. Returns {markers: [{id, frame, endFrame, name, color, comment, kind, score}]}.",
            ObjectSchema(Obj(
                ("kind", Prop("string", "Optional marker kind filter: 'manual' (no kind), 'shot_cut', 'audio_moment', or 'visual_match'. Omit to return all markers.", ["manual", "shot_cut", "audio_moment", "visual_match"])),
                ("minScore", Prop("number", "Optional minimum score filter (0-1). Excludes markers without a score or below minScore."))
            )));

        Register("update_marker",
            Annotate("Update Marker", idempotent: true),
            "Update one or more fields of an existing marker on the active timeline in one undoable step. Use add_marker to create a new marker, list_markers to look up markerId, or remove_marker to delete it. Omitted fields keep their current values; fails if markerId is not found. Returns the updated marker fields.",
            ObjectSchema(Obj(
                ("markerId", Prop("string", "Marker id from list_markers.")),
                ("frame", Prop("integer", "Optional new project frame (>= 0).")),
                ("name", Prop("string", "Optional new display label.")),
                ("color", Prop("string", "Optional new marker color.", ["red", "orange", "yellow", "green", "blue", "purple"])),
                ("comment", Prop("string", "Optional new comment note.")),
                ("kind", Prop("string", "Optional new marker kind, or 'manual' to clear kind back to a manual marker.", ["manual", "shot_cut", "audio_moment", "visual_match"])),
                ("score", Prop("number", "Optional new normalized confidence or intensity score (0-1).")),
                ("endFrame", Prop("integer", "Optional new range end frame (> frame) for span markers."))
            ), ["markerId"]));

        Register("remove_marker",
            Annotate("Remove Marker", destructive: true),
            "Delete a single marker by markerId, or clear every marker of one kind on the active timeline in one undoable step. Supply exactly one of markerId or kind; use update_marker to edit instead. Fails if markerId is not found or no project is open. Returns {status, markerId} or {status, kind, removedCount}.",
            ObjectSchema(Obj(
                ("markerId", Prop("string", "Marker id from list_markers to delete. Mutually exclusive with kind.")),
                ("kind", Prop("string", "Remove every marker of this kind in one undo step ('manual', 'shot_cut', 'audio_moment', or 'visual_match'). Mutually exclusive with markerId.", ["manual", "shot_cut", "audio_moment", "visual_match"]))
            )));

        // --- Transitions ---
        Register("add_transition",
            Annotate("Add Transition"),
            "Add a transition at an adjacent cut between two clips on one track in one undoable step. Use update_transition to adjust an existing transition or remove_transition to delete one. Video defaults to crossDissolve; audio defaults to constantPower and requires source handles on both clips. Refuses locked tracks or non-adjacent clips. Returns the updated timeline summary.",
            ObjectSchema(Obj(
                ("clipIdA", Prop("string", "Outgoing clip ID immediately before the cut.")),
                ("clipIdB", Prop("string", "Incoming clip ID immediately after the cut.")),
                ("type", Prop("string", "Optional transition type (defaults to crossDissolve for video, constantPower for audio).", [
                    "crossDissolve", "fadeToBlack", "fadeToWhite",
                    "slideLeft", "slideRight", "slideUp", "slideDown", "wipe", "constantPower", "equalGain"
                ])),
                ("durationFrames", Prop("integer", "Length of the transition in project frames (> 0)."))
            ), ["clipIdA", "clipIdB", "durationFrames"]));

        Register("list_transitions",
            Annotate("List Transitions", readOnly: true, idempotent: true),
            "List every transition on the active timeline with its transitionId, type, durationFrames, and adjacent clip IDs. Read-only; use add_transition, update_transition, or remove_transition to modify transitions. Requires an open project and returns {transitions: [...]}.",
            ObjectSchema());

        Register("update_transition",
            Annotate("Update Transition", idempotent: true),
            "Update the type and/or duration of an existing cut transition on the active timeline in one undoable step. Use list_transitions to look up transitionId, add_transition to create one, or remove_transition to delete it. Refuses locked tracks or unknown transitionId. Returns the updated timeline summary.",
            ObjectSchema(Obj(
                ("transitionId", Prop("string", "Transition id from list_transitions.")),
                ("type", Prop("string", "Optional new transition type.", [
                    "crossDissolve", "fadeToBlack", "fadeToWhite",
                    "slideLeft", "slideRight", "slideUp", "slideDown", "wipe", "constantPower", "equalGain"
                ])),
                ("durationFrames", Prop("integer", "Optional new length of the transition in project frames (> 0; clamped to available room)."))
            ), ["transitionId"]));

        Register("remove_transition",
            Annotate("Remove Transition", destructive: true),
            "Delete a transition from the active timeline in one undoable step, restoring a hard cut between its clips without removing the clips. Use update_transition to change a transition or list_transitions to find transitionId. Refuses locked tracks or unknown transitionId. Returns the updated timeline summary.",
            ObjectSchema(Obj(
                ("transitionId", Prop("string", "Transition id from list_transitions."))
            ), ["transitionId"]));

        // --- Media library ---
        Register("get_media",
            Annotate("Get Media Library", readOnly: true, idempotent: true),
            "List the open project's media library inventory: assets (id, name, type, duration, resolution, folder, tags, offline/generation status), folders, and timelines. Read-only query for normal assets (may also settle stale interrupted-import placeholders left by a prior crash); use search_media to find moments by visual or spoken content, or inspect_media to view frames and transcripts of one asset.",
            ObjectSchema(Obj(
                ("ids", Obj(("type", (JsonNode)"array"), ("items", Obj(("type", (JsonNode)"string"))), ("description", (JsonNode)"Optional asset ids filter."))),
                ("folder", Prop("string", "Optional folder path filter (e.g. 'B-roll/Aerials'); includes descendants.")),
                ("pending", Prop("boolean", "Optional. True returns only pending assets."))
            )));

        Register("inspect_media",
            Annotate("Inspect Media Asset", readOnly: true, idempotent: true),
            "Inspect one media asset's metadata, sample frames (or storyboard overview), and spoken transcript before placing or editing it. Read-only; use get_media to list all assets or search_media to search across the library. startSeconds/endSeconds scope frames, overview, and transcript (transcribing only that span on demand); clipId maps times to project frames. overview=true returns one storyboard PNG of distinct moments.",
            ObjectSchema(Obj(
                ("mediaRef", Prop("string", "Asset ID from get_media.")),
                ("clipId", Prop("string", "Optional clip ID; scopes the transcript to what the clip shows and reports its times in project frames.")),
                ("maxFrames", Prop("integer", "Sample frame count, 1-8 (default 3). Ignored with overview.")),
                ("startSeconds", Prop("number", "Source-time window start in seconds.")),
                ("endSeconds", Prop("number", "Source-time window end in seconds.")),
                ("wordTimestamps", Prop("boolean", "Add word-level timestamps.")),
                ("overview", Prop("boolean", "Video only: one storyboard PNG grid (up to 36 tiles, 6 per row) of visually "
                    + "distinct moments across the window, each tile labelled with its time. The result's overview "
                    + "object gives tileTimestamps (source seconds, row-major), columns, rows, tileWidth and tileHeight.")),
                ("language", Prop("string", "Optional BCP-47 language tag (e.g. 'en')."))
            ), ["mediaRef"]));

        Register("search_media",
            Annotate("Search Media Library", readOnly: true, idempotent: true),
            "Search the open project's media library by on-screen visual content and/or spoken transcript text. Read-only; use get_media to list all assets by metadata/folder or inspect_media to inspect one asset's frames and transcript. Defaults to scope='both'; spoken hits require prior transcription. Returns ranked matches with mediaRef, timestamps in source seconds, and snippets.",
            ObjectSchema(Obj(
                ("query", Prop("string", "Natural-language visual or spoken search query.")),
                ("scope", Prop("string", "Search scope (default 'both').", ["visual", "spoken", "both"])),
                ("mediaRef", Prop("string", "Optional mediaRef to restrict search to one asset.")),
                ("limit", Prop("integer", "Optional maximum number of matches to return."))
            ), ["query"]));

        Register("import_media",
            Annotate("Import Media", openWorld: true),
            "Import external media into the project's library (local path, HTTPS URL, base64 bytes, or solid color matte). Use relink_media to point an existing offline asset at a replacement file instead. Local paths copy into the project by default (set source.reference=true to link in place). URLs and local copies >= 64 MB run asynchronously returning {mediaRef, status:'downloading'}; poll get_media with ids:[mediaRef] until generationStatus clears. Smaller local imports finish inline with status:'ready'.",
            ObjectSchema(Obj(
                ("source", Obj(
                    ("type", (JsonNode)"object"),
                    ("description", (JsonNode)"Source details (supply one of url, path, bytes, or matte)."),
                    ("properties", Obj(
                        ("url", Prop("string",
                            "HTTPS URL. The type comes from mimeType when set, else from the URL path's "
                            + "extension; with neither, the download runs inside the call.")),
                        ("path", Prop("string", "Absolute local file or directory path. Directories mirror their folder structure into the library.")),
                        ("bytes", Prop("string", "Base64 encoded bytes.")),
                        ("matte", Obj(
                            ("type", (JsonNode)"object"),
                            ("description", (JsonNode)"Solid color PNG matte generation."),
                            ("properties", Obj(
                                ("hex", Prop("string", "Hex color (e.g. '#0B0B0D').")),
                                ("aspectRatio", Prop("string", "Aspect ratio.", ["Project", "16:9", "9:16", "1:1", "4:3", "9:14", "2.4:1"]))
                            )),
                            ("required", Arr("hex"))
                        )),
                        ("mimeType", Prop("string", "Optional MIME type override.")),
                        ("reference", Prop("boolean",
                            "Local path only. True records the file where it already is "
                            + "(media.json external.absolutePath) instead of copying it into the "
                            + "project. The project stays small and the import is instant, but it "
                            + "is no longer self-contained: move or delete the original and the "
                            + "asset goes offline. Defaults to false (copy)."))
                    ))
                )),
                ("path", Prop("string", "Legacy absolute local path. Prefer source.path. Do not combine with source.")),
                ("name", Prop("string", "Optional display name.")),
                ("targetName", Prop("string", "Legacy alias of name.")),
                ("folder", Prop("string", "Optional destination folder path.")),
                ("folderId", Prop("string", "Legacy destination folder id. Prefer folder."))
            )));

        Register("relink_media",
            Annotate("Relink Offline Media", idempotent: true),
            "Relink an existing library asset to a replacement local file path in one undoable step. Use import_media to add a new asset instead. Files inside the project's media/ folder stay portable; files outside use an external reference. Re-probes metadata and rejects incompatible media types or missing/non-absolute paths. Requires user approval in In-App Chat and external MCP Ask mode. Returns updated asset metadata.",
            ObjectSchema(Obj(
                ("mediaRef", Prop("string", "Library asset ID from get_media to relink.")),
                ("path", Prop("string", "Absolute local path to the replacement media file."))
            ), ["mediaRef", "path"]));

        Register("organize_media",
            Annotate("Organize Media Library", destructive: true),
            "Reorganize the project's media library in one undoable step: create nested folders, move assets/timelines/folders, rename items, or delete unused items (timelines inside deleted folders reparent to root). Use import_media to add files or get_media to inspect existing IDs and paths. Returns updated library counts and folder paths.",
            ObjectSchema(Obj(
                ("createFolders", Obj(("type", (JsonNode)"array"), ("description", (JsonNode)"Nested folder paths to create (e.g. ['B-roll/Aerials'])."), ("items", Obj(("type", (JsonNode)"string"))))),
                ("moves", Obj(
                    ("type", (JsonNode)"array"),
                    ("description", (JsonNode)"Batch move instructions placing items into a target folder path."),
                    ("items", Obj(
                        ("type", (JsonNode)"object"),
                        ("properties", Obj(
                            ("items", Obj(("type", (JsonNode)"array"), ("description", (JsonNode)"Asset, timeline, or folder IDs/paths to move."), ("items", Obj(("type", (JsonNode)"string"))))),
                            ("into", Prop("string", "Destination folder path (empty string for root)."))
                        )),
                        ("required", Arr("items"))
                    ))
                )),
                ("renames", Obj(
                    ("type", (JsonNode)"array"),
                    ("description", (JsonNode)"Items to rename in the library."),
                    ("items", Obj(
                        ("type", (JsonNode)"object"),
                        ("properties", Obj(
                            ("item", Prop("string", "Asset, timeline, or folder ID/path.")),
                            ("name", Prop("string", "New display name."))
                        )),
                        ("required", Arr("item", "name"))
                    ))
                )),
                ("deletes", Obj(("type", (JsonNode)"array"), ("description", (JsonNode)"Asset or folder IDs/paths to remove from the library."), ("items", Obj(("type", (JsonNode)"string")))))
            )));

        // --- Clips ---
        Register("manage_tracks",
            Annotate("Manage Timeline Tracks", destructive: true),
            "Reorder tracks, toggle track flags (muted, hidden, syncLocked, locked), or remove tracks together with all clips on them in one undoable step. Use add_clips (omitting trackIndex) to auto-create new tracks, or remove_clips to delete individual clips without removing the track. trackId takes precedence over index when both are supplied; removing a locked track is refused. Returns the updated tracks list.",
            ObjectSchema(Obj(
                ("reorder", Obj(
                    ("type", (JsonNode)"array"),
                    ("description", (JsonNode)"Track reorder moves (identify each track by trackId or current index)."),
                    ("items", Obj(
                        ("type", (JsonNode)"object"),
                        ("properties", Obj(
                            ("index", Prop("integer", "Current track index to move.")),
                            ("trackId", Prop("string", "Stable track id from get_timeline (preferred over index).")),
                            ("to", Prop("integer", "Destination track index."))
                        )),
                        ("required", Arr("to"))
                    ))
                )),
                ("set", Obj(
                    ("type", (JsonNode)"array"),
                    ("description", (JsonNode)"Track flag updates (muted, hidden, syncLocked, locked)."),
                    ("items", Obj(
                        ("type", (JsonNode)"object"),
                        ("properties", Obj(
                            ("index", Prop("integer", "Track index to change.")),
                            ("trackId", Prop("string", "Stable track id from get_timeline (preferred over index).")),
                            ("muted", Prop("boolean", "Mute/unmute track audio.")),
                            ("hidden", Prop("boolean", "Hide/unhide track video.")),
                            ("syncLocked", Prop("boolean", "Whether ripple cuts and inserts shift this track along (default true).")),
                            ("locked", Prop("boolean", "Lock/unlock track against clip edits and track removal."))
                        ))
                    ))
                )),
                ("remove", Obj(
                    ("type", (JsonNode)"array"),
                    ("description", (JsonNode)"Tracks to remove with their clips: a current track index, or {trackId} or {index}."),
                    ("items", Obj(("anyOf", new JsonArray(
                        Prop("integer", "Track index to remove."),
                        Obj(
                            ("type", (JsonNode)"object"),
                            ("properties", Obj(
                                ("index", Prop("integer", "Track index to remove.")),
                                ("trackId", Prop("string", "Stable track id from get_timeline."))
                            ))
                        )))))
                )),
                ("action", Prop("string", "Legacy operation. Prefer reorder, set, and remove.", ["add", "remove"])),
                ("type", Prop("string", "Legacy track type for action=add ('video' or 'audio').")),
                ("trackIndex", Prop("integer", "Legacy track index for action=remove."))
            )));

        Register("add_clips",
            Annotate("Add Clips (Overwrite)", destructive: true),
            "Place media assets (or nested timelineIds) on the timeline in one undoable step, overwriting anything covered on the target track. Use insert_clips to ripple-push later clips instead, or add_texts for text titles. Video with audio automatically creates a linked audio clip; set trackIndex on every entry or omit it on every entry to auto-create new tracks. Returns updated timeline summary and created clip IDs.",
            ObjectSchema(Obj(
                ("entries", Obj(
                    ("type", (JsonNode)"array"),
                    ("description", (JsonNode)"Clips to place at explicit timeline start frames."),
                    ("items", Obj(
                        ("type", (JsonNode)"object"),
                        ("properties", Obj(
                            ("mediaRef", Prop("string", "ID of a media asset, or a timelineId to nest that timeline.")),
                            ("trackIndex", Prop("integer", "Track index. Omit on every entry to place on new tracks.")),
                            ("startFrame", Prop("integer", "Timeline frame position.")),
                            ("endFrame", Prop("integer", "Optional end frame.")),
                            ("source", Obj(("type", (JsonNode)"array"), ("description", (JsonNode)"Optional [inSeconds, outSeconds] source trim range."), ("items", Obj(("type", (JsonNode)"number")))))
                        )),
                        ("required", Arr("mediaRef", "startFrame"))
                    ))
                ))
            ), ["entries"]));

        Register("insert_clips",
            Annotate("Insert Clips (Ripple)"),
            "Insert media assets (or nested timelineIds) at atFrame on an existing track and ripple later clips right in one undoable step. Use add_clips for overwrite placement or auto-creating tracks. A clip running across atFrame on that track is split so its right part moves with the push, and so are its linked partners. The gap also opens on every sync-locked track (clips there that run across atFrame stay whole) and on the audio track the linked audio lands on; timeline markers at or after atFrame move with it. Refuses an insert through the middle of a multicam clip. Returns updated timeline summary.",
            ObjectSchema(Obj(
                ("trackIndex", Prop("integer", "Existing track index to insert into.")),
                ("atFrame", Prop("integer", "Timeline frame where insertion begins.")),
                ("entries", Obj(
                    ("type", (JsonNode)"array"),
                    ("description", (JsonNode)"Ordered clips to ripple-insert sequentially at atFrame."),
                    ("items", Obj(
                        ("type", (JsonNode)"object"),
                        ("properties", Obj(
                            ("mediaRef", Prop("string", "ID of a media asset, or a timelineId to nest that timeline.")),
                            ("source", Obj(("type", (JsonNode)"array"), ("description", (JsonNode)"Optional [inSeconds, outSeconds] source trim range."), ("items", Obj(("type", (JsonNode)"number"))))),
                            ("durationFrames", Prop("integer", "Optional duration in project frames."))
                        )),
                        ("required", Arr("mediaRef"))
                    ))
                ))
            ), ["trackIndex", "atFrame", "entries"]));

        Register("move_clips",
            Annotate("Move Clips", destructive: true),
            "Move one or more clips to a target track and/or start frame in one undoable step, overwriting anything covered at the destination. Use insert_clips to ripple-insert or trim_clips to adjust edges. Time moves shift all linked partners by the same delta to preserve split edits; refuses locked tracks. Returns updated timeline summary.",
            ObjectSchema(Obj(
                ("moves", Obj(
                    ("type", (JsonNode)"array"),
                    ("description", (JsonNode)"Clip move operations specifying target track and/or frame."),
                    ("items", Obj(
                        ("type", (JsonNode)"object"),
                        ("properties", Obj(
                            ("clipId", Prop("string", "Clip ID to move.")),
                            ("toTrack", Prop("integer", "Optional destination track index.")),
                            ("toFrame", Prop("integer", "Optional destination start frame."))
                        )),
                        ("required", Arr("clipId"))
                    ))
                ))
            ), ["moves"]));

        Register("split_av_trim",
            Annotate("Split A/V Trim (J/L Cut)", idempotent: true),
            "Trim a linked video/audio pair's video and audio edges to independent absolute timeline frames (J/L cuts) in one undoable batch. Use trim_clips for ordinary single-clip edge trims or set_clip_properties for duration/speed edits. Out edges are exclusive; rollNeighbour=true also trims the touching neighbor. Returns updated timeline summary.",
            ObjectSchema(Obj(
                ("edits", Obj(
                    ("type", (JsonNode)"array"),
                    ("description", (JsonNode)"Independent A/V edge trim operations applied atomically."),
                    ("items", ObjectSchema(Obj(
                        ("clipId", Prop("string", "Either member of a linked A/V pair.")),
                        ("side", Prop("string", "Edge to move.", ["in", "out"])),
                        ("videoEdgeFrame", Prop("integer", "New video edge in timeline frames.")),
                        ("audioEdgeFrame", Prop("integer", "New audio edge in timeline frames.")),
                        ("rollNeighbour", Prop("boolean", "Roll the adjacent clip on each changed lane (default false)."))
                    ), ["clipId", "side"]))
                ))
            ), ["edits"]));

        Register("remove_clips",
            Annotate("Remove Clips", destructive: true),
            "Delete one or more clips from the active timeline in one undoable step, leaving gaps in place. Use ripple_delete_ranges to remove time ranges and close gaps, or trim_clips to shorten clip edges. Automatically expands to linked partners (removing a video clip also removes its linked audio) while skipping locked tracks; fails if all targets are locked. Returns updated timeline summary.",
            ObjectSchema(Obj(
                ("clipIds", Obj(("type", (JsonNode)"array"), ("description", (JsonNode)"Clip IDs to remove from the timeline (expands to linked partners)."), ("items", Obj(("type", (JsonNode)"string")))))
            ), ["clipIds"]));

        Register("restore_linked_audio",
            Annotate("Restore Linked Audio", idempotent: true),
            "Create missing linked audio partner clips for video clips whose source media has audio, in one undoable step without overwriting existing audio. Use link_clips to link existing clips instead. Clips that already have linked audio or lack source audio are skipped with a reason. Returns updated timeline summary and skipped notes.",
            ObjectSchema(Obj(
                ("clipIds", Obj(("type", (JsonNode)"array"), ("description", (JsonNode)"Video clip IDs to check and restore linked audio partners for."), ("items", Obj(("type", (JsonNode)"string")))))
            ), ["clipIds"]));

        Register("link_clips",
            Annotate("Link Clips", idempotent: true),
            "Link two or more clips into a shared link group in one undoable step (merging any prior groups) so moves and deletes stay synchronized. Use unlink_clips to separate them or restore_linked_audio to recreate missing audio partners. Refuses locked tracks. Returns updated timeline summary.",
            ObjectSchema(Obj(
                ("clipIds", Obj(("type", (JsonNode)"array"), ("items", Obj(("type", (JsonNode)"string"))), ("description", (JsonNode)"At least two clip IDs to link.")))
            ), ["clipIds"]));

        Register("unlink_clips",
            Annotate("Unlink Clips", idempotent: true),
            "Unlink the listed clips (and every unlocked clip sharing their link group) in one undoable step so video and audio edit independently. Use link_clips to re-link them or split_av_trim for J/L cuts while linked. Refuses locked tracks. Returns updated timeline summary.",
            ObjectSchema(Obj(
                ("clipIds", Obj(("type", (JsonNode)"array"), ("items", Obj(("type", (JsonNode)"string"))), ("description", (JsonNode)"One or more clip IDs to unlink.")))
            ), ["clipIds"]));

        Register("trim_clips",
            Annotate("Trim Clips", idempotent: true),
            "Trim the start or end edge of one or more clips to an absolute timeline frame in one undoable step. Use split_av_trim for independent video/audio J/L cuts or split_clips to divide a clip into two. Refuses locked tracks and duplicate clipIds. Returns updated timeline summary.",
            ObjectSchema(Obj(
                ("trims", Obj(
                    ("type", (JsonNode)"array"),
                    ("description", (JsonNode)"Edge trims to apply atomically."),
                    ("items", ObjectSchema(Obj(
                        ("clipId", Prop("string", "Clip ID to trim.")),
                        ("edge", Prop("string", "Which edge to move: start adjusts startFrame, durationFrames, and trimStartFrame; end adjusts durationFrames.", ["start", "end"])),
                        ("toFrame", Prop("integer", "Target absolute timeline frame for that edge."))
                    ), ["clipId", "edge", "toFrame"]))
                ))
            ), ["trims"]));

        Register("split_clips",
            Annotate("Split Clips"),
            "Split clips into two adjacent clips at one or more cut frames in one undoable step without deleting content. Pass either `splits` (per-clip cuts) OR `trackIndex` with `frames` (cut every clip on that track at those frames). Use trim_clips to shorten edges, split_av_trim for J/L cuts, or ripple_delete_ranges to cut and remove spans. Refuses locked tracks or frames outside a clip. Returns updated timeline summary with new clip IDs.",
            ObjectSchema(Obj(
                ("splits", Obj(
                    ("type", (JsonNode)"array"),
                    ("description", (JsonNode)"Explicit {clipId, atFrame} cuts. Supply either splits or (trackIndex + frames)."),
                    ("items", Obj(
                        ("type", (JsonNode)"object"),
                        ("properties", Obj(
                            ("clipId", Prop("string", "Clip ID to split.")),
                            ("atFrame", Prop("integer", "Absolute project frame strictly inside the clip."))
                        )),
                        ("required", Arr("clipId", "atFrame"))
                    ))
                )),
                ("trackIndex", Prop("integer", "Track index to cut across when using `frames` (omit when using `splits`).")),
                ("frames", Obj(("type", (JsonNode)"array"), ("description", (JsonNode)"Absolute project frames at which to split clips on `trackIndex`."), ("items", Obj(("type", (JsonNode)"integer")))))
            )));

        Register("ripple_delete_ranges",
            Annotate("Ripple Delete Ranges", destructive: true),
            "Cut one or more frame/second ranges out and close the resulting gaps in one undoable step. Give exactly one of clipId or trackIndex; use remove_clips to delete whole clips while leaving gaps, or remove_silence/remove_words for audio-driven cuts. Linked partners and multicam siblings are cut by the same frames. Other clips on sync-locked tracks are never cut: each shifts left by the ranges that end at or before its start, so one that begins inside a removed range or runs across it stays where it is (move or trim it yourself if it should follow). Timeline markers follow. Refuses before mutating if a linked clip would run into an unrelated clip, or if a sync-locked track cannot shift; the refusal names the track, and ignoreSyncLockedTracks cuts anyway and leaves that track in place. Returns updated timeline summary and removedFrames.",
            ObjectSchema(Obj(
                ("trackIndex", Prop("integer", "Track index; ranges are project frames.")),
                ("clipId", Prop("string", "Clip ID; ranges are clamped to the clip.")),
                ("ranges", Obj(
                    ("type", (JsonNode)"array"),
                    ("description", (JsonNode)"Ranges to remove, each a [start, end] pair (end > start)."),
                    ("items", Obj(
                        ("type", (JsonNode)"array"),
                        ("items", Obj(("type", (JsonNode)"number"))),
                        ("minItems", (JsonNode)2),
                        ("maxItems", (JsonNode)2)
                    ))
                )),
                ("units", Prop("string", "Ranges unit, default frames (project frames). seconds are the clip's source seconds and need clipId.", ["seconds", "frames"])),
                ("ignoreSyncLockedTracks", Obj(
                    ("type", (JsonNode)"array"),
                    ("description", (JsonNode)"Track indices to exempt from sync lock for this call only: their clips stay put instead of shifting with the cut. Use it after a refusal that names a sync-locked track. A clip linked to the cut is still cut with it."),
                    ("items", Obj(("type", (JsonNode)"integer")))
                ))
            ), ["ranges"]));

        Register("set_clip_properties",
            Annotate("Set Clip Properties", idempotent: true),
            "Apply property values to one or more clips in one undoable step; omitted fields keep their current values. Use set_keyframes for animated values or apply_color/apply_effect for grading and VFX. Timing changes (durationFrames, trimStartFrame, trimEndFrame, speed) propagate to linked partners (refused on multicam clips — use change_cam); static volume/opacity/crop/rotation clear their keyframe track. Refuses locked tracks; returns updated clips and notes.",
            ObjectSchema(Obj(
                ("clipIds", Obj(("type", (JsonNode)"array"), ("description", (JsonNode)"Clip IDs to update atomically."), ("items", Obj(("type", (JsonNode)"string"))))),
                ("durationFrames", Prop("integer", "New timeline length in frames (>= 1).")),
                ("trimStartFrame", Prop("integer", "Source frames trimmed from the start (>= 0).")),
                ("trimEndFrame", Prop("integer", "Source frames trimmed from the end (>= 0).")),
                ("speed", Prop("number", "Playback speed multiplier, 0.05 to 8. The timeline length is rescaled to keep the same source content (2x speed, half the frames), unless you also pass durationFrames. Nested timelines don't support retiming.")),
                ("volume", Prop("number", "Volume 0-1. Clears the clip's volume keyframes.")),
                ("opacity", Prop("number", "Opacity 0-1. Clears the clip's opacity keyframes.")),
                ("transform", Obj(
                    ("type", (JsonNode)"object"),
                    ("description", (JsonNode)"Partial transform; omitted fields keep their current value."),
                    ("properties", Obj(
                        ("centerX", Prop("number", "0-1 horizontal center of the clip box.")),
                        ("centerY", Prop("number", "0-1 vertical center of the clip box.")),
                        ("width", Prop("number", "0-1 width as a fraction of the canvas.")),
                        ("height", Prop("number", "0-1 height as a fraction of the canvas.")),
                        ("rotation", Prop("number", "Rotation in degrees, clockwise. Clears the clip's rotation keyframes.")),
                        ("flipHorizontal", Prop("boolean", "Mirror left to right.")),
                        ("flipVertical", Prop("boolean", "Mirror top to bottom."))
                    ))
                )),
                ("crop", Obj(
                    ("type", (JsonNode)"object"),
                    ("description", (JsonNode)"Partial edge crop insets (0-1 fractions of source; left+right < 1, top+bottom < 1). Omitted sides keep their current value; clears crop keyframes. Video/image/text clips only."),
                    ("properties", Obj(
                        ("top", Prop("number", "Top inset (0-1).")),
                        ("right", Prop("number", "Right inset (0-1).")),
                        ("bottom", Prop("number", "Bottom inset (0-1).")),
                        ("left", Prop("number", "Left inset (0-1)."))
                    ))
                )),
                ("fadeInFrames", Prop("integer", "Fade-in length in frames (>= 0; 0 clears). Clamped to available clip/transition room.")),
                ("fadeOutFrames", Prop("integer", "Fade-out length in frames (>= 0; 0 clears). Clamped to available clip/transition room.")),
                ("fadeInCurve", Prop("string", "Fade-in curve.", ["linear", "smooth", "hold"])),
                ("fadeOutCurve", Prop("string", "Fade-out curve.", ["linear", "smooth", "hold"])),
                ("enabled", Prop("boolean", "Enable or disable the clip (false skips its picture and audio without deleting it or changing opacity/volume).")),
                ("blendMode", Prop("string", "Blend mode.", [
                    "normal", "multiply", "screen", "overlay", "darken", "lighten",
                    "colorDodge", "colorBurn", "hardLight", "softLight", "difference",
                    "exclusion", "hue", "saturation", "color", "luminosity"
                ]))
            ), ["clipIds"]));

        Register("copy_clip_attributes",
            Annotate("Copy Clip Attributes", idempotent: true),
            "Copy selected attribute domains (color, effects, transform, crop, fades, audio) from one source clip onto one or more target clips in one undoable step. Use apply_color, apply_effect, or set_clip_properties to author attributes directly instead. Deep-clones mutable state, replaces the chosen domains on targets, and refuses locked target tracks. Returns updated timeline summary.",
            ObjectSchema(Obj(
                ("fromClipId", Prop("string", "Source clip ID to copy attributes from.")),
                ("toClipIds", Obj(("type", (JsonNode)"array"), ("items", Obj(("type", (JsonNode)"string"))), ("description", (JsonNode)"Target clip IDs to apply copied attributes onto."))),
                ("domains", Obj(
                    ("type", (JsonNode)"array"),
                    ("description", (JsonNode)"Attribute domains to copy."),
                    ("items", Prop("string", "Attribute domain.", ["color", "effects", "transform", "crop", "fades", "audio"]))
                ))
            ), ["fromClipId", "toClipIds", "domains"]));

        Register("set_keyframes",
            Annotate("Set Property Keyframes", idempotent: true),
            "Set animated keyframes on one property of one clip in one undoable step, replacing that property's whole keyframe track (use set_clip_properties for static values). "
            + "Frames are clip-relative (0 = the clip's first frame), so keyframes move with the clip. "
            + "Each row is [frame, ...values, interpolation?]; interpolation, toward the next keyframe, is linear, hold or smooth (default smooth). "
            + "A row with too few values is skipped; a later row for the same frame wins. "
            + "Rows by property: volume [frame, dB], a gain multiplying the static volume (0 = unchanged); "
            + "opacity [frame, 0-1], replacing the static opacity; rotation [frame, degrees clockwise]; "
            + "position [frame, x, y], the TOP-LEFT corner of the clip box in 0-1 canvas units (set_clip_properties' transform is center-based); "
            + "scale [frame, width, height], the box size as 0-1 canvas fractions, not a multiplier; "
            + "crop [frame, top, right, bottom, left], edge insets as 0-1 fractions of the source. "
            + "Active position, scale and rotation keyframes override the static transform; returns updated timeline summary.",
            ObjectSchema(Obj(
                ("clipId", Prop("string", "Clip ID.")),
                ("property", Prop("string", "Property to animate.", ["volume", "opacity", "rotation", "position", "scale", "crop"])),
                ("keyframes", Obj(
                    ("type", (JsonNode)"array"),
                    ("description", (JsonNode)"Rows of [frame, ...values, interpolation?] in the property's shape above. An empty array clears the track."),
                    ("items", Obj(
                        ("type", (JsonNode)"array"),
                        ("items", Obj(("anyOf", new JsonArray(
                            Obj(("type", (JsonNode)"number")),
                            Obj(("type", (JsonNode)"string"))))))
                    ))
                ))
            ), ["clipId", "property", "keyframes"]));

        Register("apply_layout",
            Annotate("Apply Multi-Video Layout"),
            "Arrange existing clips or media assets into a multi-video layout preset (split screen, picture-in-picture, grid) in one undoable step. Use set_clip_properties or set_keyframes for custom freeform positioning, or change_cam for multicam angle layouts. Replaces existing transforms on targeted clipIds (or creates new tracks and clips when slots use mediaRef; refuses locked tracks) and returns {layout, slots}.",
            ObjectSchema(Obj(
                ("layout", Prop("string", "Multi-video layout preset.", [
                    "full", "side_by_side", "top_bottom", "pip_bottom_right",
                    "pip_bottom_left", "pip_top_right", "pip_top_left",
                    "grid_2x2", "main_sidebar", "three_up"
                ])),
                ("slots", Obj(
                    ("type", (JsonNode)"array"),
                    ("description", (JsonNode)"Slot assignments mapping existing clipIds or mediaRef assets into the layout's cells."),
                    ("items", Obj(
                        ("type", (JsonNode)"object"),
                        ("properties", Obj(
                            ("slot", Prop("string", "Layout slot name (e.g. 'left', 'right', 'main', 'pip').")),
                            ("mediaRef", Prop("string", "Library asset ID to place into this slot (omit when targeting existing clipIds).")),
                            ("clipIds", Obj(("type", (JsonNode)"array"), ("description", (JsonNode)"Existing timeline clip IDs to position in this slot."), ("items", Obj(("type", (JsonNode)"string"))))),
                            ("anchor", Prop("string", "Coarse crop/framing anchor inside the slot.", ["center", "top", "bottom", "left", "right", "top_left", "top_right", "bottom_left", "bottom_right"])),
                            ("anchorX", Prop("number", "Fine horizontal framing offset (0-1).")),
                            ("anchorY", Prop("number", "Fine vertical framing offset (0-1)."))
                        )),
                        ("required", Arr("slot"))
                    ))
                )),
                ("startFrame", Prop("integer", "Optional timeline start frame when placing mediaRef slots.")),
                ("endFrame", Prop("integer", "Optional timeline end frame when placing mediaRef slots.")),
                ("fit", Prop("string", "How media fills each slot: 'fill' crops to cover, 'fit' letterboxes (default 'fill').", ["fill", "fit"]))
            ), ["layout", "slots"]));

        Register("suggest_crop",
            Annotate("Suggest or Apply Reframe Crop", idempotent: true),
            "Compute a centered aspect-ratio reframe for one video/image clip: the crop, and the placement that draws the cropped picture as large as the frame allows, so with the timeline's own aspect it covers the frame with no bars. Read-only preview by default (apply=false); set apply=true to overwrite the clip's crop, position and size in one undoable step (rotation and flips stay; position, scale and crop keyframes are cleared; use set_clip_properties for custom asymmetric insets). targetAspect defaults to the active timeline's aspect ratio. Returns {crop, transform, targetAspect, applied}.",
            ObjectSchema(Obj(
                ("clipId", Prop("string", "Video or image clip ID to analyze/reframe.")),
                ("targetAspect", Prop("number", "Target width/height ratio (> 0, e.g. 0.5625 for 9:16). Defaults to the active timeline's aspect ratio.")),
                ("apply", Prop("boolean", "When true, writes the suggested crop and placement onto the clip in one undo step (default false, preview only)."))
            ), ["clipId"]));

        Register("sync_clips",
            Annotate("Sync Clips to Reference"),
            "Align one or more target clips to a reference clip by shifting target start frames on the timeline in one undoable step (audio waveform correlation or timecode). Use move_clips for manual frame shifts, link_clips to lock clips together afterward, or manage_multicam to build a full multicam group. Linked partners move with each shifted clip; targets below minConfidence are reported in failed without moving. Returns {referenceClipId, synced, shiftedFrames, failed}.",
            ObjectSchema(Obj(
                ("referenceClipId", Prop("string", "Reference clip ID whose timing stays fixed.")),
                ("targetClipId", Prop("string", "Single target clip ID to align (alternative to targetClipIds).")),
                ("targetClipIds", Obj(("type", (JsonNode)"array"), ("description", (JsonNode)"Target clip IDs to align to referenceClipId (alternative to targetClipId)."), ("items", Obj(("type", (JsonNode)"string"))))),
                ("mode", Prop("string", "Alignment method (default 'auto': tries timecode then audio).", ["auto", "audio", "timecode"])),
                ("searchWindowSeconds", Prop("number", "Maximum audio correlation search offset in seconds.")),
                ("minConfidence", Prop("number", "Minimum audio match confidence (0-1) required to shift a target clip."))
            ), ["referenceClipId"]));

        Register("manage_multicam",
            Annotate("Manage Multicam Group"),
            "Create a synchronized multicam group from library media or ungroup an existing multicam group in one undoable step. Supply either `create` or `ungroup`, not both; use get_multicam to inspect a group and change_cam to switch camera angles. `ungroup` strips multicam metadata while preserving all underlying timeline clips. Returns the groupId, members, and track indexes (or ungrouped status).",
            ObjectSchema(Obj(
                ("create", Obj(
                    ("type", (JsonNode)"object"),
                    ("description", (JsonNode)"Create a new synced multicam group from library assets (mutually exclusive with ungroup)."),
                    ("properties", Obj(
                        ("name", Prop("string", "Group display name.")),
                        ("master", Prop("string", "Master mediaRef (default first camera).")),
                        ("startFrame", Prop("integer", "Timeline start frame for placement (default 0).")),
                        ("searchWindowSeconds", Prop("number", "Audio sync search window in seconds.")),
                        ("members", Obj(
                            ("type", (JsonNode)"array"),
                            ("description", (JsonNode)"Camera angle and/or audio mic assets to include in the multicam group."),
                            ("items", Obj(
                                ("type", (JsonNode)"object"),
                                ("properties", Obj(
                                    ("mediaRef", Prop("string", "Library asset ID.")),
                                    ("kind", Prop("string", "Member role in the multicam group.", ["angle", "mic", "both"])),
                                    ("angleLabel", Prop("string", "Angle label referenced by change_cam.")),
                                    ("offsetSeconds", Prop("number", "Optional pinned sync offset in seconds."))
                                )),
                                ("required", Arr("mediaRef", "kind"))
                            ))
                        ))
                    ))
                )),
                ("ungroup", Obj(
                    ("type", (JsonNode)"object"),
                    ("description", (JsonNode)"Strip multicam grouping metadata without deleting timeline clips (mutually exclusive with create)."),
                    ("properties", Obj(
                        ("groupId", Prop("string", "Multicam group id from get_multicam."))
                    )),
                    ("required", Arr("groupId"))
                ))
            )));

        Register("change_cam",
            Annotate("Switch Multicam Camera"),
            "Switch an existing multicam group's active camera angle (or multi-angle layout) over timeline frame ranges in one undoable step. Requires an existing group (create one with manage_multicam; read angle labels with get_multicam). Overwrites prior angle switches inside each range (and recreates multi-angle overlay clips); pass either groupId or any clipId in the group. Full-frame: {range, angle}; multi-angle overlay: {range, layout, angles}. Returns {groupId, switched, cutsMerged, overlayClipIds, program, clamped, skipped}.",
            ObjectSchema(Obj(
                ("groupId", Prop("string", "Multicam group id from get_multicam (alternative to clipId).")),
                ("clipId", Prop("string", "Any clip ID in the multicam group (alternative to groupId).")),
                ("entries", Obj(
                    ("type", (JsonNode)"array"),
                    ("description", (JsonNode)"Ordered camera switch or multi-angle layout instructions over timeline frame ranges."),
                    ("items", Obj(
                        ("type", (JsonNode)"object"),
                        ("properties", Obj(
                            ("range", Obj(("type", (JsonNode)"array"), ("description", (JsonNode)"Half-open [startFrame, endFrame] timeline range for this camera switch."), ("items", Obj(("type", (JsonNode)"integer"))))),
                            ("angle", Prop("string", "angleLabel for full-frame switch (from get_multicam).")),
                            ("layout", Prop("string", "Multi-angle layout (not full). angleLabels fill slots in order.", [
                                "side_by_side", "top_bottom", "pip_bottom_right", "pip_bottom_left",
                                "pip_top_right", "pip_top_left", "grid_2x2", "main_sidebar", "three_up"
                            ])),
                            ("angles", Obj(
                                ("type", (JsonNode)"array"),
                                ("items", Prop("string", "angleLabel in slot order; first is program/main.")),
                                ("description", (JsonNode)"Required with layout. Fewer than slots leaves cells empty.")
                            ))
                        )),
                        ("required", Arr("range"))
                    ))
                ))
            ), ["entries"]));

        Register("get_multicam",
            Annotate("Get Multicam Group", readOnly: true, idempotent: true),
            "Inspect an existing multicam group's member angles, program cut rows, and track indexes. Read-only; use manage_multicam to create or ungroup, and change_cam to switch angles. Identify the group by groupId or clipId (groupId takes precedence if both are passed; omits default to the sole group when only one exists). Returns {groupId, name, members, program, trackIndexes}.",
            ObjectSchema(Obj(
                ("groupId", Prop("string", "Multicam group id (takes precedence over clipId).")),
                ("clipId", Prop("string", "Any clip ID belonging to the group (alternative to groupId).")),
                ("startFrame", Prop("integer", "Optional program window start frame.")),
                ("endFrame", Prop("integer", "Optional program window end frame."))
            )));

        Register("undo",
            Annotate("Undo Agent Edit"),
            "Undo the most recent edit made by the assistant (one call reverts one full tool call). Never touches the user's own manual edits and refuses if the latest change wasn't the assistant's; use redo to re-apply an undone assistant edit. Returns undoneAction; re-read get_timeline before editing again.",
            ObjectSchema());

        Register("redo",
            Annotate("Redo Agent Edit"),
            "Re-apply the assistant's most recently undone tool call. Use undo to revert an assistant edit; refuses if the most recently undone change was the user's or no redo entry is available. Returns the re-applied action summary.",
            ObjectSchema());

        // --- Transcript ---
        Register("get_transcript",
            Annotate("Get Timeline Transcript", readOnly: true, idempotent: true),
            "Return the spoken transcript of the active timeline in project frames using packaged on-device Whisper (cached on disk, read-only). Use inspect_media for a single library asset's source-seconds transcript, remove_words to cut speech, or add_captions to place caption clips. Returns timed segments or words with frame indices.",
            ObjectSchema(Obj(
                ("startFrame", Prop("integer", "Optional window start frame.")),
                ("endFrame", Prop("integer", "Optional window end frame.")),
                ("clipId", Prop("string", "Optional clip ID filter.")),
                ("trackIndex", Prop("integer", "Transcribe only this audio/video track index.")),
                ("granularity", Prop("string", "Return word-level or segment-level entries (default 'segments').", ["words", "segments"])),
                ("language", Prop("string", "Optional BCP-47 language tag (e.g. 'en')."))
            )));

        Register("remove_words",
            Annotate("Remove Spoken Words", destructive: true),
            "Ripple-delete spoken words from the active timeline by transcript word indices or text phrases in one undoable step. Call get_transcript with granularity='words' first to inspect indices; use remove_silence for quiet pauses or ripple_delete_ranges for arbitrary frame spans. Supply either `words` or `matches` (not both); linked audio/video partners are cut together, other clips on sync-locked tracks are never cut and shift left by the cuts that end at or before their start (one that begins inside a cut or runs across it stays put), and a locked or blocked track refuses before mutating (the refusal names it). Returns {removedWords, removedFrames, removedText, cutAggressiveness, indicesIgnored}.",
            ObjectSchema(Obj(
                ("words", Obj(
                    ("type", (JsonNode)"array"),
                    ("description", (JsonNode)"Words to remove by get_transcript index: a single index (42) or an inclusive [start, end] span ([12, 18]). Use words or matches, not both."),
                    ("items", Obj(("anyOf", new JsonArray(
                        Obj(("type", (JsonNode)"integer")),
                        Obj(
                            ("type", (JsonNode)"array"),
                            ("items", Obj(("type", (JsonNode)"integer"))),
                            ("minItems", (JsonNode)2),
                            ("maxItems", (JsonNode)2)
                        )))))
                )),
                ("matches", Obj(("type", (JsonNode)"array"), ("description", (JsonNode)"Literal word or phrase strings to match in the transcript and ripple-cut (mutually exclusive with words)."), ("items", Obj(("type", (JsonNode)"string"))))),
                ("cutAggressiveness", Prop("string", "How tightly to trim around removed words (default 'balanced').", ["tight", "balanced", "loose"])),
                ("language", Prop("string", "Optional BCP-47 language tag for on-device Whisper."))
            )));

        Register("remove_silence",
            Annotate("Remove Silence", destructive: true),
            "Ripple-delete quiet, speech-free dead-air spans from the active timeline's audio (and linked video partners) in one undoable step. Dead air is where on-device speech detection hears no speech and the level sits well under the recording's own speech (12 dB under it, kept between -40 and -22 dBFS), so a quiet voice is not cut. Use remove_words to cut specific spoken phrases or ripple_delete_ranges for manual spans. Pass dryRun=true to preview detected silence ranges without modifying the timeline or undo stack. Other clips on sync-locked tracks are never cut: each shifts left by the dead air that ends at or before its start, so one that begins inside a removed section or runs across it stays where it is. Refuses if a linked clip would run into an unrelated clip or a sync-locked track cannot shift. Returns {ranges, totalRemovedFrames, sectionsFound, trackIndex}.",
            ObjectSchema(Obj(
                ("minPauseMs", Prop("number", "Minimum quiet pause length in milliseconds (default 500, >= 0). Shorter pauses are preserved.")),
                ("paddingMs", Prop("number", "Speech-side padding kept on each side of a cut in milliseconds (default 150, >= 0).")),
                ("thresholdDb", Prop("number", "Optional fixed quiet level in dBFS, replacing the one taken from the recording's speech. Detected speech is kept at any level.")),
                ("trackIndex", Prop("integer", "Optional track index to cut (plus its linked partners). Omit to auto-select the track with the most silence.")),
                ("dryRun", Prop("boolean", "When true, returns {ranges, totalRemovedFrames, sectionsFound, trackIndex} without modifying the timeline or undo stack."))
            )));

        Register("detect_beats",
            Annotate("Detect Musical Beats", readOnly: true, idempotent: true),
            "Detect musical tempo (BPM), beats, and downbeats in a media asset's audio on-device. Read-only and free of credits; use inspect_audio for loudness/peak metrics or detect_audio_moments for excitement spikes. Requires an online audio or video asset (images and offline assets fail). Returns BPM, beat timestamps, and downbeat timestamps in source seconds (optionally windowed by startSeconds/endSeconds).",
            ObjectSchema(Obj(
                ("mediaRef", Prop("string", "Audio or video library asset ID from get_media.")),
                ("startSeconds", Prop("number", "Optional source-time window start in seconds.")),
                ("endSeconds", Prop("number", "Optional source-time window end in seconds."))
            ), ["mediaRef"]));

        // Moment detection ---
        Register("detect_shot_cuts",
            Annotate("Detect Shot Cuts", destructive: true),
            "Detect hard cuts and fades in a video asset or on the active timeline on-device (cached by media hash). Read-only unless writeMarkers=true, which writes or replaces 'shot_cut' markers in one undoable step without cutting any clips; use detect_audio_moments for loudness spikes or find_similar_frames for visual matches. Returns scored cut/fade timestamps and counts.",
            ObjectSchema(Obj(
                ("mediaRef", Prop("string", "Video asset ID to analyze. Omit (or pass timeline: true) to analyze the active timeline. Mutually exclusive with timeline: true.")),
                ("timeline", Prop("boolean", "Analyze the active timeline when true (default when mediaRef is omitted). Mutually exclusive with mediaRef.")),
                ("sensitivity", Prop("number", "Adaptive detection sensitivity from 0 to 1 (default 0.5; higher detects subtler cuts).")),
                ("threshold", Prop("number", "Optional explicit cut-difference threshold from 0 to 1 overriding sensitivity.")),
                ("includeFades", Prop("boolean", "Include fades and dissolves in addition to hard cuts (default true).")),
                ("minScore", Prop("number", "Minimum normalized score (0-1) required to keep a detected moment (default 0).")),
                ("maxResults", Prop("integer", "Optional maximum number of top-scored moments to return (1-2000).")),
                ("writeMarkers", Prop("boolean", "When true, writes scored 'shot_cut' markers onto the active timeline without cutting clips (default false).")),
                ("replaceExistingKind", Prop("boolean", "When writeMarkers is true, replaces prior 'shot_cut' markers in one undo step without touching manual markers or other kinds (default true)."))
            )));

        Register("detect_audio_moments",
            Annotate("Detect Audio Moments", destructive: true),
            "Detect loudness-jump excitement moments in an audio/video asset or per track on the active timeline on-device (cached by media hash). Read-only unless writeMarkers=true, which writes or replaces 'audio_moment' range markers in one undoable step without cutting clips; use inspect_audio for overall LUFS/peak measurement or detect_beats for musical tempo. Returns scored ranges per track.",
            ObjectSchema(Obj(
                ("mediaRef", Prop("string", "Audio or video asset ID to analyze. Omit (or pass timeline: true) to analyze the active timeline. Mutually exclusive with timeline: true and trackIndex.")),
                ("timeline", Prop("boolean", "Analyze the active timeline when true (default when mediaRef is omitted). Mutually exclusive with mediaRef.")),
                ("trackIndex", Prop("integer", "Optional audio track index on the active timeline to analyze alone. Mutually exclusive with mediaRef.")),
                ("perTrack", Prop("boolean", "When analyzing the timeline without trackIndex, score each audio track separately (true, default) or as one combined mix (false).")),
                ("minScore", Prop("number", "Minimum normalized score (0-1) required to keep a detected moment (default 0.25).")),
                ("minDurationSeconds", Prop("number", "Minimum audio moment duration in seconds (>= 0, default 0.4).")),
                ("mergeGapSeconds", Prop("number", "Merge adjacent peaks separated by at most this many seconds (>= 0, default 1.0).")),
                ("maxResults", Prop("integer", "Optional maximum number of top-scored moments to return (1-2000).")),
                ("writeMarkers", Prop("boolean", "When true, writes scored 'audio_moment' range markers onto the active timeline without cutting clips (default false).")),
                ("replaceExistingKind", Prop("boolean", "When writeMarkers is true, replaces prior 'audio_moment' markers in one undo step without touching manual markers or other kinds (default true)."))
            )));

        Register("find_similar_frames",
            Annotate("Find Similar Frames", destructive: true),
            "Find frames visually similar to a reference image or library frame across one asset, the active timeline, or all visual library media on-device via SigLIP 2 (with perceptual-hash fallback, cached by media hash). Read-only unless writeMarkers=true, which writes or replaces 'visual_match' markers in one undoable step without cutting clips; use search_media for text queries. Returns scored match ranges.",
            ObjectSchema(Obj(
                ("mediaRef", Prop("string", "Optional target visual asset ID. Omit both mediaRef and timeline to search all locally available visual media. Mutually exclusive with timeline: true.")),
                ("timeline", Prop("boolean", "When true, searches visual clips placed on the active timeline and reports timeline frames. Mutually exclusive with mediaRef.")),
                ("exampleMediaRef", Prop("string", "Library video or image asset ID supplying the example frame. Supply exactly one of exampleMediaRef or exampleImagePath.")),
                ("exampleTimeSeconds", Prop("number", "Source timestamp in seconds within exampleMediaRef (>= 0, default 0). Cannot be combined with exampleImagePath.")),
                ("exampleImagePath", Prop("string", "Absolute local path to a reference image file. Mutually exclusive with exampleMediaRef/exampleTimeSeconds. Requires user consent in In-App Chat and external MCP Ask mode.")),
                ("minScore", Prop("number", "Optional minimum normalized similarity score (0-1).")),
                ("sampleFps", Prop("number", "Frame sampling rate in frames per second (0.1-10, default 2.0).")),
                ("maxResults", Prop("integer", "Optional maximum number of top-scored match ranges to return (1-500).")),
                ("writeMarkers", Prop("boolean", "When true, writes scored 'visual_match' markers onto the active timeline without cutting clips (default false).")),
                ("replaceExistingKind", Prop("boolean", "When writeMarkers is true, replaces prior 'visual_match' markers in one undo step without touching manual markers or other kinds (default true)."))
            )));

        // --- Text & captions ---
        Register("add_texts",
            Annotate("Add Text Clips"),
            "Create one or more styled title or overlay text clips on the active timeline in one undoable step. Use add_captions for speech-synced subtitles, update_text to edit existing text clips, or add_clips for video/audio/image media. Either set trackIndex on every entry (unlocked video tracks) or omit trackIndex on every entry to auto-create a shared new top video track; refuses mixed trackIndex or overlapping spans (never overwrites). Returns updated timeline summary and created clip IDs.",
            ObjectSchema(Obj(
                ("entries", Obj(
                    ("type", (JsonNode)"array"),
                    ("description", (JsonNode)"One or more text clips to create atomically (each requires startFrame, endFrame, and content)."),
                    ("items", ObjectSchema(
                        Merge(
                            Obj(
                                ("trackIndex", Prop("integer", "Optional unlocked video track index. Set on every entry or omit on every entry to auto-create a shared top video track.")),
                                ("startFrame", Prop("integer", "Inclusive start frame in project frames (>= 0).")),
                                ("endFrame", Prop("integer", "Exclusive end frame in project frames (> startFrame).")),
                                ("content", Prop("string", "Visible text string to render.")),
                                ("transform", Obj(
                                    ("type", (JsonNode)"object"),
                                    ("description", (JsonNode)"Optional 0-1 normalized canvas box placement (centerX, centerY, width, height)."),
                                    ("properties", TextBoxTransformProperties())
                                ))
                            ),
                            TextStyleProperties(),
                            TextAnimationProperties()
                        ),
                        ["startFrame", "endFrame", "content"]
                    ))
                ))
            ), ["entries"]));

        Register("update_text",
            Annotate("Update Text Clips", idempotent: true),
            "Update existing text clips or a captionGroupId in one undoable step; use add_texts to create new titles or apply_style to apply a saved style preset. "
            + "BATCH MODE (for translating, rewriting, fixing spelling, or restyling multiple caption/text clips): "
            + "call get_timeline with captionDetail:true, then pass entries: [{clipId, content?, transform?, ...style, animation?, highlightColor?, ...}] in ONE update_text call so 60-200+ caption clips update atomically in a single undo step instead of per-clip calls. "
            + "Use either entries OR (clipIds / captionGroupId with top-level patch fields), not both. Returns updated timeline summary.",
            ObjectSchema(
                Merge(
                    Obj(
                        ("entries", Obj(
                            ("type", (JsonNode)"array"),
                            ("description", (JsonNode)"Batch per-clip updates applied atomically in one undo step (handles 200+ caption clips in a single call). Cannot be combined with clipIds, captionGroupId, or top-level text fields."),
                            ("items", ObjectSchema(
                                Merge(
                                    Obj(
                                        ("clipId", Prop("string", "Text clip ID to update.")),
                                        ("content", Prop("string", "Replacement text.")),
                                        ("transform", Obj(
                                            ("type", (JsonNode)"object"),
                                            ("description", (JsonNode)"Optional 0-1 normalized canvas box placement (centerX, centerY, width, height)."),
                                            ("properties", TextBoxTransformProperties())
                                        ))
                                    ),
                                    TextStyleProperties(),
                                    TextAnimationProperties()
                                ),
                                ["clipId"]
                            ))
                        )),
                        ("clipIds", Obj(("type", (JsonNode)"array"), ("description", (JsonNode)"Text clip IDs to patch with the top-level fields (mutually exclusive with entries)."), ("items", Obj(("type", (JsonNode)"string"))))),
                        ("captionGroupId", Prop("string", "Caption group ID to patch all clips in that group (mutually exclusive with entries).")),
                        ("content", Prop("string", "Replacement text applied to targeted clips.")),
                        ("transform", Obj(
                            ("type", (JsonNode)"object"),
                            ("description", (JsonNode)"Optional 0-1 normalized canvas box placement applied to targeted clips."),
                            ("properties", TextBoxTransformProperties())
                        ))
                    ),
                    TextStyleProperties(),
                    TextAnimationProperties()
                )
            ));

        Register("add_captions",
            Annotate("Add Captions"),
            "Generate timed caption text clips on the active timeline in one undoable step, either by transcribing spoken audio on-device with Whisper (free, no credits) or by placing cues from an imported SRT/VTT asset via subtitleMediaRef (exclusive with all other arguments). Use add_texts for manual titles, update_text to edit existing captions, or get_transcript to read speech without adding clips. Creates a new captionGroupId without replacing existing captions (trackIndex overrides speech-track auto-detection). Returns {captionsCreated, captionGroupId, transcriptionSource, skipped}.",
            ObjectSchema(
                Merge(
                    Obj(
                        ("language", Prop("string", "Optional BCP-47 language tag for on-device Whisper (e.g. 'en').")),
                        ("transform", Obj(
                            ("type", (JsonNode)"object"),
                            ("description", (JsonNode)"Optional caption box position and rotation on the 0-1 normalized canvas."),
                            ("properties", Obj(
                                ("centerX", Prop("number", "Horizontal center on the 0-1 normalized canvas (default 0.5).")),
                                ("centerY", Prop("number", "Vertical center on the 0-1 normalized canvas (0 = top, 1 = bottom).")),
                                ("rotation", Prop("number", "Rotation in degrees, clockwise."))
                            ))
                        )),
                        ("textCase", Prop("string", "Caption letter casing (default 'auto').", ["auto", "upper", "lower"])),
                        ("censorProfanity", Prop("boolean", "Rejected on Windows Whisper (Apple Speech only).")),
                        ("removeFillerWords", Prop("boolean", "Omit hesitation words such as um and uh from generated captions (default false). Keeps the source transcript intact.")),
                        ("maxWords", Prop("integer", "Maximum words per caption clip (>= 1).")),
                        ("maxCharacters", Prop("integer", "Maximum characters per caption clip (>= 1).")),
                        ("maximumGapSeconds", Prop("number", "Close gaps up to this many seconds (0-2, default 0.5).")),
                        ("trackIndex", Prop("integer", "Caption only this audio/video track index instead of auto-detecting the track with the most speech.")),
                        ("subtitleMediaRef", Prop("string", "SRT/VTT library asset ID to place as captions. Cannot be combined with any other argument."))
                    ),
                    TextStyleProperties(),
                    TextAnimationProperties()
                )
            ));

        Register("list_fonts",
            Annotate("List System Fonts", readOnly: true, idempotent: true),
            "List installed DirectWrite system font family names available for text clips and captions (fontName in add_texts, update_text, add_captions, save_text_style). Read-only and machine-local. Returns {fonts: [...]}.",
            ObjectSchema());

        // --- Color & effects ---
        Register("add_adjustment_layer",
            Annotate("Add Adjustment Layer"),
            "Create one adjustment layer over all lower video tracks in one undoable step. Use the returned clipId with apply_color or apply_effect to change the composite, or set_clip_properties for opacity and blend mode. Omit trackIndex for a new top track. Refuses overlaps and locked tracks. Returns clipId and the timeline changes.",
            ObjectSchema(Obj(
                ("startFrame", Prop("integer", "First affected timeline frame, zero or greater.")),
                ("endFrame", Prop("integer", "Exclusive end of the adjustment, greater than startFrame.")),
                ("trackIndex", Prop("integer", "Optional zero-based index of an unlocked video track with space for the entire layer."))
            ), ["startFrame", "endFrame"]));

        Register("apply_color",
            Annotate("Apply Color Grade", idempotent: true),
            "Author, merge, or reset a color grade on one or more video/image clips in one undoable step. Use inspect_color to measure scopes first or apply_effect for non-color effects. Individual knobs merge into each clip's current grade (set reset=true to clear prior color adjustments first, or pass `color` alone to replace the entire grade; hueCurves replaces existing hue curves). Refuses audio/text clips and locked tracks. Returns updated timeline summary.",
            ObjectSchema(Obj(
                ("clipIds", Obj(("type", (JsonNode)"array"), ("description", (JsonNode)"Video or image clip IDs to grade atomically."), ("items", Obj(("type", (JsonNode)"string"))))),
                ("reset", Prop("boolean", "When true, clears existing color adjustments before applying any supplied knobs (cannot be combined with `color`).")),
                ("color", Obj(("type", (JsonNode)"object"), ("description", (JsonNode)"Complete grade object to paste and replace the clip's existing color stack (cannot be combined with individual knobs or reset)."))),
                ("exposure", Prop("number", $"EV, {EffectRange("color.exposure", "ev")} (0 = neutral).")),
                ("contrast", Prop("number", $"{EffectRange("color.contrast", "amount")} (1 = neutral).")),
                ("saturation", Prop("number", $"{EffectRange("color.saturation", "amount")} (1 = neutral, 0 = grey).")),
                ("vibrance", Prop("number", $"{EffectRange("color.vibrance", "amount")} (0 = neutral).")),
                ("temperature", Prop("number", $"Kelvin, {EffectRange("color.temperature", "temperature")}; higher is warmer, 6500 (D65) is no shift.")),
                ("tint", Prop("number", $"{EffectRange("color.temperature", "tint")}; positive is greener, negative more magenta.")),
                ("highlights", Prop("number", $"{EffectRange("color.highlightsShadows", "highlights")} (0 = neutral).")),
                ("shadows", Prop("number", $"{EffectRange("color.highlightsShadows", "shadows")} (0 = neutral).")),
                ("blacks", Prop("number", $"Black point, {EffectRange("color.blacksWhites", "blacks")} (0 = neutral).")),
                ("whites", Prop("number", $"White point, {EffectRange("color.blacksWhites", "whites")} (0 = neutral).")),
                ("shadowsHue", Prop("number", "Shadow color push hue, degrees 0-360 (0 red, 120 green, 240 blue). Use with shadowsAmount.")),
                ("shadowsAmount", Prop("number", "Shadow color push strength, 0-1 (0 = none).")),
                ("shadowsLum", Prop("number", $"Shadow lift, {EffectRange("color.wheels", "lift_m")} (0 = neutral).")),
                ("midsHue", Prop("number", "Midtone color push hue, degrees 0-360. Use with midsAmount.")),
                ("midsAmount", Prop("number", "Midtone color push strength, 0-1 (0 = none).")),
                ("midsGamma", Prop("number", $"Midtone gamma, {EffectRange("color.wheels", "gamma_m")} (1 = neutral).")),
                ("highsHue", Prop("number", "Highlight color push hue, degrees 0-360. Use with highsAmount.")),
                ("highsAmount", Prop("number", "Highlight color push strength, 0-1 (0 = none).")),
                ("highsGain", Prop("number", $"Highlight gain, {EffectRange("color.wheels", "gain_m")} (1 = neutral).")),
                ("masterCurve", Merge(CurvePoints(), Obj(("description", (JsonNode)"Luma tone curve: [x, y] points, input to output, 0-1.")))),
                ("redCurve", Merge(CurvePoints(), Obj(("description", (JsonNode)"Red channel curve: [x, y] points 0-1.")))),
                ("greenCurve", Merge(CurvePoints(), Obj(("description", (JsonNode)"Green channel curve: [x, y] points 0-1.")))),
                ("blueCurve", Merge(CurvePoints(), Obj(("description", (JsonNode)"Blue channel curve: [x, y] points 0-1.")))),
                ("hueCurves", Obj(
                    ("type", (JsonNode)"object"),
                    ("description", (JsonNode)"Secondary correction by source hue; replaces any existing hue curves."),
                    ("properties", Obj(
                        ("targets", Obj(
                            ("type", (JsonNode)"array"),
                            ("description", (JsonNode)"Per-hue secondary color target adjustments."),
                            ("items", ObjectSchema(Obj(
                                ("targetHue", Prop("number", "Source hue to act on, degrees 0-360.")),
                                ("hueShift", Prop("number", "Hue rotation, -30..30 degrees.")),
                                ("satScale", Prop("number", "Saturation multiplier, 0..2 (1 = neutral).")),
                                ("lumShift", Prop("number", "Lightness shift, -0.5..0.5."))
                            ), ["targetHue"]))
                        ))
                    ))
                )),
                ("lut", Obj(
                    ("type", (JsonNode)"object"),
                    ("description", (JsonNode)"Optional .cube 3D LUT file and blend intensity."),
                    ("properties", Obj(
                        ("path", Prop("string", "Path to a .cube LUT file.")),
                        ("strength", Prop("number", $"Mix, {EffectRange("color.lut", "intensity")} (default 1)."))
                    ))
                ))
            ), ["clipIds"]));

        Register("apply_effect",
            Annotate("Apply Video Effects", destructive: true, idempotent: true),
            "Add, update, or remove non-color visual effects on video/image clips in one undoable step (use apply_color for color grading or list_effects to inspect schemas). "
            + "Merges by type: each effect you pass is added or updated, others stay; optional position sets the final stack index. Params are clamped to their range; omitted ones keep their current value or default. An unknown param or a color.* type is refused. "
            + "Effects, type (name): param min..max (default): " + EffectCatalog() + ". Returns updated timeline summary.",
            ObjectSchema(Obj(
                ("clipIds", Obj(("type", (JsonNode)"array"), ("description", (JsonNode)"Video or image clip IDs to modify atomically."), ("items", Obj(("type", (JsonNode)"string"))))),
                ("effects", Obj(
                    ("type", (JsonNode)"array"),
                    ("description", (JsonNode)"Effect entries to add or update by type ID."),
                    ("items", ObjectSchema(Obj(
                        ("type", Prop("string", "Effect type ID from the list above.")),
                        ("params", Obj(("type", (JsonNode)"object"), ("description", (JsonNode)"Param values keyed by name."))),
                        ("enabled", Prop("boolean", "Default true; false bypasses the effect without removing it.")),
                        ("position", Prop("integer", "Optional zero-based final index. Omit to keep an existing effect where it is, or to insert a new effect at its catalog position."))
                    ), ["type"]))
                )),
                ("remove", Obj(("type", (JsonNode)"array"), ("items", Obj(("type", (JsonNode)"string"))), ("description", (JsonNode)"Effect type IDs to delete from the clips.")))
            ), ["clipIds"]));

        Register("apply_mask",
            Annotate("Apply Masks", destructive: true),
            "Add, update or remove masks on video/image/sequence/Lottie clips in one undoable step. A clip mask limits where the clip is visible (cut a picture-in-picture into a circle); "
            + "with effect set, the masks limit that effect to a region instead (grade only a face, or blur.mosaic over a username to redact it: add the effect with apply_effect first). "
            + "Geometry is in the clip's own uncropped picture, 0-1 across it, so a mask follows the content when the clip moves, scales or is cropped. "
            + "Masks combine in order: add (union), subtract, intersect. Masks are Temno-only: the Mac app plays masked clips unmasked and skips blur.mosaic. "
            + "Refuses invalid shapes and locked tracks. Returns addedMasks [{clipId, maskId}] and the updated timeline summary; get_timeline lists each clip's masks.",
            ObjectSchema(Obj(
                ("clipIds", Obj(("type", (JsonNode)"array"), ("description", (JsonNode)"Clip IDs to modify atomically."), ("items", Obj(("type", (JsonNode)"string"))))),
                ("effect", Prop("string", "Optional effect ID, or effect type such as blur.mosaic (the first one on each clip). The masks go on that effect instead of the clip.")),
                ("add", Obj(("type", (JsonNode)"array"), ("description", (JsonNode)"New masks, appended in order."), ("items", MaskSchema(requireId: false)))),
                ("update", Obj(("type", (JsonNode)"array"), ("description", (JsonNode)"Changes to existing masks by id; omitted fields keep their value. The shape cannot change."), ("items", MaskSchema(requireId: true)))),
                ("remove", Obj(("type", (JsonNode)"array"), ("items", Obj(("type", (JsonNode)"string"))), ("description", (JsonNode)"Mask IDs to delete, or \"all\".")))
            ), ["clipIds"]));

        Register("list_effects",
            Annotate("List Built-in Effects", readOnly: true, idempotent: true),
            "List every built-in effect with its ID, display name, category, target tool (apply_effect or apply_color), and parameter schemas (key, min, max, default) from EffectRegistry. Read-only; call before apply_effect or apply_color when verifying supported parameter keys and ranges.",
            ObjectSchema());

        Register("inspect_color",
            Annotate("Inspect Color Scopes", readOnly: true, idempotent: true),
            "Measure numeric color scopes (lumaBlack, lumaWhite, lumaMean, warmCool, greenMagenta, saturation) of a graded timeline clip or raw media asset, and optionally compare against a reference asset. Read-only; use inspect_timeline to visually view a rendered PNG frame or apply_color to adjust the grade. Supply clipId or mediaRef (required; omit atFrame to sample the clip's midpoint). Returns {subject, lumaBlack, lumaWhite, lumaMean, warmCool, greenMagenta, saturation, referenceGap?}.",
            ObjectSchema(Obj(
                ("clipId", Prop("string", "Placed timeline clip ID to measure after its color grade (supply clipId or mediaRef).")),
                ("mediaRef", Prop("string", "Library media asset ID to measure ungraded source frames (supply clipId or mediaRef).")),
                ("atFrame", Prop("integer", "Optional project frame (with clipId) or source frame (with mediaRef); defaults to the subject's midpoint.")),
                ("reference", Prop("string", "Optional reference mediaRef to compute delta scope values in referenceGap."))
            )));

        Register("inspect_audio",
            Annotate("Inspect Audio Loudness", readOnly: true, idempotent: true),
            "Measure loudness and peak metrics of the audible timeline mix (before master limiting), or one clip, audio track, or source asset. Read-only; use detect_beats for musical tempo, detect_audio_moments for excitement peaks, or duck_audio/denoise_audio to modify audio. Returns LUFS, loudness range, RMS, true peak, clipping, silence spans, and optional compareTrackIndex RMS difference over a half-open frame range.",
            ObjectSchema(Obj(
                ("clipId", Prop("string", "Measure this placed clip using its mix settings. A video clip selects its linked audio.")),
                ("mediaRef", Prop("string", "Measure the unedited source using the project frame rate and source-relative frames.")),
                ("trackIndex", Prop("integer", "Measure this audio lane alone. Omit all selectors for the full timeline.")),
                ("compareTrackIndex", Prop("integer", "Concurrent music bed lane. Requires a distinct dialogue trackIndex. Reports the median active-window RMS difference in dB.")),
                ("startFrame", Prop("integer", "First frame to measure (inclusive). Defaults to the start of the selected subject.")),
                ("endFrame", Prop("integer", "First frame after the range. Defaults to the end of the selected subject."))
            )));

        Register("denoise_audio",
            Annotate("Denoise Audio Clips", idempotent: true),
            "Enable, adjust, or disable non-destructive Windows audio noise reduction on one or more audio clips in one undoable step (applied at decode time; never modifies source files). Use duck_audio to lower background music under dialogue, inspect_audio to measure loudness, or remove_silence to cut dead air. Refuses non-audio clips (such as video clips), missing clipIds, or locked tracks. Returns {enabled, strength, clips} plus updated timeline summary.",
            ObjectSchema(Obj(
                ("clipIds", Obj(("type", (JsonNode)"array"), ("description", (JsonNode)"Audio clip IDs to apply or toggle non-destructive denoise on (audio clips only)."), ("items", Obj(("type", (JsonNode)"string"))))),
                ("strength", Prop("number", "Noise-reduction amount from 0 (none) to 1 (strongest).")),
                ("enabled", Prop("boolean", "True activates denoise on the listed clips; false bypasses it without deleting the clip."))
            ), ["clipIds"]));

        Register("duck_audio",
            Annotate("Duck Background Audio", idempotent: true),
            "Write non-destructive attack/release volume-ducking keyframes on clips in a background audio track wherever clips on voiceTrack are audible, in one undoable step. Use denoise_audio for noise cleanup or set_keyframes for custom volume curves. Replaces existing volume keyframes on the ducked background clips; fails if track indices are out of range or tracks are locked. Returns {voiceTrack, bgTrack, reductionDb, attack, release, source, voiceIntervals, clipsDucked}.",
            ObjectSchema(Obj(
                ("voiceTrack", Prop("integer", "Audio or video track index carrying the dialogue/voice clips.")),
                ("bgTrack", Prop("integer", "Background music/ambience audio track index to attenuate under voice.")),
                ("reductionDb", Prop("number", "Attenuation depth during voice coverage in dB (negative or positive magnitude).")),
                ("attack", Prop("number", "Fade-down attack time in seconds (default 0.12).")),
                ("release", Prop("number", "Fade-up release time in seconds (default 0.30).")),
                ("source", Prop("string", "What counts as voice: auto, the audible voice-clip coverage (the only source on Windows).", ["auto"]))
            ), ["voiceTrack", "bgTrack", "reductionDb"]));

        // --- Generation ---
        Register("list_models",
            Annotate("List AI Models", readOnly: true, openWorld: true, idempotent: true),
            "List configured AI generation models and their supported operations, option schemas (`settings`), input roles (`inputs`), and whether quote-first pricing is required. Read-only and free of credits; call before quote_image, quote_media, or BYOK generate_* tools to discover valid model IDs and setting values. Omit `type` to list all categories. Returns {loaded, configured, models, note?, demo?}.",
            ObjectSchema(Obj(
                ("type", Prop("string", "Optional model category filter; omit to list all categories.", ["video", "image", "audio", "upscale"]))
            )));

        Register("get_credit_balance",
            Annotate("Get Hosted Credit Balance", readOnly: true, idempotent: true),
            "Return whether the user is signed in to a Temno hosted account and their cached hosted credit balance without triggering a network refresh or spending credits. Call before proposing hosted generations alongside quote_image or quote_media. Returns {signedIn, availableCredits, totalCredits, reservedCredits, nextExpiry?, note?}.",
            ObjectSchema());

        Register("generate_video",
            Annotate("Generate AI Video", openWorld: true),
            "Start an async AI video generation and add a placeholder asset to the project library. " + SpendsMoney + " Hosted generation is quote-only: call quote_media first, show its credits in the proposal, and pass its quoteId; the quote binds prompt, settings and inputs. BYOK and demo take direct arguments (use generate_image for stills or generate_audio for audio). Returns {mediaRef, status}; poll get_media until generationStatus clears.",
            ObjectSchema(Obj(
                ("prompt", Prop("string", "Text description. Required for BYOK and demo; with a quoteId it may be omitted, or must match the quote.")),
                ("name", Prop("string", "Optional library display name.")),
                ("model", Prop("string", "Model ID from list_models.")),
                ("duration", Prop("integer", "Duration in seconds (BYOK and demo; hosted durations are quote_media settings).")),
                ("operation", Prop("string", "Must match the quoted operation when given.")),
                ("aspectRatio", Prop("string", "Aspect ratio (e.g. '16:9', '9:16').")),
                ("resolution", Prop("string", "Output resolution preset.")),
                ("startFrameMediaRef", Prop("string", "Start frame mediaRef.")),
                ("endFrameMediaRef", Prop("string", "End frame mediaRef.")),
                ("sourceVideoMediaRef", Prop("string", "Source video mediaRef.")),
                ("sourceClipId", Prop("string", "Optional. A timeline clip (from get_timeline) of sourceVideoMediaRef. When the clip is trimmed, only the range it shows is sent to the model, not the whole source. Hosted: pass it to quote_media, which uploads and prices that range.")),
                ("referenceImageMediaRefs", Obj(("type", (JsonNode)"array"), ("description", (JsonNode)"Optional library image asset IDs used as visual references (BYOK/demo)."), ("items", Obj(("type", (JsonNode)"string"))))),
                ("referenceVideoMediaRefs", Obj(("type", (JsonNode)"array"), ("description", (JsonNode)"Optional library video asset IDs used as motion/style references (BYOK/demo)."), ("items", Obj(("type", (JsonNode)"string"))))),
                ("referenceAudioMediaRefs", Obj(("type", (JsonNode)"array"), ("description", (JsonNode)"Optional library audio asset IDs used as audio references (BYOK/demo)."), ("items", Obj(("type", (JsonNode)"string"))))),
                ("quoteId", Prop("string", "Accepted quote_media id. Required for hosted generation.")),
                ("maxCredits", Prop("integer", "Optional accepted spend cap; the submit fails when the quote exceeds it.")),
                ("settings", Obj(("type", (JsonNode)"object"), ("description", (JsonNode)"Must match the quoted settings when given."))),
                ("inputs", MediaInputs("Must match the quoted inputs when given.")),
                ("folder", Prop("string", "Optional destination library folder path."))
            )));

        Register("quote_media",
            Annotate("Quote Hosted Media Generation", openWorld: true),
            "Price a hosted video, audio, or upscale generation without spending credits (uploads referenced inputs to the hosted gateway to compute exact pricing). Call list_models first to pick valid model/operation/settings; use quote_image for image generation or edits. Pass the returned quoteId to generate_video, generate_audio, or upscale_media after the user agrees; any model, operation, prompt, settings, or input change needs a fresh quote. Free to cancel until rendering starts. Returns {quoteId, credits, expiresAt}.",
            ObjectSchema(Obj(
                ("model", Prop("string", "Hosted media model ID from list_models.")),
                ("operation", Prop("string", "Media operation.", ["text_to_video", "image_to_video", "reference_to_video", "video_edit", "motion_control", "lip_sync", "text_to_music", "video_to_music", "text_to_sfx", "video_to_sfx", "text_to_speech", "dubbing", "audio_isolation", "text_to_audio", "upscale_video", "upscale_image"])),
                ("prompt", Prop("string", "Text description. May be empty only for input-only operations.")),
                ("settings", Obj(("type", (JsonNode)"object"), ("description", (JsonNode)"Temno option names to values; unknown names are rejected."))),
                ("inputs", MediaInputs("Ordered {role, mediaRef} inputs. Roles: first_frame, last_frame, reference_image, source_video, source_audio.")),
                ("sourceClipId", Prop("string", "Optional. A timeline clip (from get_timeline) of the video input. When the clip is trimmed, only the range it shows is uploaded and priced, not the whole source; the result reports it as sourceRange. Changing the clip's trim afterwards needs a fresh quote.")),
                ("videoSourceStartFrame", Prop("integer", "Video-to-audio operations only. Start frame (timeline) of a span to render and score instead of a source_video input; pair with videoSourceEndFrame. Use get_timeline for frame numbers.")),
                ("videoSourceEndFrame", Prop("integer", "Video-to-audio operations only. End frame (exclusive) of the span to score. Must be greater than videoSourceStartFrame. Editing the span afterwards needs a fresh quote."))
            ), ["model", "operation"]));

        Register("generate_image",
            Annotate("Generate AI Image", openWorld: true),
            "Start an async AI image generation and add a placeholder asset to the project library. " + SpendsMoney + " Hosted generation is quote-only: call quote_image first, show its credits in the proposal, and pass its quoteId. BYOK and demo take direct arguments (use edit_image for hosted image edits or generate_video for video). Returns {mediaRef, status}; poll get_media until generationStatus clears.",
            ObjectSchema(Obj(
                ("prompt", Prop("string", "Text description. Required for BYOK and demo; with a quoteId it may be omitted, or must match the quote.")),
                ("name", Prop("string", "Optional library display name.")),
                ("model", Prop("string", "Model ID from list_models.")),
                ("aspectRatio", Prop("string", "Aspect ratio (e.g. '16:9', '1:1').")),
                ("resolution", Prop("string", "Output resolution preset.")),
                ("quality", Prop("string", "Quality tier.")),
                ("settings", Obj(("type", (JsonNode)"object"), ("description", (JsonNode)"Hosted Temno option names to values; unknown names are rejected."))),
                ("referenceMediaRefs", Obj(("type", (JsonNode)"array"), ("description", (JsonNode)"Optional library image asset IDs used as visual references."), ("items", Obj(("type", (JsonNode)"string"))))),
                ("maskMediaRef", Prop("string", "Mask asset ID (hosted mask-capable operations).")),
                ("quoteId", Prop("string", "Accepted quote_image id. Required for hosted generation.")),
                ("maxCredits", Prop("integer", "Optional accepted spend cap; the submit fails when the quote exceeds it.")),
                ("folder", Prop("string", "Optional destination library folder path."))
            )));

        Register("quote_image",
            Annotate("Quote Hosted Image Generation", openWorld: true),
            "Price a hosted image generation or image edit without spending credits (uploads any source images to compute exact pricing). Call list_models first for valid image models; use quote_media for video, audio, or upscaling. Pass the returned quoteId to generate_image or edit_image after the user agrees; any prompt, model, operation, settings, or source change needs a fresh quote. Free to cancel until rendering starts. Returns {quoteId, credits, expiresAt}.",
            ObjectSchema(Obj(
                ("prompt", Prop("string", "Text description of the image or edit.")),
                ("model", Prop("string", "Hosted image model ID from list_models.")),
                ("operation", Prop("string", "Image operation.", ["generate_image", "edit_image"])),
                ("settings", Obj(("type", (JsonNode)"object"), ("description", (JsonNode)"Temno option names to values; unknown names are rejected."))),
                ("aspectRatio", Prop("string", "Legacy alias for the aspect_ratio setting.")),
                ("resolution", Prop("string", "Legacy alias for the resolution setting.")),
                ("quality", Prop("string", "Legacy alias for the quality setting.")),
                ("referenceMediaRefs", Obj(("type", (JsonNode)"array"), ("description", (JsonNode)"Library image asset IDs used as source or reference images."), ("items", Obj(("type", (JsonNode)"string"))))),
                ("maskMediaRef", Prop("string", "Mask asset ID (mask-capable operations)."))
            ), ["prompt", "model"]));

        Register("edit_image",
            Annotate("Edit Image with AI", openWorld: true),
            "Start an async hosted AI image edit from an accepted quote_image quote (use generate_image for text-to-image from scratch). It spends the user's Temno credits, so call it only after the user says yes to a proposal that showed the quote's credits. Edit needs at least one source image bound in the quote. Returns {mediaRef, status}; poll get_media until generationStatus clears.",
            ObjectSchema(Obj(
                ("quoteId", Prop("string", "Accepted quote_image id.")),
                ("maxCredits", Prop("integer", "Optional accepted spend cap; the submit fails when the quote exceeds it.")),
                ("prompt", Prop("string", "Must match the quoted prompt when given.")),
                ("model", Prop("string", "Must match the quoted model when given.")),
                ("name", Prop("string", "Optional library display name.")),
                ("settings", Obj(("type", (JsonNode)"object"), ("description", (JsonNode)"Must match the quoted settings when given."))),
                ("referenceMediaRefs", Obj(("type", (JsonNode)"array"), ("description", (JsonNode)"Must match the quoted source/reference asset IDs when given."), ("items", Obj(("type", (JsonNode)"string"))))),
                ("maskMediaRef", Prop("string", "Must match the quoted mask when given.")),
                ("folder", Prop("string", "Optional destination library folder path."))
            ), ["quoteId"]));

        Register("resume_generation",
            Annotate("Resume Pending Generations", idempotent: true, openWorld: true),
            "Resume a hosted generation that is still pending, rendering, or recovering without starting a new job or spending credits again. Use cancel_generation to abort an in-flight job instead. Pass mediaRef to resume one placeholder, or omit it to resume every unfinished generation for this account, including ones whose project is not open. Returns resumed job status.",
            ObjectSchema(Obj(
                ("mediaRef", Prop("string", "Placeholder asset id. Omit to resume every unfinished hosted generation."))
            )));

        Register("cancel_generation",
            Annotate("Cancel Generation Job", destructive: true, idempotent: true, openWorld: true),
            "Cancel an in-flight AI generation job by its placeholder mediaRef (use resume_generation to continue a paused/recovering job instead). Hosted jobs are free to cancel while pending; jobs already rendering, recovering, or landed are reported honestly without pretending cancellation was free. Returns cancellation status.",
            ObjectSchema(Obj(
                ("mediaRef", Prop("string", "Placeholder asset id of the generation job to cancel."))
            ), ["mediaRef"]));

        Register("generate_audio",
            Annotate("Generate AI Audio", openWorld: true),
            "Start an async AI audio generation: text-to-speech, text-to-music, SFX, or video-to-music. " + SpendsMoney + " Hosted generation is quote-only: call quote_media first, show its credits in the proposal, and pass its quoteId; the quote binds prompt, settings and inputs. BYOK and demo take direct arguments. Returns {mediaRef, status}; poll get_media until generationStatus clears.",
            ObjectSchema(Obj(
                ("prompt", Prop("string", "Required for TTS and text-to-music.")),
                ("name", Prop("string", "Optional library display name.")),
                ("model", Prop("string", "Model ID from list_models.")),
                ("voice", Prop("string", "TTS only voice name.")),
                ("operation", Prop("string", "Must match the quoted operation when given.")),
                ("lyrics", Prop("string", "MiniMax only lyrics.")),
                ("styleInstructions", Prop("string", "Gemini TTS only delivery instructions.")),
                ("instrumental", Prop("boolean", "Music models only.")),
                ("duration", Prop("integer", "Length in seconds (BYOK and demo; hosted lengths are quote_media settings).")),
                ("videoSourceMediaRef", Prop("string", "Score this video asset.")),
                ("videoSourceStartFrame", Prop("integer", "Video-to-audio models only. Start frame (timeline) of a span to render and score instead of an asset; pair with videoSourceEndFrame. The result lands in the library; place it with add_clips at this frame. Hosted: pass the span to quote_media, which renders and prices it.")),
                ("videoSourceEndFrame", Prop("integer", "Video-to-audio models only. End frame (exclusive) of the span to score. Must be greater than videoSourceStartFrame.")),
                ("quoteId", Prop("string", "Accepted quote_media id. Required for hosted generation.")),
                ("maxCredits", Prop("integer", "Optional accepted spend cap; the submit fails when the quote exceeds it.")),
                ("settings", Obj(("type", (JsonNode)"object"), ("description", (JsonNode)"Must match the quoted settings when given."))),
                ("inputs", MediaInputs("Must match the quoted inputs when given.")),
                ("folder", Prop("string", "Optional destination library folder path."))
            )));

        Register("upscale_media",
            Annotate("Upscale Media with AI", openWorld: true),
            "Upscale an existing video or image asset to higher resolution. " + SpendsMoney + " Hosted generation is quote-only: call quote_media first, show its credits in the proposal, and pass its quoteId; mediaRef must then be the quoted source. BYOK and demo take direct arguments. Returns {mediaRef, status}; poll get_media until generationStatus clears.",
            ObjectSchema(Obj(
                ("mediaRef", Prop("string", "Asset ID to upscale. Required for BYOK and demo; with a quoteId it may be omitted, or must be the quoted source.")),
                ("sourceClipId", Prop("string", "Optional. A video clip (from get_timeline) of mediaRef. When the clip is trimmed, only the range it shows is upscaled, not the whole source. Hosted: pass it to quote_media, which uploads and prices that range.")),
                ("model", Prop("string", "Upscaler model ID from list_models.")),
                ("operation", Prop("string", "Must match the quoted operation when given.")),
                ("quoteId", Prop("string", "Accepted quote_media id. Required for hosted generation.")),
                ("maxCredits", Prop("integer", "Optional accepted spend cap; the submit fails when the quote exceeds it.")),
                ("settings", Obj(("type", (JsonNode)"object"), ("description", (JsonNode)"Must match the quoted settings when given."))),
                ("inputs", MediaInputs("Must match the quoted inputs when given."))
            )));

        Register("generate_google",
            Annotate("Generate Media (BYOK/Demo Alias)", openWorld: true),
            "Compatibility Windows alias routing to generate_image or generate_video ONLY for BYOK (Convex/HTTP) or demo generation — do NOT use for hosted Temno credits (prefer generate_image/generate_video with quote_image/quote_media instead). Not a Google cloud generation API. On BYOK it bills the user's own provider, so call it only after the user says yes to your proposal. Returns {mediaRef, status}.",
            ObjectSchema(Obj(
                ("type", Prop("string", "Media type.", ["image", "video"])),
                ("prompt", Prop("string", "Prompt details.")),
                ("model", Prop("string", "Model ID from list_models.")),
                ("aspectRatio", Prop("string", "Aspect ratio.")),
                ("resolution", Prop("string", "Resolution quality preset.", ["720p", "1080p", "2k", "4k"])),
                ("name", Prop("string", "Optional display name.")),
                ("folder", Prop("string", "Destination folder path."))
            ), ["type", "prompt"]));

        // --- Presets & templates ---
        Register("apply_style",
            Annotate("Apply Text Style", idempotent: true),
            "Apply a saved text style preset from list_text_styles onto existing text clips (by clipIds) or a caption group (by captionGroupId) in one undoable step. Use update_text for custom ad-hoc text edits, save_text_style to store a preset, or apply_color/apply_effect for video styling. Overwrites style properties (font, size, weight, color, alignment, outline, fill) on targeted text clips while keeping their text content and timing; fails if styleId or target clips are not found. Returns {styleId, styleName} and updated timeline summary.",
            ObjectSchema(Obj(
                ("styleId", Prop("string", "Saved text style preset ID or name from list_text_styles.")),
                ("clipIds", Obj(("type", (JsonNode)"array"), ("description", (JsonNode)"Text clip IDs to style (supply clipIds and/or captionGroupId)."), ("items", Obj(("type", (JsonNode)"string"))))),
                ("captionGroupId", Prop("string", "Caption group ID whose text clips will receive the style (supply clipIds and/or captionGroupId)."))
            ), ["styleId"]));

        Register("save_text_style",
            Annotate("Save Text Style Preset", idempotent: true),
            "Save a named text style preset in persistent user storage (shared across all projects; not on the project undo stack). Use apply_style to apply a saved preset, update_text for one-off clip edits, or list_text_styles/remove_text_style to inspect or delete presets. Optionally pass clipIds or captionGroupId to copy an existing clip's style as the base before applying top-level overrides; overwrites any existing preset with the same name (case-insensitive). Returns {status, id, name}.",
            ObjectSchema(
                Merge(
                    Obj(
                        ("name", Prop("string", "Preset name (overwrites any existing preset with the same name, case-insensitive).")),
                        ("clipIds", Obj(("type", (JsonNode)"array"), ("description", (JsonNode)"Optional existing text clip ID(s) to sample base styling from before applying field overrides."), ("items", Obj(("type", (JsonNode)"string"))))),
                        ("captionGroupId", Prop("string", "Optional caption group ID to sample base styling from before applying field overrides."))
                    ),
                    TextStyleProperties()
                ),
                ["name"]
            ));

        Register("list_text_styles",
            Annotate("List Text Styles", readOnly: true, idempotent: true),
            "List all saved reusable text style presets stored in user settings across projects. Read-only; call before apply_style or remove_text_style, or use save_text_style to create/update a preset. Returns {styles: [{id, name, fontName, fontSize}]}.",
            ObjectSchema());

        Register("remove_text_style",
            Annotate("Delete Text Style Preset", destructive: true),
            "Permanently delete a saved text style preset from user storage by ID or name (not undoable via Ctrl+Z). Use list_text_styles to find IDs or save_text_style to update a preset. Does not alter existing text clips already styled with the preset; fails if not found. Returns {status, removed}.",
            ObjectSchema(Obj(
                ("styleId", Prop("string", "Preset ID or name from list_text_styles to delete."))
            ), ["styleId"]));

        Register("save_export_preset",
            Annotate("Save Export Preset", idempotent: true),
            "Save a named export configuration in persistent user storage (shared across all projects; not on the project undo stack) for reuse with export_project or validate_timeline. Use export_project to render immediately or list_export_presets/remove_export_preset to inspect or delete presets. Overwrites any existing preset with the same name (case-insensitive). Returns {status, id, name, quality, proresProfile, bitrateMbps, customWidth, customHeight, warnings?}.",
            ObjectSchema(Obj(
                ("name", Prop("string", "Preset name (overwrites any existing preset with the same name, case-insensitive).")),
                ("audio", ExportAudioSchema()),
                ("codec", Prop("string", "Video codec.", ["H.264", "H.265", "ProRes", "HEVC 10-bit HDR"])),
                ("quality", Prop("string", "Target visual quality across all non-ProRes encoders (x264, x265, NVENC, AMF, QSV, OpenH264). Default 'standard'. Ignored when bitrateMbps is set; for ProRes use proresProfile.", ["standard", "high", "maximum"])),
                ("proresProfile", Prop("string", "ProRes profile ('proxy', 'lt', '422', 'hq', '4444'). Default 'hq'. Used when codec is ProRes.", ["proxy", "lt", "422", "hq", "4444"])),
                ("resolution", Prop("string", "Output resolution preset.", ["720p", "1080p", "2K", "4K", "Match Timeline"])),
                ("customWidth", Prop("integer", "Optional custom output width in pixels (even, 2-7680). Supply together with customHeight.")),
                ("customHeight", Prop("integer", "Optional custom output height in pixels (even, 2-7680). Supply together with customWidth.")),
                ("maxRenderQuality", Prop("boolean", "Deprecated alias for quality='maximum'; ignored when quality is specified. Prefer quality ('standard', 'high', 'maximum').")),
                ("maxBitDepth", Prop("boolean", "Deprecated compatibility flag; no longer switches the codec. Pass codec='HEVC 10-bit HDR' explicitly for 10-bit HLG output (converted from the 8-bit SDR render).")),
                ("bitrateMbps", Prop("number", "Optional target average video bitrate in Mbps (0.1-1000) for non-ProRes codecs. Overrides quality."))
            ), ["name"]));

        Register("list_export_presets",
            Annotate("List Export Presets", readOnly: true, idempotent: true),
            "List saved reusable export presets from user settings. Read-only; inspect saved settings before calling export_project or remove_export_preset, or use save_export_preset to store one. Returns {presets: [{id, name, codec, resolution, quality, proresProfile, customWidth, customHeight, audio, bitrateMbps}]}.",
            ObjectSchema());

        Register("remove_export_preset",
            Annotate("Delete Export Preset", destructive: true),
            "Permanently delete a saved export preset from user storage by ID or name (not undoable via Ctrl+Z). Use list_export_presets to find IDs or save_export_preset to overwrite a preset. Does not affect prior exports; fails if not found. Returns {status, removed}.",
            ObjectSchema(Obj(
                ("presetId", Prop("string", "Preset ID or name from list_export_presets to delete."))
            ), ["presetId"]));

        Register("save_project_template",
            Annotate("Save Project Template", idempotent: true),
            "Save a frozen snapshot of the currently open project (timelines, settings, and manifest) as a reusable template in persistent user storage (not on the project undo stack). Use new_project with `template` to create a project from it, or list_project_templates/remove_project_template to inspect or delete templates. Overwrites any existing template with the same name. Returns {status, name, path}.",
            ObjectSchema(Obj(
                ("name", Prop("string", "Template name (overwrites any existing template with the same sanitized name)."))
            ), ["name"]));

        Register("list_project_templates",
            Annotate("List Project Templates", readOnly: true, idempotent: true),
            "List user-saved project templates stored on disk (does not include built-in presets). Read-only; call before new_project (with `template`) or remove_project_template, or use save_project_template to save one. Returns {templates: [{name, path, modifiedUtc}]}.",
            ObjectSchema());

        Register("remove_project_template",
            Annotate("Delete Project Template", destructive: true),
            "Permanently delete a user-saved project template from disk by name (not undoable via Ctrl+Z). Use list_project_templates to inspect saved names or save_project_template to update one. Does not affect existing projects already created from the template; fails if not found. Returns {status, removed}.",
            ObjectSchema(Obj(
                ("name", Prop("string", "Template name from list_project_templates to delete."))
            ), ["name"]));

        // --- Meta & Skill ---
        Register("send_feedback",
            Annotate("Send Feedback"),
            "Record an agent limitation, bug report, or UX suggestion as a local JSON file under ~/.temno/feedback (no remote upload on Windows; never modifies the open project). Do not include secrets or user media. Returns {status, stored, note}.",
            ObjectSchema(Obj(
                ("category", Prop("string", "Feedback classification.", ["missing_capability", "wrong_result", "confusing_ux", "failure", "suggestion"])),
                ("summary", Prop("string", "One-line summary of the issue or suggestion.")),
                ("details", Prop("string", "Optional paraphrased context and reproduction notes.")),
                ("severity", Prop("string", "Optional impact severity.", ["low", "medium", "high"]))
            ), ["category", "summary"]));

        Register("read_skill",
            Annotate("Read Editing Skill", readOnly: true, idempotent: true),
            "Load the full markdown instructions for one editing skill listed under # Skills in the system prompt. Read-only; call when a user request matches a listed skill before executing complex multi-step edits. Fails if the skill id is unknown. Returns the skill text.",
            ObjectSchema(Obj(
                ("id", Prop("string", "Skill ID from the # Skills list."))
            ), ["id"]));
    }
}
