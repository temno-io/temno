using Temno.Core.Generation;
using Temno.Core.Ui;
using Xunit;

namespace Temno.Core.Tests;

public sealed class ImageGenerationStatusLabelTests
{
    [Theory]
    [InlineData(null, "failed: old", false, "image")]
    [InlineData(null, null, true, "image · linked")]
    [InlineData("generate_image", "preparing", false, "Preparing…")]
    [InlineData("edit_image", "generating", false, "Generating…")]
    [InlineData("edit_image", "rendering", false, "Rendering…")]
    [InlineData("edit_image", HostedJobPhases.CantCancelStatus, false, "Rendering…")]
    [InlineData("edit_image", "recovering", false, "Downloading…")]
    [InlineData("edit_image", "downloading", false, "Downloading…")]
    [InlineData("generate_image", "failed: Insufficient credits.", false, "Failed: Insufficient credits.")]
    [InlineData("edit_image", null, false, "image")]
    public void Hosted_image_states_are_visible_without_changing_ordinary_media(string? operation, string? status, bool linked, string expected)
        => Assert.Equal(expected, ImageGenerationStatusLabel.Format("image", linked, operation, status));

    [Theory]
    [InlineData("video", "text_to_video", "rendering", "Rendering…")]
    [InlineData("video", "image_to_video", HostedJobPhases.CantCancelStatus, "Rendering…")]
    [InlineData("audio", "text_to_music", "generating", "Generating…")]
    [InlineData("audio", "sound_effects", "recovering", "Downloading…")]
    [InlineData("image", "upscale_image", "preparing", "Preparing…")]
    [InlineData("video", "upscale_video", "failed: Provider timeout", "Failed: Provider timeout")]
    [InlineData("video", "text_to_video", null, "video")]
    public void Hosted_video_audio_and_upscale_operations_format_all_active_and_failed_states(
        string kind, string operation, string? status, string expected)
        => Assert.Equal(expected, ImageGenerationStatusLabel.Format(kind, linked: false, operation, status));

    [Theory]
    [InlineData("preparing", "Preparing…")]
    [InlineData("generating", "Generating…")]
    [InlineData("rendering", "Rendering…")]
    [InlineData(HostedJobPhases.CantCancelStatus, "Rendering…")]
    [InlineData("recovering", "Downloading…")]
    [InlineData("downloading", "Downloading…")]
    [InlineData("failed: Rate limited", "Failed: Rate limited")]
    [InlineData("demo", "video")]
    [InlineData(null, "video")]
    public void Byok_and_demo_entries_with_null_operation_use_generation_context(string? status, string expected)
        => Assert.Equal(
            expected,
            ImageGenerationStatusLabel.Format("video", linked: false, operation: null, status: status, hasGenerationContext: true));

    // WP-169: the view model passes "import_media" while a queued import's importInput is set.
    [Theory]
    [InlineData("downloading", "Downloading…")]
    [InlineData("failed: Import interrupted", "Failed: Import interrupted")]
    [InlineData(null, "video")]
    public void Queued_import_states_read_like_image_jobs(string? status, string expected)
        => Assert.Equal(expected, ImageGenerationStatusLabel.Format("video", linked: false, "import_media", status));
}
