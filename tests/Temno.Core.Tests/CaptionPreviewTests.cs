using System.Text.Json;
using Temno.Core.Models;
using Temno.Media;
using Temno.Media.Compositing;
using Temno.Media.Playback;
using Temno.Media.Text;
using Xunit;

namespace Temno.Core.Tests;

/// <summary>
/// The preview primitive. A caption preview must be produced by the same renderer as the
/// final pixels, or it is decoration rather than a preview.
/// </summary>
public sealed class CaptionPreviewTests
{
    private static readonly TextStyle.RGBA White = new() { R = 1, G = 1, B = 1, A = 1 };

    private static TextStyle Style() => new() { FontSize = 90, Color = White };

    private static TextAnimation Anim(string preset) => new()
    {
        Preset = preset,
        PerWordFrames = 6,
        Highlight = new TextStyle.RGBA { R = 1, G = 0, B = 0, A = 1 },
    };

    // ------------------------------------------------------------------ loop policy

    [Theory]
    [InlineData(null, CaptionPreview.EntranceLoopFrames)]
    [InlineData("none", CaptionPreview.EntranceLoopFrames)]
    [InlineData("fadeIn", CaptionPreview.EntranceLoopFrames)]
    [InlineData("popIn", CaptionPreview.EntranceLoopFrames)]
    [InlineData("slideUp", CaptionPreview.EntranceLoopFrames)]
    [InlineData("typewriter", CaptionPreview.EntranceLoopFrames)]
    [InlineData("wordReveal", CaptionPreview.PerWordLoopFrames)]
    [InlineData("wordSlide", CaptionPreview.PerWordLoopFrames)]
    [InlineData("wordPop", CaptionPreview.PerWordLoopFrames)]
    [InlineData("wordCycle", CaptionPreview.PerWordLoopFrames)]
    [InlineData("highlightPop", CaptionPreview.PerWordLoopFrames)]
    [InlineData("highlightBlock", CaptionPreview.PerWordLoopFrames)]
    public void LoopFramesFollowsTheRenderMode(string? preset, int expected)
        => Assert.Equal(expected, CaptionPreview.LoopFrames(preset));

    [Fact]
    public void MacLoopLengthsArePreserved()
    {
        // Mac CaptionPreviewRender.loopFrames: 28 entrance, 54 per-word.
        Assert.Equal(28, CaptionPreview.EntranceLoopFrames);
        Assert.Equal(54, CaptionPreview.PerWordLoopFrames);
    }

    // ------------------------------------------------------------------ synthetic clip

    [Fact]
    public void BuiltClipLooksLikeAGeneratedCaptionClip()
    {
        var clip = CaptionPreview.BuildClip(
            CaptionPreview.SampleText, Style(), CaptionPreview.GalleryTransform(), Anim("highlightPop"));

        Assert.Equal(ClipType.text, clip.MediaType);
        Assert.Equal(ClipType.text, clip.SourceClipType);
        Assert.Equal("", clip.MediaRef);
        Assert.Equal(0, clip.StartFrame);
        Assert.Equal(CaptionPreview.PerWordLoopFrames, clip.DurationFrames);
        Assert.Equal(CaptionPreview.SampleText, clip.TextContent);

        // Style and animation round-trip through the same JSON a real caption clip stores.
        Assert.NotNull(clip.TextStyle);
        Assert.Equal(90, clip.TextStyle!.Value.GetProperty("fontSize").GetDouble());
        Assert.NotNull(clip.TextAnimation);
        Assert.Equal("highlightPop", clip.TextAnimation!.Value.GetProperty("preset").GetString());

        var style = JsonSerializer.Deserialize<TextStyle>(clip.TextStyle.Value.GetRawText(), JsonOptions.ForProject);
        Assert.NotNull(style);
        Assert.Equal(90, style!.FontSize);
    }

    [Fact]
    public void AnOffPresetStoresNoAnimation()
    {
        foreach (var preset in new string?[] { null, "", "none", "off" })
        {
            var anim = preset is null ? null : new TextAnimation { Preset = preset };
            var clip = CaptionPreview.BuildClip(
                CaptionPreview.GallerySample, Style(), CaptionPreview.GalleryTransform(), anim);

            Assert.Null(clip.TextAnimation);
            Assert.Equal(CaptionPreview.EntranceLoopFrames, clip.DurationFrames);
        }
    }

    [Fact]
    public void SuppliedWordTimingsAreClonedNotAliased()
    {
        List<WordTiming> timings = [new() { Text = "Aa", StartFrame = 0, EndFrame = 10 }];
        var clip = CaptionPreview.BuildClip(
            CaptionPreview.GallerySample, Style(), CaptionPreview.GalleryTransform(),
            Anim("highlightPop"), timings);

        Assert.NotNull(clip.WordTimings);
        timings[0].StartFrame = 999;
        Assert.Equal(0, clip.WordTimings![0].StartFrame);
    }

    [Fact]
    public void GalleryTransformMatchesMacsPreviewClip()
    {
        var t = CaptionPreview.GalleryTransform();
        Assert.Equal(0.5, t.CenterX, 3);
        Assert.Equal(0.5, t.CenterY, 3);
        Assert.Equal(0.92, t.Width, 3);
        Assert.Equal(0.55, t.Height, 3);
    }

    // ------------------------------------------------------------------ the guarantee

    [Fact]
    public async Task APreviewFrameIsByteIdenticalToTheRealRenderer()
    {
        // The whole point: a preview must be produced by the renderer that produces the export, so
        // the two cannot drift. Build the same timeline by hand and compare buffers on the same
        // transparent-canvas compositor, and verify that compositing the transparent preview over
        // opaque black matches the default opaque export renderer.
        var clip = CaptionPreview.BuildClip(
            CaptionPreview.SampleText, Style(), CaptionPreview.GalleryTransform(), Anim("highlightPop"));

        using var viaPreview = await CaptionPreview.RenderAsync(clip, frame: 12, 320, 120);
        Assert.NotNull(viaPreview);

        var timeline = new Timeline
        {
            Fps = 30,
            Width = 320,
            Height = 120,
            Tracks = [new Track { Type = ClipType.video, Clips = [clip] }],
        };
        using var viaTransparentRenderer = await new TimelineFrameRenderer(
                new NeverFrameSource(),
                compositor: new CpuCompositor(transparentCanvas: true))
            .RenderAsync(timeline, 12, 320, 120);
        Assert.NotNull(viaTransparentRenderer);

        Assert.Equal(viaTransparentRenderer!.Width, viaPreview!.Width);
        Assert.Equal(viaTransparentRenderer.Height, viaPreview.Height);
        Assert.Equal(viaTransparentRenderer.PixelFormat, viaPreview.PixelFormat);
        Assert.Equal(viaTransparentRenderer.Data, viaPreview.Data);

        // Background pixels outside the caption must be fully transparent (not opaque black),
        // while visible caption pixels are present.
        Assert.Equal(0, viaPreview.Data[3]);
        var lastPixelAlphaIndex = viaPreview.Data.Length - 1;
        Assert.Equal(0, viaPreview.Data[lastPixelAlphaIndex]);

        var hasVisiblePixels = false;
        for (var i = 3; i < viaPreview.Data.Length; i += 4)
        {
            if (viaPreview.Data[i] > 0) { hasVisiblePixels = true; break; }
        }
        Assert.True(hasVisiblePixels, "caption preview must contain visible text pixels");

        // Compositing the transparent preview over opaque black must match the opaque export render.
        using var flattened = new CpuCompositor().Render(
            [new CompositorLayer(viaPreview, 0, opacity: 1, placementIsFinal: true)],
            320, 120);
        using var viaOpaqueExport = await new TimelineFrameRenderer(
                new NeverFrameSource(),
                compositor: new CpuCompositor())
            .RenderAsync(timeline, 12, 320, 120);
        Assert.NotNull(viaOpaqueExport);

        var maxChannelDelta = 0;
        for (var i = 0; i < viaOpaqueExport!.Data.Length; i++)
            maxChannelDelta = Math.Max(maxChannelDelta, Math.Abs(flattened.Data[i] - viaOpaqueExport.Data[i]));
        Assert.True(maxChannelDelta <= 1, $"flattened preview diverged from export by {maxChannelDelta} LSB");
    }

    [Fact]
    public async Task FullyTransparentCaptionReturnsNullInsteadOfOpaqueBlack()
    {
        var clip = CaptionPreview.BuildClip(
            CaptionPreview.SampleText, Style(), CaptionPreview.GalleryTransform(), animation: null);
        clip.Opacity = 0;

        using var frame = await CaptionPreview.RenderAsync(clip, 0, 320, 180);
        Assert.Null(frame);
    }

    [Theory]
    [InlineData(3840, 2160, 1.0, 3840, 2160)]
    [InlineData(3840, 2160, 1.5, 4096, 2304)]
    [InlineData(3840, 2160, 2.0, 4096, 2304)]
    [InlineData(2160, 3840, 1.5, 2304, 4096)]
    [InlineData(2160, 3840, 2.0, 2304, 4096)]
    [InlineData(168, 96, 1.5, 252, 144)]
    [InlineData(1920, 1080, 1.5, 2880, 1620)]
    public void ComputeRenderPixelsPreservesAspectRatioWhenClampingAtHighDpi(
        int logicalW, int logicalH, double scale, int expectedW, int expectedH)
    {
        var (w, h) = CaptionPreview.ComputeRenderPixels(logicalW, logicalH, scale);
        Assert.Equal(expectedW, w);
        Assert.Equal(expectedH, h);
    }

    [Theory]
    [InlineData(3840, 2160, 1200, 675, 1.5, 1800, 1013)]
    [InlineData(3840, 2160, 900, 506.25, 2.0, 1800, 1012)]
    [InlineData(3840, 2160, 0, 0, 2.0, 1920, 1080)]
    [InlineData(1920, 1080, 640, 360, 1.0, 1280, 720)]
    [InlineData(1080, 1920, 360, 640, 1.5, 720, 1280)]
    public void ComputeOverlayLogicalSizePreservesCanvasAspectAcrossDpiAndViewportSizes(
        int canvasW, int canvasH, double contentW, double contentH, double scale,
        int expectedEffectiveW, int expectedEffectiveH)
    {
        var (logicalW, logicalH) = CaptionPreview.ComputeOverlayLogicalSize(
            canvasW, canvasH, contentW, contentH, scale);
        var (effectiveW, effectiveH) = CaptionPreview.ComputeRenderPixels(logicalW, logicalH, scale);

        Assert.InRange(effectiveW, expectedEffectiveW - 2, expectedEffectiveW + 2);
        Assert.InRange(effectiveH, expectedEffectiveH - 2, expectedEffectiveH + 2);

        var expectedAspect = (double)canvasW / canvasH;
        var actualAspect = (double)effectiveW / effectiveH;
        Assert.True(
            Math.Abs(actualAspect - expectedAspect) < 0.01,
            $"aspect ratio drifted: expected {expectedAspect:0.####}, got {actualAspect:0.####} ({effectiveW}x{effectiveH})");
    }

    [Fact]
    public void ToPremultipliedBgraClearsTransparentPixelsAndPremultipliesSemiTransparentOnes()
    {
        // 3 pixels in RGBA: transparent with non-zero RGB, opaque red-ish, 50% white-ish.
        byte[] rgba =
        [
            255, 128, 64, 0,
            200, 100, 50, 255,
            255, 200, 100, 128,
        ];
        using var frame = new VideoFrame(3, 1, rgba, "rgba");
        var dst = new byte[12];
        Array.Fill(dst, (byte)99);

        var written = CaptionPreview.ToPremultipliedBgra(frame, dst);
        Assert.Equal(12, written);

        // Pixel 0: alpha 0 -> (0,0,0,0)
        Assert.Equal([0, 0, 0, 0], dst[0..4]);
        // Pixel 1: opaque RGBA(200,100,50,255) -> BGRA(50,100,200,255)
        Assert.Equal([50, 100, 200, 255], dst[4..8]);
        // Pixel 2: straight RGBA(255,200,100,128) -> premultiplied BGRA(50,100,128,128)
        Assert.Equal([50, 100, 128, 128], dst[8..12]);
    }

    [Fact]
    public void TransparentCpuCompositorLeavesUntouchedPixelsClearAndBlendsOverTransparentCanvas()
    {
        var redHalf = new byte[4 * 4 * 4];
        for (var i = 0; i < redHalf.Length; i += 4)
        {
            redHalf[i] = 200;
            redHalf[i + 1] = 40;
            redHalf[i + 2] = 20;
            redHalf[i + 3] = 128;
        }
        using var src = new VideoFrame(4, 4, redHalf, "rgba");
        var layer = new CompositorLayer(
            src,
            0,
            opacity: 1,
            transform: new Transform { CenterX = 0.5, CenterY = 0.5, Width = 0.5, Height = 0.5 },
            placementIsFinal: true);

        using var outFrame = new CpuCompositor(transparentCanvas: true).Render([layer], 8, 8);

        // Corner (0,0) is outside the centered 4x4 layer -> stays fully transparent.
        Assert.Equal([0, 0, 0, 0], outFrame.Data[0..4]);
        // Center pixel (4,4) keeps straight RGBA(200,40,20,128).
        var centerIdx = (4 * 8 + 4) * 4;
        Assert.Equal([200, 40, 20, 128], outFrame.Data[centerIdx..(centerIdx + 4)]);
    }

    [Fact]
    public async Task APerWordPreviewAdvancesAcrossItsLoop()
    {
        var clip = CaptionPreview.BuildClip(
            "AAA BBB CCC", Style(), CaptionPreview.GalleryTransform(), Anim("highlightPop"));

        using var early = await CaptionPreview.RenderAsync(clip, 4, 320, 120);
        using var late = await CaptionPreview.RenderAsync(clip, 40, 320, 120);

        Assert.NotNull(early);
        Assert.NotNull(late);
        Assert.NotEqual(early!.Data, late!.Data);
    }

    [Fact]
    public async Task ThePosterFrameIsStable()
    {
        // The gallery shows LoopFrames - 1 at rest; rendering it twice must produce the same bytes,
        // otherwise poster-frame caching would flicker.
        var clip = CaptionPreview.BuildClip(
            CaptionPreview.GallerySample, Style(), CaptionPreview.GalleryTransform(), Anim("wordReveal"));
        var poster = CaptionPreview.LoopFrames("wordReveal") - 1;

        using var a = await CaptionPreview.RenderAsync(clip, poster, 168, 96);
        using var b = await CaptionPreview.RenderAsync(clip, poster, 168, 96);

        Assert.NotNull(a);
        Assert.NotNull(b);
        Assert.Equal(a!.Data, b!.Data);
    }

    [Fact]
    public async Task RenderingHonoursTheRequestedPixelSize()
    {
        // Backing-resolution rendering just means asking for more pixels; prove the size is respected.
        var clip = CaptionPreview.BuildClip(
            CaptionPreview.GallerySample, Style(), CaptionPreview.GalleryTransform(), null);

        using var oneX = await CaptionPreview.RenderAsync(clip, 0, 168, 96);
        using var oneAndAHalfX = await CaptionPreview.RenderAsync(clip, 0, 252, 144);

        Assert.Equal(168, oneX!.Width);
        Assert.Equal(96, oneX.Height);
        Assert.Equal(252, oneAndAHalfX!.Width);
        Assert.Equal(144, oneAndAHalfX.Height);
    }

    [Fact]
    public async Task ThePreviewNeverAsksForMediaFrames()
    {
        // A text-only preview timeline must not touch a frame source. If it ever does, the throwing
        // source turns a silent wrong-pixels bug into a loud one.
        var clip = CaptionPreview.BuildClip(
            CaptionPreview.SampleText, Style(), CaptionPreview.GalleryTransform(), Anim("wordSlide"));

        var frames = CaptionPreview.LoopFrames("wordSlide");
        var rendered = 0;
        for (var f = 0; f < frames; f += 6)
        {
            // Early frames of a per-word preset legitimately draw nothing — every word is still at
            // zero opacity — so the assertion is that no frame source is touched, not that every
            // frame produces pixels.
            using var output = await CaptionPreview.RenderAsync(clip, f, 200, 80);
            if (output is not null) rendered++;
        }
        Assert.True(rendered > 0, "the preview must produce pixels once its words arrive");
    }

    [Fact]
    public async Task RenderRejectsANonPositiveSize()
    {
        var clip = CaptionPreview.BuildClip(
            CaptionPreview.GallerySample, Style(), CaptionPreview.GalleryTransform(), null);

        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(
            () => CaptionPreview.RenderAsync(clip, 0, 0, 96));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(
            () => CaptionPreview.RenderAsync(clip, 0, 168, 0));
    }

    private sealed class NeverFrameSource : IFrameSource
    {
        public Task<VideoFrame> GetFrameAsync(
            string path, double sourceSeconds, CancellationToken cancellationToken = default)
            => throw new FileNotFoundException(path);
    }
}
