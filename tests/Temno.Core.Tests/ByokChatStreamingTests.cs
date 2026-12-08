using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using Temno.Core.Agent;
using Temno.Core.IO;
using Xunit;

namespace Temno.Core.Tests;

// Chat on the user's own key streams, caches, takes an effort, carries the user's images, and closes with a report.
public sealed class ByokChatStreamingTests
{
    private static readonly AnthropicToolSchema Timeline = new()
    {
        Name = "get_timeline", Description = "Read", InputSchema = new JsonObject { ["type"] = "object" },
    };

    private static AgentImageAttachment Attachment(int width = 800, int height = 600, string name = "look.png") => new()
    {
        MediaType = "image/png", Base64 = HostedToolImageTests.Png(width, height, 64), Width = width, Height = height, Name = name,
    };

    private static string Sse(params string[] events) =>
        string.Concat(events.Select(e => $"event: {JsonNode.Parse(e)!["type"]!.GetValue<string>()}\ndata: {e}\n\n"));

    private static string TextReply(params string[] parts) => Sse([
        "{\"type\":\"message_start\",\"message\":{\"id\":\"msg_1\",\"usage\":{\"input_tokens\":10}}}",
        "{\"type\":\"content_block_start\",\"index\":0,\"content_block\":{\"type\":\"text\",\"text\":\"\"}}",
        .. parts.Select(p => "{\"type\":\"content_block_delta\",\"index\":0,\"delta\":{\"type\":\"text_delta\",\"text\":" + JsonValue.Create(p)!.ToJsonString() + "}}"),
        "{\"type\":\"content_block_stop\",\"index\":0}",
        "{\"type\":\"message_delta\",\"delta\":{\"stop_reason\":\"end_turn\"},\"usage\":{\"output_tokens\":5}}",
        "{\"type\":\"message_stop\"}",
    ]);

    private static string ToolReply(string id) => Sse(
        "{\"type\":\"message_start\",\"message\":{\"id\":\"msg_t\"}}",
        "{\"type\":\"content_block_start\",\"index\":0,\"content_block\":{\"type\":\"thinking\",\"thinking\":\"\",\"signature\":\"\"}}",
        "{\"type\":\"content_block_delta\",\"index\":0,\"delta\":{\"type\":\"signature_delta\",\"signature\":\"sig-" + id + "\"}}",
        "{\"type\":\"content_block_stop\",\"index\":0}",
        "{\"type\":\"content_block_start\",\"index\":1,\"content_block\":{\"type\":\"tool_use\",\"id\":\"" + id + "\",\"name\":\"get_timeline\",\"input\":{}}}",
        "{\"type\":\"content_block_delta\",\"index\":1,\"delta\":{\"type\":\"input_json_delta\",\"partial_json\":\"{\\\"tr\"}}",
        "{\"type\":\"content_block_delta\",\"index\":1,\"delta\":{\"type\":\"input_json_delta\",\"partial_json\":\"acks\\\":true}\"}}",
        "{\"type\":\"content_block_stop\",\"index\":1}",
        "{\"type\":\"message_delta\",\"delta\":{\"stop_reason\":\"tool_use\"}}",
        "{\"type\":\"message_stop\"}");

    private sealed class Endpoint : HttpMessageHandler
    {
        public readonly Queue<(string Body, string MediaType)> Replies = new();
        public readonly List<string> Bodies = [];
        public readonly List<string> Urls = [];
        public readonly List<string?> Authorization = [];
        public readonly Queue<HttpStatusCode> Statuses = new();
        public Action? BeforeReply;

        public void Stream(string sse) => Replies.Enqueue((sse, "text/event-stream"));

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Bodies.Add(await request.Content!.ReadAsStringAsync(ct));
            Urls.Add(request.RequestUri!.ToString());
            Authorization.Add(request.Headers.Authorization?.ToString());
            BeforeReply?.Invoke();
            var (body, type) = Replies.Dequeue();
            return new(Statuses.Count > 0 ? Statuses.Dequeue() : HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, type) };
        }
    }

    private sealed class Runner : IToolRunner
    {
        public int Calls;
        public Task<AgentToolExecutionResult> ExecuteAsync(string name, string inputJson, CancellationToken cancellationToken)
        {
            Calls++;
            return Task.FromResult(AgentToolExecutionResult.Ok("{\"tracks\":[]}"));
        }
    }

    [Fact]
    public async Task Text_streams_fragment_by_fragment_and_the_turn_holds_the_whole_reply()
    {
        var parts = new List<string>();
        using var stream = new MemoryStream(Encoding.UTF8.GetBytes(TextReply("The time", "line is ", "empty.")));
        var turn = await AnthropicClient.ReadStreamAsync(stream, parts.Add, CancellationToken.None);
        Assert.Equal(["The time", "line is ", "empty."], parts);
        Assert.Equal("end_turn", turn.StopReason);
        Assert.Equal("The timeline is empty.", Assert.Single(turn.Blocks).Text);
    }

    [Fact]
    public async Task A_tool_input_is_joined_from_its_fragments_and_thinking_is_kept_only_in_the_raw_reply()
    {
        using var stream = new MemoryStream(Encoding.UTF8.GetBytes(ToolReply("toolu_1")));
        var turn = await AnthropicClient.ReadStreamAsync(stream, null, CancellationToken.None);
        Assert.Equal("tool_use", turn.StopReason);
        var use = Assert.Single(turn.Blocks);
        Assert.Equal(AgentContentBlock.KindToolUse, use.Kind);
        Assert.Equal("{\"tracks\":true}", use.Input);
        Assert.Equal("thinking", turn.ProviderContent![0]!["type"]!.GetValue<string>());
        Assert.Equal("sig-toolu_1", turn.ProviderContent[0]!["signature"]!.GetValue<string>());
        Assert.True(turn.ProviderContent[1]!["input"]!["tracks"]!.GetValue<bool>());
    }

    [Fact]
    public async Task A_frame_of_the_wrong_shape_ends_the_reply_with_a_readable_error()
    {
        using var array = new MemoryStream(Encoding.UTF8.GetBytes("event: x\ndata: []\n\n"));
        var anthropic = await Assert.ThrowsAsync<AnthropicClientException>(() => AnthropicClient.ReadStreamAsync(array, null, CancellationToken.None));
        Assert.Equal(AnthropicClientErrorKind.InvalidResponse, anthropic.Kind);
        using var number = new MemoryStream(Encoding.UTF8.GetBytes("event: x\ndata: {\"type\":1}\n\n"));
        await Assert.ThrowsAsync<AnthropicClientException>(() => AnthropicClient.ReadStreamAsync(number, null, CancellationToken.None));
        using var repeated = new MemoryStream(Encoding.UTF8.GetBytes("data: {\"choices\":[],\"choices\":[]}\n\n"));
        var openAi = await Assert.ThrowsAsync<AnthropicClientException>(() => OpenAiCompatibleAgentClient.ReadStreamAsync(repeated, null, CancellationToken.None));
        Assert.Equal(AnthropicClientErrorKind.InvalidResponse, openAi.Kind);
        // Local and proxy servers send a plain string as the error.
        using var plain = new MemoryStream(Encoding.UTF8.GetBytes("data: {\"error\":\"rate limited\"}\n\n"));
        var limited = await Assert.ThrowsAsync<AnthropicClientException>(() => OpenAiCompatibleAgentClient.ReadStreamAsync(plain, null, CancellationToken.None));
        Assert.Equal("Chat endpoint error: rate limited", limited.Message);
    }

    [Fact]
    public void A_message_Temno_wrote_is_never_sent_back_on_either_wire()
    {
        var report = AgentMessage.Assistant(AgentContentBlock.FromText("Temno's report: two edits"));
        report.Origin = HostedTurnReport.Origin;
        var request = new AgentChatRequest { System = "s", Tools = [], Messages = [AgentMessage.UserText("hi"), report, AgentMessage.UserText("again")] };
        Assert.DoesNotContain("Temno's report", new AnthropicClient("sk-fixture", model: "claude-opus-5-5").BuildRequestBody(request));
        Assert.DoesNotContain("Temno's report", new OpenAiCompatibleAgentClient("sk", "https://api.example.test/v1", "m").BuildRequestBody(request));
    }

    [Fact]
    public void A_null_image_entry_in_a_chat_file_is_dropped_as_it_loads()
    {
        var session = new ChatSession();
        session.Messages.Add(AgentMessage.User("look", [new AgentImageAttachment { MediaType = "image/png", Base64 = HostedToolImageTests.Png(8, 8, 2), Width = 8, Height = 8 }]));
        var json = Encoding.UTF8.GetString(ChatSessionStore.Encode(session));
        var start = json.IndexOf("\"images\"", StringComparison.Ordinal);
        var bracket = json.IndexOf('[', start);
        var loaded = ChatSessionStore.Decode(json[..(bracket + 1)] + "null, " + json[(bracket + 1)..]);
        var image = Assert.Single(loaded.Messages[0].Images!);
        Assert.Equal(8, image.Width);
        // A policy without media types accepts nothing, rather than throwing.
        Assert.Null(HostedImages.Accepted(new HostedImagePolicy { MediaTypes = null!, MaxBytes = 1_048_576, MaxSide = 4096, MaxPixels = 4_194_304 },
            "image/png", image.Base64));
    }

    [Fact]
    public async Task An_error_event_or_a_stream_cut_short_fails_the_call()
    {
        using var error = new MemoryStream(Encoding.UTF8.GetBytes(Sse("{\"type\":\"error\",\"error\":{\"type\":\"overloaded_error\",\"message\":\"Overloaded\"}}")));
        var ex = await Assert.ThrowsAsync<AnthropicClientException>(() => AnthropicClient.ReadStreamAsync(error, null, CancellationToken.None));
        Assert.Contains("Overloaded", ex.Message);
        var cut = TextReply("partial");
        using var shortStream = new MemoryStream(Encoding.UTF8.GetBytes(cut[..cut.IndexOf("event: message_stop", StringComparison.Ordinal)]));
        await Assert.ThrowsAsync<AnthropicClientException>(() => AnthropicClient.ReadStreamAsync(shortStream, null, CancellationToken.None));
    }

    [Fact]
    public void The_request_streams_and_caches_tools_system_and_the_conversation_tail()
    {
        var client = new AnthropicClient("sk-fixture", model: "claude-opus-5-5", effort: "high");
        var body = JsonNode.Parse(client.BuildRequestBody(new AgentChatRequest
        {
            System = "sys", Tools = [Timeline, new AnthropicToolSchema { Name = "undo", Description = "Undo" }], Messages = [AgentMessage.UserText("hi")],
        }))!;
        Assert.True(body["stream"]!.GetValue<bool>());
        Assert.Equal("ephemeral", body["system"]![0]!["cache_control"]!["type"]!.GetValue<string>());
        Assert.Null(body["tools"]![0]!["cache_control"]);
        Assert.Equal("ephemeral", body["tools"]![1]!["cache_control"]!["type"]!.GetValue<string>());
        Assert.Equal("ephemeral", body["messages"]![0]!["content"]![0]!["cache_control"]!["type"]!.GetValue<string>());
        Assert.Equal("high", body["output_config"]!["effort"]!.GetValue<string>());
        Assert.Equal(16384, body["max_tokens"]!.GetValue<int>());
        Assert.Null(body["tool_choice"]);
    }

    [Theory]
    [InlineData("", AgentPrefs.DefaultModel, "low")]
    [InlineData("", "claude-opus-5-5", null)]
    [InlineData("default", AgentPrefs.DefaultModel, null)]
    [InlineData("xhigh", "claude-sonnet-5-5", "xhigh")]
    [InlineData(" Max ", "claude-opus-5-5", "max")]
    public void Effort_is_the_users_choice_and_an_unset_one_keeps_the_old_rule(string preference, string model, string? sent)
    {
        var client = new AnthropicClient("sk-fixture", model: model, effort: preference);
        var body = JsonNode.Parse(client.BuildRequestBody("sys", [], [AgentMessage.UserText("hi")]))!;
        Assert.Equal(sent, body["output_config"]?["effort"]?.GetValue<string>());
        Assert.Equal(sent is "xhigh" or "max" ? 32768 : 8192, body["max_tokens"]!.GetValue<int>());
    }

    [Fact]
    public void The_users_images_come_first_and_a_reply_in_its_tool_loop_goes_back_as_the_provider_sent_it()
    {
        var image = Attachment();
        var assistant = AgentMessage.Assistant(AgentContentBlock.ToolUse("toolu_9", "get_timeline", "{}"));
        assistant.ProviderContent = new JsonArray(
            new JsonObject { ["type"] = "thinking", ["thinking"] = "", ["signature"] = "opaque" },
            new JsonObject { ["type"] = "tool_use", ["id"] = "toolu_9", ["name"] = "get_timeline", ["input"] = new JsonObject() });
        var results = new AgentMessage
        {
            Role = AgentMessageRole.user,
            Blocks = [AgentContentBlock.ToolResult("toolu_9", [AgentToolResultBlock.FromText("{}")], false)],
        };
        var client = new AnthropicClient("sk-fixture");
        var body = JsonNode.Parse(client.BuildRequestBody(new AgentChatRequest
        {
            System = "sys", Tools = [Timeline], ToolsOff = true, FinalInstruction = "[Temno] report now",
            Messages = [AgentMessage.User("match this look", [image]), assistant, results],
        }))!;
        var first = body["messages"]![0]!["content"]!.AsArray();
        Assert.Equal("image", first[0]!["type"]!.GetValue<string>());
        Assert.Equal(image.Base64, first[0]!["source"]!["data"]!.GetValue<string>());
        Assert.Equal("match this look", first[1]!["text"]!.GetValue<string>());
        Assert.Equal("opaque", body["messages"]![1]!["content"]![0]!["signature"]!.GetValue<string>());
        // The report: no tool may be called, and Temno's instruction follows the tool results in the same user turn.
        Assert.Equal("none", body["tool_choice"]!["type"]!.GetValue<string>());
        var last = body["messages"]![2]!["content"]!.AsArray();
        Assert.Equal("tool_result", last[0]!["type"]!.GetValue<string>());
        Assert.Equal("[Temno] report now", last[1]!["text"]!.GetValue<string>());
        Assert.Equal("ephemeral", last[1]!["cache_control"]!["type"]!.GetValue<string>());
    }

    [Fact]
    public void History_images_are_held_to_the_desktop_budget_and_the_message_being_sent_keeps_its_own()
    {
        var messages = new List<AgentMessage>();
        for (var r = 0; r < 5; r++)
        {
            messages.Add(AgentMessage.Assistant(AgentContentBlock.ToolUse($"t{r}", "inspect_timeline", "{}")));
            messages.Add(new AgentMessage
            {
                Role = AgentMessageRole.user,
                Blocks = [AgentContentBlock.ToolResult($"t{r}",
                    [AgentToolResultBlock.FromText("frames"), AgentToolResultBlock.Image(HostedToolImageTests.Png(64, 64, 8), "image/png"),
                     AgentToolResultBlock.Image(HostedToolImageTests.Png(64, 64, 9), "image/png")], false)],
            });
        }
        messages.Add(AgentMessage.User("and this", [Attachment(), Attachment(name: "b.png"), Attachment(name: "c.png"), Attachment(name: "d.png")]));
        var body = JsonNode.Parse(new AnthropicClient("sk-fixture").BuildRequestBody("sys", [], messages))!.ToJsonString();
        // Eight images in all: the four the user is sending, then the two newest results' frames.
        Assert.Equal(8, CountOf(body, "\"type\":\"image\""));
        Assert.Equal(3, CountOf(body, "from this tool result are no longer attached"));
    }

    private static int CountOf(string text, string needle)
    {
        int count = 0, at = 0;
        while ((at = text.IndexOf(needle, at, StringComparison.Ordinal)) >= 0) { count++; at += needle.Length; }
        return count;
    }

    [Fact]
    public async Task A_reply_streams_into_the_session_while_it_is_read_and_its_raw_content_is_not_kept()
    {
        var handler = new Endpoint();
        handler.Stream(ToolReply("toolu_1"));
        handler.Stream(TextReply("Two ", "tracks."));
        using var http = new HttpClient(handler);
        var conversation = new AgentConversation();
        var seen = new List<string>();
        await conversation.SendUserAsync("what's here?", new AnthropicClient("sk-fixture", httpClient: http), [Timeline], new Runner(),
            onUpdate: () =>
            {
                var snapshot = ChatSessionStore.Snapshot(conversation.Session);
                if (snapshot.Messages[^1] is { Role: AgentMessageRole.assistant } m && m.Blocks.FirstOrDefault()?.Text is { Length: > 0 } t)
                    seen.Add(t);
            });
        Assert.Contains("Two ", seen);
        Assert.Contains("Two tracks.", seen);
        Assert.Equal("Two tracks.", conversation.Session.Messages[^1].Blocks.Single().Text);
        // The second request carried the first reply's thinking signature back; nothing raw stays afterwards.
        Assert.Contains("sig-toolu_1", handler.Bodies[1], StringComparison.Ordinal);
        Assert.All(conversation.Session.Messages, m => Assert.Null(m.ProviderContent));
        Assert.DoesNotContain("sig-toolu_1", Encoding.UTF8.GetString(ChatSessionStore.Encode(conversation.Session)), StringComparison.Ordinal);
    }

    [Fact]
    public async Task At_the_step_limit_the_model_reports_with_tools_off_and_any_call_it_returns_is_dropped()
    {
        var handler = new Endpoint();
        handler.Stream(ToolReply("toolu_1"));
        handler.Stream(ToolReply("toolu_2"));
        handler.Stream(ToolReply("toolu_3"));
        using var http = new HttpClient(handler);
        var runner = new Runner();
        var conversation = new AgentConversation();
        await conversation.SendUserAsync("work", new AnthropicClient("sk-fixture", httpClient: http), [Timeline], runner, maxIterations: 2);
        Assert.Equal(2, runner.Calls);
        Assert.Equal(3, handler.Bodies.Count);
        var report = JsonNode.Parse(handler.Bodies[2])!;
        Assert.Equal("none", report["tool_choice"]!["type"]!.GetValue<string>());
        Assert.Contains("limit of 2 steps", report["messages"]!.AsArray()[^1]!["content"]!.AsArray()[^1]!["text"]!.GetValue<string>());
        var last = conversation.Session.Messages[^1];
        Assert.Equal(AgentMessageRole.assistant, last.Role);
        Assert.DoesNotContain(last.Blocks, b => b.Kind == AgentContentBlock.KindToolUse);
        // The report's instruction is Temno's, never saved as the user's words.
        Assert.DoesNotContain(conversation.Session.Messages, m => m.Blocks.Any(b => b.Text?.Contains("Stop working now") == true));
    }

    [Fact]
    public void The_default_step_limit_is_twenty()
    {
        Assert.Equal(20, AgentConversation.DefaultMaxIterations);
    }

    [Fact]
    public async Task An_image_only_message_is_sent_and_saved_with_its_attachment()
    {
        var handler = new Endpoint();
        handler.Stream(TextReply("Warm, low contrast."));
        using var http = new HttpClient(handler);
        var conversation = new AgentConversation();
        var image = Attachment();
        await conversation.SendUserAsync("", new AnthropicClient("sk-fixture", httpClient: http), [], new Runner(), images: [image]);
        var user = conversation.Session.Messages[0];
        Assert.Empty(user.Blocks);
        Assert.Equal(image.Base64, Assert.Single(user.Images!).Base64);
        Assert.Equal("Image", conversation.Session.Title);
        var saved = ChatSessionStore.Decode(ChatSessionStore.Encode(conversation.Session));
        Assert.Equal(800, saved.Messages[0].Images![0].Width);
        Assert.Contains("\"type\":\"image\"", handler.Bodies[0], StringComparison.Ordinal);
    }

    [Fact]
    public async Task An_attachment_that_is_not_a_fitted_png_or_jpeg_is_refused_before_anything_is_sent()
    {
        var handler = new Endpoint();
        using var http = new HttpClient(handler);
        var conversation = new AgentConversation();
        var bad = Attachment() ;
        bad.Width = 801;
        await Assert.ThrowsAsync<AnthropicClientException>(() =>
            conversation.SendUserAsync("x", new AnthropicClient("sk-fixture", httpClient: http), [], new Runner(), images: [bad]));
        var huge = new AgentImageAttachment { MediaType = "image/png", Base64 = HostedToolImageTests.Png(4000, 3000, 8), Width = 4000, Height = 3000 };
        await Assert.ThrowsAsync<AnthropicClientException>(() =>
            conversation.SendUserAsync("x", new AnthropicClient("sk-fixture", httpClient: http), [], new Runner(), images: [huge]));
        Assert.Empty(handler.Bodies);
        Assert.Empty(conversation.Session.Messages);
    }

    [Fact]
    public void A_message_without_images_saves_exactly_as_before()
    {
        var json = Encoding.UTF8.GetString(ChatSessionStore.Encode(new ChatSession { Messages = [AgentMessage.UserText("hi")] }));
        Assert.DoesNotContain("\"images\"", json, StringComparison.Ordinal);
    }

    // OpenAI-compatible Chat Completions.

    private static string Chunk(string delta, string? finish = null) =>
        "data: {\"choices\":[{\"index\":0,\"delta\":" + delta + (finish is null ? "" : ",\"finish_reason\":\"" + finish + "\"") + "}]}\n\n";

    [Fact]
    public async Task OpenAi_chunks_stream_text_and_join_tool_calls_by_index()
    {
        var sse = Chunk("{\"role\":\"assistant\",\"content\":\"Look\"}") + Chunk("{\"content\":\"ing.\"}")
            + Chunk("{\"tool_calls\":[{\"index\":0,\"id\":\"call_a\",\"type\":\"function\",\"function\":{\"name\":\"get_timeline\",\"arguments\":\"{\\\"a\"}}]}")
            + Chunk("{\"tool_calls\":[{\"index\":0,\"function\":{\"arguments\":\"\\\":1}\"}}]}")
            + Chunk("{}", "tool_calls") + "data: [DONE]\n\n";
        var parts = new List<string>();
        using var stream = new MemoryStream(Encoding.UTF8.GetBytes(sse));
        var turn = await OpenAiCompatibleAgentClient.ReadStreamAsync(stream, parts.Add, CancellationToken.None);
        Assert.Equal(["Look", "ing."], parts);
        Assert.Equal("tool_use", turn.StopReason);
        Assert.Equal("Looking.", turn.Blocks[0].Text);
        Assert.Equal("call_a", turn.Blocks[1].Id);
        Assert.Equal("{\"a\":1}", turn.Blocks[1].Input);
    }

    [Fact]
    public async Task An_OpenAi_error_chunk_or_a_stream_without_an_end_fails()
    {
        using var error = new MemoryStream(Encoding.UTF8.GetBytes("data: {\"error\":{\"message\":\"model not found\"}}\n\n"));
        var ex = await Assert.ThrowsAsync<AnthropicClientException>(() => OpenAiCompatibleAgentClient.ReadStreamAsync(error, null, CancellationToken.None));
        Assert.Contains("model not found", ex.Message);
        using var cut = new MemoryStream(Encoding.UTF8.GetBytes(Chunk("{\"content\":\"half\"}")));
        await Assert.ThrowsAsync<AnthropicClientException>(() => OpenAiCompatibleAgentClient.ReadStreamAsync(cut, null, CancellationToken.None));
    }

    [Fact]
    public void The_OpenAi_request_sends_tool_results_as_text_with_their_images_after_them()
    {
        var frame = HostedToolImageTests.Png(64, 64, 8);
        var messages = new List<AgentMessage>
        {
            AgentMessage.User("grade it like this", [Attachment()]),
            AgentMessage.Assistant(AgentContentBlock.FromText("Checking."), AgentContentBlock.ToolUse("call_1", "inspect_timeline", "{}")),
            new()
            {
                Role = AgentMessageRole.user,
                Blocks = [AgentContentBlock.ToolResult("call_1", [AgentToolResultBlock.FromText("frame 42"), AgentToolResultBlock.Image(frame, "image/png")], false)],
            },
        };
        var client = new OpenAiCompatibleAgentClient("sk-fixture", "https://api.openai.com/v1", "gpt-6.2-sol", effort: "high");
        var body = JsonNode.Parse(client.BuildRequestBody(new AgentChatRequest
        {
            System = "sys", Tools = [Timeline], Messages = messages, ToolsOff = true, FinalInstruction = "[Temno] report",
        }))!;
        var sent = body["messages"]!.AsArray();
        Assert.Equal("system", sent[0]!["role"]!.GetValue<string>());
        Assert.Equal("image_url", sent[1]!["content"]![0]!["type"]!.GetValue<string>());
        Assert.Equal("grade it like this", sent[1]!["content"]![1]!["text"]!.GetValue<string>());
        Assert.Equal("call_1", sent[2]!["tool_calls"]![0]!["id"]!.GetValue<string>());
        Assert.Equal("tool", sent[3]!["role"]!.GetValue<string>());
        Assert.Equal("frame 42", sent[3]!["content"]!.GetValue<string>());
        Assert.Equal("user", sent[4]!["role"]!.GetValue<string>());
        Assert.Equal("data:image/png;base64," + frame, sent[4]!["content"]![1]!["image_url"]!["url"]!.GetValue<string>());
        Assert.Equal("[Temno] report", sent[5]!["content"]!.GetValue<string>());
        Assert.Equal("none", body["tool_choice"]!.GetValue<string>());
        Assert.Equal("function", body["tools"]![0]!["type"]!.GetValue<string>());
        Assert.Equal("high", body["reasoning_effort"]!.GetValue<string>());
        // No output cap: OpenAI refuses one above a model's maximum (16,384 on some), and without one each model uses its own.
        Assert.Null(body["max_completion_tokens"]);
        Assert.Null(body["max_tokens"]);
    }

    [Fact]
    public async Task A_model_that_refuses_images_is_asked_again_without_them_for_the_rest_of_the_message()
    {
        var handler = new Endpoint();
        handler.Statuses.Enqueue(HttpStatusCode.NotFound);
        handler.Replies.Enqueue(("{\"error\":{\"message\":\"No endpoints found that support image input\",\"code\":404}}", "application/json"));
        handler.Stream(Chunk("{\"content\":\"ok\"}", "stop") + "data: [DONE]\n\n");
        handler.Stream(Chunk("{\"content\":\"next step\"}", "stop") + "data: [DONE]\n\n");
        handler.Statuses.Enqueue(HttpStatusCode.OK);
        handler.Statuses.Enqueue(HttpStatusCode.OK);
        handler.Statuses.Enqueue(HttpStatusCode.BadRequest);
        handler.Replies.Enqueue(("{\"error\":{\"message\":\"Invalid content type. image_url is only supported by certain models.\"}}", "application/json"));
        handler.Stream(Chunk("{\"content\":\"again\"}", "stop") + "data: [DONE]\n\n");
        using var http = new HttpClient(handler);
        const string url = "https://openrouter.ai/api/v1";
        var client = new OpenAiCompatibleAgentClient("sk-or", url, "text/only", http);
        var picture = new AgentImageAttachment { MediaType = "image/png", Base64 = HostedToolImageTests.Png(32, 32, 4), Width = 32, Height = 32 };
        var request = new AgentChatRequest { System = "s", Tools = [], Messages = [AgentMessage.User("grade it like this", [picture])] };

        Assert.Equal("ok", (await client.CompleteAsync(request)).Blocks.Single().Text);
        Assert.Contains("\"image_url\"", handler.Bodies[0]);
        Assert.DoesNotContain("\"image_url\"", handler.Bodies[1]);
        var said = JsonNode.Parse(handler.Bodies[1])!["messages"]![1]!["content"]!.GetValue<string>();
        Assert.StartsWith("grade it like this\n[Temno: image 1", said);
        Assert.Contains("not sent: this model does not take images", said);
        Assert.False(client.SendsImages);

        // The same message's next step goes without images from the start.
        Assert.Equal("next step", (await client.CompleteAsync(request)).Blocks.Single().Text);
        Assert.DoesNotContain("\"image_url\"", handler.Bodies[2]);

        // A new message tries images again (each message gets a new client), so a passing error never sticks.
        var again = new OpenAiCompatibleAgentClient("sk-or", url, "text/only", http);
        Assert.True(again.SendsImages);
        Assert.Equal("again", (await again.CompleteAsync(request)).Blocks.Single().Text);
        Assert.Equal(5, handler.Bodies.Count);
        Assert.Contains("\"image_url\"", handler.Bodies[3]);
        Assert.DoesNotContain("\"image_url\"", handler.Bodies[4]);
    }

    [Fact]
    public async Task An_error_that_only_mentions_an_image_is_reported_and_not_retried()
    {
        var handler = new Endpoint();
        handler.Statuses.Enqueue(HttpStatusCode.BadRequest);
        // A safety refusal names image content without saying the model takes no images.
        handler.Replies.Enqueue(("{\"error\":{\"message\":\"Your request was rejected: the prompt may contain text or image content that is not allowed.\"}}", "application/json"));
        using var http = new HttpClient(handler);
        var client = new OpenAiCompatibleAgentClient("sk", $"https://api.example.test/{Guid.NewGuid():N}/v1", "m", http);
        var picture = new AgentImageAttachment { MediaType = "image/png", Base64 = HostedToolImageTests.Png(32, 32, 4), Width = 32, Height = 32 };
        var error = await Assert.ThrowsAsync<AnthropicClientException>(() => client.CompleteAsync(
            new AgentChatRequest { System = "s", Tools = [], Messages = [AgentMessage.User("hi", [picture])] }));
        Assert.Equal(400, error.StatusCode);
        Assert.Single(handler.Bodies);
        Assert.True(client.SendsImages);
    }

    [Theory]
    [InlineData("https://openrouter.ai/api/v1", "https://openrouter.ai/api/v1/chat/completions", true)]
    [InlineData("http://localhost:1234/v1/", "http://localhost:1234/v1/chat/completions", false)]
    [InlineData("http://127.0.0.1:8080/v1/chat/completions", "http://127.0.0.1:8080/v1/chat/completions", false)]
    public async Task The_endpoint_url_effort_and_key_follow_the_server(string baseUrl, string url, bool openRouter)
    {
        var handler = new Endpoint();
        handler.Replies.Enqueue((Chunk("{\"content\":\"ok\"}", "stop") + "data: [DONE]\n\n", "text/event-stream"));
        using var http = new HttpClient(handler);
        var client = new OpenAiCompatibleAgentClient(openRouter ? "sk-or" : "", baseUrl, "some/model", http, "low");
        Assert.True(client.HasApiKey);
        var turn = await client.CompleteAsync(new AgentChatRequest { System = "s", Tools = [], Messages = [AgentMessage.UserText("hi")] });
        Assert.Equal("ok", turn.Blocks.Single().Text);
        Assert.Equal(url, handler.Urls.Single());
        var body = JsonNode.Parse(handler.Bodies.Single())!;
        Assert.Equal(openRouter ? "low" : null, body["reasoning"]?["effort"]?.GetValue<string>());
        Assert.Equal(openRouter ? null : "low", body["reasoning_effort"]?.GetValue<string>());
        Assert.Equal(openRouter ? "Bearer sk-or" : null, handler.Authorization.Single());
        Assert.Null(body["max_completion_tokens"]);
    }

    [Fact]
    public async Task A_remote_endpoint_without_a_key_or_a_model_is_not_ready()
    {
        Assert.False(new OpenAiCompatibleAgentClient("", "https://api.openai.com/v1", "gpt").HasApiKey);
        await Assert.ThrowsAsync<AnthropicClientException>(() =>
            new OpenAiCompatibleAgentClient("k", "https://api.openai.com/v1", "").CompleteAsync(
                new AgentChatRequest { System = "s", Tools = [], Messages = [AgentMessage.UserText("hi")] }));
    }

    [Fact]
    public void Settings_round_trip_the_own_key_provider_endpoint_and_effort()
    {
        var prefs = new UserPreferences();
        SettingsPrefsMapper.Apply(new SettingsDraft
        {
            AgentProvider = "OpenAI", AgentOpenAiBaseUrl = " http://localhost:11434/v1/ ", AgentOpenAiApiKey = " ",
            AgentOpenAiModel = " qwen3 ", AgentEffort = " High ",
        }, prefs);
        Assert.True(prefs.UsesOpenAiCompatibleChat);
        Assert.Equal("http://localhost:11434/v1", prefs.Agent.OpenAiBaseUrl);
        Assert.Equal("qwen3", prefs.ResolveOpenAiModel());
        Assert.Equal("high", prefs.Agent.Effort);
        var draft = SettingsPrefsMapper.FromPreferences(prefs);
        Assert.Equal(AgentPrefs.OpenAiProvider, draft.AgentProvider);
        SettingsPrefsMapper.Apply(new SettingsDraft { AgentProvider = "something-else" }, prefs);
        Assert.False(prefs.UsesOpenAiCompatibleChat);
    }
}
