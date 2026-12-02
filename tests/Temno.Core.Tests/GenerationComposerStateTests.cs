using System.Text.Json.Nodes;
using Temno.Core.Models;
using Temno.Core.Account;
using Temno.Core.Session;
using Temno.Generation;
using Temno.Mcp;
using Xunit;

namespace Temno.Core.Tests;

[Collection("EnvRegistry")]
public sealed class GenerationComposerStateTests
{
    private static readonly DateTimeOffset Now = new(2026, 9, 18, 0, 0, 0, TimeSpan.Zero);

    [Fact]
    public void Changed_draft_rejects_late_quote_response()
    {
        var draft = new GenerationDraftQuote();
        draft.SetContext(new object(), "owner");
        var revision = draft.Revision;
        draft.Invalidate();
        Assert.False(draft.Accept(revision, "old-quote", 4, Now.AddMinutes(2), Now));
        Assert.Null(draft.QuoteId);
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public void Project_or_account_switch_invalidates_accepted_price(bool projectChanges, bool ownerChanges)
    {
        var project = new object();
        var draft = new GenerationDraftQuote();
        draft.SetContext(project, "first");
        Assert.True(draft.Accept(draft.Revision, "quote", 4, Now.AddMinutes(2), Now));
        draft.SetContext(projectChanges ? new object() : project, ownerChanges ? "second" : "first");
        Assert.False(draft.IsValid(Now));
        Assert.Null(draft.QuoteId);
    }

    [Fact]
    public void Balance_and_token_refresh_for_same_account_preserves_the_quote()
    {
        var project = new object();
        var draft = new GenerationDraftQuote();
        draft.SetContext(project, "owner");
        Assert.True(draft.Accept(draft.Revision, "quote", 9, Now.AddMinutes(2), Now));
        draft.SetContext(project, "owner");
        Assert.True(draft.IsValid(Now.AddSeconds(90)));
        Assert.Equal(9, draft.Credits);
        Assert.False(draft.IsValid(Now.AddMinutes(2)));
    }

    [Fact]
    public void Replacement_lookup_clears_old_expiry_before_capturing_its_revision()
    {
        var draft = new GenerationDraftQuote();
        Assert.True(draft.Accept(draft.Revision, "old", 4, Now.AddSeconds(1), Now));
        var replacementRevision = draft.BeginQuote();
        // The UI expiry tick invalidates only a currently displayed quote.
        if (draft.QuoteId is not null && !draft.IsValid(Now.AddSeconds(2))) draft.Invalidate();
        Assert.True(draft.Accept(replacementRevision, "new", 8, Now.AddMinutes(2), Now.AddSeconds(2)));
        Assert.Equal("new", draft.QuoteId);
    }

    [Theory]
    [InlineData("", 4, 120)]
    [InlineData("quote", -1, 120)]
    [InlineData("quote", 4, 0)]
    public void Invalid_provider_quote_never_enables_submit(string id, int credits, int seconds)
    {
        var draft = new GenerationDraftQuote();
        Assert.False(draft.Accept(draft.Revision, id, credits, Now.AddSeconds(seconds), Now));
        Assert.False(draft.IsValid(Now));
    }

    [Theory]
    [InlineData("quote_image")]
    [InlineData("generate_image")]
    [InlineData("edit_image")]
    [InlineData("generate_video")]
    [InlineData("generate_audio")]
    [InlineData("upscale_media")]
    public void Bound_generation_rejects_a_project_switch_before_any_work(string tool)
    {
        var previous = ProjectHub.ActiveSession;
        var first = new ProjectSession(new ProjectFile());
        var second = new ProjectSession(new ProjectFile());
        try
        {
            ProjectHub.ActiveSession = second;
            var result = ToolExecutor.ExecuteGenerationForProject(first, tool, new JsonObject { ["prompt"] = "draft from first project" });
            Assert.True(result.IsError);
            Assert.Contains("active project changed", result.Content[0].Text);
            Assert.Empty(first.Manifest.Entries);
            Assert.Empty(second.Manifest.Entries);
        }
        finally { ProjectHub.ActiveSession = previous; }
    }

    // WP-329: hosted generation is quote-only, so the panel has no fixed hosted offer: no forced
    // MiniMax parameters, no fixed price table, and a hosted catalog that fails to load is the
    // panel's error state rather than a fall back to list_models. Read from source, like
    // SessionMutationSignalTests, because Temno.App is not referenced here.
    [Fact]
    public void Composer_has_no_hosted_fixed_offer_fallback()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !Directory.Exists(Path.Combine(dir.FullName, "src", "Temno.App")))
            dir = dir.Parent;
        Assert.NotNull(dir);
        var files = Directory.GetFiles(Path.Combine(dir!.FullName, "src", "Temno.App", "Controls"), "GenerationComposer*.cs");
        Assert.NotEmpty(files);
        var source = string.Concat(files.Select(File.ReadAllText));
        foreach (var gone in new[] { "768p", "16:9\"; args", "LegacyCredits", "CreditsPerSecond", "CreditsPerImage",
                     "LoadMediaCatalogAsync", "catch (GenerationException) { return null; }" })
            Assert.DoesNotContain(gone, source, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("ToolExecutor.IsHostedMediaConfigured() ? ToolExecutor.GetMediaCatalogAsync() : null", source, StringComparison.Ordinal);
    }

    [Fact]
    public void Bound_generation_cannot_call_an_unrelated_mutation()
    {
        var result = ToolExecutor.ExecuteGenerationForProject(new ProjectSession(new ProjectFile()), "close_project", new JsonObject());
        Assert.True(result.IsError);
        Assert.Contains("Only generation tools", result.Content[0].Text);
    }

    [Theory]
    [InlineData("quote_image")]
    [InlineData("generate_image")]
    public void Bound_generation_rejects_a_changed_owner_before_transport(string tool)
    {
        var previousProject = ProjectHub.ActiveSession;
        var previousAccount = HostedRuntime.Session;
        var project = new ProjectSession(new ProjectFile());
        try
        {
            ProjectHub.ActiveSession = project;
            HostedRuntime.Session = null;
            var result = ToolExecutor.ExecuteGenerationForProject(project, tool, new JsonObject(), "previous-owner");
            Assert.True(result.IsError);
            Assert.Contains("account changed", result.Content[0].Text);
            Assert.Empty(project.Manifest.Entries);
        }
        finally { ProjectHub.ActiveSession = previousProject; HostedRuntime.Session = previousAccount; }
    }

    [Theory]
    [InlineData(GenerationKind.Upscale, "upscale_image", false, "upscale_media", false)]
    [InlineData(GenerationKind.Upscale, "upscale_video", true, "upscale_media", false)]
    [InlineData(GenerationKind.Video, "text_to_video", true, "generate_video", true)]
    [InlineData(GenerationKind.Video, "lip_sync", false, "generate_video", false)]
    [InlineData(GenerationKind.Audio, "text_to_speech", true, "generate_audio", true)]
    [InlineData(GenerationKind.Audio, "audio_isolation", false, "generate_audio", false)]
    public void Hosted_media_submission_only_emits_schema_valid_arguments(
        GenerationKind kind, string operation, bool acceptsPrompt, string expectedTool, bool expectsPrompt)
    {
        var (tool, args) = GenerationComposerSubmission.BuildHostedMediaSubmit(
            kind, "q-1", 24, "model-1", operation, "upscale prompt", acceptsPrompt);

        Assert.Equal(expectedTool, tool);
        Assert.Equal(expectsPrompt, args.ContainsKey("prompt"));

        var schemaProps = McpToolRegistry.Tools
            .Single(t => t.Name == tool)
            .InputSchema["properties"]!
            .AsObject();
        foreach (var kv in args)
            Assert.True(schemaProps.ContainsKey(kv.Key), $"{tool} schema does not declare argument '{kv.Key}'");
    }

    [Fact]
    public void Legacy_upscale_submission_omits_prompt_and_matches_schema()
    {
        var (tool, args) = GenerationComposerSubmission.BuildLegacySubmit(
            GenerationKind.Upscale,
            "topaz-upscale",
            "upscale the image to higher quality.",
            new JsonObject { ["duration"] = "5", ["aspect_ratio"] = "16:9" },
            ["ASSET-1"],
            ClipType.image);

        Assert.Equal("upscale_media", tool);
        Assert.False(args.ContainsKey("prompt"));
        Assert.False(args.ContainsKey("duration"));
        Assert.False(args.ContainsKey("aspectRatio"));
        Assert.Equal("ASSET-1", args["mediaRef"]?.GetValue<string>());
        Assert.Equal("topaz-upscale", args["model"]?.GetValue<string>());

        var schemaProps = McpToolRegistry.Tools
            .Single(t => t.Name == tool)
            .InputSchema["properties"]!
            .AsObject();
        foreach (var kv in args)
            Assert.True(schemaProps.ContainsKey(kv.Key), $"{tool} schema does not declare argument '{kv.Key}'");
    }

    [Fact]
    public void Hosted_media_submission_rejects_image_kind()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            GenerationComposerSubmission.BuildHostedMediaSubmit(
                GenerationKind.Image, "q-1", 10, "flux-schnell", "generate_image", "a cat", acceptsPrompt: true));
    }

    [Fact]
    public void In_flight_quote_clears_when_draft_changes_and_stale_completion_does_not_clobber_newer_quote()
    {
        var draft = new GenerationDraftQuote();
        draft.SetContext(new object(), "owner");
        var first = draft.BeginQuote();
        Assert.True(draft.IsQuoting);
        Assert.Equal(first, draft.InFlightRevision);

        // Resuming typing invalidates the draft immediately without waiting for the old quote.
        draft.Invalidate();
        Assert.False(draft.IsQuoting);
        Assert.Null(draft.InFlightRevision);

        // A new quote starts after the user pauses again.
        var second = draft.BeginQuote();
        Assert.True(draft.IsQuoting);
        Assert.Equal(second, draft.InFlightRevision);

        // Stale quote unwinding or returning late must not disturb the active quote.
        draft.EndQuote(first);
        Assert.True(draft.IsQuoting);
        Assert.False(draft.Accept(first, "stale-quote", 16, Now.AddMinutes(2), Now));
        Assert.True(draft.IsQuoting);
        Assert.Null(draft.QuoteId);

        // Active quote lands cleanly.
        Assert.True(draft.Accept(second, "fresh-quote", 16, Now.AddMinutes(2), Now));
        Assert.False(draft.IsQuoting);
        Assert.Equal("fresh-quote", draft.QuoteId);
        Assert.Equal(16, draft.Credits);
    }

    [Fact]
    public void Failed_in_flight_quote_clears_quoting_state_via_end_quote()
    {
        var draft = new GenerationDraftQuote();
        var revision = draft.BeginQuote();
        Assert.True(draft.IsQuoting);
        draft.EndQuote(revision);
        Assert.False(draft.IsQuoting);
        Assert.Null(draft.QuoteId);
    }

    [Fact]
    public void Composer_quote_requests_never_lock_controls_with_set_busy()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !Directory.Exists(Path.Combine(dir.FullName, "src", "Temno.App")))
            dir = dir.Parent;
        Assert.NotNull(dir);
        var controls = Path.Combine(dir!.FullName, "src", "Temno.App", "Controls");
        var images = File.ReadAllText(Path.Combine(controls, "GenerationComposer.Images.cs"));
        var media = File.ReadAllText(Path.Combine(controls, "GenerationComposer.Media.cs"));

        static string MethodSlice(string source, string startMarker, string? endMarker)
        {
            var start = source.IndexOf(startMarker, StringComparison.Ordinal);
            Assert.True(start >= 0, $"Missing method marker '{startMarker}'");
            var end = endMarker is null ? source.Length : source.IndexOf(endMarker, start, StringComparison.Ordinal);
            Assert.True(end > start, $"Missing end marker '{endMarker}'");
            return source[start..end];
        }

        Assert.DoesNotContain("SetBusy(", MethodSlice(images, "private async Task RunImageQuoteAsync()", "private async Task SubmitAsync()"), StringComparison.Ordinal);
        Assert.DoesNotContain("SetBusy(", MethodSlice(media, "private async Task RunMediaQuoteAsync()", null), StringComparison.Ordinal);
    }

    [Fact]
    public void GenerationModelGrouping_separates_video_and_audio_models_by_reference_requirement()
    {
        var catalog = new HostedMediaCatalog
        {
            Configured = true,
            AcceptJobs = true,
            QualificationOwner = true,
            Models =
            [
                new HostedMediaProfile
                {
                    Id = "seedance-2.5", DisplayName = "Seedance 2.5", Category = "video",
                    Operations =
                    [
                        new HostedMediaOperationProfile { Operation = HostedMediaOperations.TextToVideo, Available = true, Inputs = [] },
                        new HostedMediaOperationProfile { Operation = HostedMediaOperations.ImageToVideo, Available = true,
                            Inputs = [new HostedMediaInputSlot { Role = HostedMediaRoles.FirstFrame, Kinds = ["image"], Min = 0, Max = 1 }] },
                        new HostedMediaOperationProfile { Operation = HostedMediaOperations.ReferenceToVideo, Available = true,
                            Inputs = [new HostedMediaInputSlot { Role = HostedMediaRoles.ReferenceImage, Kinds = ["image"], Min = 0, Max = 4 }] },
                    ],
                },
                new HostedMediaProfile
                {
                    Id = "kling-o3", DisplayName = "Kling O3", Category = "video",
                    Operations =
                    [
                        new HostedMediaOperationProfile { Operation = HostedMediaOperations.ImageToVideo, Available = true,
                            Inputs = [new HostedMediaInputSlot { Role = HostedMediaRoles.FirstFrame, Kinds = ["image"], Min = 1, Max = 1 }] },
                    ],
                },
                new HostedMediaProfile
                {
                    Id = "veed-lipsync", DisplayName = "VEED Lip Sync v2", Category = "video",
                    Operations =
                    [
                        new HostedMediaOperationProfile { Operation = HostedMediaOperations.LipSync, Available = true,
                            Inputs =
                            [
                                new HostedMediaInputSlot { Role = HostedMediaRoles.SourceVideo, Kinds = ["video"], Min = 1, Max = 1 },
                                new HostedMediaInputSlot { Role = HostedMediaRoles.SourceAudio, Kinds = ["audio"], Min = 1, Max = 1 },
                            ] },
                    ],
                },
                new HostedMediaProfile
                {
                    Id = "elevenlabs-dubbing", DisplayName = "ElevenLabs Dubbing", Category = "audio",
                    Operations =
                    [
                        new HostedMediaOperationProfile { Operation = HostedMediaOperations.Dubbing, Available = true,
                            Inputs =
                            [
                                new HostedMediaInputSlot { Role = HostedMediaRoles.SourceAudio, Kinds = ["audio"], Min = 0, Max = 1 },
                                new HostedMediaInputSlot { Role = HostedMediaRoles.SourceVideo, Kinds = ["video"], Min = 0, Max = 1 },
                            ] },
                    ],
                },
                new HostedMediaProfile
                {
                    Id = "lyria-3-pro", DisplayName = "Lyria 3 Pro", Category = "audio",
                    Operations =
                    [
                        new HostedMediaOperationProfile { Operation = HostedMediaOperations.TextToMusic, Available = true,
                            Inputs = [new HostedMediaInputSlot { Role = HostedMediaRoles.ReferenceImage, Kinds = ["image"], Min = 0, Max = 1 }] },
                    ],
                },
                new HostedMediaProfile
                {
                    Id = "elevenlabs-isolation", DisplayName = "ElevenLabs Voice Isolator", Category = "audio",
                    Operations =
                    [
                        new HostedMediaOperationProfile { Operation = HostedMediaOperations.AudioIsolation, Available = true,
                            Inputs =
                            [
                                new HostedMediaInputSlot { Role = HostedMediaRoles.SourceAudio, Kinds = ["audio"], Min = 0, Max = 1 },
                                new HostedMediaInputSlot { Role = HostedMediaRoles.SourceVideo, Kinds = ["video"], Min = 0, Max = 1 },
                            ] },
                    ],
                },
                new HostedMediaProfile
                {
                    Id = "topaz-upscale", DisplayName = "Topaz Upscale", Category = "upscale",
                    Operations =
                    [
                        new HostedMediaOperationProfile { Operation = HostedMediaOperations.UpscaleVideo, Available = true,
                            Inputs = [new HostedMediaInputSlot { Role = HostedMediaRoles.SourceVideo, Kinds = ["video"], Min = 1, Max = 1 }] },
                    ],
                },
            ],
        };

        var videoChoices = catalog.Models.Where(m => m.Category == "video")
            .Select(m => new GenerationModelChoice(m.Id, m.DisplayName, GenerationModelGrouping.RequiresReferences(catalog, m)))
            .ToList();
        var videoSections = GenerationModelGrouping.Partition(videoChoices);
        Assert.Equal(2, videoSections.Count);
        Assert.Equal(GenerationModelGrouping.NoReferencesTitle, videoSections[0].Title);
        Assert.Equal(["seedance-2.5"], videoSections[0].Models.Select(m => m.Id));
        Assert.Equal(GenerationModelGrouping.RequiresReferencesTitle, videoSections[1].Title);
        Assert.Equal(["kling-o3", "veed-lipsync"], videoSections[1].Models.Select(m => m.Id));

        // Search preserves the section label so the user still sees reference requirements.
        var klingSearch = GenerationModelGrouping.Partition(videoChoices, "kling");
        Assert.Single(klingSearch);
        Assert.Equal(GenerationModelGrouping.RequiresReferencesTitle, klingSearch[0].Title);
        Assert.Equal(["kling-o3"], klingSearch[0].Models.Select(m => m.Id));

        // Audio separates optional-reference/text models from dubbing & voice isolation.
        var audioChoices = catalog.Models.Where(m => m.Category == "audio")
            .Select(m => new GenerationModelChoice(m.Id, m.DisplayName, GenerationModelGrouping.RequiresReferences(catalog, m)))
            .ToList();
        var audioSections = GenerationModelGrouping.Partition(audioChoices);
        Assert.Equal(2, audioSections.Count);
        Assert.Equal(["lyria-3-pro"], audioSections[0].Models.Select(m => m.Id));
        Assert.Equal(["elevenlabs-dubbing", "elevenlabs-isolation"], audioSections[1].Models.Select(m => m.Id));
        Assert.Equal("lyria-3-pro", GenerationModelGrouping.PreferredDefaultModelId(catalog, GenerationKind.Audio));

        // Single-group categories (all require references, e.g. Upscale) stay untitled.
        var upscaleChoices = catalog.Models.Where(m => m.Category == "upscale")
            .Select(m => new GenerationModelChoice(m.Id, m.DisplayName, GenerationModelGrouping.RequiresReferences(catalog, m)))
            .ToList();
        var upscaleSections = GenerationModelGrouping.Partition(upscaleChoices);
        Assert.Single(upscaleSections);
        Assert.Null(upscaleSections[0].Title);
    }

    [Fact]
    public void GenerationModelGrouping_preferred_operation_switches_to_text_to_video_when_no_references_attached()
    {
        var veo = new HostedMediaProfile
        {
            Id = "veo-3.1", DisplayName = "Veo 3.1", Category = "video",
            Operations =
            [
                new HostedMediaOperationProfile { Operation = HostedMediaOperations.TextToVideo, Available = true, Inputs = [] },
                new HostedMediaOperationProfile { Operation = HostedMediaOperations.ImageToVideo, Available = true,
                    Inputs = [new HostedMediaInputSlot { Role = HostedMediaRoles.FirstFrame, Kinds = ["image"], Min = 1, Max = 1 }] },
            ],
        };
        var catalog = new HostedMediaCatalog { Configured = true, AcceptJobs = true, QualificationOwner = true, Models = [veo] };

        // Coming from Kling O3 (image_to_video) with no sources attached lands on text_to_video.
        Assert.Equal(HostedMediaOperations.TextToVideo,
            GenerationModelGrouping.PreferredOperation(catalog, veo, HostedMediaOperations.ImageToVideo, hasAttachedReferences: false)?.Operation);

        // Coming from Kling O3 with a source attached keeps image_to_video.
        Assert.Equal(HostedMediaOperations.ImageToVideo,
            GenerationModelGrouping.PreferredOperation(catalog, veo, HostedMediaOperations.ImageToVideo, hasAttachedReferences: true)?.Operation);

        // Explicitly choosing Animate frames via the operation menu is honored even with no sources attached.
        Assert.Equal(HostedMediaOperations.ImageToVideo,
            GenerationModelGrouping.PreferredOperation(catalog, veo, HostedMediaOperations.ImageToVideo, hasAttachedReferences: false, preserveOperation: true)?.Operation);
    }

    [Theory]
    [InlineData("quote_image")]
    [InlineData("quote_media")]
    public void Bound_generation_quote_honors_cancellation_before_work(string tool)
    {
        var previousProject = ProjectHub.ActiveSession;
        var previousAccount = HostedRuntime.Session;
        var project = new ProjectSession(new ProjectFile());
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        try
        {
            ProjectHub.ActiveSession = project;
            HostedRuntime.Session = null;
            Assert.Throws<OperationCanceledException>(() =>
                ToolExecutor.ExecuteGenerationForProject(project, tool, new JsonObject(), null, cts.Token));
        }
        finally { ProjectHub.ActiveSession = previousProject; HostedRuntime.Session = previousAccount; }
    }

    [Fact]
    public void Credit_estimate_shows_spinner_during_debounce_and_in_flight_quote_without_flashing_placeholder()
    {
        var pending = GenerationCreditEstimate.Resolve(
            loading: false, busy: false, hasModel: true, hasHostedQuote: true,
            quoting: false, pendingQuote: true, quotedCredits: null, canCheckPrice: true, canCover: true);
        Assert.Equal(GenerationCreditEstimatePhase.Estimating, pending.Phase);
        Assert.True(pending.ShowSpinner);
        Assert.Equal("credits", pending.Label);
        Assert.False(pending.IsError);
        Assert.True(pending.IsInteractive);
        Assert.Contains("Click to check now", pending.ToolTip);

        var quoting = GenerationCreditEstimate.Resolve(
            loading: false, busy: false, hasModel: true, hasHostedQuote: true,
            quoting: true, pendingQuote: false, quotedCredits: null, canCheckPrice: true, canCover: true);
        Assert.Equal(GenerationCreditEstimatePhase.Estimating, quoting.Phase);
        Assert.True(quoting.ShowSpinner);
        Assert.Equal("credits", quoting.Label);
        Assert.False(quoting.IsError);
        Assert.False(quoting.IsInteractive);
        Assert.DoesNotContain("Checking", quoting.Label);
    }

    [Fact]
    public void Credit_estimate_resolves_quoted_insufficient_idle_submitting_and_provider_states()
    {
        var quoted = GenerationCreditEstimate.Resolve(
            loading: false, busy: false, hasModel: true, hasHostedQuote: true,
            quoting: false, pendingQuote: false, quotedCredits: 11, canCheckPrice: true, canCover: true);
        Assert.Equal(GenerationCreditEstimatePhase.Quoted, quoted.Phase);
        Assert.False(quoted.ShowSpinner);
        Assert.Equal("11 credits", quoted.Label);
        Assert.False(quoted.IsError);
        Assert.True(quoted.IsInteractive);

        var singular = GenerationCreditEstimate.Resolve(
            loading: false, busy: false, hasModel: true, hasHostedQuote: true,
            quoting: false, pendingQuote: false, quotedCredits: 1, canCheckPrice: true, canCover: true);
        Assert.Equal("1 credit", singular.Label);

        var insufficient = GenerationCreditEstimate.Resolve(
            loading: false, busy: false, hasModel: true, hasHostedQuote: true,
            quoting: false, pendingQuote: false, quotedCredits: 16, canCheckPrice: true, canCover: false, availableCredits: 4);
        Assert.Equal(GenerationCreditEstimatePhase.Quoted, insufficient.Phase);
        Assert.False(insufficient.ShowSpinner);
        Assert.True(insufficient.IsError);
        Assert.Contains("Needs 16 credits; 4 available", insufficient.ToolTip);

        var submitting = GenerationCreditEstimate.Resolve(
            loading: false, busy: true, hasModel: true, hasHostedQuote: true,
            quoting: false, pendingQuote: false, quotedCredits: 11, canCheckPrice: true, canCover: true);
        Assert.Equal(GenerationCreditEstimatePhase.Submitting, submitting.Phase);
        Assert.True(submitting.ShowSpinner);
        Assert.Equal("11 credits", submitting.Label);
        Assert.False(submitting.IsInteractive);

        var idle = GenerationCreditEstimate.Resolve(
            loading: false, busy: false, hasModel: true, hasHostedQuote: true,
            quoting: false, pendingQuote: false, quotedCredits: null, canCheckPrice: false, canCover: true);
        Assert.Equal(GenerationCreditEstimatePhase.Idle, idle.Phase);
        Assert.False(idle.ShowSpinner);
        Assert.Equal("— credits", idle.Label);
        Assert.True(idle.IsSubtle);
        Assert.False(idle.IsInteractive);

        var provider = GenerationCreditEstimate.Resolve(
            loading: false, busy: false, hasModel: true, hasHostedQuote: false,
            quoting: false, pendingQuote: false, quotedCredits: null, canCheckPrice: true, canCover: true);
        Assert.Equal(GenerationCreditEstimatePhase.ProviderBilling, provider.Phase);
        Assert.False(provider.ShowSpinner);
        Assert.Equal("Provider billing", provider.Label);
        Assert.False(provider.IsInteractive);

        var loading = GenerationCreditEstimate.Resolve(
            loading: true, busy: true, hasModel: false, hasHostedQuote: false,
            quoting: false, pendingQuote: false, quotedCredits: null, canCheckPrice: false, canCover: true);
        Assert.Equal(GenerationCreditEstimatePhase.Loading, loading.Phase);
        Assert.False(loading.ShowSpinner);
        Assert.Equal("—", loading.Label);
    }

    [Fact]
    public void Composer_uses_inline_spinner_for_credit_estimates_instead_of_checking_text_banner()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !Directory.Exists(Path.Combine(dir.FullName, "src", "Temno.App")))
            dir = dir.Parent;
        Assert.NotNull(dir);
        var controls = Path.Combine(dir!.FullName, "src", "Temno.App", "Controls");
        var source = string.Concat(Directory.GetFiles(controls, "GenerationComposer*.cs").Select(File.ReadAllText));
        Assert.DoesNotContain("Checking price…", source, StringComparison.Ordinal);
        Assert.DoesNotContain("\"Checking…\"", source, StringComparison.Ordinal);
        Assert.Contains("GenerationCreditEstimate.Resolve(", source, StringComparison.Ordinal);
    }
}
