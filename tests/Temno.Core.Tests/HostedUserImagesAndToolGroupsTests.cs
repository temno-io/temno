using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using Temno.Core.Account;
using Temno.Core.Agent;
using Xunit;

namespace Temno.Core.Tests;

// The user's reference images on hosted chat messages, and tool schemas attached by group.
public sealed class HostedUserImagesAndToolGroupsTests
{
    private static readonly HostedImagePolicy ToolPolicy = new()
    {
        MediaTypes = ["image/png", "image/jpeg"], MaxPerResult = 10, MaxPerRequest = 20, MaxBytes = 1_048_576,
        MaxSide = 4096, MaxPixels = 4_194_304, BaseTokens = 2560, PixelsPerToken = 196,
    };

    // The catalog's userImages exactly as the Gateway publishes it (AgentImages.UserPolicy): no maxPerRequest.
    private static readonly HostedImagePolicy UserPolicy = new()
    {
        MediaTypes = ["image/png", "image/jpeg"], MaxPerMessage = 4, MaxBytes = 1_048_576,
        MaxSide = 4096, MaxPixels = 4_194_304, BaseTokens = 2560, PixelsPerToken = 196,
    };

    private static readonly HostedToolGroupSet Groups = new()
    {
        Loader = HostedToolGroups.Loader,
        Core = ["get_timeline", "undo"],
        Groups = new() { ["look"] = ["apply_color", "inspect_color"], ["audio"] = ["duck_audio"] },
    };

    private static AgentImageAttachment Attachment(int width = 800, int height = 600, int padding = 64) => new()
    {
        MediaType = "image/png", Base64 = HostedToolImageTests.Png(width, height, padding), Width = width, Height = height, Name = "ref.png",
    };

    private static HostedAgentProfile Profile(bool images = true, bool userImages = true) => new()
    {
        Id = "fixture", DefaultEffort = "high", Efforts = ["high"], MaxOutputTokens = 128000, Qualified = true,
        InputUsdPerMillion = 5, OutputUsdPerMillion = 25,
        Completion = new() { ["high"] = new() { Target = 32768, Floor = 16384, Typical = 6144 } },
        ImageInput = images, ImagePolicy = images ? ToolPolicy : null, UserImagePolicy = images && userImages ? UserPolicy : null,
        ToolGroups = Groups,
    };

    private sealed class Gateway : HttpMessageHandler, IDisposable
    {
        public readonly List<(string Kind, string Data)> Events = [];
        public readonly List<string> Quotes = [];
        public readonly List<string> ToolResults = [];
        public HttpStatusCode QuoteStatus = HttpStatusCode.OK;
        public string QuoteError = "";
        public HostedAgentClient Client { get; }
        public Gateway() => Client = new HostedAgentClient("https://fixture.test", () => "local-fixture", new HttpClient(this), accountId: "fixture-owner");

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path.EndsWith("/quotes"))
            {
                Quotes.Add(await request.Content!.ReadAsStringAsync(ct));
                if (QuoteStatus != HttpStatusCode.OK)
                    return new(QuoteStatus) { Content = new StringContent(QuoteError, Encoding.UTF8, "application/json") };
                return Json("{\"id\":\"" + Guid.NewGuid() + "\",\"cap\":200,\"callBound\":150}");
            }
            if (path == "/v1/agent/turns") return Json("{\"id\":\"" + Guid.NewGuid() + "\",\"status\":\"queued\"}");
            if (path.EndsWith("/events"))
            {
                var after = request.Headers.TryGetValues("Last-Event-ID", out var values) ? int.Parse(values.Single()) : 0;
                var body = new StringBuilder();
                for (var i = 0; i < Events.Count; i++)
                    if (i + 1 > after) body.Append($"id: {i + 1}\nevent: {Events[i].Kind}\ndata: {Events[i].Data}\n\n");
                return new(HttpStatusCode.OK) { Content = new StringContent(body.ToString(), Encoding.UTF8, "text/event-stream") };
            }
            if (path.EndsWith("/tool-results"))
            {
                ToolResults.Add(await request.Content!.ReadAsStringAsync(ct));
                return Json("{}");
            }
            if (path.EndsWith("/cancel")) return Json("{\"status\":\"canceled\",\"charge\":0}");
            if (path.StartsWith("/v1/agent/turns/")) return Json("{\"status\":\"waiting_tools\"}");
            throw new InvalidOperationException(path);
        }

        private static HttpResponseMessage Json(string body) => new(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
    }

    private sealed class Runner : IToolRunner
    {
        public readonly List<string> Calls = [];
        public Task<AgentToolExecutionResult> ExecuteAsync(string name, string inputJson, CancellationToken cancellationToken)
        {
            Calls.Add(name);
            return Task.FromResult(AgentToolExecutionResult.Ok("{}"));
        }
    }

    [Fact]
    public void The_users_images_ride_on_their_own_message_and_a_model_without_images_is_told_they_existed()
    {
        var image = Attachment();
        var history = new[] { AgentMessage.User("match this", [image]) };
        var sent = HostedHistory.ToQuoteMessages(history, ToolPolicy, UserPolicy);
        var message = sent.Single()!.AsObject();
        Assert.Equal("match this", message["content"]!.GetValue<string>());
        Assert.Equal(image.Base64, message["images"]![0]!["data"]!.GetValue<string>());
        Assert.Equal("image/png", message["images"]![0]!["mediaType"]!.GetValue<string>());
        Assert.Equal(2, message["images"]![0]!.AsObject().Count);

        var blind = HostedHistory.ToQuoteMessages(history, null, null).Single()!.AsObject();
        Assert.False(blind.ContainsKey("images"));
        Assert.Contains("does not take images", blind["content"]!.GetValue<string>());
    }

    [Fact]
    public void A_history_without_user_images_composes_exactly_as_before()
    {
        var history = new List<AgentMessage>
        {
            AgentMessage.UserText("look"),
            AgentMessage.Assistant(AgentContentBlock.ToolUse("t1", "inspect_timeline", "{}")),
            new()
            {
                Role = AgentMessageRole.user,
                Blocks = [AgentContentBlock.ToolResult("t1", [AgentToolResultBlock.FromText("frame"),
                    AgentToolResultBlock.Image(HostedToolImageTests.Png(64, 64, 8), "image/png")], false)],
            },
        };
        Assert.Equal(HostedHistory.ToQuoteMessages(history, ToolPolicy).ToJsonString(),
            HostedHistory.ToQuoteMessages(history, ToolPolicy, UserPolicy).ToJsonString());
    }

    [Fact]
    public void A_follow_up_still_carries_the_earlier_reference_image()
    {
        var image = Attachment();
        var history = new List<AgentMessage>
        {
            AgentMessage.User("grade this clip like the attached still", [image]),
            AgentMessage.Assistant(AgentContentBlock.FromText("done")),
            AgentMessage.UserText("now a bit warmer, same reference"),
        };
        var sent = HostedHistory.ToQuoteMessages(history, ToolPolicy, UserPolicy);
        Assert.Equal(image.Base64, sent[0]!["images"]![0]!["data"]!.GetValue<string>());
        Assert.Equal("grade this clip like the attached still", sent[0]!["content"]!.GetValue<string>());
    }

    [Fact]
    public void The_message_being_sent_keeps_its_images_and_older_ones_give_way_with_a_note()
    {
        var history = new List<AgentMessage>();
        for (var i = 0; i < 3; i++)
        {
            history.Add(AgentMessage.User($"old {i}", [Attachment(), Attachment(), Attachment()]));
            history.Add(AgentMessage.Assistant(AgentContentBlock.FromText("noted")));
        }
        history.Add(AgentMessage.User("this one", [Attachment(), Attachment(), Attachment(), Attachment()]));
        var sent = HostedHistory.ToQuoteMessages(history, ToolPolicy, UserPolicy);
        Assert.Equal(4, sent[^1]!["images"]!.AsArray().Count);
        // Eight in all: the four being sent, then the newest older message's three, then one of the next.
        Assert.Equal(8, sent.Sum(m => m!["images"]?.AsArray().Count ?? 0));
        Assert.Contains("no longer attached", sent[0]!["content"]!.GetValue<string>());
        Assert.False(sent[0]!.AsObject().ContainsKey("images"));
    }

    [Fact]
    public async Task A_model_that_takes_no_images_is_refused_before_anything_is_recorded_or_sent()
    {
        using var g = new Gateway();
        var c = new HostedAgentConversation();
        var ex = await Assert.ThrowsAsync<HostedApiException>(() =>
            c.SendUserAsync("look", [Attachment()], g.Client, Profile(images: false), ["get_timeline"], new Runner(), 0, null));
        Assert.Equal("model_no_image_input", ex.Code);
        Assert.Empty(c.Session.Messages);
        Assert.Empty(g.Quotes);
        // A Gateway that takes tool images but predates user images refuses them the same way.
        ex = await Assert.ThrowsAsync<HostedApiException>(() =>
            c.SendUserAsync("look", [Attachment()], g.Client, Profile(userImages: false), ["get_timeline"], new Runner(), 0, null));
        Assert.Equal("model_no_image_input", ex.Code);
        ex = await Assert.ThrowsAsync<HostedApiException>(() => c.SendUserAsync("look",
            [Attachment(), Attachment(), Attachment(), Attachment(), Attachment()], g.Client, Profile(), ["get_timeline"], new Runner(), 0, null));
        Assert.Equal("invalid_user_images", ex.Code);
    }

    [Fact]
    public async Task An_image_message_is_quoted_with_its_images_and_saved_with_them()
    {
        using var g = new Gateway();
        g.Events.Add(("delta", "{\"text\":\"Warm grade.\"}"));
        g.Events.Add(("terminal", "{\"status\":\"succeeded\",\"charge\":9}"));
        var c = new HostedAgentConversation();
        var image = Attachment();
        await c.SendUserAsync("", [image], g.Client, Profile(), ["get_timeline"], new Runner(), 0, null);
        var quote = JsonNode.Parse(g.Quotes.Single())!;
        var user = quote["messages"]!.AsArray().Last(m => m!["role"]!.GetValue<string>() == "user")!;
        Assert.Equal("", user["content"]!.GetValue<string>());
        Assert.Equal(image.Base64, user["images"]![0]!["data"]!.GetValue<string>());
        Assert.Equal(image.Base64, c.Session.Messages[0].Images![0].Base64);
        Assert.Equal("Image", c.Session.Title);
    }

    [Fact]
    public async Task A_refused_quote_hands_the_images_back_with_the_text()
    {
        using var g = new Gateway { QuoteStatus = HttpStatusCode.RequestEntityTooLarge, QuoteError = "{\"error\":\"context_too_large\"}" };
        var c = new HostedAgentConversation();
        var image = Attachment();
        var ex = await Assert.ThrowsAsync<HostedApiException>(() =>
            c.SendUserAsync("match this", [image], g.Client, Profile(), ["get_timeline"], new Runner(), 0, null));
        Assert.Equal("match this", ex.WithdrawnText);
        Assert.Equal(image.Base64, Assert.Single(ex.WithdrawnImages!).Base64);
        Assert.DoesNotContain(c.Session.Messages, m => m.Role == AgentMessageRole.user);
    }

    [Fact]
    public async Task The_catalog_gives_user_image_rules_to_image_models_and_the_groups_to_every_model()
    {
        using var g = new CatalogGateway("{\"tools\":[\"get_timeline\",\"apply_color\",\"load_tools\"],"
            + "\"toolResultImages\":{\"mediaTypes\":[\"image/png\"],\"maxPerResult\":10,\"maxPerRequest\":20,\"maxBytes\":1048576,\"maxSide\":4096,\"maxPixels\":4194304,\"baseTokens\":2560,\"pixelsPerToken\":196},"
            + "\"userImages\":{\"mediaTypes\":[\"image/png\",\"image/jpeg\"],\"maxPerMessage\":4,\"maxBytes\":1048576,\"maxSide\":4096,\"maxPixels\":4194304,\"baseTokens\":2560,\"pixelsPerToken\":196},"
            + "\"toolGroups\":{\"loader\":\"load_tools\",\"core\":[\"get_timeline\"],\"groups\":{\"look\":[\"apply_color\"]}},"
            + "\"models\":[{\"id\":\"sees\",\"imageInput\":true},{\"id\":\"blind\",\"imageInput\":false}]}");
        var catalog = await g.Client.GetCatalogAsync();
        Assert.Equal(4, catalog.Models.Single(m => m.Id == "sees").UserImagePolicy!.MaxPerMessage);
        Assert.Null(catalog.Models.Single(m => m.Id == "blind").UserImagePolicy);
        Assert.Equal("load_tools", catalog.Models.Single(m => m.Id == "blind").ToolGroups!.Loader);
        Assert.Equal(["get_timeline", "apply_color", "load_tools"], catalog.SelectTools(["get_timeline", "apply_color", "redo"]));
        // Without groups, or without the loader approved, the loader is never offered.
        catalog.ToolGroups = null;
        Assert.Equal(["get_timeline", "apply_color"], catalog.SelectTools(["get_timeline", "apply_color"]));
    }

    private sealed class CatalogGateway(string json) : HttpMessageHandler, IDisposable
    {
        public HostedAgentClient Client => new("https://fixture.test", () => "local-fixture", new HttpClient(this), accountId: "fixture-owner");
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") });
    }

    [Fact]
    public async Task Temno_answers_load_tools_itself_from_the_turns_frozen_groups()
    {
        using var g = new Gateway();
        g.Events.Add(("tool_request", "[{\"id\":\"call_1\",\"function\":{\"name\":\"load_tools\",\"arguments\":\"{\\\"groups\\\":[\\\"look\\\"]}\"}}]"));
        g.Events.Add(("terminal", "{\"status\":\"succeeded\",\"charge\":5}"));
        var runner = new Runner();
        var c = new HostedAgentConversation();
        await c.SendUserAsync("grade it", g.Client, Profile(), ["get_timeline", "undo", "apply_color", "load_tools"], runner, 0, null);
        Assert.Empty(runner.Calls);
        var result = JsonNode.Parse(g.ToolResults.Single())!["results"]![0]!;
        Assert.Equal("call_1", result["id"]!.GetValue<string>());
        Assert.StartsWith("Loaded look: apply_color.", result["content"]!.GetValue<string>());
        var frozen = c.Session.Hosted!.ToolGroups!;
        Assert.Equal(["apply_color"], frozen.Groups["look"]);
        Assert.False(frozen.Groups.ContainsKey("audio"));
        Assert.Equal(result["content"]!.GetValue<string>(), c.Session.Hosted.ToolResults["call_1"]);
        // Its quote offered the loader, and the hosted instructions told the model how loading works.
        var quote = JsonNode.Parse(g.Quotes.Single())!;
        Assert.Contains("load_tools", quote["tools"]!.AsArray().Select(t => t!.GetValue<string>()));
        Assert.Contains("call load_tools with its group", quote["messages"]![0]!["content"]!.GetValue<string>());
    }

    [Fact]
    public void Attached_tools_are_the_core_the_loader_and_whatever_the_history_loaded_or_called()
    {
        string[] offered = ["get_timeline", "undo", "apply_color", "inspect_color", "duck_audio", "load_tools"];
        Assert.Equal(["get_timeline", "undo", "load_tools"], HostedToolGroups.Attached(Groups, offered, []));
        var loaded = new[] { AgentMessage.Assistant(AgentContentBlock.ToolUse("c1", "load_tools", "{\"groups\":[\"look\",\"nope\"]}")) };
        Assert.Equal(["get_timeline", "undo", "apply_color", "inspect_color", "load_tools"], HostedToolGroups.Attached(Groups, offered, loaded));
        var called = new[] { AgentMessage.Assistant(AgentContentBlock.ToolUse("c2", "duck_audio", "{}")) };
        Assert.Equal(["get_timeline", "undo", "duck_audio", "load_tools"], HostedToolGroups.Attached(Groups, offered, called));
        // Only history the Gateway sees counts: a Temno-written message and a call without an id load nothing.
        var report = AgentMessage.Assistant(AgentContentBlock.ToolUse("c3", "load_tools", "{\"groups\":[\"look\"]}"));
        report.Origin = HostedTurnReport.Origin;
        var unnamed = AgentMessage.Assistant(AgentContentBlock.ToolUse("", "duck_audio", "{}"));
        Assert.Equal(["get_timeline", "undo", "load_tools"], HostedToolGroups.Attached(Groups, offered, [report, unnamed]));
        // A turn that does not offer the loader attaches everything, as before.
        Assert.Equal(offered[..5], HostedToolGroups.Attached(Groups, offered[..5], []));
        Assert.Empty(HostedToolGroups.RequestedGroups("[1,2]"));
        // A repeated key throws when the object is read; a chat file is untrusted, so it asks for nothing.
        Assert.Empty(HostedToolGroups.RequestedGroups("{\"groups\":[\"look\"],\"groups\":[\"audio\"]}"));
        Assert.Empty(HostedToolGroups.RequestedGroups("not json"));
    }

    [Fact]
    public void An_unknown_or_missing_group_is_named_and_is_an_error()
    {
        var unknown = HostedToolGroups.Answer(Groups, "{\"groups\":[\"colour\"]}");
        Assert.True(unknown.IsError);
        Assert.Contains("Unknown group: colour. Groups: audio, look.", unknown.Content[0].Text);
        Assert.True(HostedToolGroups.Answer(Groups, "{}").IsError);
        var both = HostedToolGroups.Answer(Groups, "{\"groups\":[\"audio\",\"look\",\"audio\"]}");
        Assert.False(both.IsError);
        Assert.Equal("Loaded audio: duck_audio.\nLoaded look: apply_color, inspect_color.\nTheir schemas are attached from your next step.", both.Content[0].Text);
    }

    [Fact]
    public void Loading_tools_is_a_read_and_only_a_loader_turn_gets_the_loading_line()
    {
        Assert.True(HostedTurnReport.IsReadOnly(HostedToolGroups.Loader));
        Assert.Contains("load_tools", AgentInstructions.Hosted(["get_timeline", HostedToolGroups.Loader]));
        Assert.DoesNotContain("load_tools", AgentInstructions.Hosted(["get_timeline"]));
    }

    [Fact]
    public void The_estimate_counts_only_attached_schemas_and_prices_draft_images()
    {
        var catalog = new HostedAgentCatalog
        {
            BillingPolicy = new() { Hold = "estimated", LikelySteps = 3 },
            ToolSchemaBytes = new() { ["get_timeline"] = 500, ["undo"] = 400, ["apply_color"] = 30_000, ["load_tools"] = 2000 },
        };
        var profile = Profile();
        string[] tools = ["get_timeline", "undo", "apply_color", "load_tools"];
        var all = HostedEstimate.ForDraft(catalog, profile, "high", true, 0, "hi", tools)!.Value;
        var core = HostedEstimate.ForDraft(catalog, profile, "high", true, 0, "hi", tools, ["get_timeline", "undo", "load_tools"])!.Value;
        Assert.True(core.High < all.High);
        var withImage = HostedEstimate.ForDraft(catalog, profile, "high", true, 0, "hi", tools, ["get_timeline", "undo", "load_tools"],
            [Attachment(1568, 765)])!.Value;
        Assert.True(withImage.High > core.High);
    }

    [Theory]
    [InlineData(4000, 3000)]
    [InlineData(1568, 1568)]
    [InlineData(100, 5000)]
    [InlineData(800, 600)]
    public void Fitting_keeps_the_aspect_inside_the_long_edge_and_the_pixel_cap(int width, int height)
    {
        var (w, h) = ChatImageLimits.Fit(width, height);
        Assert.InRange(Math.Max(w, h), 1, ChatImageLimits.MaxLongEdge);
        Assert.InRange((long)w * h, 1, ChatImageLimits.MaxPixels);
        Assert.True(w <= width && h <= height);
        Assert.InRange((double)w / h, (double)width / height * 0.97, (double)width / height * 1.03 + 0.02);
        if (width == 800) Assert.Equal((800, 600), (w, h));
    }

    [Fact]
    public void An_attachment_must_be_a_png_or_jpeg_of_its_stated_size_within_the_limits()
    {
        Assert.True(ChatImageLimits.IsValid(Attachment()));
        var wrongSize = Attachment();
        wrongSize.Height = 601;
        Assert.False(ChatImageLimits.IsValid(wrongSize));
        Assert.Null(ChatImageLimits.Validate("image/png", HostedToolImageTests.Png(1600, 900)));
        Assert.Null(ChatImageLimits.Validate("image/gif", HostedToolImageTests.Png(100, 100)));
        Assert.Null(ChatImageLimits.Validate("image/png", HostedToolImageTests.Png(100, 100, ChatImageLimits.MaxEncodedBytes)));
    }
}
