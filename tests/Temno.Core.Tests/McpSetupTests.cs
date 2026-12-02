using Temno.Core.Account;
using Temno.Environments;
using Temno.Mcp;
using Xunit;

namespace Temno.Core.Tests;

public class McpSetupTests
{
    [Fact]
    public void LoadOrCreate_MintsStableTokenAndDefaultsEnabled()
    {
        var path = Path.Combine(Path.GetTempPath(), "temno-mcp-tests", Guid.NewGuid().ToString("N"), "mcp-preferences.json");
        try
        {
            var first = McpPreferences.LoadOrCreate(path);
            Assert.True(first.Enabled);
            Assert.True(McpPreferences.LooksLikeToken(first.AuthToken));

            var second = McpPreferences.LoadOrCreate(path);
            Assert.Equal(first.AuthToken, second.AuthToken);
            Assert.True(second.Enabled);
        }
        finally
        {
            TryDeleteTree(Path.GetDirectoryName(path));
        }
    }

    [Fact]
    public void Load_MissingEnabledDefaultsOn()
    {
        var path = Path.Combine(Path.GetTempPath(), "temno-mcp-tests", Guid.NewGuid().ToString("N"), "mcp-preferences.json");
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, """{"authToken":"aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa"}""");
            var prefs = McpPreferences.Load(path);
            Assert.True(prefs.Enabled);
            Assert.Equal("aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa", prefs.AuthToken);
        }
        finally
        {
            TryDeleteTree(Path.GetDirectoryName(path));
        }
    }

    [Fact]
    public void Save_RoundTripsDisabled()
    {
        var path = Path.Combine(Path.GetTempPath(), "temno-mcp-tests", Guid.NewGuid().ToString("N"), "mcp-preferences.json");
        try
        {
            var prefs = new McpPreferences
            {
                Enabled = false,
                AuthToken = McpPreferences.NewAuthToken(),
            };
            McpPreferences.Save(prefs, path);
            var loaded = McpPreferences.Load(path);
            Assert.False(loaded.Enabled);
            Assert.Equal(prefs.AuthToken, loaded.AuthToken);
        }
        finally
        {
            TryDeleteTree(Path.GetDirectoryName(path));
        }
    }

    [Fact]
    public void ClientSetup_IncludesLocalAgentsAndAuthHeader()
    {
        const string endpoint = "http://127.0.0.1:19789/mcp";
        const string token = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
        var headerLine = $"{McpDefaults.AuthHeaderName}: {token}";
        var snippets = McpClientSetup.Build(endpoint, token);
        var ids = snippets.Select(s => s.Id).ToArray();
        var names = snippets.Select(s => s.Name).ToArray();

        Assert.Equal(
            new[] { "claude", "codex", "antigravity", "grok-build", "custom" },
            ids);
        Assert.Equal(
            new[] { "Claude", "Codex", "Antigravity", "Grok Build", "Custom" },
            names);
        foreach (var removed in new[] { "claude-code", "claude-desktop", "cursor", "grok", "gemini", "muse" })
            Assert.DoesNotContain(removed, ids);

        foreach (var snippet in snippets)
        {
            Assert.Contains(endpoint, snippet.Body);
            Assert.Contains(McpDefaults.AuthHeaderName, snippet.Body);
            Assert.Contains(token, snippet.Body);
        }

        var claude = snippets[0];
        Assert.Contains("--scope user", claude.Body);
        Assert.Contains("--transport http", claude.Body);
        Assert.Contains($"--header \"{headerLine}\"", claude.Body);
        Assert.Contains("~/.claude.json", claude.Intro);

        var codex = snippets[1];
        Assert.Contains("[mcp_servers.temno]", codex.Body);
        Assert.Contains("http_headers", codex.Body);
        Assert.DoesNotContain("codex mcp add", codex.Body);
        Assert.Contains("cannot reach 127.0.0.1", codex.Intro);

        var antigravity = snippets[2];
        Assert.Equal($"agy mcp add --header \"{headerLine}\" temno {endpoint}", antigravity.Body);
        Assert.Contains("~/.gemini/config/mcp_config.json", antigravity.Intro);

        var grokBuild = snippets[3];
        Assert.Contains("grok mcp add --transport http temno", grokBuild.Body);
        Assert.Contains($"--header \"{headerLine}\"", grokBuild.Body);
        Assert.Contains("~/.grok/config.toml", grokBuild.Intro);
        Assert.Contains("~/.cursor/mcp.json", grokBuild.Intro);

        var custom = snippets[4];
        Assert.Contains("\"type\": \"http\"", custom.Body);
        Assert.Contains("mcpServers", custom.Body);
    }

    [Theory]
    [InlineData("claude", "claude")]
    [InlineData("claude-code", "claude")]
    [InlineData("claude-desktop", "claude")]
    [InlineData(" Claude-Code ", "claude")]
    [InlineData("codex", "codex")]
    [InlineData("antigravity", "antigravity")]
    [InlineData("gemini", "antigravity")]
    [InlineData(" GEMINI ", "antigravity")]
    [InlineData("grok-build", "grok-build")]
    [InlineData("cursor", "grok-build")]
    [InlineData(" Cursor ", "grok-build")]
    [InlineData("grok", "grok-build")]
    [InlineData("custom", "custom")]
    [InlineData("muse", null)]
    [InlineData("unknown", null)]
    [InlineData("", null)]
    [InlineData("   ", null)]
    [InlineData(null, null)]
    public void NormalizeClientId_MapsLegacyIdsAndClearsRemoved(string? saved, string? expected)
    {
        Assert.Equal(expected, McpClientSetup.NormalizeClientId(saved));
        Assert.Equal("claude", McpClientSetup.DefaultClientId);
    }

    [Theory]
    [InlineData(McpExternalAccess.Ask, "ask")]
    [InlineData(McpExternalAccess.Trusted, "trusted")]
    [InlineData(McpExternalAccess.ReadOnly, "readOnly")]
    public void Save_RoundTripsExternalAccessAndSelectedClient(McpExternalAccess mode, string wire)
    {
        var path = Path.Combine(Path.GetTempPath(), "temno-mcp-tests", Guid.NewGuid().ToString("N"), "mcp-preferences.json");
        try
        {
            var prefs = new McpPreferences
            {
                AuthToken = McpPreferences.NewAuthToken(),
                ExternalAccess = mode,
                SelectedClient = "antigravity",
            };
            McpPreferences.Save(prefs, path);
            Assert.Contains($"\"externalAccess\": \"{wire}\"", File.ReadAllText(path));

            var loaded = McpPreferences.Load(path);
            Assert.Equal(mode, loaded.ExternalAccess);
            Assert.Equal("antigravity", loaded.SelectedClient);
            Assert.Equal(prefs.AuthToken, loaded.AuthToken);
            Assert.Equal(mode, McpPreferences.ReadExternalAccess(path));
        }
        finally
        {
            TryDeleteTree(Path.GetDirectoryName(path));
        }
    }

    [Theory]
    [InlineData("""{"authToken":"aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa"}""", McpExternalAccess.Ask, null)]
    [InlineData("""{"authToken":"aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa","externalAccess":"everything"}""", McpExternalAccess.Ask, null)]
    [InlineData("""{"authToken":"aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa","externalAccess":"TRUSTED"}""", McpExternalAccess.Trusted, null)]
    [InlineData("""{"authToken":"aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa","externalAccess":"readonly","selectedClient":"cursor"}""", McpExternalAccess.ReadOnly, "grok-build")]
    [InlineData("""{"authToken":"aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa","selectedClient":"grok"}""", McpExternalAccess.Ask, "grok-build")]
    [InlineData("""{"authToken":"aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa","selectedClient":"claude-desktop"}""", McpExternalAccess.Ask, "claude")]
    [InlineData("""{"authToken":"aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa","selectedClient":"gemini"}""", McpExternalAccess.Ask, "antigravity")]
    [InlineData("""{"authToken":"aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa","selectedClient":"muse"}""", McpExternalAccess.Ask, null)]
    [InlineData("""{"authToken":"aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa","selectedClient":"  "}""", McpExternalAccess.Ask, null)]
    public void Load_ReadsAccessSafelyAndMigratesLegacyClients(string json, McpExternalAccess access, string? client)
    {
        var path = Path.Combine(Path.GetTempPath(), "temno-mcp-tests", Guid.NewGuid().ToString("N"), "mcp-preferences.json");
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, json);
            var prefs = McpPreferences.Load(path);
            Assert.Equal(access, prefs.ExternalAccess);
            Assert.Equal(client, prefs.SelectedClient);
            Assert.True(prefs.Enabled);
            Assert.Equal(access, McpPreferences.ReadExternalAccess(path));
        }
        finally
        {
            TryDeleteTree(Path.GetDirectoryName(path));
        }
    }

    [Fact]
    public void ExternalAccess_MissingFileReadsAsAsk()
    {
        var path = Path.Combine(Path.GetTempPath(), "temno-mcp-tests", Guid.NewGuid().ToString("N"), "mcp-preferences.json");
        Assert.Equal(McpExternalAccess.Ask, McpPreferences.ReadExternalAccess(path));
        Assert.False(File.Exists(path));
    }

    [Fact]
    public void ExternalAccess_EveryModeHasALabelAndExplanation()
    {
        // WP-460: Settings → MCP lists every mode with its label and shows the explanation of the one picked.
        var labels = new HashSet<string>(StringComparer.Ordinal);
        foreach (var mode in Enum.GetValues<McpExternalAccess>())
        {
            Assert.False(string.IsNullOrWhiteSpace(McpExternalAccessPolicy.Label(mode)));
            Assert.False(string.IsNullOrWhiteSpace(McpExternalAccessPolicy.Explanation(mode)));
            Assert.True(labels.Add(McpExternalAccessPolicy.Label(mode)));
            Assert.Equal(mode, McpExternalAccessPolicy.FromWire(McpExternalAccessPolicy.ToWire(mode)));
        }
    }

    [Fact]
    public void Defaults_EndpointMatchesLoopbackContract()
    {
        // WP-334: the Mac contract's port is the production app's; a development build (Temno-Dev, and every test
        // build) binds the next port, so both apps answer at once.
        Assert.Equal(19789, McpDefaults.PortFor(TemnoEnvironment.Production));
        Assert.Equal(19790, McpDefaults.PortFor(TemnoEnvironment.Development));
        Assert.Equal(TemnoEnvironment.Development, HostedEndpoints.BuildEnvironment);
        Assert.Equal("http://127.0.0.1:19790/mcp", McpDefaults.Endpoint);
        Assert.Equal(19790, new McpServer().Port);
    }

    private static void TryDeleteTree(string? dir)
    {
        try
        {
            if (dir is not null && Directory.Exists(dir))
                Directory.Delete(dir, recursive: true);
        }
        catch
        {
            // temp cleanup is best-effort
        }
    }
}
