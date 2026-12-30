using System.Buffers.Binary;
using Temno.Core.Agent;
using Temno.Generation;
using Xunit;

namespace Temno.Core.Tests;

public sealed class ProviderMarkResolutionTests
{
    private static readonly string[] ExpectedAll25Marks =
    [
        "anthropic", "openai", "google", "meta", "moonshotai", "x-ai", "z-ai",
        "bytedance", "wan", "happyhorse", "kling", "flux", "microsoft",
        "krea", "ideogram", "recraft", "ltx", "luma", "veed",
        "elevenlabs", "minimax", "sonilo", "mirelo", "topaz", "flashvsr",
    ];

    [Theory]
    [InlineData("anthropic/claude-opus-5.6", "anthropic")]
    [InlineData("anthropic/claude-opus-5.5", "anthropic")]
    [InlineData("anthropic/claude-sonnet-5.6", "anthropic")]
    [InlineData("anthropic/claude-sonnet-5.5", "anthropic")]
    [InlineData("anthropic/claude-haiku-5.5", "anthropic")]
    [InlineData("anthropic/claude-fable-5.2", "anthropic")]
    [InlineData("anthropic/claude-opus-4.6", "anthropic")]
    [InlineData("openai/gpt-6.2-sol", "openai")]
    [InlineData("openai/gpt-6.3-astra", "openai")]
    [InlineData("openai/gpt-6.2-astra", "openai")]
    [InlineData("openai/gpt-6.1-terra", "openai")]
    [InlineData("openai/gpt-6-luna", "openai")]
    [InlineData("google/gemini-4-carbon", "google")]
    [InlineData("google/gemini-4-neon", "google")]
    [InlineData("google/gemini-helium", "google")]
    [InlineData("google/gemini-4-hydrogen", "google")]
    [InlineData("google/gemini-3.8-flash", "google")]
    [InlineData("meta/muse-spark-1.3", "meta")]
    [InlineData("meta/muse-ember-1.1", "meta")]
    [InlineData("meta/muse-ember", "meta")]
    [InlineData("moonshotai/kimi-k3.1-pro", "moonshotai")]
    [InlineData("x-ai/grok-4.7", "x-ai")]
    [InlineData("z-ai/glm-5.4", "z-ai")]
    [InlineData("claude-opus-5", "anthropic")]
    [InlineData("claude-sonnet-5", "anthropic")]
    [InlineData("gpt-6.1-sol", "openai")]
    [InlineData("gemini-4-argon", "google")]
    [InlineData("muse-spark-1.3", "meta")]
    [InlineData("kimi-k3.1-pro", "moonshotai")]
    [InlineData("grok-4.7", "x-ai")]
    [InlineData("glm-5.4", "z-ai")]
    [InlineData("mistralai/mistral-9", "mistralai")]
    [InlineData("bare-unknown-model", "")]
    [InlineData("", "")]
    [InlineData("   ", "")]
    [InlineData(null, "")]
    public void Hosted_author_resolution_handles_full_ids_bare_ids_aliases_and_unknowns(string? input, string expected)
    {
        Assert.Equal(expected, HostedModelNames.AuthorFor(input));
    }

    [Fact]
    public void Hosted_author_for_profile_prefers_model_prefix_and_falls_back_to_id()
    {
        Assert.Equal("anthropic", HostedModelNames.AuthorFor(new HostedAgentProfile { Id = "custom", Model = "anthropic/claude-opus-5.5" }));
        Assert.Equal("z-ai", HostedModelNames.AuthorFor(new HostedAgentProfile { Id = "glm-5.4", Model = "z-ai/glm-5.4" }));
        Assert.Equal("openai", HostedModelNames.AuthorFor(new HostedAgentProfile { Id = "gpt-6.2-sol", Model = "" }));
        Assert.Equal("", HostedModelNames.AuthorFor(new HostedAgentProfile { Id = "mystery", Model = "mystery" }));
        Assert.Equal("", HostedModelNames.AuthorFor((HostedAgentProfile?)null));
    }

    [Theory]
    // Image (21 active)
    [InlineData("gpt-image-2.6-flare", "GPT Image", "openai")]
    [InlineData("gpt-image-2.6-sunburst", "GPT Image", "openai")]
    [InlineData("nano-banana-3", "Nano Banana", "google")]
    [InlineData("nano-banana-pro", "Nano Banana", "google")]
    [InlineData("nano-banana-2.1", "Nano Banana", "google")]
    [InlineData("nano-banana-lite", "Nano Banana", "google")]
    [InlineData("grok-imagine-2", "Grok Imagine", "x-ai")]
    [InlineData("mai-image-2.7", "MAI Image", "microsoft")]
    [InlineData("mai-image-2.7-flash", "MAI Image", "microsoft")]
    [InlineData("muse-image-2", "Muse Image", "meta")]
    [InlineData("muse-image", "Muse Image", "meta")]
    [InlineData("krea-3", "Krea", "krea")]
    [InlineData("ideogram-4.6", "Ideogram", "ideogram")]
    [InlineData("seedream-5.5", "Seedream", "bytedance")]
    [InlineData("recraft-v4.1", "Recraft", "recraft")]
    [InlineData("recraft-v4.1-flash", "Recraft", "recraft")]
    [InlineData("recraft-v4.1-pro", "Recraft", "recraft")]
    [InlineData("recraft-v3", "Recraft", "recraft")]
    [InlineData("flux-schnell", "FLUX", "flux")]
    [InlineData("flux-3-image", "FLUX", "flux")]
    [InlineData("flux-3-klein", "FLUX", "flux")]
    // Video (23 active)
    [InlineData("seedance-2.5", "Seedance", "bytedance")]
    [InlineData("seedance-2.5-flash", "Seedance", "bytedance")]
    [InlineData("seedance-2-mini", "Seedance", "bytedance")]
    [InlineData("wan-3.0", "Wan", "wan")]
    [InlineData("wan-3.0-prime", "Wan", "wan")]
    [InlineData("happy-horse", "Happy Horse", "happyhorse")]
    [InlineData("happy-horse-edit", "Happy Horse", "happyhorse")]
    [InlineData("flux-3", "FLUX", "flux")]
    [InlineData("flux-3-max", "FLUX", "flux")]
    [InlineData("veo-3.1-fast", "Veo", "google")]
    [InlineData("veo-3.1", "Veo", "google")]
    [InlineData("veo-3.1-lite", "Veo", "google")]
    [InlineData("gemini-omni", "Gemini Omni", "google")]
    [InlineData("gemini-omni-edit", "Gemini Omni", "google")]
    [InlineData("kling-4", "Kling", "kling")]
    [InlineData("kling-4-flash", "Kling", "kling")]
    [InlineData("kling-v3-motion", "Kling", "kling")]
    [InlineData("ltx-2.5-pro", "LTX", "ltx")]
    [InlineData("ltx-2.5-fast", "LTX", "ltx")]
    [InlineData("veed-lipsync", "VEED", "veed")]
    [InlineData("grok-imagine-video", "Grok Imagine", "x-ai")]
    [InlineData("grok-imagine-video-lite", "Grok Imagine", "x-ai")]
    [InlineData("luma-ray-3.2", "Luma", "luma")]
    [InlineData("muse-video-2", "Muse Video", "meta")]
    [InlineData("muse-video-2-continue", "Muse Video", "meta")]
    // Audio (14 active)
    [InlineData("elevenlabs-dubbing", "ElevenLabs", "elevenlabs")]
    [InlineData("seed-audio-1.5", "Seed", "bytedance")]
    [InlineData("elevenlabs-music", "ElevenLabs", "elevenlabs")]
    [InlineData("lyria-3.5", "Lyria", "google")]
    [InlineData("minimax-music-2.6", "MiniMax", "minimax")]
    [InlineData("sonilo-music", "Sonilo", "sonilo")]
    [InlineData("elevenlabs-sfx", "ElevenLabs", "elevenlabs")]
    [InlineData("mirelo-sfx", "Mirelo", "mirelo")]
    [InlineData("sonilo-sfx", "Sonilo", "sonilo")]
    [InlineData("elevenlabs-tts", "ElevenLabs", "elevenlabs")]
    [InlineData("elevenlabs-tts-turbo", "ElevenLabs", "elevenlabs")]
    [InlineData("gemini-tts", "Gemini", "google")]
    [InlineData("gemini-tts-lite", "Gemini", "google")]
    [InlineData("elevenlabs-isolation", "ElevenLabs", "elevenlabs")]
    // Upscale (8 active)
    [InlineData("topaz-upscale", "Topaz", "topaz")]
    [InlineData("bytedance-upscaler", "Bytedance", "bytedance")]
    [InlineData("seedvr", "SeedVR", "bytedance")]
    [InlineData("flux-video-upscale", "FLUX", "flux")]
    [InlineData("gemini-omni-upscale", "Gemini Omni", "google")]
    [InlineData("ltx-2.5-upscale", "LTX", "ltx")]
    [InlineData("flashvsr-plus", "FlashVSR", "flashvsr")]
    [InlineData("nano-banana-3-upsample", "Nano Banana", "google")]
    public void Every_active_generation_model_resolves_by_family_and_by_id(string id, string family, string expectedMark)
    {
        Assert.Equal(expectedMark, GenerationModelGrouping.MarkKeyFor(id, family));
        Assert.Equal(expectedMark, GenerationModelGrouping.MarkKeyFor(id));
    }

    [Theory]
    [InlineData("reve-2.1", "Reve")]
    [InlineData("runway-aleph-2.0", "Runway")]
    [InlineData("unknown-future-vendor-v9", "FutureVendor")]
    [InlineData("", "")]
    [InlineData(null, null)]
    public void Deferred_and_unknown_generation_models_return_empty_mark_for_neutral_fallback(string? id, string? family)
    {
        Assert.Equal("", GenerationModelGrouping.MarkKeyFor(id, family));
    }

    [Fact]
    public void All_25_provider_mark_assets_exist_as_valid_56x56_pngs()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !Directory.Exists(Path.Combine(dir.FullName, "src", "Temno.App", "Assets", "providers")))
            dir = dir.Parent;
        Assert.NotNull(dir);
        var assetsDir = Path.Combine(dir!.FullName, "src", "Temno.App", "Assets", "providers");
        var actualFiles = Directory.GetFiles(assetsDir, "*.png")
            .Select(p => Path.GetFileNameWithoutExtension(p))
            .OrderBy(n => n, StringComparer.Ordinal)
            .ToArray();
        Assert.Equal(ExpectedAll25Marks.OrderBy(n => n, StringComparer.Ordinal).ToArray(), actualFiles);

        foreach (var mark in ExpectedAll25Marks)
        {
            var bytes = File.ReadAllBytes(Path.Combine(assetsDir, mark + ".png"));
            Assert.True(bytes.Length >= 24, $"{mark}.png is too short");
            Assert.Equal(new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A }, bytes[..8]);
            var width = BinaryPrimitives.ReadUInt32BigEndian(bytes.AsSpan(16, 4));
            var height = BinaryPrimitives.ReadUInt32BigEndian(bytes.AsSpan(20, 4));
            Assert.Equal((56u, 56u), (width, height));
        }
    }
}
