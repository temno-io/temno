using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Temno.Mcp;
using Xunit;

namespace Temno.Core.Tests;

/// <summary>
/// Guards MCP tool metadata quality across the registry and the live HTTP <c>tools/list</c>
/// wire payload — titles, MCP ToolAnnotations parity with <see cref="McpExternalAccessPolicy"/>,
/// and 100% non-trivial schema property descriptions.
/// </summary>
public sealed class McpToolQualityTests
{
    private static readonly HashSet<string> ExpectedOpenWorldTools = new(StringComparer.Ordinal)
    {
        "open_project",
        "manage_project",
        "import_media",
        "list_models",
        "quote_media",
        "quote_image",
        "generate_video",
        "generate_image",
        "edit_image",
        "resume_generation",
        "cancel_generation",
        "generate_audio",
        "upscale_media",
        "generate_google",
    };

    [Fact]
    public void EveryRegisteredTool_HasTitleAnnotationsAndNonTrivialDescription()
    {
        var tools = McpToolRegistry.Tools;
        Assert.NotEmpty(tools);

        foreach (var tool in tools)
        {
            Assert.False(string.IsNullOrWhiteSpace(tool.Name));
            Assert.False(string.IsNullOrWhiteSpace(tool.Title), $"{tool.Name} is missing Title.");
            Assert.NotNull(tool.Annotations);
            Assert.Equal(tool.Title, tool.Annotations!.Title);
            Assert.False(string.IsNullOrWhiteSpace(tool.Description), $"{tool.Name} is missing Description.");
            Assert.NotEqual(tool.Name, tool.Description.Trim(), StringComparer.OrdinalIgnoreCase);
            Assert.NotEqual(tool.Title, tool.Description.Trim(), StringComparer.OrdinalIgnoreCase);
        }
    }

    [Fact]
    public void ReadOnlyAndOpenWorldAnnotations_MatchRuntimeContracts()
    {
        var readOnlyAnnotated = McpToolRegistry.Tools
            .Where(t => t.Annotations?.ReadOnlyHint == true)
            .Select(t => t.Name)
            .ToHashSet(StringComparer.Ordinal);

        Assert.Equal(McpExternalAccessPolicy.ReadOnlyTools, readOnlyAnnotated);

        foreach (var tool in McpToolRegistry.Tools)
        {
            var ann = Assert.IsType<McpToolAnnotations>(tool.Annotations);
            if (ann.ReadOnlyHint)
            {
                Assert.False(ann.DestructiveHint, $"{tool.Name} cannot be both readOnlyHint and destructiveHint.");
            }
        }

        var openWorldAnnotated = McpToolRegistry.Tools
            .Where(t => t.Annotations?.OpenWorldHint == true)
            .Select(t => t.Name)
            .ToHashSet(StringComparer.Ordinal);

        Assert.Equal(ExpectedOpenWorldTools, openWorldAnnotated);
    }

    [Fact]
    public void EverySchemaProperty_HasNonTrivialDescription()
    {
        var missing = new List<string>();
        var tautologies = new List<string>();

        foreach (var tool in McpToolRegistry.Tools)
        {
            WalkSchema(tool.Name, tool.InputSchema, "", missing, tautologies);
        }

        Assert.True(missing.Count == 0, "Undocumented schema properties:\n" + string.Join("\n", missing));
        Assert.True(tautologies.Count == 0, "Tautological schema property descriptions:\n" + string.Join("\n", tautologies));
    }

    [Fact]
    public async Task ToolsList_WirePayload_EmitsTitleAndAllAnnotationHints()
    {
        var port = FreeLoopbackPort();
        var origin = $"http://127.0.0.1:{port}";
        var server = new McpServer("127.0.0.1", port)
        {
            AccessMode = () => McpExternalAccess.Trusted,
        };
        server.Start();

        using var client = new HttpClient();
        client.DefaultRequestHeaders.Add(McpDefaults.AuthHeaderName, server.AuthToken);

        try
        {
            var payload = JsonSerializer.Serialize(new
            {
                jsonrpc = "2.0",
                method = "tools/list",
                id = 1,
            });
            using var content = new StringContent(payload, Encoding.UTF8, "application/json");
            var response = await client.PostAsync(origin + "/mcp", content);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);

            var body = await response.Content.ReadAsStringAsync();
            var root = JsonNode.Parse(body)!.AsObject();
            var tools = root["result"]!["tools"]!.AsArray();
            Assert.Equal(McpToolRegistry.Tools.Count, tools.Count);

            var byName = new Dictionary<string, JsonObject>(StringComparer.Ordinal);
            foreach (var node in tools)
            {
                var obj = node!.AsObject();
                var name = obj["name"]!.GetValue<string>();
                byName[name] = obj;

                var title = obj["title"]?.GetValue<string>();
                Assert.False(string.IsNullOrWhiteSpace(title), $"{name} missing wire title.");

                var ann = obj["annotations"] as JsonObject;
                Assert.NotNull(ann);
                Assert.Equal(title, ann!["title"]?.GetValue<string>());
                Assert.NotNull(ann["readOnlyHint"]);
                Assert.NotNull(ann["destructiveHint"]);
                Assert.NotNull(ann["idempotentHint"]);
                Assert.NotNull(ann["openWorldHint"]);
            }

            AssertHints(byName["get_timeline"], readOnly: true, destructive: false, idempotent: true, openWorld: false);
            AssertHints(byName["open_project"], readOnly: false, destructive: false, idempotent: true, openWorld: true);
            AssertHints(byName["list_models"], readOnly: true, destructive: false, idempotent: true, openWorld: true);
            AssertHints(byName["get_credit_balance"], readOnly: true, destructive: false, idempotent: true, openWorld: false);
            AssertHints(byName["add_texts"], readOnly: false, destructive: false, idempotent: false, openWorld: false);
            AssertHints(byName["apply_layout"], readOnly: false, destructive: false, idempotent: false, openWorld: false);
            AssertHints(byName["apply_effect"], readOnly: false, destructive: true, idempotent: true, openWorld: false);
            AssertHints(byName["detect_shot_cuts"], readOnly: false, destructive: true, idempotent: false, openWorld: false);
            AssertHints(byName["remove_clips"], readOnly: false, destructive: true, idempotent: false, openWorld: false);
            AssertHints(byName["export_project"], readOnly: false, destructive: true, idempotent: false, openWorld: false);
            AssertHints(byName["generate_video"], readOnly: false, destructive: false, idempotent: false, openWorld: true);
            AssertHints(byName["send_feedback"], readOnly: false, destructive: false, idempotent: false, openWorld: false);
        }
        finally
        {
            server.Stop();
        }
    }

    private static void AssertHints(JsonObject tool, bool readOnly, bool destructive, bool idempotent, bool openWorld)
    {
        var ann = tool["annotations"]!.AsObject();
        var name = tool["name"]!.GetValue<string>();
        Assert.Equal(readOnly, ann["readOnlyHint"]!.GetValue<bool>());
        Assert.Equal(destructive, ann["destructiveHint"]!.GetValue<bool>());
        Assert.Equal(idempotent, ann["idempotentHint"]!.GetValue<bool>());
        Assert.Equal(openWorld, ann["openWorldHint"]!.GetValue<bool>());
        Assert.False(string.IsNullOrWhiteSpace(name));
    }

    private static void WalkSchema(
        string toolName,
        JsonObject? schema,
        string path,
        List<string> missing,
        List<string> tautologies)
    {
        if (schema is null)
            return;

        if (schema["properties"] is JsonObject props)
        {
            foreach (var (key, value) in props)
            {
                var subPath = string.IsNullOrEmpty(path) ? key : $"{path}.{key}";
                if (value is JsonObject propObj)
                {
                    var desc = propObj["description"]?.GetValue<string>()?.Trim();
                    if (string.IsNullOrWhiteSpace(desc))
                        missing.Add($"{toolName}.{subPath}");
                    else if (string.Equals(desc, key, StringComparison.OrdinalIgnoreCase))
                        tautologies.Add($"{toolName}.{subPath} == {desc}");

                    WalkSchema(toolName, propObj, subPath, missing, tautologies);
                }
            }
        }

        if (schema["items"] is JsonObject itemSchema)
            WalkSchema(toolName, itemSchema, $"{path}[]", missing, tautologies);

        foreach (var combiner in new[] { "anyOf", "oneOf", "allOf" })
        {
            if (schema[combiner] is JsonArray branches)
            {
                for (var i = 0; i < branches.Count; i++)
                {
                    if (branches[i] is JsonObject branchObj)
                        WalkSchema(toolName, branchObj, $"{path}|{combiner}[{i}]", missing, tautologies);
                }
            }
        }
    }

    private static int FreeLoopbackPort()
    {
        var probe = new TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        try { return ((IPEndPoint)probe.LocalEndpoint).Port; }
        finally { probe.Stop(); }
    }
}
