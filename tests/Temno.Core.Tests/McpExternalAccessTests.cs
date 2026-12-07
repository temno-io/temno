using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json.Nodes;
using Temno.Core.Agent;
using Temno.Core.Session;
using Temno.Mcp;
using Xunit;

namespace Temno.Core.Tests;

/// <summary>
/// The external agent access mode, enforced by the loopback MCP server over HTTP. Read-only lists and runs
/// only tools that change nothing; Ask applies the in-app chat's consent (AgentToolGate) and runs what the user
/// allowed; Trusted runs everything as before. The server also keeps the last-request readout Settings shows.
/// </summary>
[Collection("EnvRegistry")]
public sealed class McpExternalAccessTests : IDisposable
{
    public McpExternalAccessTests()
    {
        McpActivity.Reset();
        ProjectHub.ActiveSession = ProjectSession.CreateNew();
    }

    public void Dispose()
    {
        ProjectHub.ActiveSession = null;
        McpActivity.Reset();
    }

    [Fact]
    public async Task ReadOnly_ListsOnlyReadOnlyTools_AndRefusesEdits()
    {
        await using var host = await Host.StartAsync(McpExternalAccess.ReadOnly);

        var listed = (await host.Rpc("tools/list", null))["result"]!["tools"]!.AsArray()
            .Select(t => t!["name"]!.GetValue<string>()).ToHashSet();
        Assert.Equal(
            McpExternalAccessPolicy.ReadOnlyTools.Where(ToolExecutor.ImplementedTools.Contains).ToHashSet(),
            listed);
        Assert.DoesNotContain("add_marker", listed);

        var refused = await host.Tool("add_marker", new JsonObject { ["frame"] = 3 });
        Assert.True(refused.IsError);
        Assert.Contains("Read-only inspection", refused.Text);
        Assert.Empty(ProjectHub.ActiveSession!.ActiveTimeline.Markers);

        var read = await host.Tool("get_timeline", new JsonObject());
        Assert.False(read.IsError, read.Text);
    }

    [Fact]
    public async Task Ask_WithNoOneToAsk_RefusesConsentCalls_ButRunsEdits()
    {
        await using var host = await Host.StartAsync(McpExternalAccess.Ask, consent: null);

        var import = await host.Tool("import_media", new JsonObject
        {
            ["source"] = new JsonObject { ["path"] = @"C:\outside\clip.mp4" },
        });
        Assert.True(import.IsError);
        Assert.Contains("needs the user's approval in Temno", import.Text);

        var marker = await host.Tool("add_marker", new JsonObject { ["frame"] = 3 });
        Assert.False(marker.IsError, marker.Text);
        Assert.Single(ProjectHub.ActiveSession!.ActiveTimeline.Markers);
        Assert.Equal("ok", (await RecordAfter(host, "add_marker")).Outcome);
    }

    [Fact]
    public async Task Ask_RunsTheCallTheUserAllowed_AndRefusesOneTheyDeclined()
    {
        var consent = new ScriptedConsent(allow: true);
        await using var host = await Host.StartAsync(McpExternalAccess.Ask, consent);
        var missing = Path.Combine(Path.GetTempPath(), "temno-mcp-access-" + Guid.NewGuid().ToString("N") + ".mp4");

        var allowed = await host.Tool("import_media", new JsonObject
        {
            ["source"] = new JsonObject { ["path"] = missing },
        });

        var request = Assert.Single(consent.Requests);
        Assert.Equal("import_media", request.ToolName);
        Assert.Equal(AgentToolConsentKind.OutsideFile, request.Kind);
        // It ran: the executor, not the gate, answered (the file does not exist).
        Assert.True(allowed.IsError);
        Assert.DoesNotContain("Not run:", allowed.Text);

        consent.Allow = false;
        var declined = await host.Tool("import_media", new JsonObject
        {
            ["source"] = new JsonObject { ["path"] = missing },
        });
        Assert.True(declined.IsError);
        Assert.Contains("the user declined", declined.Text);
        Assert.Equal(2, consent.Requests.Count);
    }

    [Fact]
    public async Task AModeMadeStricterWhileACallWaits_AppliesAtDispatch()
    {
        // The mode is read again when the call reaches the session. Here the call is admitted under
        // Trusted, and the next read (at dispatch) finds Read-only, then Ask.
        var reads = 0;
        McpExternalAccess[] modes = [McpExternalAccess.Trusted, McpExternalAccess.ReadOnly, McpExternalAccess.Trusted, McpExternalAccess.Ask];
        await using var host = await Host.StartAsync(() => modes[Math.Min(Interlocked.Increment(ref reads) - 1, modes.Length - 1)]);

        var marker = await host.Tool("add_marker", new JsonObject { ["frame"] = 3 });
        Assert.True(marker.IsError);
        Assert.Contains("Read-only inspection", marker.Text);
        Assert.Empty(ProjectHub.ActiveSession!.ActiveTimeline.Markers);

        var import = await host.Tool("import_media", new JsonObject
        {
            ["source"] = new JsonObject { ["path"] = @"C:\outside\clip.mp4" },
        });
        Assert.True(import.IsError);
        Assert.Contains("while this call was waiting", import.Text);
        Assert.Equal("refused", McpActivity.Last!.Outcome);
    }

    [Fact]
    public async Task AnApproval_DoesNotCarryOverToAProjectOpenedWhileTheUserWasAsked()
    {
        // The approval is for the project that was open when the user was asked.
        var consent = new ScriptedConsent(allow: true)
        {
            WhileAsking = () => ProjectHub.ActiveSession = ProjectSession.CreateNew(),
        };
        await using var host = await Host.StartAsync(McpExternalAccess.Ask, consent);

        var import = await host.Tool("import_media", new JsonObject
        {
            ["source"] = new JsonObject { ["path"] = Path.Combine(Path.GetTempPath(), "temno-mcp-access-" + Guid.NewGuid().ToString("N") + ".mp4") },
        });

        Assert.Single(consent.Requests);
        Assert.True(import.IsError);
        Assert.Contains("open project or timeline changed", import.Text);
    }

    [Fact]
    public async Task Trusted_RunsWithoutAsking()
    {
        var consent = new ScriptedConsent(allow: false);
        await using var host = await Host.StartAsync(McpExternalAccess.Trusted, consent);

        var import = await host.Tool("import_media", new JsonObject
        {
            ["source"] = new JsonObject { ["path"] = Path.Combine(Path.GetTempPath(), "temno-mcp-access-missing-" + Guid.NewGuid().ToString("N") + ".mp4") },
        });

        Assert.Empty(consent.Requests);
        Assert.DoesNotContain("Not run:", import.Text);
    }

    [Fact]
    public async Task TheReadoutRecordsTheLastToolTheClientAndTheOutcome()
    {
        await using var host = await Host.StartAsync(McpExternalAccess.ReadOnly);
        await host.Rpc("initialize", new JsonObject
        {
            ["protocolVersion"] = "2024-11-05",
            ["clientInfo"] = new JsonObject { ["name"] = "grok-build", ["version"] = "3.33" },
        });

        await host.Tool("get_timeline", new JsonObject());
        var ok = await RecordAfter(host, "get_timeline");
        Assert.Equal("grok-build", ok.Client);
        Assert.Equal("ok", ok.Outcome);

        await host.Tool("add_marker", new JsonObject { ["frame"] = 1 });
        var refused = await RecordAfter(host, "add_marker");
        Assert.Equal("refused", refused.Outcome);
        Assert.True(McpActivity.Count >= 3);
    }

    [Fact]
    public void TheModeRoundTripsThroughThePreferenceFile_AndUnknownReadsAsAsk()
    {
        var dir = Path.Combine(Path.GetTempPath(), "temno-mcp-access-prefs-" + Guid.NewGuid().ToString("N"));
        var path = Path.Combine(dir, "mcp-preferences.json");
        try
        {
            Assert.Equal(McpExternalAccess.Ask, McpPreferences.ReadExternalAccess(path));
            var prefs = McpPreferences.LoadOrCreate(path);
            Assert.Equal(McpExternalAccess.Ask, prefs.ExternalAccess);
            prefs.ExternalAccess = McpExternalAccess.ReadOnly;
            McpPreferences.Save(prefs, path);
            Assert.Equal(McpExternalAccess.ReadOnly, McpPreferences.ReadExternalAccess(path));
            Assert.Contains("\"externalAccess\": \"readOnly\"", File.ReadAllText(path));

            File.WriteAllText(path, File.ReadAllText(path).Replace("readOnly", "everything"));
            Assert.Equal(McpExternalAccess.Ask, McpPreferences.ReadExternalAccess(path));
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch (IOException) { }
        }
    }

    private static Task<McpRequestRecord> RecordAfter(Host host, string tool)
    {
        _ = host;
        var last = McpActivity.Last;
        Assert.NotNull(last);
        Assert.Equal(tool, last!.Tool);
        return Task.FromResult(last);
    }

    private sealed class ScriptedConsent(bool allow) : IAgentToolConsent
    {
        public bool Allow { get; set; } = allow;
        public Action? WhileAsking { get; init; }
        public List<AgentToolConsentRequest> Requests { get; } = [];

        public Task<AgentToolApproval?> AskAsync(AgentToolConsentRequest request, CancellationToken cancellationToken)
        {
            lock (Requests)
                Requests.Add(request);
            WhileAsking?.Invoke();
            return Task.FromResult(Allow ? new AgentToolApproval(request.Id) : null);
        }
    }

    private sealed class Host : IAsyncDisposable
    {
        private readonly McpServer _server;
        private readonly HttpClient _client = new();
        private readonly string _origin;
        private int _id;

        private Host(McpServer server, string origin)
        {
            _server = server;
            _origin = origin;
            _client.DefaultRequestHeaders.Add(McpDefaults.AuthHeaderName, server.AuthToken);
        }

        public static Task<Host> StartAsync(McpExternalAccess mode, IAgentToolConsent? consent = null)
            => StartAsync(() => mode, consent);

        public static Task<Host> StartAsync(Func<McpExternalAccess> mode, IAgentToolConsent? consent = null)
        {
            var port = FreeLoopbackPort();
            var server = new McpServer("127.0.0.1", port)
            {
                AccessMode = mode,
                ExternalConsent = consent,
            };
            server.Start();
            return Task.FromResult(new Host(server, $"http://127.0.0.1:{port}"));
        }

        public async Task<JsonNode> Rpc(string method, JsonObject? parameters)
        {
            var payload = new JsonObject { ["jsonrpc"] = "2.0", ["id"] = Interlocked.Increment(ref _id), ["method"] = method };
            if (parameters is not null)
                payload["params"] = parameters;
            using var response = await _client.PostAsync(
                _origin + "/mcp", new StringContent(payload.ToJsonString(), Encoding.UTF8, "application/json"));
            return JsonNode.Parse(await response.Content.ReadAsStringAsync())!;
        }

        public async Task<(bool IsError, string Text)> Tool(string name, JsonObject arguments)
        {
            var node = await Rpc("tools/call", new JsonObject { ["name"] = name, ["arguments"] = arguments });
            var result = node["result"] ?? throw new InvalidOperationException(node.ToJsonString());
            return (result["isError"]?.GetValue<bool>() == true, result["content"]?[0]?["text"]?.GetValue<string>() ?? "");
        }

        public ValueTask DisposeAsync()
        {
            _client.Dispose();
            _server.Stop();
            return ValueTask.CompletedTask;
        }

        private static int FreeLoopbackPort()
        {
            var probe = new TcpListener(IPAddress.Loopback, 0);
            probe.Start();
            try { return ((IPEndPoint)probe.LocalEndpoint).Port; }
            finally { probe.Stop(); }
        }
    }
}
