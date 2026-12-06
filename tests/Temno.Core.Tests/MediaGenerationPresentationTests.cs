using Temno.Core.Generation;
using Temno.Core.Models;
using Temno.Core.Ui;
using Xunit;

namespace Temno.Core.Tests;

public sealed class MediaGenerationPresentationTests
{
    [Theory]
    [InlineData("preparing", "Preparing…")]
    [InlineData("generating", "Generating…")]
    [InlineData("pending", "Generating…")]
    [InlineData("rendering", "Rendering…")]
    [InlineData(HostedJobPhases.CantCancelStatus, "Rendering…")]
    [InlineData("downloading", "Downloading…")]
    [InlineData("recovering", "Downloading…")]
    public void ActiveStatuses_ClassifyAsGenerating_AndNotExpectedOnDiskYet(string status, string expectedLabel)
    {
        Assert.True(MediaGenerationPresentation.IsActiveStatus(status));
        Assert.False(MediaGenerationPresentation.IsFailedStatus(status));
        Assert.True(MediaGenerationPresentation.IsFileNotExpectedYet(status));
        Assert.Equal(expectedLabel, MediaGenerationPresentation.PhaseLabel(status));
        Assert.Null(MediaGenerationPresentation.FailureReason(status));

        var entry = new MediaManifestEntry
        {
            Id = "gen-1",
            Name = "Generated shot",
            Type = ClipType.video,
            GenerationInput = new GenerationInput { Prompt = "city rain", Model = "kling", Operation = "text_to_video" },
            GenerationStatus = status,
        };
        Assert.Equal(MediaGenerationState.Generating, MediaGenerationPresentation.Classify(entry));
        Assert.True(MediaGenerationPresentation.IsGenerating(entry));
        Assert.False(MediaGenerationPresentation.IsFailed(entry));
    }

    [Theory]
    [InlineData("failed: Insufficient credits.", "Insufficient credits.", "Failed: Insufficient credits.")]
    [InlineData("failed:", "Generation failed", "Failed")]
    [InlineData(HostedJobPhases.SuspendedMessage, HostedJobPhases.SuspendedMessage, "Failed: " + HostedJobPhases.SuspendedMessage)]
    public void FailedStatuses_ClassifyAsFailed_AndExtractReason(string status, string expectedReason, string expectedLabel)
    {
        Assert.False(MediaGenerationPresentation.IsActiveStatus(status));
        Assert.True(MediaGenerationPresentation.IsFailedStatus(status));
        Assert.True(MediaGenerationPresentation.IsFileNotExpectedYet(status));
        Assert.Null(MediaGenerationPresentation.PhaseLabel(status));
        Assert.Equal(expectedReason, MediaGenerationPresentation.FailureReason(status));
        Assert.Equal(expectedLabel, MediaGenerationPresentation.FormatFailedLabel(status));

        var entry = new MediaManifestEntry
        {
            Id = "gen-fail",
            Name = "Failed shot",
            Type = ClipType.image,
            GenerationInput = new GenerationInput { Prompt = "portrait", Model = "flux" },
            GenerationStatus = status,
        };
        Assert.Equal(MediaGenerationState.Failed, MediaGenerationPresentation.Classify(entry));
        Assert.True(MediaGenerationPresentation.IsFailed(entry));
        Assert.False(MediaGenerationPresentation.IsGenerating(entry));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("none")]
    [InlineData("demo")]
    public void CompletedAndEmptyStatuses_AreNotGeneratingOrFailed(string? status)
    {
        Assert.False(MediaGenerationPresentation.IsActiveStatus(status));
        Assert.False(MediaGenerationPresentation.IsFailedStatus(status));
        Assert.False(MediaGenerationPresentation.IsFileNotExpectedYet(status));
        Assert.Null(MediaGenerationPresentation.PhaseLabel(status));
        Assert.Null(MediaGenerationPresentation.FailureReason(status));

        var entry = new MediaManifestEntry
        {
            Id = "done-1",
            Name = "Completed still",
            Type = ClipType.image,
            GenerationInput = new GenerationInput { Prompt = "sunset", Model = "imagen" },
            GenerationStatus = status,
        };
        Assert.Equal(MediaGenerationState.None, MediaGenerationPresentation.Classify(entry));
    }

    [Fact]
    public void OrdinaryMediaWithoutGenerationOrImportContext_ClassifiesAsNone()
    {
        var entry = new MediaManifestEntry
        {
            Id = "ord-1",
            Name = "Camera roll",
            Type = ClipType.image,
            GenerationStatus = "failed: stale",
        };
        Assert.False(MediaGenerationPresentation.HasGenerationOrImportContext(entry));
        Assert.Equal(MediaGenerationState.None, MediaGenerationPresentation.Classify(entry));
    }

    [Fact]
    public void ByokAndQueuedImportContexts_ClassifyProperlyEvenWithoutOperationName()
    {
        var byok = new MediaManifestEntry
        {
            Id = "byok-1",
            Name = "BYOK clip",
            Type = ClipType.video,
            GenerationInput = new GenerationInput { Prompt = "waves", Model = "fal-ai/veo", Operation = null },
            GenerationStatus = "rendering",
        };
        Assert.Equal(MediaGenerationState.Generating, MediaGenerationPresentation.Classify(byok));

        var queuedImport = new MediaManifestEntry
        {
            Id = "imp-1",
            Name = "Downloaded footage",
            Type = ClipType.video,
            ImportInput = new MediaImportInput { SourceUrl = "https://example.com/a.mp4", CreatedAt = DateTimeOffset.UtcNow },
            GenerationStatus = "downloading",
        };
        Assert.Equal(MediaGenerationState.Generating, MediaGenerationPresentation.Classify(queuedImport));
    }

    [Fact]
    public void AsymptoticProgress_IsMonotonic_BoundedAtNinetyPercent_AndPinnedUnderReduceMotion()
    {
        var t0 = new DateTimeOffset(2026, 12, 5, 18, 0, 0, TimeSpan.Zero);

        // Before start or null anchor -> 0
        Assert.Equal(0.0, MediaGenerationPresentation.ComputeAsymptoticProgress(null, t0));
        Assert.Equal(0.0, MediaGenerationPresentation.ComputeAsymptoticProgress(t0, t0.AddSeconds(-5)));
        Assert.Equal(0.0, MediaGenerationPresentation.ComputeAsymptoticProgress(t0, t0));

        // Strictly monotonic across rebuild timestamps over 0..45 s
        var previous = 0.0;
        for (var sec = 1; sec <= 45; sec++)
        {
            var p = MediaGenerationPresentation.ComputeAsymptoticProgress(t0, t0.AddSeconds(sec));
            Assert.True(p > previous, $"Expected progress at {sec}s ({p}) > previous ({previous})");
            Assert.True(p <= MediaGenerationPresentation.ProgressTarget + 1e-12);
            previous = p;
        }

        // Caps at 90% at and beyond 45 s
        Assert.Equal(MediaGenerationPresentation.ProgressTarget, MediaGenerationPresentation.ComputeAsymptoticProgress(t0, t0.AddSeconds(45)), precision: 9);
        Assert.Equal(MediaGenerationPresentation.ProgressTarget, MediaGenerationPresentation.ComputeAsymptoticProgress(t0, t0.AddSeconds(300)), precision: 9);

        // Remaining duration decreases monotonically to zero
        Assert.Equal(TimeSpan.FromSeconds(45), MediaGenerationPresentation.ComputeRemainingProgressDuration(t0, t0));
        Assert.Equal(TimeSpan.FromSeconds(30), MediaGenerationPresentation.ComputeRemainingProgressDuration(t0, t0.AddSeconds(15)));
        Assert.Equal(TimeSpan.Zero, MediaGenerationPresentation.ComputeRemainingProgressDuration(t0, t0.AddSeconds(50)));

        // Reduced motion pins immediately to 90% with zero remaining animation duration
        Assert.Equal(MediaGenerationPresentation.ProgressTarget, MediaGenerationPresentation.ComputeAsymptoticProgress(t0, t0, reduceMotion: true));
        Assert.Equal(MediaGenerationPresentation.ProgressTarget, MediaGenerationPresentation.ComputeAsymptoticProgress(null, t0, reduceMotion: true));
        Assert.Equal(TimeSpan.Zero, MediaGenerationPresentation.ComputeRemainingProgressDuration(t0, t0, reduceMotion: true));
    }

    [Fact]
    public void ReferenceImageAssetIds_CombinesAndDeduplicatesInPriorityOrder()
    {
        var entry = new MediaManifestEntry
        {
            Id = "gen-ref",
            GenerationInput = new GenerationInput
            {
                ImageUrlAssetIds = ["IMG-1", " ", "IMG-2"],
                ReferenceImageAssetIds = ["IMG-2", "REF-3"],
                SourceAssetIds = ["SRC-4", "IMG-1"],
            },
        };

        Assert.Equal(["IMG-1", "IMG-2", "REF-3", "SRC-4"], MediaGenerationPresentation.ReferenceImageAssetIds(entry));
        Assert.Empty(MediaGenerationPresentation.ReferenceImageAssetIds(new MediaManifestEntry { Id = "plain" }));
    }

    [Fact]
    public void AnchorTimestamp_PrefersGenerationCreatedAt_ThenImportCreatedAt()
    {
        var genTime = new DateTimeOffset(2026, 12, 5, 18, 10, 0, TimeSpan.Zero);
        var impTime = new DateTimeOffset(2026, 12, 5, 18, 20, 0, TimeSpan.Zero);

        var genEntry = new MediaManifestEntry
        {
            Id = "g1",
            GenerationInput = new GenerationInput { CreatedAt = genTime },
            ImportInput = new MediaImportInput { CreatedAt = impTime },
        };
        Assert.Equal(genTime, MediaGenerationPresentation.AnchorTimestamp(genEntry));

        var impEntry = new MediaManifestEntry
        {
            Id = "i1",
            ImportInput = new MediaImportInput { CreatedAt = impTime },
        };
        Assert.Equal(impTime, MediaGenerationPresentation.AnchorTimestamp(impEntry));
        Assert.Null(MediaGenerationPresentation.AnchorTimestamp(new MediaManifestEntry { Id = "plain" }));
    }
}
