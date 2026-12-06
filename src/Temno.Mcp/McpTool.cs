using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace Temno.Mcp;

public class McpTool
{
    [JsonPropertyName("name")]
    public string Name { get; set; } = string.Empty;

    [JsonPropertyName("title")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Title { get; set; }

    [JsonPropertyName("description")]
    public string Description { get; set; } = string.Empty;

    [JsonPropertyName("inputSchema")]
    public JsonObject InputSchema { get; set; } = [];

    [JsonPropertyName("annotations")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public McpToolAnnotations? Annotations { get; set; }
}

/// <summary>
/// MCP ToolAnnotations (2025-03-26+). Declarative behavioral hints advertised on <c>tools/list</c>;
/// omitted from hosted OpenAI function exports (<c>approved-tools.json</c>).
/// </summary>
public sealed class McpToolAnnotations
{
    [JsonPropertyName("title")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Title { get; set; }

    [JsonPropertyName("readOnlyHint")]
    public bool ReadOnlyHint { get; init; }

    [JsonPropertyName("destructiveHint")]
    public bool DestructiveHint { get; init; }

    [JsonPropertyName("idempotentHint")]
    public bool IdempotentHint { get; init; }

    [JsonPropertyName("openWorldHint")]
    public bool OpenWorldHint { get; init; }
}
