using System;
using System.IO;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;

namespace Temno.Mcp;

public class McpServer
{
    private HttpListener? _listener;
    private readonly int _port;
    private readonly string _host;
    private readonly SemaphoreSlim _requestGate = new(1, 1);
    private bool _isRunning;
    private CancellationTokenSource? _cts;
    private const int MaxRequestBodyChars = 20 * 1024 * 1024;

    public bool IsRunning => _isRunning;

    /// <summary>The loopback port this server binds.</summary>
    public int Port => _port;

    /// <summary>
    /// WP-460: asks the user in Temno about an external call that needs consent when the access mode is
    /// <see cref="McpExternalAccess.Ask"/> (the app sets it). Null refuses those calls instead of running them.
    /// </summary>
    public Temno.Core.Agent.IAgentToolConsent? ExternalConsent { get; set; }

    /// <summary>
    /// WP-460: the external agent access mode, read on every call so Settings applies without a restart. Defaults to
    /// the saved preference.
    /// </summary>
    public Func<McpExternalAccess> AccessMode { get; set; } = () => McpPreferences.ReadExternalAccess();

    /// <summary>Per-launch secret required on POST /mcp.</summary>
    public string AuthToken { get; }

    /// <param name="port">Null binds this build's port (<see cref="McpDefaults.Port"/>).</param>
    public McpServer(string host = McpDefaults.Host, int? port = null, string? authToken = null)
    {
        if (!IsLoopbackHost(host))
            throw new ArgumentException("MCP host must be a loopback address.", nameof(host));
        var bound = port ?? McpDefaults.Port;
        if (bound is < 1 or > 65535)
            throw new ArgumentOutOfRangeException(nameof(port));
        _host = host;
        _port = bound;
        AuthToken = string.IsNullOrWhiteSpace(authToken) ? McpPreferences.NewAuthToken() : authToken.Trim();
    }

    public void Start()
    {
        if (_isRunning) return;

        _cts = new CancellationTokenSource();
        _listener = new HttpListener();
        
        // Bind to loopback IP only as per WP-10 sacred rule
        _listener.Prefixes.Add($"http://{_host}:{_port}/");
        _listener.Start();
        _isRunning = true;

        Task.Run(() => ListenLoopAsync(_cts.Token));
    }

    public void Stop()
    {
        if (!_isRunning) return;

        _isRunning = false;
        _cts?.Cancel();
        
        try
        {
            if (_listener != null && _listener.IsListening)
            {
                _listener.Stop();
                _listener.Close();
            }
        }
        catch (Exception)
        {
            // Ignore socket shutdown exception
        }

        _cts?.Dispose();
        _cts = null;
    }

    private async Task ListenLoopAsync(CancellationToken token)
    {
        while (_isRunning && _listener != null && _listener.IsListening)
        {
            try
            {
                if (token.IsCancellationRequested) break;

                var context = await _listener.GetContextAsync();
                _ = Task.Run(() => HandleRequestAsync(context), token);
            }
            catch (Exception)
            {
                if (token.IsCancellationRequested || !_isRunning) break;
            }
        }
    }

    private async Task HandleRequestAsync(HttpListenerContext context)
    {
        var request = context.Request;
        var response = context.Response;

        var origin = request.Headers["Origin"];
        if (!string.IsNullOrWhiteSpace(origin) && !IsLoopbackOrigin(origin))
        {
            await WriteJsonResponseAsync(response, HttpStatusCode.Forbidden, new
            {
                error = "Browser origin is not allowed to access the Temno MCP server.",
            });
            return;
        }

        if (request.HttpMethod == "OPTIONS")
        {
            response.StatusCode = (int)HttpStatusCode.NoContent;
            response.Close();
            return;
        }

        try
        {
            var rawPath = request.Url?.AbsolutePath ?? "/";
            var path = rawPath.TrimEnd('/');

            if (request.HttpMethod == "GET")
            {
                if (path == "/.well-known/oauth-protected-resource")
                {
                    await WriteJsonResponseAsync(response, HttpStatusCode.OK, new
                    {
                        resource = $"http://{_host}:{_port}",
                    });
                    return;
                }

                if (path is "" or "/health")
                {
                    await WriteJsonResponseAsync(response, HttpStatusCode.OK, new { status = "healthy" });
                    return;
                }

                if (path == "/mcp")
                {
                    // Streamable HTTP clients probe GET for SSE. We are POST JSON-RPC only;
                    // 405 is the spec signal to fall back to POST (200 JSON on GET breaks Grok Build, formerly Cursor).
                    response.StatusCode = (int)HttpStatusCode.MethodNotAllowed;
                    response.AddHeader("Allow", "POST");
                    response.Close();
                    return;
                }

                response.StatusCode = (int)HttpStatusCode.NotFound;
                response.Close();
                return;
            }

            if (request.HttpMethod == "POST" && (path == "" || path == "/mcp"))
            {
                if (!HasValidAuthToken(request))
                {
                    await WriteJsonResponseAsync(response, HttpStatusCode.Unauthorized, new
                    {
                        error = $"Missing or invalid {McpDefaults.AuthHeaderName}.",
                    });
                    return;
                }

                string requestBody;
                try
                {
                    if (request.ContentLength64 > MaxRequestBodyChars)
                        throw new InvalidDataException("MCP request body is too large.");
                    requestBody = await ReadRequestBodyAsync(request.InputStream);
                }
                catch (InvalidDataException ex)
                {
                    await WriteJsonResponseAsync(response, HttpStatusCode.RequestEntityTooLarge, new
                    {
                        error = ex.Message,
                    });
                    return;
                }

                JsonRpcRequest? rpcRequest = null;
                try
                {
                    rpcRequest = JsonSerializer.Deserialize<JsonRpcRequest>(requestBody);
                }
                catch (JsonException)
                {
                    await WriteJsonResponseAsync(response, HttpStatusCode.BadRequest, new JsonRpcResponse
                    {
                        Error = new JsonRpcError
                        {
                            Code = -32700,
                            Message = "Parse error"
                        }
                    });
                    return;
                }

                if (rpcRequest == null)
                {
                    await WriteJsonResponseAsync(response, HttpStatusCode.BadRequest, new JsonRpcResponse
                    {
                        Error = new JsonRpcError
                        {
                            Code = -32600,
                            Message = "Invalid Request"
                        }
                    });
                    return;
                }

                // WP-460: the access mode decides a tool call before it queues for the session. A consent prompt can
                // wait minutes for the user, and other clients' requests must not wait behind it.
                ExternalAdmission? admission = null;
                if (rpcRequest.Method == "tools/call" && rpcRequest.Params?["name"] is JsonValue toolNode
                    && toolNode.TryGetValue<string>(out var admittedTool))
                {
                    admission = await AdmitExternalCallAsync(
                        admittedTool, rpcRequest.Params["arguments"] as JsonObject, StopToken());
                }

                JsonRpcResponse? rpcResponse;
                await _requestGate.WaitAsync();
                try
                {
                    rpcResponse = ProcessJsonRpcRequest(rpcRequest, admission);
                }
                finally
                {
                    _requestGate.Release();
                }
                RecordActivity(rpcRequest, rpcResponse, admission);
                if (rpcResponse == null)
                {
                    // If it was a notification (like initialized), return 204 No Content
                    response.StatusCode = (int)HttpStatusCode.NoContent;
                    response.Close();
                    return;
                }

                await WriteJsonResponseAsync(response, HttpStatusCode.OK, rpcResponse);
                return;
            }

            response.StatusCode = (int)HttpStatusCode.NotFound;
            response.Close();
        }
        catch (Exception ex)
        {
            try
            {
                response.StatusCode = (int)HttpStatusCode.InternalServerError;
                using var writer = new StreamWriter(response.OutputStream, Encoding.UTF8);
                await writer.WriteAsync(ex.Message);
            }
            catch
            {
                // Ignore nested writing issues
            }
        }
    }

    private static async Task<string> ReadRequestBodyAsync(Stream stream)
    {
        using var reader = new StreamReader(stream, Encoding.UTF8);
        var body = new StringBuilder();
        var buffer = new char[16 * 1024];
        int read;
        while ((read = await reader.ReadAsync(buffer, 0, buffer.Length)) > 0)
        {
            if (body.Length + read > MaxRequestBodyChars)
                throw new InvalidDataException("MCP request body is too large.");
            body.Append(buffer, 0, read);
        }
        return body.ToString();
    }

    private static bool IsLoopbackHost(string host)
    {
        if (string.Equals(host, "localhost", StringComparison.OrdinalIgnoreCase))
            return true;
        var normalized = host.Trim('[', ']');
        return IPAddress.TryParse(normalized, out var address) && IPAddress.IsLoopback(address);
    }

    private static bool IsLoopbackOrigin(string origin)
    {
        if (!Uri.TryCreate(origin, UriKind.Absolute, out var uri)) return false;
        if (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps) return false;
        if (!string.IsNullOrEmpty(uri.UserInfo)) return false;
        return uri.IsLoopback;
    }

    private bool HasValidAuthToken(HttpListenerRequest request)
    {
        var sent = request.Headers[McpDefaults.AuthHeaderName] ?? string.Empty;
        var expected = Encoding.UTF8.GetBytes(AuthToken);
        var actual = Encoding.UTF8.GetBytes(sent);
        return actual.Length == expected.Length
            && CryptographicOperations.FixedTimeEquals(actual, expected);
    }

    // WP-309: the skill index and its pointer from one scan, as they are when this client connects.
    private static string McpInstructions()
    {
        var (section, pointer) = Temno.Core.Agent.Skills.SkillLibrary.Index();
        return Temno.Core.Agent.AgentInstructions.Mcp(section, pointer);
    }

    /// <summary>A tool call the access mode let through, with the arguments to run, or the reason it did not run.</summary>
    /// <summary>
    /// A tool call the access mode let through, with the arguments to run, or the reason it did not run. A call the
    /// user allowed in Temno also carries the project and timeline that were open when they were asked.
    /// </summary>
    private sealed record ExternalAdmission(
        bool Allowed,
        JsonObject? Arguments,
        string? Refusal,
        bool Consented = false,
        Temno.Core.Session.ProjectSession? AskedOn = null,
        string? AskedOnTimeline = null);

    private static ExternalAdmission Refused(string reason) => new(false, null, reason);

    private static string ReadOnlyRefusal(string toolName) =>
        $"Not run: Temno's external agent access is set to {McpExternalAccessPolicy.Label(McpExternalAccess.ReadOnly)}, "
        + $"and {toolName} changes the project or works outside it. The user can change this in Temno under Settings → MCP.";

    private static bool NeedsConsent(string toolName, JsonObject? arguments)
    {
        if (Temno.Core.Agent.AgentToolGate.ProjectTools.Contains(toolName))
            return false;
        try
        {
            return Temno.Core.Agent.AgentToolGate.ConsentFor(toolName, arguments?.ToJsonString()) is not null;
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or FormatException)
        {
            return true; // unreadable arguments: the gate refuses them before asking, so treat them as needing it
        }
    }

    /// <summary>
    /// WP-460 T1: the decision is taken again when the call reaches the session, because it may have queued behind
    /// another client. A mode made stricter in the meantime applies, and a call the user allowed runs only on the
    /// project and timeline that were open when they were asked.
    /// </summary>
    private ExternalAdmission RecheckAtDispatch(string toolName, JsonObject? arguments, ExternalAdmission admission)
    {
        if (!admission.Allowed || !ToolExecutor.ImplementedTools.Contains(toolName))
            return admission;
        var mode = CurrentAccessMode();
        if (mode == McpExternalAccess.ReadOnly && !McpExternalAccessPolicy.IsReadOnlyTool(toolName))
            return Refused(ReadOnlyRefusal(toolName));
        if (mode == McpExternalAccess.Ask && !admission.Consented && NeedsConsent(toolName, arguments))
            return Refused(
                $"Not run: Temno's external agent access changed to {McpExternalAccessPolicy.Label(McpExternalAccess.Ask)} "
                + $"while this call was waiting, so the user has not been asked about {toolName}. Call it again.");
        if (admission.Consented)
        {
            var open = Temno.Core.Session.ProjectHub.ActiveSession;
            if (!ReferenceEquals(open, admission.AskedOn) || open?.ProjectFile.ActiveTimelineId != admission.AskedOnTimeline)
                return Refused(
                    $"Not run: the open project or timeline changed in Temno while the user was being asked about {toolName}, "
                    + "so that approval does not cover it. Call it again to ask.");
        }
        return admission;
    }

    // Cancelled when the listener stops (the switch, a new token, app exit), so a pending prompt answers no.
    private CancellationToken StopToken()
    {
        try
        {
            return _cts?.Token ?? CancellationToken.None;
        }
        catch (ObjectDisposedException)
        {
            return new CancellationToken(canceled: true);
        }
    }

    private McpExternalAccess CurrentAccessMode()
    {
        try
        {
            return AccessMode();
        }
        catch
        {
            return McpExternalAccess.Ask;
        }
    }

    /// <summary>
    /// WP-460: the external agent access mode. Trusted runs everything, as before. Read-only runs only tools that change
    /// nothing. Ask applies the in-app chat's consent (AgentToolGate): an export, a file outside the project, a
    /// download or a paid generation runs only after the user allows that exact call in Temno, with the arguments
    /// they saw. Unknown tools pass through so the executor reports them as it always has.
    /// </summary>
    private async Task<ExternalAdmission> AdmitExternalCallAsync(string toolName, JsonObject? arguments, CancellationToken cancellationToken)
    {
        if (!ToolExecutor.ImplementedTools.Contains(toolName))
            return new ExternalAdmission(true, arguments, null);

        switch (CurrentAccessMode())
        {
            case McpExternalAccess.Trusted:
                return new ExternalAdmission(true, arguments, null);

            case McpExternalAccess.ReadOnly:
                return McpExternalAccessPolicy.IsReadOnlyTool(toolName)
                    ? new ExternalAdmission(true, arguments, null)
                    : Refused(ReadOnlyRefusal(toolName));

            default:
                // Project switching has no consent rule; the in-app chat never runs it, but an external agent may.
                if (Temno.Core.Agent.AgentToolGate.ProjectTools.Contains(toolName))
                    return new ExternalAdmission(true, arguments, null);
                var consented = NeedsConsent(toolName, arguments);
                var askedOn = Temno.Core.Session.ProjectHub.ActiveSession;
                var askedOnTimeline = askedOn?.ProjectFile.ActiveTimelineId;
                var gate = new Temno.Core.Agent.AgentToolGate(ToolExecutor.ImplementedTools, ExternalConsent);
                Temno.Core.Agent.AgentToolAdmission admitted;
                try
                {
                    admitted = await gate.AdmitAsync(toolName, arguments?.ToJsonString(), offered: null, cancellationToken)
                        .ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    return new ExternalAdmission(false, null, $"Not run: Temno stopped its MCP server before the user answered about {toolName}.");
                }
                if (!admitted.Allowed)
                    return new ExternalAdmission(false, null, admitted.Refusal ?? $"Not run: {toolName} was not allowed in Temno.");
                // Run what the user saw: the gate's normalized arguments, not the original request's.
                return new ExternalAdmission(true, JsonNode.Parse(admitted.InputJson) as JsonObject ?? new JsonObject(), null,
                    consented, askedOn, askedOnTimeline);
        }
    }

    private static void RecordActivity(JsonRpcRequest request, JsonRpcResponse? response, ExternalAdmission? admission)
    {
        if (request.Id is null && request.Method.StartsWith("notifications/", StringComparison.Ordinal))
            return;
        var tool = request.Method == "tools/call" && request.Params?["name"] is JsonValue name && name.TryGetValue<string>(out var t)
            ? t
            : null;
        // A refusal at dispatch (RecheckAtDispatch) is also a refusal, and says so in its text.
        var refusedAtDispatch = response?.Result is ToolCallResult { IsError: true } r
            && r.Content.FirstOrDefault()?.Text?.StartsWith("Not run:", StringComparison.Ordinal) == true;
        var outcome = admission is { Allowed: false } || refusedAtDispatch ? "refused"
            : response?.Error is not null ? "error"
            : response?.Result is ToolCallResult { IsError: true } ? "error"
            : "ok";
        McpActivity.Record(request.Method, tool, outcome);
    }

    private JsonRpcResponse? ProcessJsonRpcRequest(JsonRpcRequest request, ExternalAdmission? admission = null)
    {
        // Handle notifications (requests with no ID)
        if (request.Id == null && request.Method.StartsWith("notifications/"))
        {
            return null; // Notifications return no response
        }

        var response = new JsonRpcResponse
        {
            Id = request.Id
        };

        try
        {
            switch (request.Method)
            {
                case "initialize":
                    if (request.Params?["clientInfo"]?["name"] is JsonValue clientName
                        && clientName.TryGetValue<string>(out var client))
                        McpActivity.RecordClient(client);
                    response.Result = new
                    {
                        protocolVersion = "2024-11-05",
                        capabilities = new
                        {
                            resources = new { subscribe = false, listChanged = false },
                            tools = new { listChanged = false }
                        },
                        serverInfo = new
                        {
                            name = "temno",
                            version = "1.0.0"
                        },
                        // WP-309: the skills as they are when this client connects.
                        instructions = McpInstructions()
                    };
                    break;

                case "tools/list":
                    var readOnly = CurrentAccessMode() == McpExternalAccess.ReadOnly;
                    response.Result = new
                    {
                        // Only advertise tools the executor actually implements, so the agent never
                        // discovers advertised-but-unimplemented tools that error at call time. WP-460: in
                        // Read-only inspection, only the tools that change nothing.
                        tools = McpToolRegistry.Tools
                            .Where(t => ToolExecutor.ImplementedTools.Contains(t.Name))
                            .Where(t => !readOnly || McpExternalAccessPolicy.IsReadOnlyTool(t.Name))
                            .ToList()
                    };
                    break;

                case "tools/call":
                    if (request.Params == null)
                    {
                        response.Error = new JsonRpcError { Code = -32602, Message = "Invalid params" };
                        break;
                    }

                    var nameToken = request.Params["name"];
                    if (nameToken == null)
                    {
                        response.Error = new JsonRpcError { Code = -32602, Message = "Missing tool name" };
                        break;
                    }

                    var toolName = nameToken.GetValue<string>();
                    var toolArgs = request.Params["arguments"] as JsonObject;

                    if (admission is not null)
                        admission = RecheckAtDispatch(toolName, admission.Arguments ?? toolArgs, admission);
                    if (admission is { Allowed: false })
                    {
                        response.Result = new ToolCallResult
                        {
                            IsError = true,
                            Content = [new TextContent { Type = "text", Text = admission.Refusal }],
                        };
                        break;
                    }

                    response.Result = ToolExecutor.Execute(toolName, admission?.Arguments ?? toolArgs);
                    break;

                case "resources/list":
                    response.Result = new ResourceListResult { Resources = ListResources() };
                    break;

                case "resources/read":
                    if (request.Params == null)
                    {
                        response.Error = new JsonRpcError { Code = -32602, Message = "Invalid params" };
                        break;
                    }

                    if (request.Params["uri"] is not JsonValue uriValue
                        || !uriValue.TryGetValue<string>(out var resourceUri)
                        || string.IsNullOrWhiteSpace(resourceUri))
                    {
                        response.Error = new JsonRpcError { Code = -32602, Message = "Missing resource URI" };
                        break;
                    }

                    response.Result = ReadResource(resourceUri);
                    break;

                default:
                    response.Error = new JsonRpcError
                    {
                        Code = -32601,
                        Message = $"Method '{request.Method}' not found"
                    };
                    break;
            }
        }
        catch (Exception ex)
        {
            response.Error = new JsonRpcError
            {
                Code = -32603,
                Message = $"Internal error: {ex.Message}"
            };
        }

        return response;
    }

    // WP-193: temno:// is canonical; palmier:// stays as an alias, not a redirect. A palmier:// read answers the same
    // content under the uri it was asked for, as the Mac answers palmier:// reads.
    private const string ResourceScheme = "temno://";
    private const string LegacyResourceScheme = "palmier://";

    /// <summary>
    /// How long resources/read waits for the model catalog. The read holds the request gate, so a backend that does
    /// not answer must not hold every other MCP call for the HttpClient's full timeout.
    /// </summary>
    public TimeSpan ModelResourceTimeout { get; set; } = TimeSpan.FromSeconds(10);

    private static readonly (string Path, string Name, string Description)[] ResourceCatalog =
    [
        ("models/video", "Video Models", "Available AI video generation models and their capabilities: the list_models answer for type video"),
        ("models/image", "Image Models", "Available AI image generation models and their capabilities: the list_models answer for type image"),
        ("effects", "Effects", "Every effect type with its params' ranges and defaults, and whether apply_effect or apply_color sets it"),
        ("fonts", "Fonts", "Font family names installed on this computer, for fontName"),
    ];

    private static List<Resource> ListResources()
    {
        var resources = ResourceCatalog
            .Select(r => new Resource
            {
                Name = r.Name,
                Uri = ResourceScheme + r.Path,
                Description = r.Description,
                MimeType = "application/json",
            })
            .ToList();
        resources.AddRange(ResourceCatalog.Select(r => new Resource
        {
            Name = r.Name + " (legacy alias)",
            Uri = LegacyResourceScheme + r.Path,
            Description = "Alias of " + ResourceScheme + r.Path,
            MimeType = "application/json",
        }));
        return resources;
    }

    private ResourceReadResult ReadResource(string uri)
    {
        var path = uri.StartsWith(ResourceScheme, StringComparison.Ordinal) ? uri[ResourceScheme.Length..]
            : uri.StartsWith(LegacyResourceScheme, StringComparison.Ordinal) ? uri[LegacyResourceScheme.Length..]
            : null;
        JsonNode? json = path switch
        {
            "models/video" => ModelsResource("video"),
            "models/image" => ModelsResource("image"),
            "effects" => EffectsResource(),
            "fonts" => FontsResource(),
            _ => null,
        };

        // Mac MCPService.readResource: an unknown uri is a text answer, not a JSON-RPC error.
        var content = json is null
            ? new ResourceContent { Uri = uri, MimeType = "text/plain", Text = $"Unknown resource: {uri}" }
            : new ResourceContent { Uri = uri, MimeType = "application/json", Text = json.ToJsonString() };
        return new ResourceReadResult { Contents = [content] };
    }

    /// <summary>
    /// The list_models answer for <paramref name="type"/>, the same object an agent gets from the tool, so an
    /// unconfigured build says configured:false with its note instead of an empty list.
    /// </summary>
    private JsonNode ModelsResource(string type)
    {
        var call = Task.Run(() => ToolExecutor.Execute("list_models", new JsonObject { ["type"] = type }));
        if (!call.Wait(ModelResourceTimeout))
        {
            var seconds = ModelResourceTimeout.TotalSeconds.ToString("0.#", System.Globalization.CultureInfo.InvariantCulture);
            return new JsonObject
            {
                ["loaded"] = false,
                ["models"] = new JsonArray(),
                ["note"] = $"The model catalog did not answer within {seconds} s. Call list_models to wait for it.",
            };
        }

        var result = call.Result;
        var text = result.Content.FirstOrDefault()?.Text ?? "";
        if (!result.IsError)
        {
            try
            {
                if (JsonNode.Parse(text) is JsonObject answer)
                    return answer;
            }
            catch (JsonException)
            {
            }
        }

        return new JsonObject { ["loaded"] = false, ["models"] = new JsonArray(), ["note"] = text };
    }

    private static JsonNode EffectsResource()
    {
        var ids = Temno.Core.Editing.EffectRegistry.CanonicalOrder
            .Concat(Temno.Core.Editing.EffectRegistry.Descriptors.Keys
                .Except(Temno.Core.Editing.EffectRegistry.CanonicalOrder)
                .Order(StringComparer.Ordinal));
        var effects = new JsonArray();
        foreach (var id in ids)
        {
            if (Temno.Core.Editing.EffectRegistry.GetDescriptor(id) is not { } descriptor)
                continue;
            var parameters = new JsonArray();
            foreach (var spec in descriptor.Params)
            {
                parameters.Add(new JsonObject
                {
                    ["key"] = spec.Key,
                    ["min"] = spec.Min,
                    ["max"] = spec.Max,
                    ["default"] = spec.DefaultValue,
                });
            }
            effects.Add(new JsonObject
            {
                ["id"] = id,
                ["name"] = Temno.Core.Editing.EffectRegistry.GetDisplayName(id),
                ["category"] = Temno.Core.Editing.EffectRegistry.GetCategory(id),
                // apply_effect refuses color.* types: a grade is set through apply_color's named knobs.
                ["tool"] = id.StartsWith("color.", StringComparison.Ordinal) ? "apply_color" : "apply_effect",
                ["params"] = parameters,
            });
        }

        return new JsonObject
        {
            ["effects"] = effects,
            ["note"] = "apply_effect takes the apply_effect rows: {type: id, params: {key: value}}. Rows whose tool is apply_color are set through apply_color's named controls, not by id.",
        };
    }

    private static JsonNode FontsResource()
    {
        var fonts = new JsonArray();
        foreach (var family in Temno.Media.Text.SystemFontCatalog.FamilyNames())
            fonts.Add(family);
        return new JsonObject
        {
            ["fonts"] = fonts,
            ["note"] = "Pass a family name as fontName to add_texts, update_text, add_captions or save_text_style.",
        };
    }

    private static async Task WriteJsonResponseAsync(HttpListenerResponse response, HttpStatusCode statusCode, object data)
    {
        response.ContentType = "application/json";
        response.StatusCode = (int)statusCode;
        
        var bytes = JsonSerializer.SerializeToUtf8Bytes(data, new JsonSerializerOptions
        {
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
        });
        response.ContentLength64 = bytes.Length;
        await response.OutputStream.WriteAsync(bytes);
        response.Close();
    }
}
