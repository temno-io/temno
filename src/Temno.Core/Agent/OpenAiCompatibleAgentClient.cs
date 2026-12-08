using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Temno.Core.IO;

namespace Temno.Core.Agent;

/// <summary>
/// Chat on the user's own key against an OpenAI-compatible <c>/chat/completions</c> endpoint (OpenAI, OpenRouter,
/// LM Studio, Ollama, llama.cpp and the like), streamed. The base URL ends at the API root
/// (<c>https://api.openai.com/v1</c>); a URL that already ends in <c>/chat/completions</c> is used as given. A loopback
/// server needs no key. Tool results are text: their images follow them in one user message, as OpenAI requires.
/// A model that refuses image input (a 4xx saying so, to a request that carried images) is asked again without them, and
/// this client sends none for the rest of its message, so a text-only model keeps working in a chat that holds pictures.
/// Each message starts with images again, so a passing error never downgrades a model that can see.
/// </summary>
public sealed class OpenAiCompatibleAgentClient : IAgentChatClient
{
    public const string DefaultBaseUrl = "https://api.openai.com/v1";
    public static readonly TimeSpan StreamIdleTimeout = TimeSpan.FromSeconds(90);

    // Set once this endpoint's model refused image input during this message (one client serves one message's steps).
    private bool _textOnly;

    private readonly string _apiKey;
    private readonly string _baseUrl;
    private readonly string _model;
    private readonly string? _effort;
    private readonly HttpClient _http;

    public OpenAiCompatibleAgentClient(string? apiKey, string? baseUrl, string? model, HttpClient? httpClient = null, string? effort = null)
    {
        _apiKey = apiKey?.Trim() ?? "";
        _baseUrl = string.IsNullOrWhiteSpace(baseUrl) ? DefaultBaseUrl : baseUrl.Trim().TrimEnd('/');
        _model = model?.Trim() ?? "";
        var level = effort?.Trim().ToLowerInvariant() ?? "";
        _effort = level.Length == 0 || level == AgentEffort.ModelDefault ? null : level;
        _http = httpClient ?? new HttpClient { Timeout = TimeSpan.FromMinutes(5) };
    }

    public static OpenAiCompatibleAgentClient FromPreferences(UserPreferences prefs, HttpClient? httpClient = null)
    {
        ArgumentNullException.ThrowIfNull(prefs);
        return new OpenAiCompatibleAgentClient(prefs.ResolveOpenAiApiKey(), prefs.ResolveOpenAiBaseUrl(),
            prefs.ResolveOpenAiModel(), httpClient, prefs.Agent.Effort);
    }

    /// <summary>A key, or a server on this machine, which usually takes none.</summary>
    public bool HasApiKey => _apiKey.Length > 0 || IsLoopback(_baseUrl);

    public string CompletionsUrl => _baseUrl.EndsWith("/chat/completions", StringComparison.OrdinalIgnoreCase)
        ? _baseUrl : _baseUrl + "/chat/completions";

    public string Model => _model;

    /// <summary>True for an http(s) URL on localhost or a loopback address.</summary>
    public static bool IsLoopback(string? url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https"
        && (uri.IsLoopback || string.Equals(uri.Host, "localhost", StringComparison.OrdinalIgnoreCase));

    private bool IsOpenRouter => Uri.TryCreate(_baseUrl, UriKind.Absolute, out var uri)
        && uri.Host.EndsWith("openrouter.ai", StringComparison.OrdinalIgnoreCase);

    /// <summary>False once this endpoint's model has refused image input during this client's message.</summary>
    public bool SendsImages => !_textOnly;

    public async Task<AnthropicTurn> CompleteAsync(AgentChatRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (!HasApiKey)
            throw new AnthropicClientException(AnthropicClientErrorKind.MissingApiKey, AgentSetup.MissingKeyError);
        if (_model.Length == 0)
            throw new AnthropicClientException(AnthropicClientErrorKind.InvalidRequest,
                "Set a model ID for your OpenAI-compatible endpoint in Settings → AI Chat.");

        var json = BuildRequestBody(request);
        var response = await PostAsync(json, cancellationToken).ConfigureAwait(false);
        try
        {
            if ((int)response.StatusCode >= 400)
            {
                var body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
                if (SendsImages && RefusedImages((int)response.StatusCode, body) && json.Contains("\"image_url\"", StringComparison.Ordinal))
                {
                    // A text-only model: every picture in the history becomes a note, now and for this message's later steps.
                    _textOnly = true;
                    response.Dispose();
                    response = await PostAsync(BuildRequestBody(request), cancellationToken).ConfigureAwait(false);
                    if ((int)response.StatusCode >= 400)
                        body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
                }
                if ((int)response.StatusCode >= 400)
                {
                    var excerpt = body.Length > 500 ? body[..500] : body;
                    throw new AnthropicClientException(AnthropicClientErrorKind.HttpError,
                        $"Chat endpoint error ({(int)response.StatusCode}): {excerpt}", (int)response.StatusCode);
                }
            }
            return await ReadResponseAsync(response, request, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            response.Dispose();
        }
    }

    // OpenRouter answers 404 "No endpoints found that support image input"; OpenAI, vLLM, Ollama and LM Studio a 400 saying
    // the model takes no images or vision. A refusal that only mentions an image (a safety block, a tool named
    // generate_image) does not count.
    private static readonly System.Text.RegularExpressions.Regex ImageRefusal = new(
        "image input|support(s|ed)? (for )?images?|images? (are|is) not supported|does ?n[o']t support (image|vision)|not (a )?(vision|multimodal)|image_url is only supported|vision is not supported",
        System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.CultureInvariant);

    private static bool RefusedImages(int status, string body) => status is 400 or 404 or 415 or 422 && ImageRefusal.IsMatch(body);

    private static string ErrorText(JsonNode error) =>
        error is JsonValue value && value.TryGetValue<string>(out var plain) ? plain
        : error is JsonObject o && o["message"] is JsonValue m && m.TryGetValue<string>(out var message) ? message
        : error.ToJsonString();

    private async Task<HttpResponseMessage> PostAsync(string json, CancellationToken cancellationToken)
    {
        using var message = new HttpRequestMessage(HttpMethod.Post, CompletionsUrl);
        if (_apiKey.Length > 0)
            message.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _apiKey);
        if (IsOpenRouter)
        {
            message.Headers.TryAddWithoutValidation("HTTP-Referer", "https://temno.io");
            message.Headers.TryAddWithoutValidation("X-Title", "Temno");
        }
        message.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));
        message.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        message.Content = new StringContent(json, Encoding.UTF8, "application/json");
        return await _http.SendAsync(message, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
    }

    private static async Task<AnthropicTurn> ReadResponseAsync(HttpResponseMessage response, AgentChatRequest request, CancellationToken cancellationToken)
    {
        if (!string.Equals(response.Content.Headers.ContentType?.MediaType, "text/event-stream", StringComparison.OrdinalIgnoreCase))
        {
            var turn = ParseCompletion(await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false));
            foreach (var block in turn.Blocks.Where(b => b.Kind == AgentContentBlock.KindText))
                request.OnTextDelta?.Invoke(block.Text ?? "");
            return turn;
        }

        using var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        return await ReadStreamAsync(stream, request.OnTextDelta, cancellationToken).ConfigureAwait(false);
    }

    public string BuildRequestBody(AgentChatRequest request)
    {
        var body = new JsonObject
        {
            ["model"] = _model,
            ["stream"] = true,
            ["messages"] = BuildMessages(request, SendsImages),
        };
        if (request.Tools.Count > 0)
        {
            body["tools"] = new JsonArray(request.Tools.Select(tool => (JsonNode)new JsonObject
            {
                ["type"] = "function",
                ["function"] = new JsonObject
                {
                    ["name"] = tool.Name,
                    ["description"] = tool.Description,
                    ["parameters"] = tool.InputSchema?.DeepClone() ?? new JsonObject { ["type"] = "object" },
                },
            }).ToArray());
            if (request.ToolsOff)
                body["tool_choice"] = "none";
        }
        // OpenRouter takes reasoning.effort; OpenAI and most local servers take reasoning_effort.
        if (_effort is not null)
        {
            if (IsOpenRouter) body["reasoning"] = new JsonObject { ["effort"] = _effort };
            else body["reasoning_effort"] = _effort;
        }
        // No output cap is sent: every endpoint then allows the model's own maximum, and OpenAI refuses a cap above it.
        return body.ToJsonString();
    }

    internal static JsonArray BuildMessages(AgentChatRequest request, bool sendImages = true)
    {
        var images = sendImages ? AgentImageBudget.For(request.Messages) : AgentImageBudget.NoImages;
        var result = new JsonArray(new JsonObject { ["role"] = "system", ["content"] = request.System });
        foreach (var message in request.Messages)
        {
            // A message Temno wrote (a turn report) is shown, never sent back as model history.
            if (message.Role == AgentMessageRole.system || message.Origin is not null)
                continue;

            if (message.Role == AgentMessageRole.assistant)
            {
                var text = string.Join("\n", message.Blocks.Where(b => b.Kind == AgentContentBlock.KindText && !string.IsNullOrEmpty(b.Text)).Select(b => b.Text));
                var calls = message.Blocks.Where(b => b.Kind == AgentContentBlock.KindToolUse).Select(b => (JsonNode)new JsonObject
                {
                    ["id"] = b.Id ?? "",
                    ["type"] = "function",
                    ["function"] = new JsonObject { ["name"] = b.Name ?? "", ["arguments"] = string.IsNullOrWhiteSpace(b.Input) ? "{}" : b.Input },
                }).ToArray();
                if (text.Length == 0 && calls.Length == 0)
                    continue;
                var assistant = new JsonObject { ["role"] = "assistant", ["content"] = text.Length > 0 ? text : null };
                if (calls.Length > 0)
                    assistant["tool_calls"] = new JsonArray(calls);
                result.Add(assistant);
                continue;
            }

            // A user message: tool results first (each a tool message, their images after them in one user message), then
            // anything the user said or attached.
            var pictures = new JsonArray();
            foreach (var block in message.Blocks.Where(b => b.Kind == AgentContentBlock.KindToolResult))
            {
                var items = block.Content ?? [];
                var frames = items.Where(i => i.Kind == AgentToolResultBlock.KindImage && !string.IsNullOrEmpty(i.Base64)).ToList();
                var kept = frames.Where(images.Keeps).ToList();
                var omitted = frames.Select((f, i) => (f, i)).Where(x => !images.Keeps(x.f)).Select(x => x.i + 1).ToList();
                var text = string.Join("\n", items.Where(i => i.Kind != AgentToolResultBlock.KindImage).Select(i => i.Text ?? ""));
                if (images.Omitted(omitted, frames.Count, "from this tool result") is { } note)
                    text += (text.Length > 0 ? "\n" : "") + note;
                if (block.IsError == true)
                    text = "Error: " + text;
                result.Add(new JsonObject { ["role"] = "tool", ["tool_call_id"] = block.ToolUseId ?? "", ["content"] = text });
                if (kept.Count > 0)
                {
                    pictures.Add(new JsonObject { ["type"] = "text", ["text"] = $"[Temno] {kept.Count} image(s) returned by tool call {block.ToolUseId}:" });
                    foreach (var frame in kept)
                        pictures.Add(ImagePart(frame.MediaType, frame.Base64));
                }
            }
            if (pictures.Count > 0)
                result.Add(new JsonObject { ["role"] = "user", ["content"] = pictures });

            var said = string.Join("\n", message.Blocks.Where(b => b.Kind == AgentContentBlock.KindText && !string.IsNullOrEmpty(b.Text)).Select(b => b.Text));
            var parts = new JsonArray();
            if (message.Images is { Count: > 0 } attached)
            {
                var omitted = new List<int>();
                for (var i = 0; i < attached.Count; i++)
                {
                    if (images.Keeps(attached[i])) parts.Add(ImagePart(attached[i].MediaType, attached[i].Base64));
                    else omitted.Add(i + 1);
                }
                if (images.Omitted(omitted, attached.Count, "the user attached to this message") is { } note)
                    said += (said.Length > 0 ? "\n" : "") + note;
            }
            if (parts.Count > 0)
            {
                if (said.Length > 0) parts.Add(new JsonObject { ["type"] = "text", ["text"] = said });
                result.Add(new JsonObject { ["role"] = "user", ["content"] = parts });
            }
            else if (said.Length > 0)
                result.Add(new JsonObject { ["role"] = "user", ["content"] = said });
        }
        if (!string.IsNullOrEmpty(request.FinalInstruction))
            result.Add(new JsonObject { ["role"] = "user", ["content"] = request.FinalInstruction });
        return result;
    }

    private static JsonObject ImagePart(string? mediaType, string? data) => new()
    {
        ["type"] = "image_url",
        ["image_url"] = new JsonObject { ["url"] = $"data:{mediaType};base64,{data}" },
    };

    /// <summary>
    /// Reads the server-sent chunks into one reply: content deltas stream to <paramref name="onText"/>, tool-call fragments
    /// are joined by index. A chunk carrying <c>error</c>, or a stream with neither <c>[DONE]</c> nor a finish reason, fails.
    /// </summary>
    public static async Task<AnthropicTurn> ReadStreamAsync(Stream stream, Action<string>? onText, CancellationToken cancellationToken)
    {
        var text = new StringBuilder();
        var calls = new SortedDictionary<int, (StringBuilder Id, StringBuilder Name, StringBuilder Arguments)>();
        string? finish = null;
        bool done = false;
        using var reader = new StreamReader(stream, new UTF8Encoding(false));
        while (true)
        {
            using var idle = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            idle.CancelAfter(StreamIdleTimeout);
            string? line;
            try { line = await reader.ReadLineAsync(idle.Token).ConfigureAwait(false); }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                throw new AnthropicClientException(AnthropicClientErrorKind.InvalidResponse,
                    "The chat stream went quiet and was closed. Send the message again.");
            }
            if (line is null)
                break;
            if (!line.StartsWith("data:", StringComparison.Ordinal))
                continue;
            var payload = line[5..].Trim();
            if (payload == "[DONE]") { done = true; break; }
            if (payload.Length == 0)
                continue;
            JsonNode? chunk;
            try { chunk = JsonNode.Parse(payload); }
            catch (JsonException)
            {
                throw new AnthropicClientException(AnthropicClientErrorKind.InvalidResponse, "The chat endpoint sent a chunk that is not valid JSON.");
            }
            try
            {
                if (chunk is not JsonObject frame)
                    continue;
                if (frame["error"] is JsonNode error)
                    throw new AnthropicClientException(AnthropicClientErrorKind.HttpError, "Chat endpoint error: " + ErrorText(error));
                if (frame["choices"] is not JsonArray { Count: > 0 } choices || choices[0] is not JsonObject choice)
                    continue;
                if (choice["finish_reason"] is JsonValue reason && reason.TryGetValue<string>(out var value) && value.Length > 0)
                    finish = value;
                if (choice["delta"] is not JsonObject delta)
                    continue;
                if (delta["content"] is JsonValue content && content.TryGetValue<string>(out var part) && part.Length > 0)
                {
                    text.Append(part);
                    onText?.Invoke(part);
                }
                if (delta["tool_calls"] is JsonArray fragments)
                {
                    foreach (var fragment in fragments.OfType<JsonObject>())
                    {
                        var index = fragment["index"] is JsonValue i && i.TryGetValue<int>(out var n) ? n : calls.Count;
                        if (!calls.TryGetValue(index, out var call))
                            calls[index] = call = (new StringBuilder(), new StringBuilder(), new StringBuilder());
                        if (fragment["id"] is JsonValue id && id.TryGetValue<string>(out var idText) && call.Id.Length == 0)
                            call.Id.Append(idText);
                        if (fragment["function"] is JsonObject fn)
                        {
                            if (fn["name"] is JsonValue name && name.TryGetValue<string>(out var nameText))
                                call.Name.Append(nameText);
                            if (fn["arguments"] is JsonValue args && args.TryGetValue<string>(out var argText))
                                call.Arguments.Append(argText);
                        }
                    }
                }
            }
            catch (Exception ex) when (ex is InvalidOperationException or FormatException or ArgumentException)
            {
                // A chunk of the wrong shape (a repeated key, a number where text belongs) ends the reply with a readable error.
                throw new AnthropicClientException(AnthropicClientErrorKind.InvalidResponse, "The chat endpoint sent a chunk Temno cannot read.");
            }
        }
        if (!done && finish is null)
            throw new AnthropicClientException(AnthropicClientErrorKind.InvalidResponse,
                "The chat stream ended before the reply finished. Send the message again.");
        return Turn(text.ToString(), calls.Select(c => (c.Value.Id.Length > 0 ? c.Value.Id.ToString() : $"call_{c.Key}",
            c.Value.Name.ToString(), c.Value.Arguments.ToString())).ToList(), finish);
    }

    internal static AnthropicTurn ParseCompletion(string body)
    {
        JsonNode? root;
        try { root = JsonNode.Parse(body); }
        catch (JsonException ex)
        {
            throw new AnthropicClientException(AnthropicClientErrorKind.InvalidResponse, "The chat endpoint returned invalid JSON: " + ex.Message);
        }
        if (root?["choices"] is not JsonArray { Count: > 0 } choices || choices[0]?["message"] is not JsonObject message)
            throw new AnthropicClientException(AnthropicClientErrorKind.InvalidResponse, "The chat endpoint returned no message.");
        var calls = (message["tool_calls"] as JsonArray ?? []).OfType<JsonObject>().Select((c, i) => (
            c["id"]?.GetValue<string>() ?? $"call_{i}",
            c["function"]?["name"]?.GetValue<string>() ?? "",
            c["function"]?["arguments"]?.GetValue<string>() ?? "{}")).ToList();
        return Turn(message["content"] is JsonValue v && v.TryGetValue<string>(out var s) ? s : "", calls,
            choices[0]?["finish_reason"]?.GetValue<string>());
    }

    private static AnthropicTurn Turn(string text, List<(string Id, string Name, string Arguments)> calls, string? finish)
    {
        var blocks = new List<AgentContentBlock>();
        if (text.Length > 0)
            blocks.Add(AgentContentBlock.FromText(text));
        foreach (var (id, name, arguments) in calls)
        {
            var json = string.IsNullOrWhiteSpace(arguments) ? "{}" : arguments;
            try { JsonNode.Parse(json); }
            catch (JsonException)
            {
                throw new AnthropicClientException(AnthropicClientErrorKind.InvalidResponse,
                    $"The model returned a {name} call whose arguments are not valid JSON.");
            }
            blocks.Add(AgentContentBlock.ToolUse(id, name, json));
        }
        var stop = calls.Count > 0 ? "tool_use" : finish switch { "length" => "max_tokens", _ => "end_turn" };
        return new AnthropicTurn { StopReason = stop, Blocks = blocks };
    }
}
