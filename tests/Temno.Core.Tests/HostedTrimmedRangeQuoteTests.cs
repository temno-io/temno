using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using Temno.Core.Account;
using Temno.Core.IO;
using Temno.Core.Models;
using Temno.Core.Session;
using Temno.Generation;
using Temno.Mcp;
using Xunit;

namespace Temno.Core.Tests;

// The hosted path uploads at quote_media, so that is where a trimmed clip's range and a timeline span are cut,
// sent and priced; the submit then checks that the clip or the span is still what the quote priced.
[Collection("EnvRegistry")]
public sealed class HostedTrimmedRangeQuoteTests : IDisposable
{
    private const string CatalogJson = """
        {"version":"media-v1","developmentPrices":true,"configured":true,"acceptJobs":true,"qualificationOwner":true,"enabledOperations":[],
        "models":[
        {"id":"edit-1","displayName":"Edit One","family":"Edit","category":"video","route":"fal",
        "operations":[{"operation":"video_edit","available":true,"inputs":[{"role":"source_video","kinds":["video"],"min":1,"max":1},{"role":"reference_image","kinds":["image"],"min":0,"max":1}],"maxOutputs":1,"pricingUnit":"per_second"}],
        "settings":[],"outputKinds":["video"]},
        {"id":"up-v","displayName":"Up Video","family":"Up","category":"upscale","route":"fal",
        "operations":[{"operation":"upscale_video","promptRequired":false,"promptMaxLength":0,"available":true,"inputs":[{"role":"source_video","kinds":["video"],"min":1,"max":1}],"maxOutputs":1,"pricingUnit":"per_second"}],
        "settings":[],"outputKinds":["video"]},
        {"id":"score-1","displayName":"Score One","family":"Score","category":"audio","route":"fal",
        "operations":[{"operation":"video_to_music","promptRequired":false,"available":true,"inputs":[{"role":"source_video","kinds":["video"],"min":1,"max":1}],"maxOutputs":1,"pricingUnit":"per_second"}],
        "settings":[],"outputKinds":["audio"]},
        {"id":"tts-1","displayName":"Speech One","family":"Speech","category":"audio","route":"fal",
        "operations":[{"operation":"text_to_speech","available":true,"inputs":[],"maxOutputs":1,"pricingUnit":"per_1k_chars"}],
        "settings":[],"outputKinds":["audio"]}
        ]}
        """;

    private sealed class Gateway : HttpMessageHandler
    {
        public readonly List<(string ContentType, string Body)> Uploads = [];
        public JsonNode? QuotedInputs;
        // The quotes a job was asked for. A test that lets a submit through leaves work running behind it, and
        // that work can reach the next test's gateway, so a refusal is checked by its own quote, not by a count.
        public readonly HashSet<string> SubmittedQuotes = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri!.AbsolutePath;
            string json;
            switch (path)
            {
                case "/v1/media/uploads/start":
                    return new HttpResponseMessage(HttpStatusCode.NotFound);
                case "/v1/media/catalog":
                    json = CatalogJson;
                    break;
                case "/v1/media/uploads":
                    var contentType = request.Content!.Headers.ContentType!.MediaType!;
                    Uploads.Add((contentType, await request.Content.ReadAsStringAsync(cancellationToken)));
                    json = JsonSerializer.Serialize(new
                    {
                        asset = new { id = Guid.NewGuid().ToString("D"), sha256 = "00", kind = HostedMediaClient.KindFor(contentType), bytes = 1, contentType },
                        expiresAt = DateTimeOffset.UtcNow.AddHours(24).ToString("O"),
                    });
                    break;
                case "/v1/media/quotes":
                    var body = JsonNode.Parse(await request.Content!.ReadAsStringAsync(cancellationToken))!;
                    QuotedInputs = body["inputs"]?.DeepClone();
                    json = JsonSerializer.Serialize(new
                    {
                        quoteId = Guid.NewGuid().ToString("D"),
                        model = body["model"]!.GetValue<string>(),
                        operation = body["operation"]!.GetValue<string>(),
                        credits = 7,
                        priceVersion = "media-test",
                        expiresAt = DateTimeOffset.UtcNow.AddMinutes(5).ToString("O"),
                        fingerprint = "fp",
                        outputCount = 1,
                        settings = body["settings"] ?? new JsonObject(),
                        inputs = body["inputs"] ?? new JsonArray(),
                    });
                    break;
                case "/v1/media/jobs" when request.Method == HttpMethod.Post:
                    // A submit that got past the local checks. The job itself is not this test's subject.
                    var submitted = JsonNode.Parse(await request.Content!.ReadAsStringAsync(cancellationToken))!;
                    lock (SubmittedQuotes)
                        SubmittedQuotes.Add(submitted["quoteId"]!.GetValue<string>());
                    return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
                default:
                    return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
            }
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json) };
        }
    }

    private readonly string _folder;
    private readonly ProjectSession _session;
    private readonly Gateway _gateway = new();

    public HostedTrimmedRangeQuoteTests()
    {
        _folder = Path.Combine(Path.GetTempPath(), "temno-trimmed-quote-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(_folder, "media"));
        File.WriteAllText(Path.Combine(_folder, "media", "source.mp4"), "WHOLE-SOURCE-BYTES");
        _session = ProjectSession.CreateNew(fps: 30);
        _session.Manifest.Entries.Add(new MediaManifestEntry
        {
            Id = "VID", Name = "source.mp4", Type = ClipType.video, HasAudio = false,
            Source = MediaSource.Project("media/source.mp4"), Duration = 10,
        });
        _session.ActiveTimeline.Tracks[0].Clips.Add(new Clip
        {
            Id = "TRIMMED", MediaRef = "VID", MediaType = ClipType.video, StartFrame = 0, DurationFrames = 60, TrimStartFrame = 90,
        });
        _session.ActiveTimeline.Tracks[0].Clips.Add(new Clip
        {
            Id = "LATER", MediaRef = "VID", MediaType = ClipType.video, StartFrame = 200, DurationFrames = 100,
        });
        _session.Save(_folder);
        ProjectHub.ActiveSession = _session;
        UserPreferences.SetPathForTests(Path.Combine(_folder, "prefs.json"));
        ToolExecutor.ResetGenerationService();
        ToolExecutor.ResetMediaCatalog();
        ToolExecutor.ResetMediaQuotes();
        ToolExecutor.MediaClientOverride = new HostedMediaClient("https://fixture.invalid", () => "test-token", new HttpClient(_gateway));
        ToolExecutor.SourceRangeExportOverride = (_, range, output, _) =>
        {
            // The uploader refuses anything under twelve bytes.
            File.WriteAllText(output, $"CUT-OF-SOURCE {range.StartSeconds:0.###}+{range.DurationSeconds:0.###}");
            return Task.CompletedTask;
        };
        ToolExecutor.TimelineSpanRenderOverride = (_, range, output, _) =>
        {
            File.WriteAllText(output, $"TIMELINE-SPAN {range.StartFrame}-{range.EndFrame}");
            return Task.CompletedTask;
        };
    }

    public void Dispose()
    {
        ToolExecutor.SourceRangeExportOverride = null;
        ToolExecutor.TimelineSpanRenderOverride = null;
        ToolExecutor.MediaClientOverride = null;
        ToolExecutor.GenerationServiceOverride = null;
        ToolExecutor.ResetGenerationService();
        ToolExecutor.ResetMediaCatalog();
        ToolExecutor.ResetMediaQuotes();
        ProjectHub.ActiveSession = null;
        UserPreferences.SetPathForTests(null);
        HostedRuntime.Session = null;
        try { Directory.Delete(_folder, true); } catch { /* best effort */ }
    }

    private static string Text(ToolCallResult result) => result.Content[0].Text!;

    private static JsonArray SourceVideo() =>
        new(new JsonObject { ["role"] = "source_video", ["mediaRef"] = "VID" });

    private JsonNode Quote(JsonObject args)
    {
        var result = ToolExecutor.Execute("quote_media", args);
        Assert.False(result.IsError, Text(result));
        return JsonNode.Parse(Text(result))!;
    }

    [Fact]
    public void A_quote_with_a_trimmed_clip_uploads_and_reports_only_its_range()
    {
        var quote = Quote(new JsonObject
        {
            ["model"] = "edit-1", ["operation"] = "video_edit", ["prompt"] = "make it night",
            ["inputs"] = SourceVideo(), ["sourceClipId"] = "TRIMMED",
        });

        var upload = Assert.Single(_gateway.Uploads);
        Assert.Equal("video/mp4", upload.ContentType);
        Assert.Contains("CUT-OF-SOURCE 3+2", upload.Body);
        Assert.DoesNotContain("WHOLE-SOURCE-BYTES", upload.Body);
        Assert.Equal("TRIMMED", quote["sourceRange"]!["clipId"]!.GetValue<string>());
        Assert.Equal(3.0, quote["sourceRange"]!["startSeconds"]!.GetValue<double>(), 6);
        Assert.Equal(2.0, quote["sourceRange"]!["durationSeconds"]!.GetValue<double>(), 6);
        Assert.Empty(Directory.GetFiles(Path.GetTempPath(), "temno-trimmed-*.mp4")
            .Where(f => File.ReadAllText(f).StartsWith("CUT-OF-SOURCE 3+2", StringComparison.Ordinal)));
    }

    [Fact]
    public void A_quote_without_a_clip_uploads_the_whole_source()
    {
        var quote = Quote(new JsonObject
        {
            ["model"] = "edit-1", ["operation"] = "video_edit", ["prompt"] = "make it night", ["inputs"] = SourceVideo(),
        });
        Assert.Contains("WHOLE-SOURCE-BYTES", Assert.Single(_gateway.Uploads).Body);
        Assert.Null(quote["sourceRange"]);
    }

    [Fact]
    public void The_submit_is_refused_once_the_clip_no_longer_shows_the_quoted_range()
    {
        var quote = Quote(new JsonObject
        {
            ["model"] = "up-v", ["operation"] = "upscale_video", ["inputs"] = SourceVideo(), ["sourceClipId"] = "TRIMMED",
        });
        var quoteId = quote["quoteId"]!.GetValue<string>();

        var other = ToolExecutor.Execute("upscale_media", new JsonObject { ["quoteId"] = quoteId, ["sourceClipId"] = "LATER" });
        Assert.True(other.IsError);
        Assert.Contains("sourceClipId differs from the accepted quote", Text(other));

        _session.ActiveTimeline.Tracks[0].Clips.Single(c => c.Id == "TRIMMED").TrimStartFrame = 120;
        var stale = ToolExecutor.Execute("upscale_media", new JsonObject { ["quoteId"] = quoteId, ["sourceClipId"] = "TRIMMED" });
        Assert.True(stale.IsError);
        Assert.Contains("Clip TRIMMED changed since the quote", Text(stale));
        Assert.DoesNotContain(_session.Manifest.Entries, e => e.GenerationStatus is not null);
        Assert.DoesNotContain(quoteId, _gateway.SubmittedQuotes);
    }

    // A clip that showed its whole source when quoted sent the whole file. Trimmed since, it names a range the
    // quote never priced, so the quote is spent no more than a trimmed clip's would be.
    [Fact]
    public void The_submit_is_refused_once_a_clip_quoted_whole_is_trimmed()
    {
        _session.ActiveTimeline.Tracks[0].Clips.Add(new Clip
        {
            Id = "WHOLE", MediaRef = "VID", MediaType = ClipType.video, StartFrame = 400, DurationFrames = 300,
        });
        var quote = Quote(new JsonObject
        {
            ["model"] = "up-v", ["operation"] = "upscale_video", ["inputs"] = SourceVideo(), ["sourceClipId"] = "WHOLE",
        });
        var quoteId = quote["quoteId"]!.GetValue<string>();

        _session.ActiveTimeline.Tracks[0].Clips.Single(c => c.Id == "WHOLE").DurationFrames = 60;
        var stale = ToolExecutor.Execute("upscale_media", new JsonObject { ["quoteId"] = quoteId, ["sourceClipId"] = "WHOLE" });

        Assert.True(stale.IsError);
        Assert.Contains("Clip WHOLE changed since the quote: it no longer shows the whole source", Text(stale));
        Assert.DoesNotContain(_session.Manifest.Entries, e => e.GenerationStatus is not null);
        Assert.DoesNotContain(quoteId, _gateway.SubmittedQuotes);
    }

    // A nested sequence in the span shows another timeline. A change inside that timeline changes the picture.
    [Fact]
    public void The_submit_is_refused_once_a_nested_timeline_in_the_span_changes()
    {
        var child = new Timeline { Id = "CHILD", Name = "Child" };
        child.Tracks.Add(new Track { Type = ClipType.video });
        child.Tracks[0].Clips.Add(new Clip { Id = "INNER", MediaRef = "VID", MediaType = ClipType.video, StartFrame = 0, DurationFrames = 60 });
        _session.ProjectFile.Timelines.Add(child);
        _session.ActiveTimeline.Tracks[1].Clips.Add(new Clip
        {
            Id = "CARRIER", MediaRef = "CHILD", MediaType = ClipType.sequence, SourceClipType = ClipType.sequence,
            StartFrame = 0, DurationFrames = 60,
        });
        var quote = Quote(new JsonObject
        {
            ["model"] = "score-1", ["operation"] = "video_to_music", ["videoSourceStartFrame"] = 0, ["videoSourceEndFrame"] = 90,
        });
        var quoteId = quote["quoteId"]!.GetValue<string>();

        child.Tracks[0].Clips[0].Opacity = 0.5;
        var stale = ToolExecutor.Execute("generate_audio", new JsonObject { ["quoteId"] = quoteId });

        Assert.True(stale.IsError);
        Assert.Contains("The timeline changed between frames 0 and 90 since the quote", Text(stale));
        Assert.DoesNotContain(quoteId, _gateway.SubmittedQuotes);
    }

    [Fact]
    public void The_submit_goes_ahead_while_the_clip_is_as_quoted_and_carries_the_ranges_length()
    {
        var quote = Quote(new JsonObject
        {
            ["model"] = "up-v", ["operation"] = "upscale_video", ["inputs"] = SourceVideo(), ["sourceClipId"] = "TRIMMED",
        });

        var result = ToolExecutor.Execute("upscale_media", new JsonObject
        {
            ["quoteId"] = quote["quoteId"]!.GetValue<string>(), ["mediaRef"] = "VID", ["sourceClipId"] = "TRIMMED",
        });

        Assert.False(result.IsError, Text(result));
        var placeholder = _session.Manifest.Entries.Single(e => e.GenerationInput is not null);
        Assert.Equal(2.0, placeholder.Duration, 6);
        Assert.Equal(["VID"], placeholder.GenerationInput!.SourceAssetIds);
    }

    [Fact]
    public void A_quote_for_a_timeline_span_renders_and_sends_it_as_the_source_video()
    {
        var quote = Quote(new JsonObject
        {
            ["model"] = "score-1", ["operation"] = "video_to_music", ["videoSourceStartFrame"] = 0, ["videoSourceEndFrame"] = 90,
        });

        var upload = Assert.Single(_gateway.Uploads);
        Assert.Equal("video/mp4", upload.ContentType);
        // The timeline holds picture up to frame 300; the span is what was asked for.
        Assert.Contains("TIMELINE-SPAN 0-90", upload.Body);
        Assert.Equal("source_video", Assert.Single(_gateway.QuotedInputs!.AsArray())!["role"]!.GetValue<string>());
        Assert.Equal(0, quote["placeAtFrame"]!.GetValue<int>());
        Assert.Equal(90, quote["timelineSpan"]!["endFrame"]!.GetValue<int>());
        var quoteId = quote["quoteId"]!.GetValue<string>();

        // Unchanged, the submit goes ahead with the span echoed or not, and names no asset as its source.
        var submitted = ToolExecutor.Execute("generate_audio", new JsonObject
        {
            ["quoteId"] = quoteId, ["videoSourceStartFrame"] = 0, ["videoSourceEndFrame"] = 90,
        });
        Assert.False(submitted.IsError, Text(submitted));
        Assert.Contains("place it with add_clips at startFrame 0", Text(submitted));
        Assert.Empty(_session.Manifest.Entries.Single(e => e.GenerationInput is not null).GenerationInput!.SourceAssetIds!);
    }

    [Fact]
    public void The_submit_is_refused_once_the_span_shows_a_different_picture()
    {
        var quote = Quote(new JsonObject
        {
            ["model"] = "score-1", ["operation"] = "video_to_music", ["videoSourceStartFrame"] = 0, ["videoSourceEndFrame"] = 90,
        });
        var quoteId = quote["quoteId"]!.GetValue<string>();

        var other = ToolExecutor.Execute("generate_audio", new JsonObject
        {
            ["quoteId"] = quoteId, ["videoSourceStartFrame"] = 30, ["videoSourceEndFrame"] = 90,
        });
        Assert.True(other.IsError);
        Assert.Contains("differ from the accepted quote", Text(other));

        // An edit outside the span changes nothing the quote priced.
        _session.ActiveTimeline.Tracks[0].Clips.Single(c => c.Id == "LATER").Opacity = 0.5;
        // An edit inside it does.
        _session.ActiveTimeline.Tracks[0].Clips.Single(c => c.Id == "TRIMMED").Opacity = 0.5;
        var stale = ToolExecutor.Execute("generate_audio", new JsonObject { ["quoteId"] = quoteId });
        Assert.True(stale.IsError);
        Assert.Contains("The timeline changed between frames 0 and 90 since the quote", Text(stale));
        Assert.DoesNotContain(quoteId, _gateway.SubmittedQuotes);
    }

    [Fact]
    public void An_edit_outside_the_span_leaves_the_quote_good()
    {
        var quote = Quote(new JsonObject
        {
            ["model"] = "score-1", ["operation"] = "video_to_music", ["videoSourceStartFrame"] = 0, ["videoSourceEndFrame"] = 90,
        });
        _session.ActiveTimeline.Tracks[0].Clips.Single(c => c.Id == "LATER").Opacity = 0.5;

        var result = ToolExecutor.Execute("generate_audio", new JsonObject { ["quoteId"] = quote["quoteId"]!.GetValue<string>() });
        Assert.False(result.IsError, Text(result));
    }

    [Theory]
    [InlineData("""{"model":"tts-1","operation":"text_to_speech","prompt":"hello","videoSourceStartFrame":0,"videoSourceEndFrame":90}""", "does not take a source video, so it cannot score a timeline span")]
    [InlineData("""{"model":"score-1","operation":"video_to_music","inputs":[{"role":"source_video","mediaRef":"VID"}],"videoSourceStartFrame":0,"videoSourceEndFrame":90}""", "not both")]
    [InlineData("""{"model":"score-1","operation":"video_to_music","videoSourceStartFrame":90,"videoSourceEndFrame":90}""", "videoSourceEndFrame must be greater than videoSourceStartFrame")]
    [InlineData("""{"model":"tts-1","operation":"text_to_speech","prompt":"hello","sourceClipId":"TRIMMED"}""", "sourceClipId needs a video input")]
    [InlineData("""{"model":"edit-1","operation":"video_edit","prompt":"x","inputs":[{"role":"source_video","mediaRef":"VID"}],"sourceClipId":"NOPE"}""", "sourceClipId not found: NOPE")]
    public void A_quote_refuses_a_range_it_cannot_bind_before_any_upload(string json, string message)
    {
        var result = ToolExecutor.Execute("quote_media", JsonNode.Parse(json)!.AsObject());
        Assert.True(result.IsError);
        Assert.Contains(message, Text(result));
        Assert.Empty(_gateway.Uploads);
    }
}
