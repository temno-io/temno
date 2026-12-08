using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Temno.Core.IO;

namespace Temno.Core.Agent;

public sealed class AnthropicToolSchema
{
    public required string Name { get; init; }
    public required string Description { get; init; }
    public JsonNode? InputSchema { get; init; }

    public static IReadOnlyList<AnthropicToolSchema> FromCatalog(
        IEnumerable<(string Name, string Description, JsonNode? InputSchema)> tools)
    {
        ArgumentNullException.ThrowIfNull(tools);
        return tools.Select(t => new AnthropicToolSchema
        {
            Name = t.Name,
            Description = t.Description,
            InputSchema = t.InputSchema,
        }).ToList();
    }
}

public sealed class AnthropicTurn
{
    public required string StopReason { get; init; }
    public required IReadOnlyList<AgentContentBlock> Blocks { get; init; }

    /// <summary>
    /// The provider's own content array, thinking blocks and signatures included, which Anthropic requires back
    /// unmodified while the reply's tool loop runs. Null from a provider that has no such requirement.
    /// </summary>
    public JsonArray? ProviderContent { get; init; }
}

public enum AnthropicClientErrorKind
{
    MissingApiKey,
    HttpError,
    InvalidResponse,
    // A message the client refuses before sending (an attachment it cannot read, too many images).
    InvalidRequest,
}

public sealed class AnthropicClientException : Exception
{
    public AnthropicClientErrorKind Kind { get; }
    public int? StatusCode { get; }

    public AnthropicClientException(AnthropicClientErrorKind kind, string message, int? statusCode = null)
        : base(message)
    {
        Kind = kind;
        StatusCode = statusCode;
    }
}

public static class AgentSetup
{
    public const string MissingKeyError = "No API key is set for chat on your own key.";

    public const string MissingKeyCta =
        "Sign in for hosted chat, add your own API key in Settings, or use the Tools console.";
}

/// <summary>
/// The effort a chat on the user's own key asks for. An unset preference keeps the rule this client always had:
/// low on the default model, the model's own default on any other. "default" never sends one.
/// </summary>
public static class AgentEffort
{
    public const string ModelDefault = "default";
    public static readonly IReadOnlyList<string> AnthropicLevels = ["low", "medium", "high", "xhigh", "max"];
    public static readonly IReadOnlyList<string> OpenAiLevels = ["minimal", "low", "medium", "high", "xhigh"];

    /// <summary>The level to send, or null to send none.</summary>
    public static string? Resolve(string? preference, string model)
    {
        var value = preference?.Trim().ToLowerInvariant() ?? "";
        if (value.Length == 0)
            return string.Equals(model, AgentPrefs.DefaultModel, StringComparison.Ordinal) ? "low" : null;
        return value == ModelDefault ? null : value;
    }
}

public sealed class AnthropicClient : IAgentChatClient
{
    public const string ApiVersion = "2023-06-01";
    public const string DefaultModel = AgentPrefs.DefaultModel;
    public const string DefaultBaseUrl = AgentPrefs.DefaultBaseUrl;
    // A quiet stream longer than this is a lost connection; Anthropic pings an open stream well inside it.
    public static readonly TimeSpan StreamIdleTimeout = TimeSpan.FromSeconds(90);

    private readonly string _apiKey;
    private readonly string _baseUrl;
    private readonly string _model;
    private readonly int _maxTokens;
    private readonly string? _effort;
    private readonly HttpClient _http;
    private readonly bool _ownsHttp;

    /// <param name="maxTokens">0 picks by effort: thinking shares the output budget on Claude 5, so higher effort gets more.</param>
    /// <param name="effort"> the effort preference (<see cref="AgentEffort.Resolve"/>); null keeps the old rule.</param>
    public AnthropicClient(
        string? apiKey,
        string? baseUrl = null,
        string? model = null,
        HttpClient? httpClient = null,
        int maxTokens = 0,
        string? effort = null)
    {
        _apiKey = apiKey?.Trim() ?? "";
        _baseUrl = string.IsNullOrWhiteSpace(baseUrl)
            ? DefaultBaseUrl
            : baseUrl.Trim().TrimEnd('/');
        _model = string.IsNullOrWhiteSpace(model) ? DefaultModel : model.Trim();
        _effort = AgentEffort.Resolve(effort, _model);
        _maxTokens = maxTokens > 0 ? maxTokens : _effort is "xhigh" or "max" ? 32768 : _effort is "high" ? 16384 : 8192;
        if (httpClient is null)
        {
            _http = new HttpClient { Timeout = TimeSpan.FromMinutes(5) };
            _ownsHttp = true;
        }
        else
        {
            _http = httpClient;
            _ownsHttp = false;
        }
    }

    public bool HasApiKey => _apiKey.Length > 0;

    public string MessagesUrl => _baseUrl + "/v1/messages";

    public string Model => _model;

    /// <summary>The effort this client sends, or null when it sends none.</summary>
    public string? Effort => _effort;

    public static AnthropicClient FromPreferences(UserPreferences prefs, HttpClient? httpClient = null)
    {
        ArgumentNullException.ThrowIfNull(prefs);
        return new AnthropicClient(
            prefs.ResolveAgentApiKey(),
            prefs.ResolveAgentBaseUrl(),
            prefs.ResolveAgentModel(),
            httpClient,
            effort: prefs.Agent.Effort);
    }

    public Task<AnthropicTurn> CompleteAsync(
        string system,
        IReadOnlyList<AnthropicToolSchema> tools,
        IReadOnlyList<AgentMessage> messages,
        CancellationToken cancellationToken = default) =>
        CompleteAsync(new AgentChatRequest { System = system, Tools = tools, Messages = messages }, cancellationToken);

    /// <summary>
    /// One streamed call. Visible text reaches <see cref="AgentChatRequest.OnTextDelta"/> as it arrives; the turn
    /// returned holds the reply's blocks and the provider's raw content. A server that answers with plain JSON (a proxy that
    /// ignores <c>stream</c>) is read as one reply.
    /// </summary>
    public async Task<AnthropicTurn> CompleteAsync(AgentChatRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (!HasApiKey)
            throw new AnthropicClientException(AnthropicClientErrorKind.MissingApiKey, AgentSetup.MissingKeyError);

        using var message = new HttpRequestMessage(HttpMethod.Post, MessagesUrl);
        message.Headers.TryAddWithoutValidation("x-api-key", _apiKey);
        message.Headers.TryAddWithoutValidation("anthropic-version", ApiVersion);
        message.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));
        message.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        message.Content = new StringContent(BuildRequestBody(request), Encoding.UTF8, "application/json");

        using var response = await _http.SendAsync(message, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
            .ConfigureAwait(false);
        if ((int)response.StatusCode >= 400)
        {
            var body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            var excerpt = body.Length > 500 ? body[..500] : body;
            throw new AnthropicClientException(
                AnthropicClientErrorKind.HttpError,
                $"Anthropic API error ({(int)response.StatusCode}): {excerpt}",
                (int)response.StatusCode);
        }

        if (!string.Equals(response.Content.Headers.ContentType?.MediaType, "text/event-stream", StringComparison.OrdinalIgnoreCase))
        {
            var turn = ParseTurn(await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false));
            foreach (var block in turn.Blocks.Where(b => b.Kind == AgentContentBlock.KindText))
                request.OnTextDelta?.Invoke(block.Text ?? "");
            return turn;
        }

        using var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        return await ReadStreamAsync(stream, request.OnTextDelta, cancellationToken).ConfigureAwait(false);
    }

    public string BuildRequestBody(
        string system,
        IReadOnlyList<AnthropicToolSchema> tools,
        IReadOnlyList<AgentMessage> messages) =>
        BuildRequestBody(new AgentChatRequest { System = system, Tools = tools, Messages = messages });

    /// <summary>
    /// The request: streamed, with three prompt-cache breakpoints: the last tool definition (caching every tool),
    /// the system text, and the last block of the conversation, so each step of a tool loop reads what the step before
    /// wrote. Prompts under a model's minimum are simply not cached.
    /// </summary>
    public string BuildRequestBody(AgentChatRequest request)
    {
        var messages = BuildMessages(request.Messages, request.FinalInstruction);
        if (messages.LastOrDefault() is JsonObject last && last["content"] is JsonArray content
            && content.LastOrDefault(b => b is JsonObject o && o["type"]?.GetValue<string>() is "text" or "tool_result" or "image"
                && !(o["type"]?.GetValue<string>() == "text" && string.IsNullOrEmpty(o["text"]?.GetValue<string>()))) is JsonObject tail)
            tail["cache_control"] = Ephemeral();

        var body = new JsonObject
        {
            ["model"] = _model,
            ["max_tokens"] = _maxTokens,
            ["stream"] = true,
            ["system"] = new JsonArray(new JsonObject
            {
                ["type"] = "text",
                ["text"] = request.System,
                ["cache_control"] = Ephemeral(),
            }),
            ["messages"] = messages,
        };

        if (request.Tools.Count > 0)
        {
            var toolBlocks = new JsonArray();
            foreach (var tool in request.Tools)
            {
                JsonNode schema = tool.InputSchema is null
                    ? new JsonObject { ["type"] = "object" }
                    : JsonNode.Parse(tool.InputSchema.ToJsonString())
                      ?? new JsonObject { ["type"] = "object" };
                toolBlocks.Add(new JsonObject
                {
                    ["name"] = tool.Name,
                    ["description"] = tool.Description,
                    ["input_schema"] = schema,
                });
            }

            ((JsonObject)toolBlocks[^1]!)["cache_control"] = Ephemeral();
            body["tools"] = toolBlocks;
            // The closing report: the history keeps its tool calls, and the model may call none.
            if (request.ToolsOff)
                body["tool_choice"] = new JsonObject { ["type"] = "none" };
        }

        if (_effort is not null)
        {
            body["output_config"] = new JsonObject
            {
                ["effort"] = _effort,
            };
        }

        return body.ToJsonString();
    }

    private static JsonObject Ephemeral() => new() { ["type"] = "ephemeral" };

    private static JsonArray BuildMessages(IReadOnlyList<AgentMessage> messages, string? finalInstruction)
    {
        var images = AgentImageBudget.For(messages);
        var merged = new List<(string Role, JsonArray Content)>();
        foreach (var message in messages)
        {
            // A message Temno wrote (a turn report) is shown, never sent back as model history.
            if (message.Role == AgentMessageRole.system || message.Origin is not null)
                continue;

            var content = new JsonArray();
            if (message.Role == AgentMessageRole.assistant && message.ProviderContent is { Count: > 0 } raw)
            {
                // The reply as the provider sent it, thinking and signatures included, during its own tool loop.
                foreach (var node in raw)
                    content.Add(node?.DeepClone());
            }
            else
            {
                // The user's attachments first, which is how Claude reads images best, then the text.
                if (message.Role == AgentMessageRole.user && message.Images is { Count: > 0 } attached)
                {
                    var omitted = new List<int>();
                    for (var i = 0; i < attached.Count; i++)
                    {
                        if (images.Keeps(attached[i]))
                            content.Add(ImageBlock(attached[i].MediaType, attached[i].Base64));
                        else
                            omitted.Add(i + 1);
                    }
                    if (AgentImageBudget.Note(omitted, attached.Count, "the user attached to this message") is { } note)
                        content.Add(new JsonObject { ["type"] = "text", ["text"] = note });
                }
                foreach (var block in message.Blocks)
                {
                    var node = ToApiContent(block, images);
                    if (node is not null)
                        content.Add(node);
                }
            }

            if (content.Count == 0)
                continue;

            var role = message.Role == AgentMessageRole.assistant ? "assistant" : "user";
            if (merged.Count > 0 && merged[^1].Role == role)
            {
                foreach (var node in content)
                {
                    if (node is not null)
                        merged[^1].Content.Add(node.DeepClone());
                }
            }
            else
            {
                merged.Add((role, content));
            }
        }

        // Temno's report instruction follows the last tool results in the same user turn (tool_result blocks first).
        if (!string.IsNullOrEmpty(finalInstruction))
        {
            var instruction = new JsonObject { ["type"] = "text", ["text"] = finalInstruction };
            if (merged.Count > 0 && merged[^1].Role == "user")
                merged[^1].Content.Add(instruction);
            else
                merged.Add(("user", new JsonArray(instruction)));
        }

        var result = new JsonArray();
        foreach (var (role, content) in merged)
        {
            result.Add(new JsonObject
            {
                ["role"] = role,
                ["content"] = content,
            });
        }

        return result;
    }

    private static JsonObject ImageBlock(string? mediaType, string? data) => new()
    {
        ["type"] = "image",
        ["source"] = new JsonObject
        {
            ["type"] = "base64",
            ["media_type"] = mediaType,
            ["data"] = data,
        },
    };

    private static JsonObject? ToApiContent(AgentContentBlock block, AgentImageBudget images)
    {
        switch (block.Kind)
        {
            case AgentContentBlock.KindText:
                if (string.IsNullOrEmpty(block.Text))
                    return null;
                return new JsonObject { ["type"] = "text", ["text"] = block.Text };

            case AgentContentBlock.KindToolUse:
                JsonNode input;
                try
                {
                    input = JsonNode.Parse(string.IsNullOrWhiteSpace(block.Input) ? "{}" : block.Input)
                            ?? new JsonObject();
                }
                catch (JsonException)
                {
                    input = new JsonObject();
                }

                return new JsonObject
                {
                    ["type"] = "tool_use",
                    ["id"] = block.Id ?? "",
                    ["name"] = block.Name ?? "",
                    ["input"] = input,
                };

            case AgentContentBlock.KindToolResult:
                var content = new JsonArray();
                var items = block.Content ?? [];
                var pictures = items.Count(i => i.Kind == AgentToolResultBlock.KindImage && !string.IsNullOrEmpty(i.Base64));
                var position = 0;
                var omitted = new List<int>();
                foreach (var item in items)
                {
                    if (item.Kind == AgentToolResultBlock.KindImage
                        && !string.IsNullOrEmpty(item.Base64)
                        && !string.IsNullOrEmpty(item.MediaType))
                    {
                        position++;
                        // The desktop budget; an older frame is named where it was.
                        if (images.Keeps(item))
                            content.Add(ImageBlock(item.MediaType, item.Base64));
                        else
                            omitted.Add(position);
                    }
                    else if (item.Kind != AgentToolResultBlock.KindImage)
                    {
                        content.Add(new JsonObject
                        {
                            ["type"] = "text",
                            ["text"] = item.Text ?? "",
                        });
                    }
                }
                if (AgentImageBudget.Note(omitted, pictures, "from this tool result") is { } note)
                    content.Add(new JsonObject { ["type"] = "text", ["text"] = note });

                return new JsonObject
                {
                    ["type"] = "tool_result",
                    ["tool_use_id"] = block.ToolUseId ?? "",
                    ["content"] = content,
                    ["is_error"] = block.IsError ?? false,
                };

            default:
                return null;
        }
    }

    /// <summary>
    /// Reads Anthropic's server-sent events into one reply. Text blocks stream to <paramref name="onText"/>
    /// tool inputs are assembled from their JSON fragments; thinking blocks are kept, with their signatures, in the raw
    /// content only. An <c>error</c> event, or a stream that ends before <c>message_stop</c>, is a failed call.
    /// </summary>
    public static async Task<AnthropicTurn> ReadStreamAsync(Stream stream, Action<string>? onText, CancellationToken cancellationToken)
    {
        var blocks = new SortedDictionary<int, JsonObject>();
        var inputs = new Dictionary<int, StringBuilder>();
        string stop = "end_turn";
        bool stopped = false;
        using var reader = new StreamReader(stream, new UTF8Encoding(false));
        var data = new StringBuilder();
        while (true)
        {
            using var idle = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            idle.CancelAfter(StreamIdleTimeout);
            string? line;
            try { line = await reader.ReadLineAsync(idle.Token).ConfigureAwait(false); }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                throw new AnthropicClientException(AnthropicClientErrorKind.InvalidResponse,
                    "The Anthropic stream went quiet and was closed. Send the message again.");
            }
            if (line is null)
                break;
            if (line.Length == 0)
            {
                if (data.Length > 0 && Handle(data.ToString()))
                    break;
                data.Clear();
                continue;
            }
            if (line.StartsWith("data:", StringComparison.Ordinal))
            {
                if (data.Length > 0) data.Append('\n');
                data.Append(line.AsSpan(5).TrimStart());
            }
        }
        if (!stopped && data.Length > 0)
            Handle(data.ToString());
        if (!stopped)
            throw new AnthropicClientException(AnthropicClientErrorKind.InvalidResponse,
                "The Anthropic stream ended before the reply finished. Send the message again.");

        var raw = new JsonArray();
        var result = new List<AgentContentBlock>();
        foreach (var (index, block) in blocks)
        {
            var type = block["type"]?.GetValue<string>();
            if (type == "tool_use")
            {
                var json = inputs.TryGetValue(index, out var parts) && parts.Length > 0 ? parts.ToString() : "{}";
                JsonNode input;
                try { input = JsonNode.Parse(json) ?? new JsonObject(); }
                catch (JsonException)
                {
                    throw new AnthropicClientException(AnthropicClientErrorKind.InvalidResponse,
                        "Anthropic returned a tool call whose input is not valid JSON.");
                }
                block["input"] = input;
                result.Add(AgentContentBlock.ToolUse(block["id"]?.GetValue<string>() ?? "", block["name"]?.GetValue<string>() ?? "",
                    input.ToJsonString()));
            }
            else if (type == "text" && block["text"]?.GetValue<string>() is { Length: > 0 } text)
                result.Add(AgentContentBlock.FromText(text));
            // A text block that stayed empty is not sent back: Anthropic refuses empty text blocks.
            if (type != "text" || block["text"]?.GetValue<string>() is { Length: > 0 })
                raw.Add(block);
        }
        return new AnthropicTurn { StopReason = stop, Blocks = result, ProviderContent = raw };

        // An event of the wrong shape (an array, a repeated key, a number where text belongs) is the provider's fault, not the
        // user's: it ends the reply with a readable error rather than a runtime message.
        bool Handle(string payload)
        {
            try { return HandleEvent(payload); }
            catch (Exception ex) when (ex is InvalidOperationException or FormatException or ArgumentException)
            {
                throw new AnthropicClientException(AnthropicClientErrorKind.InvalidResponse, "Anthropic sent an event Temno cannot read.");
            }
        }

        bool HandleEvent(string payload)
        {
            JsonNode? evt;
            try { evt = JsonNode.Parse(payload); }
            catch (JsonException)
            {
                throw new AnthropicClientException(AnthropicClientErrorKind.InvalidResponse, "Anthropic sent an event that is not valid JSON.");
            }
            switch (evt?["type"]?.GetValue<string>())
            {
                case "content_block_start":
                {
                    var index = evt["index"]?.GetValue<int>() ?? 0;
                    if (evt["content_block"] is JsonObject start)
                        blocks[index] = (JsonObject)start.DeepClone();
                    break;
                }
                case "content_block_delta":
                {
                    var index = evt["index"]?.GetValue<int>() ?? 0;
                    if (!blocks.TryGetValue(index, out var block) || evt["delta"] is not JsonObject delta) break;
                    switch (delta["type"]?.GetValue<string>())
                    {
                        case "text_delta":
                            var part = delta["text"]?.GetValue<string>() ?? "";
                            block["text"] = (block["text"]?.GetValue<string>() ?? "") + part;
                            onText?.Invoke(part);
                            break;
                        case "input_json_delta":
                            if (!inputs.TryGetValue(index, out var input)) inputs[index] = input = new StringBuilder();
                            input.Append(delta["partial_json"]?.GetValue<string>() ?? "");
                            break;
                        case "thinking_delta":
                            block["thinking"] = (block["thinking"]?.GetValue<string>() ?? "") + (delta["thinking"]?.GetValue<string>() ?? "");
                            break;
                        case "signature_delta":
                            block["signature"] = (block["signature"]?.GetValue<string>() ?? "") + (delta["signature"]?.GetValue<string>() ?? "");
                            break;
                    }
                    break;
                }
                case "message_delta":
                    if (evt["delta"]?["stop_reason"] is JsonValue reason && reason.TryGetValue<string>(out var value) && value.Length > 0)
                        stop = value;
                    break;
                case "message_stop":
                    stopped = true;
                    return true;
                case "error":
                    var error = evt["error"]?["message"]?.GetValue<string>() ?? "unknown error";
                    var kind = evt["error"]?["type"]?.GetValue<string>();
                    throw new AnthropicClientException(AnthropicClientErrorKind.HttpError,
                        $"Anthropic API error ({kind ?? "stream"}): {error}");
            }
            return false;
        }
    }

    internal static AnthropicTurn ParseTurn(string body)
    {
        JsonNode? root;
        try
        {
            root = JsonNode.Parse(body);
        }
        catch (JsonException ex)
        {
            throw new AnthropicClientException(
                AnthropicClientErrorKind.InvalidResponse,
                "Anthropic API returned invalid JSON: " + ex.Message);
        }

        if (root is not JsonObject obj)
        {
            throw new AnthropicClientException(
                AnthropicClientErrorKind.InvalidResponse,
                "Anthropic API returned a non-object response.");
        }

        var stop = obj["stop_reason"]?.GetValue<string>() ?? "end_turn";
        var blocks = new List<AgentContentBlock>();
        var raw = new JsonArray();
        if (obj["content"] is JsonArray content)
        {
            foreach (var item in content)
            {
                if (item is not JsonObject block)
                    continue;
                var type = block["type"]?.GetValue<string>();
                if (type == "text")
                {
                    var text = block["text"]?.GetValue<string>() ?? "";
                    if (text.Length > 0)
                    {
                        blocks.Add(AgentContentBlock.FromText(text));
                        raw.Add(block.DeepClone());
                    }
                }
                else if (type == "tool_use")
                {
                    var id = block["id"]?.GetValue<string>() ?? "";
                    var name = block["name"]?.GetValue<string>() ?? "";
                    var input = block["input"] is null ? "{}" : block["input"]!.ToJsonString();
                    blocks.Add(AgentContentBlock.ToolUse(id, name, input));
                    raw.Add(block.DeepClone());
                }
                else if (type is "thinking" or "redacted_thinking")
                    raw.Add(block.DeepClone());
            }
        }

        return new AnthropicTurn { StopReason = stop, Blocks = blocks, ProviderContent = raw };
    }

    public void DisposeOwned()
    {
        if (_ownsHttp)
            _http.Dispose();
    }
}
