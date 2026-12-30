using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Temno.Core.Account;
using Temno.Core.Editing;
using Temno.Core.IO;
using Temno.Core.Session;
using Temno.Generation;
using Temno.Mcp;
using Xunit;

namespace Temno.Core.Tests;

/// <summary>
/// What the MCP surface advertises is what it does. resources/read serves real catalogs instead of "[]",
/// dead generation keys are gone, the remove_words / duck_audio / manage_tracks schemas match their executors, the
/// inline import_media answer has the media.json shape, and the unconfigured-generation hint names no setting a
/// production build ignores.
/// </summary>
[Collection("EnvRegistry")]
public sealed class McpSchemaHonestyTests : IDisposable
{
    private static readonly byte[] Png = Convert.FromBase64String(
        "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mNk+A8AAQUBAScY42YAAAAASUVORK5CYII=");

    private static readonly string[] BackendVariables =
    [
        "TEMNO_SUPABASE_URL", "TEMNO_SUPABASE_ANON_KEY", "TEMNO_GATEWAY_URL", "TEMNO_ACCOUNTS_URL",
        "TEMNO_USE_FAKE_GENERATION", "TEMNO_API_KEY", "TEMNO_API_BASE_URL", "TEMNO_PROJECTS_DIR", "TEMNO_REGISTRY_PATH",
    ];

    private readonly string _root = Path.Combine(Path.GetTempPath(), "temno-mcp-schema-" + Guid.NewGuid().ToString("N"));
    private readonly Dictionary<string, string?> _savedEnvironment = new(StringComparer.Ordinal);

    public McpSchemaHonestyTests()
    {
        Directory.CreateDirectory(_root);
        foreach (var name in BackendVariables)
        {
            _savedEnvironment[name] = Environment.GetEnvironmentVariable(name);
            Environment.SetEnvironmentVariable(name, null);
        }
        UserPreferences.SetPathForTests(Path.Combine(_root, "prefs.json"));
        HostedRuntime.Session = null;
        ToolExecutor.GenerationServiceOverride = null;
        ToolExecutor.ResetGenerationService();
    }

    public void Dispose()
    {
        ToolExecutor.GenerationServiceOverride = null;
        ToolExecutor.ResetGenerationService();
        ProjectHub.ActiveSession = null;
        HostedRuntime.Session = null;
        UserPreferences.SetPathForTests(null);
        foreach (var (name, value) in _savedEnvironment)
            Environment.SetEnvironmentVariable(name, value);
        try { Directory.Delete(_root, recursive: true); } catch { /* temp */ }
    }

    // --- resources ---

    [Fact]
    public async Task ResourcesList_NamesEveryCatalog_UnderBothSchemes()
    {
        await WithServer(async rpc =>
        {
            var resources = (await rpc("resources/list", null))["result"]!["resources"]!.AsArray();
            var uris = resources.Select(r => r!["uri"]!.GetValue<string>()).ToHashSet(StringComparer.Ordinal);
            foreach (var path in new[] { "models/video", "models/image", "effects", "fonts" })
            {
                Assert.Contains("temno://" + path, uris);
                Assert.Contains("palmier://" + path, uris);
            }
            Assert.All(resources, r => Assert.Equal("application/json", r!["mimeType"]!.GetValue<string>()));
        });
    }

    [Fact]
    public async Task ResourcesRead_ServesEffectsAndFonts_SameUnderTheAlias()
    {
        await WithServer(async rpc =>
        {
            var effects = await ReadJson(rpc, "temno://effects");
            var rows = effects["effects"]!.AsArray();
            Assert.Equal(EffectRegistry.Descriptors.Count, rows.Count);
            var blur = rows.Single(r => r!["id"]!.GetValue<string>() == "blur.gaussian")!;
            Assert.Equal("apply_effect", blur["tool"]!.GetValue<string>());
            Assert.Equal("Gaussian Blur", blur["name"]!.GetValue<string>());
            var radius = blur["params"]!.AsArray().Single()!;
            Assert.Equal("radius", radius["key"]!.GetValue<string>());
            Assert.Equal(0, radius["min"]!.GetValue<double>());
            Assert.Equal(100, radius["max"]!.GetValue<double>());
            Assert.Equal(8, radius["default"]!.GetValue<double>());
            Assert.Equal("apply_color",
                rows.Single(r => r!["id"]!.GetValue<string>() == "color.exposure")!["tool"]!.GetValue<string>());

            var fonts = (await ReadJson(rpc, "temno://fonts"))["fonts"]!.AsArray();
            Assert.NotEmpty(fonts);
            Assert.All(fonts, f => Assert.False(string.IsNullOrWhiteSpace(f!.GetValue<string>())));

            foreach (var path in new[] { "effects", "fonts" })
            {
                var canonical = await ReadContent(rpc, "temno://" + path);
                var alias = await ReadContent(rpc, "palmier://" + path);
                Assert.Equal("palmier://" + path, alias["uri"]!.GetValue<string>());
                Assert.Equal(canonical["text"]!.GetValue<string>(), alias["text"]!.GetValue<string>());
            }
        });
    }

    [Fact]
    public async Task ResourcesRead_Models_AreTheListModelsAnswer()
    {
        Environment.SetEnvironmentVariable("TEMNO_USE_FAKE_GENERATION", "true");
        ToolExecutor.ResetGenerationService();

        await WithServer(async rpc =>
        {
            foreach (var (uri, model) in new[]
            {
                ("temno://models/video", "video-gen-v1"),
                ("palmier://models/video", "video-gen-v1"),
                ("temno://models/image", "image-gen-v1"),
                ("palmier://models/image", "image-gen-v1"),
            })
            {
                var answer = await ReadJson(rpc, uri);
                Assert.True(answer["configured"]!.GetValue<bool>());
                var ids = answer["models"]!.AsArray().Select(m => m!["id"]!.GetValue<string>()).ToList();
                Assert.Contains(model, ids);
            }
        });
    }

    [Fact]
    public async Task ResourcesRead_Models_WhenUnconfigured_SayWhyInsteadOfAnEmptyList()
    {
        await WithServer(async rpc =>
        {
            var content = await ReadContent(rpc, "temno://models/video");
            Assert.NotEqual("[]", content["text"]!.GetValue<string>());
            var answer = JsonNode.Parse(content["text"]!.GetValue<string>())!;
            Assert.False(answer["configured"]!.GetValue<bool>());
            Assert.Equal(ToolExecutor.GenerationUnavailableMessage(), answer["note"]!.GetValue<string>());
        });
    }

    [Fact]
    public async Task ResourcesRead_Models_AreBoundedWhenTheCatalogHangs()
    {
        var release = new TaskCompletionSource<List<CatalogEntry>>(TaskCreationOptions.RunContinuationsAsynchronously);
        ToolExecutor.GenerationServiceOverride = new GenerationService(new HangingCatalogClient(release.Task));
        try
        {
            await WithServer(async rpc =>
            {
                var clock = Stopwatch.StartNew();
                var answer = await ReadJson(rpc, "temno://models/image");
                clock.Stop();

                Assert.False(answer["loaded"]!.GetValue<bool>());
                Assert.Empty(answer["models"]!.AsArray());
                Assert.Contains("list_models", answer["note"]!.GetValue<string>());
                Assert.True(clock.Elapsed < TimeSpan.FromSeconds(10), $"resources/read took {clock.Elapsed}.");
            }, modelTimeout: TimeSpan.FromMilliseconds(300));
        }
        finally
        {
            release.TrySetResult([]);
        }
    }

    [Fact]
    public async Task ResourcesRead_UnknownUri_IsATextAnswerLikeTheMac()
    {
        await WithServer(async rpc =>
        {
            var response = await rpc("resources/read", new JsonObject { ["uri"] = "temno://nope" });
            Assert.Null(response["error"]);
            var content = response["result"]!["contents"]!.AsArray().Single()!;
            Assert.Equal("temno://nope", content["uri"]!.GetValue<string>());
            Assert.Equal("text/plain", content["mimeType"]!.GetValue<string>());
            Assert.Equal("Unknown resource: temno://nope", content["text"]!.GetValue<string>());

            var missing = await rpc("resources/read", new JsonObject { ["uri"] = 7 });
            Assert.Equal(-32602, missing["error"]!["code"]!.GetValue<int>());
        });
    }

    // --- schemas ---

    // These Mac keys were on the schemas and never read, so they were taken off. They are back now that the
    // executor reads them (TrimmedRangeGenerationTests, HostedTrimmedRangeQuoteTests), on the tools that take the
    // source and on quote_media, where a hosted upload happens.
    [Theory]
    [InlineData("generate_video", "sourceClipId", "string")]
    [InlineData("upscale_media", "sourceClipId", "string")]
    [InlineData("quote_media", "sourceClipId", "string")]
    [InlineData("generate_audio", "videoSourceStartFrame", "integer")]
    [InlineData("generate_audio", "videoSourceEndFrame", "integer")]
    [InlineData("quote_media", "videoSourceStartFrame", "integer")]
    [InlineData("quote_media", "videoSourceEndFrame", "integer")]
    public void TrimmedRangeKeys_AreDeclared_AndNoLongerRefusedAsUnknown(string tool, string key, string type)
    {
        Assert.Equal(type, Properties(tool)[key]!["type"]!.GetValue<string>());

        var result = ToolExecutor.Execute(tool, new JsonObject { [key] = type == "string" ? "y" : 1 });
        Assert.DoesNotContain("unknown argument(s)", result.Content[0].Text);
    }

    [Theory]
    [InlineData("generate_audio", "sourceClipId")]
    [InlineData("generate_video", "videoSourceStartFrame")]
    [InlineData("upscale_media", "videoSourceEndFrame")]
    public void TrimmedRangeKeys_StayOffTheToolsThatDoNotReadThem(string tool, string key)
    {
        Assert.Null(Properties(tool)[key]);

        var result = ToolExecutor.Execute(tool, new JsonObject { [key] = "y" });
        Assert.True(result.IsError);
        Assert.Contains($"{tool}: unknown argument(s) {key}", result.Content[0].Text);
    }

    [Fact]
    public void RemoveWords_DeclaresIndicesAndInclusiveSpans()
    {
        var words = Properties("remove_words")["words"]!;
        var branches = words["items"]!["anyOf"]!.AsArray();
        Assert.Equal("integer", branches[0]!["type"]!.GetValue<string>());
        Assert.Equal("array", branches[1]!["type"]!.GetValue<string>());
        Assert.Equal("integer", branches[1]!["items"]!["type"]!.GetValue<string>());
        Assert.Equal(2, branches[1]!["minItems"]!.GetValue<int>());
        Assert.Equal(2, branches[1]!["maxItems"]!.GetValue<int>());
        Assert.Contains("inclusive", words["description"]!.GetValue<string>());

        // Both shapes pass the argument check; the call then stops only at the missing project.
        var result = ToolExecutor.Execute("remove_words", new JsonObject { ["words"] = new JsonArray(3, new JsonArray(12, 18)) });
        Assert.True(result.IsError);
        Assert.DoesNotContain("unknown argument", result.Content[0].Text);
        Assert.Contains("No active project session", result.Content[0].Text);
    }

    [Fact]
    public void DuckAudioSource_OffersOnlyAuto()
    {
        var values = Properties("duck_audio")["source"]!["enum"]!.AsArray().Select(v => v!.GetValue<string>());
        Assert.Equal(new[] { "auto" }, values.ToArray());
    }

    [Fact]
    public void ManageTracksRemove_TakesAnIndexOrASelector()
    {
        var branches = Properties("manage_tracks")["remove"]!["items"]!["anyOf"]!.AsArray();
        Assert.Equal("integer", branches[0]!["type"]!.GetValue<string>());
        var selector = branches[1]!["properties"]!.AsObject();
        Assert.NotNull(selector["index"]);
        Assert.NotNull(selector["trackId"]);

        // The anyOf still closes the selector object: an unknown key in it is refused, as in legacy builds.
        ProjectHub.ActiveSession = ProjectSession.CreateNew();
        var refused = ToolExecutor.Execute("manage_tracks", new JsonObject
        {
            ["remove"] = new JsonArray(new JsonObject { ["index"] = 3, ["trak"] = "x" }),
        });
        Assert.True(refused.IsError);
        Assert.Contains("remove[0].trak", refused.Content[0].Text);
        Assert.Equal(4, ProjectHub.ActiveSession.ActiveTimeline.Tracks.Count);
    }

    [Fact]
    public void ApplyEffect_ListsTheNonColorCatalog()
    {
        var description = McpToolRegistry.Tools.Single(t => t.Name == "apply_effect").Description;
        foreach (var (id, descriptor) in EffectRegistry.Descriptors)
        {
            if (id.StartsWith("color.", StringComparison.Ordinal))
            {
                Assert.DoesNotContain(id, description);
                continue;
            }
            Assert.Contains(id + " (", description);
            foreach (var spec in descriptor.Params)
                Assert.Contains(spec.Key + " ", description);
        }
        Assert.Contains("radius 0..100 (8)", description);
    }

    [Fact]
    public void SetKeyframes_StatesItsCoordinateContract()
    {
        var description = McpToolRegistry.Tools.Single(t => t.Name == "set_keyframes").Description;
        Assert.Contains("clip-relative", description);
        Assert.Contains("TOP-LEFT", description);
        Assert.Contains("volume [frame, dB]", description);
        Assert.Contains("crop [frame, top, right, bottom, left]", description);
        Assert.Contains("default smooth", description);
    }

    [Fact]
    public void ApplyColor_GivesEachKnobItsRange()
    {
        var properties = Properties("apply_color");
        Assert.Contains("-3..3", properties["exposure"]!["description"]!.GetValue<string>());
        Assert.Contains("2000..11000", properties["temperature"]!["description"]!.GetValue<string>());
        Assert.Contains("0.5..2", properties["midsGamma"]!["description"]!.GetValue<string>());
        foreach (var (key, schema) in properties)
            Assert.False(string.Equals(schema!["description"]?.GetValue<string>(), key, StringComparison.Ordinal), $"{key} only repeats its name.");
    }

    [Fact]
    public void RippleDeleteRanges_ValidatesIgnoreSyncLockedTracks()
    {
        NewProject("IgnoreSyncLocked");

        var refused = ToolExecutor.Execute("ripple_delete_ranges", new JsonObject
        {
            ["trackIndex"] = 0,
            ["ranges"] = new JsonArray(new JsonArray(0, 10)),
            ["ignoreSyncLockedTracks"] = "V2",
        });
        Assert.True(refused.IsError);
        Assert.Contains("ignoreSyncLockedTracks must be an array of track indices", refused.Content[0].Text);

        var fractional = ToolExecutor.Execute("ripple_delete_ranges", new JsonObject
        {
            ["trackIndex"] = 0,
            ["ranges"] = new JsonArray(new JsonArray(0, 10)),
            ["ignoreSyncLockedTracks"] = new JsonArray(1.5),
        });
        Assert.Contains("ignoreSyncLockedTracks[0]", fractional.Content[0].Text);

        var accepted = ToolExecutor.Execute("ripple_delete_ranges", new JsonObject
        {
            ["trackIndex"] = 0,
            ["ranges"] = new JsonArray(new JsonArray(0, 10)),
            ["ignoreSyncLockedTracks"] = new JsonArray(1),
        });
        Assert.DoesNotContain("ignoreSyncLockedTracks", accepted.Content[0].Text);
    }

    // --- import answers ---

    [Fact]
    public void InlineImport_AnswersTheMediaJsonShape()
    {
        NewProject("InlineImportShape");

        var answer = Call("import_media", new JsonObject
        {
            ["source"] = new JsonObject { ["bytes"] = Convert.ToBase64String(Png), ["mimeType"] = "image/png" },
        });

        AssertReadyShape(answer, "image");
    }

    [Fact]
    public void ImportMediaFile_AnswersTheSameShape()
    {
        var session = NewProject("ImportFileShape");
        var file = Path.Combine(_root, "still.png");
        File.WriteAllBytes(file, Png);

        var result = ToolExecutor.ImportMediaFile(session, file);

        Assert.False(result.IsError, result.Content[0].Text);
        AssertReadyShape(JsonNode.Parse(result.Content[0].Text!)!.AsObject(), "image");
    }

    private static void AssertReadyShape(JsonObject answer, string type)
    {
        Assert.Equal(JsonValueKind.String, answer["type"]!.GetValueKind());
        Assert.Equal(type, answer["type"]!.GetValue<string>());
        var source = Assert.IsType<JsonObject>(answer["source"]);
        Assert.NotEmpty(source);
        Assert.Equal("ready", answer["status"]!.GetValue<string>());
        Assert.Equal(answer["id"]!.GetValue<string>(), answer["mediaRef"]!.GetValue<string>());
        Assert.False(string.IsNullOrEmpty(answer["name"]!.GetValue<string>()));
    }

    // --- unconfigured generation ---

    [Fact]
    public void UnconfiguredMessage_NamesNoGatewayVariable_WhenThereIsNoBackend()
    {
        var message = ToolExecutor.GenerationUnconfiguredMessage;

        Assert.DoesNotContain("TEMNO_GATEWAY_URL", message);
        Assert.Contains("TEMNO_API_BASE_URL", message);
        Assert.Contains("TEMNO_USE_FAKE_GENERATION", message);
        Assert.Contains(HostedEndpoints.NotConfiguredMessage, message);
    }

    [Fact]
    public void UnconfiguredMessage_SaysSignIn_WhenTheBackendIsThere()
    {
        Environment.SetEnvironmentVariable("TEMNO_SUPABASE_URL", "https://project.supabase.example.test");
        Environment.SetEnvironmentVariable("TEMNO_SUPABASE_ANON_KEY", "anon-test-key");
        Environment.SetEnvironmentVariable("TEMNO_GATEWAY_URL", "https://gateway.example.test");
        Environment.SetEnvironmentVariable("TEMNO_ACCOUNTS_URL", "https://accounts.example.test");

        var message = ToolExecutor.GenerationUnconfiguredMessage;

        Assert.DoesNotContain("TEMNO_GATEWAY_URL", message);
        Assert.Contains("sign in to your Temno account", message);
    }

    // --- helpers ---

    private static JsonObject Properties(string tool)
        => McpToolRegistry.Tools.Single(t => t.Name == tool).InputSchema["properties"]!.AsObject();

    private ProjectSession NewProject(string name)
    {
        Environment.SetEnvironmentVariable("TEMNO_PROJECTS_DIR", Path.Combine(_root, "Projects"));
        Environment.SetEnvironmentVariable("TEMNO_REGISTRY_PATH", Path.Combine(_root, "registry.json"));
        Call("new_project", new JsonObject { ["name"] = name });
        return Assert.IsType<ProjectSession>(ProjectHub.ActiveSession);
    }

    private static JsonObject Call(string tool, JsonObject args)
    {
        var result = ToolExecutor.Execute(tool, args);
        Assert.False(result.IsError, result.Content[0].Text);
        return JsonNode.Parse(result.Content[0].Text!)!.AsObject();
    }

    private static async Task<JsonNode> ReadContent(Func<string, JsonObject?, Task<JsonNode>> rpc, string uri)
    {
        var response = await rpc("resources/read", new JsonObject { ["uri"] = uri });
        Assert.Null(response["error"]);
        var content = response["result"]!["contents"]!.AsArray().Single()!;
        Assert.Equal(uri, content["uri"]!.GetValue<string>());
        return content;
    }

    private static async Task<JsonNode> ReadJson(Func<string, JsonObject?, Task<JsonNode>> rpc, string uri)
    {
        var content = await ReadContent(rpc, uri);
        Assert.Equal("application/json", content["mimeType"]!.GetValue<string>());
        return JsonNode.Parse(content["text"]!.GetValue<string>())!;
    }

    private static async Task WithServer(Func<Func<string, JsonObject?, Task<JsonNode>>, Task> body, TimeSpan? modelTimeout = null)
    {
        var probe = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
        probe.Start();
        var port = ((System.Net.IPEndPoint)probe.LocalEndpoint).Port;
        probe.Stop();

        var server = new McpServer("127.0.0.1", port);
        if (modelTimeout is { } timeout) server.ModelResourceTimeout = timeout;
        server.Start();
        using var client = new HttpClient();
        client.DefaultRequestHeaders.Add(McpDefaults.AuthHeaderName, server.AuthToken);
        var id = 0;
        try
        {
            await body(async (method, ps) =>
            {
                var payload = JsonSerializer.Serialize(new { jsonrpc = "2.0", method, id = ++id, @params = (object?)ps });
                using var response = await client.PostAsync(
                    $"http://127.0.0.1:{port}/mcp", new StringContent(payload, Encoding.UTF8, "application/json"));
                Assert.Equal(System.Net.HttpStatusCode.OK, response.StatusCode);
                return JsonNode.Parse(await response.Content.ReadAsStringAsync())!;
            });
        }
        finally
        {
            server.Stop();
        }
    }

    private sealed class HangingCatalogClient(Task<List<CatalogEntry>> catalog) : IGenerationClient
    {
        public Task<List<CatalogEntry>> ListModelsAsync(CancellationToken cancellationToken = default) => catalog;

        public Task<string> SubmitGenerationAsync(string model, BackendGenerationParams parameters, string? projectId = null, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task<BackendGenerationJob?> GetJobStatusAsync(string jobId, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task<string> UploadReferenceAsync(string filePath, string contentType, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();
    }
}
