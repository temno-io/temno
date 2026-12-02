using System.Text.Json.Nodes;

namespace Temno.Mcp;

/// <summary>Copy-paste configs so local MCP clients can reach the loopback Temno server.</summary>
public readonly record struct McpClientSnippet(string Id, string Name, string Intro, string Body);

public static class McpClientSetup
{
    /// <summary>The snippet shown when nothing has been picked yet.</summary>
    public const string DefaultClientId = ClaudeId;

    public const string ClaudeId = "claude";
    public const string CodexId = "codex";
    public const string AntigravityId = "antigravity";
    public const string GrokBuildId = "grok-build";
    public const string CustomId = "custom";

    /// <summary>
    /// Normalizes a saved client pick to one of the current preset IDs, migrating legacy picks
    /// (claude-code/claude-desktop → claude; gemini → antigravity; cursor/grok → grok-build)
    /// and clearing removed IDs so they fall back to the default.
    /// </summary>
    public static string? NormalizeClientId(string? id)
    {
        if (string.IsNullOrWhiteSpace(id))
            return null;
        return id.Trim().ToLowerInvariant() switch
        {
            ClaudeId or "claude-code" or "claude-desktop" => ClaudeId,
            CodexId => CodexId,
            AntigravityId or "gemini" => AntigravityId,
            GrokBuildId or "cursor" or "grok" => GrokBuildId,
            CustomId => CustomId,
            _ => null,
        };
    }

    public static IReadOnlyList<McpClientSnippet> Build(string endpoint, string authToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(endpoint);
        ArgumentException.ThrowIfNullOrWhiteSpace(authToken);

        var headerName = McpDefaults.AuthHeaderName;
        var headerLine = $"{headerName}: {authToken}";

        return
        [
            new(
                ClaudeId,
                "Claude",
                "Run once in a terminal. Saves user-wide to ~/.claude.json so Claude Code CLI and Claude Desktop share it across projects. Restart Claude afterward.",
                $"claude mcp add --scope user --transport http temno {endpoint} --header \"{headerLine}\""),
            new(
                CodexId,
                "Codex",
                "Add this to ~/.codex/config.toml on this PC (loopback only — browser ChatGPT cannot reach 127.0.0.1).",
                $"[mcp_servers.temno]\n" +
                $"url = \"{endpoint}\"\n" +
                $"http_headers = {{ \"{headerName}\" = \"{authToken}\" }}"),
            new(
                AntigravityId,
                "Antigravity",
                "Run once in a terminal. Saves globally to ~/.gemini/config/mcp_config.json so Antigravity and the agy CLI share it across sessions.",
                $"agy mcp add --header \"{headerLine}\" temno {endpoint}"),
            new(
                GrokBuildId,
                "Grok Build",
                "Run once in a terminal. Saves user-wide to ~/.grok/config.toml for Grok Build and Grok CLI (which also reads ~/.cursor/mcp.json). grok.com cannot see loopback.",
                $"grok mcp add --transport http temno {endpoint} --header \"{headerLine}\""),
            new(
                CustomId,
                "Custom",
                "For any other local Streamable HTTP MCP client. Merge into its mcpServers config, or use the Server URL and Access token above.",
                ToPrettyJson(new JsonObject
                {
                    ["mcpServers"] = new JsonObject
                    {
                        ["temno"] = new JsonObject
                        {
                            ["type"] = "http",
                            ["url"] = endpoint,
                            ["headers"] = new JsonObject { [headerName] = authToken },
                        },
                    },
                })),
        ];
    }

    public static IReadOnlyList<McpClientSnippet> ForCurrent(string? authToken)
        => string.IsNullOrWhiteSpace(authToken)
            ? []
            : Build(McpDefaults.Endpoint, authToken);

    private static string ToPrettyJson(JsonObject node)
        => node.ToJsonString(new System.Text.Json.JsonSerializerOptions { WriteIndented = true });
}
