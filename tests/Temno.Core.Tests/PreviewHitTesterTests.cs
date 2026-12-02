using Temno.Core.Editing;
using Temno.Core.IO;
using Temno.Core.Models;
using Temno.Core.Preview;
using Xunit;

namespace Temno.Core.Tests;

public sealed class PreviewHitTesterTests
{
    private static Timeline MakeTimeline(int width = 1920, int height = 1080, int fps = 30, params Track[] tracks)
    {
        var timeline = new Timeline { Width = width, Height = height, Fps = fps };
        timeline.Tracks.AddRange(tracks);
        return timeline;
    }

    private static Clip MakeClip(
        string id,
        ClipType mediaType = ClipType.video,
        int startFrame = 0,
        int durationFrames = 100,
        Transform? transform = null,
        Crop? crop = null,
        double opacity = 1.0,
        string mediaRef = "",
        string? textContent = null)
    {
        return new Clip
        {
            Id = id,
            MediaType = mediaType,
            SourceClipType = mediaType,
            StartFrame = startFrame,
            DurationFrames = durationFrames,
            Transform = transform ?? new Transform(),
            Crop = crop ?? new Crop(),
            Opacity = opacity,
            MediaRef = mediaRef,
            TextContent = textContent,
        };
    }

    // ------------------------------------------------------------------ LetterboxRect

    [Fact]
    public void LetterboxRect_PillarboxesWideViewportFor16x9Canvas()
    {
        // Viewport 2000×1000 (aspect 2.0) vs 16:9 canvas (aspect 1.777...) -> pillarboxed horizontally.
        var rect = PreviewHitTester.LetterboxRect(2000, 1000, 1920, 1080);

        var expectedW = 1000.0 * (1920.0 / 1080.0);
        Assert.False(rect.IsEmpty);
        Assert.Equal(expectedW, rect.Width, precision: 6);
        Assert.Equal(1000.0, rect.Height, precision: 6);
        Assert.Equal((2000.0 - expectedW) / 2.0, rect.X, precision: 6);
        Assert.Equal(0.0, rect.Y, precision: 6);
    }

    [Fact]
    public void LetterboxRect_LetterboxesTallViewportFor16x9Canvas()
    {
        // Viewport 1000×1000 (aspect 1.0) vs 16:9 canvas -> letterboxed vertically.
        var rect = PreviewHitTester.LetterboxRect(1000, 1000, 1920, 1080);

        var expectedH = 1000.0 / (1920.0 / 1080.0);
        Assert.False(rect.IsEmpty);
        Assert.Equal(1000.0, rect.Width, precision: 6);
        Assert.Equal(expectedH, rect.Height, precision: 6);
        Assert.Equal(0.0, rect.X, precision: 6);
        Assert.Equal((1000.0 - expectedH) / 2.0, rect.Y, precision: 6);
    }

    [Fact]
    public void LetterboxRect_PortraitCanvasInWideViewport_PillarboxesCentered()
    {
        // 9:16 portrait canvas (1080×1920) inside 1600×900 viewport.
        var rect = PreviewHitTester.LetterboxRect(1600, 900, 1080, 1920);

        var expectedW = 900.0 * (1080.0 / 1920.0);
        Assert.Equal(expectedW, rect.Width, precision: 6);
        Assert.Equal(900.0, rect.Height, precision: 6);
        Assert.Equal((1600.0 - expectedW) / 2.0, rect.X, precision: 6);
        Assert.Equal(0.0, rect.Y, precision: 6);
    }

    [Theory]
    [InlineData(0, 500, 1.77)]
    [InlineData(500, 0, 1.77)]
    [InlineData(-10, 500, 1.77)]
    [InlineData(500, 500, 0)]
    [InlineData(double.NaN, 500, 1.77)]
    [InlineData(500, double.PositiveInfinity, 1.77)]
    public void LetterboxRect_InvalidInputsReturnEmpty(double viewW, double viewH, double aspect)
    {
        Assert.True(PreviewHitTester.LetterboxRect(viewW, viewH, aspect).IsEmpty);
    }

    [Fact]
    public void HitTest_ReturnsNullInLetterboxBars_EvenForOversizedClip()
    {
        // Oversized clip extending past [0,1] must not be hit in the black letterbox bars.
        var clip = MakeClip("wide", transform: new Transform { CenterX = 0.5, CenterY = 0.5, Width = 2.0, Height = 2.0 });
        var timeline = MakeTimeline(1920, 1080, 30, new Track { Type = ClipType.video, Clips = [clip] });

        // Viewport 1000×1000 -> letterbox Y spans [218.75, 781.25].
        Assert.Null(PreviewHitTester.HitTest(timeline, 10, viewX: 500, viewY: 100, viewWidth: 1000, viewHeight: 1000));
        Assert.Null(PreviewHitTester.HitTest(timeline, 10, viewX: 500, viewY: 900, viewWidth: 1000, viewHeight: 1000));
        Assert.Equal("wide", PreviewHitTester.HitTest(timeline, 10, viewX: 500, viewY: 500, viewWidth: 1000, viewHeight: 1000));
    }

    // ------------------------------------------------------------------ Track z-order & text over media

    [Fact]
    public void HitTest_LowerTrackIndexWinsForMedia()
    {
        var top = MakeClip("top", transform: new Transform { CenterX = 0.5, CenterY = 0.5, Width = 0.4, Height = 0.4 });
        var bottom = MakeClip("bottom", transform: new Transform { CenterX = 0.5, CenterY = 0.5, Width = 1.0, Height = 1.0 });
        var timeline = MakeTimeline(1000, 1000, 30,
            new Track { Type = ClipType.video, Clips = [top] },
            new Track { Type = ClipType.video, Clips = [bottom] });

        // Center hits Track 0 ("top"); corner outside Track 0 hits Track 1 ("bottom").
        Assert.Equal("top", PreviewHitTester.HitTest(timeline, 10, 500, 500, 1000, 1000));
        Assert.Equal("bottom", PreviewHitTester.HitTest(timeline, 10, 100, 100, 1000, 1000));
    }

    [Fact]
    public void HitTest_TextDrawsAboveAllMedia_RegardlessOfTrackIndex()
    {
        // Media is on Track 0, text is on Track 1 -> Windows AppendTextLayers renders text ABOVE media.
        var video = MakeClip("video-top-track", ClipType.video, transform: new Transform { CenterX = 0.5, CenterY = 0.5, Width = 1.0, Height = 1.0 });
        var text = MakeClip("text-lower-track", ClipType.text,
            transform: new Transform { CenterX = 0.5, CenterY = 0.5, Width = 0.3, Height = 0.2 },
            textContent: "Hello");
        var timeline = MakeTimeline(1000, 1000, 30,
            new Track { Type = ClipType.video, Clips = [video] },
            new Track { Type = ClipType.video, Clips = [text] });

        Assert.Equal("text-lower-track", PreviewHitTester.HitTest(timeline, 10, 500, 500, 1000, 1000));
        // Outside text box falls through to the video underneath.
        Assert.Equal("video-top-track", PreviewHitTester.HitTest(timeline, 10, 100, 100, 1000, 1000));
    }

    [Fact]
    public void HitTest_LowerTrackIndexWinsForText_MatchingWindowsAppendTextLayers()
    {
        // Windows AppendTextLayers iterates trackIndex from Count-1 down to 0, so Tracks[0] is topmost.
        var upperText = MakeClip("text-track-0", ClipType.text,
            transform: new Transform { CenterX = 0.5, CenterY = 0.5, Width = 0.4, Height = 0.2 },
            textContent: "Top");
        var lowerText = MakeClip("text-track-1", ClipType.text,
            transform: new Transform { CenterX = 0.5, CenterY = 0.5, Width = 0.8, Height = 0.4 },
            textContent: "Bottom");
        var timeline = MakeTimeline(1000, 1000, 30,
            new Track { Type = ClipType.video, Clips = [upperText] },
            new Track { Type = ClipType.video, Clips = [lowerText] });

        Assert.Equal("text-track-0", PreviewHitTester.HitTest(timeline, 10, 500, 500, 1000, 1000));
        Assert.Equal("text-track-1", PreviewHitTester.HitTest(timeline, 10, 200, 500, 1000, 1000));
    }

    [Fact]
    public void HitTest_SameTrackTextOverlap_LaterClipInListWins()
    {
        // Within a single track, AppendTextLayers draws track.Clips forward, so later clip draws on top.
        var first = MakeClip("text-first", ClipType.text,
            transform: new Transform { CenterX = 0.5, CenterY = 0.5, Width = 0.5, Height = 0.2 },
            textContent: "First");
        var second = MakeClip("text-second", ClipType.text,
            transform: new Transform { CenterX = 0.5, CenterY = 0.5, Width = 0.5, Height = 0.2 },
            textContent: "Second");
        var timeline = MakeTimeline(1000, 1000, 30,
            new Track { Type = ClipType.video, Clips = [first, second] });

        Assert.Equal("text-second", PreviewHitTester.HitTest(timeline, 10, 500, 500, 1000, 1000));
    }

    // ------------------------------------------------------------------ Skip rules

    [Fact]
    public void HitTest_SkipsAudioHiddenLockedTransparentEmptyTextAndFullyCropped()
    {
        var audio = MakeClip("audio", ClipType.audio);
        var hidden = MakeClip("hidden");
        var locked = MakeClip("locked");
        var transparentExact = MakeClip("transparent-001", opacity: 0.01);
        var transparentFadeIn = MakeClip("fade-in-0", startFrame: 10, durationFrames: 50, opacity: 1.0);
        transparentFadeIn.FadeInFrames = 10; // frame 10 -> FadeMultiplier == 0
        var emptyText = MakeClip("empty-text", ClipType.text, textContent: "");
        var nullText = MakeClip("null-text", ClipType.text, textContent: null);
        var fullyCroppedH = MakeClip("cropped-h", crop: new Crop { Left = 0.6, Right = 0.4 });
        var fullyCroppedV = MakeClip("cropped-v", crop: new Crop { Top = 0.5, Bottom = 0.5 });
        var visible = MakeClip("visible-bottom", opacity: 0.02);

        var timeline = MakeTimeline(1000, 1000, 30,
            new Track { Type = ClipType.audio, Clips = [audio] },
            new Track { Type = ClipType.video, Hidden = true, Clips = [hidden] },
            new Track { Type = ClipType.video, Locked = true, Clips = [locked] },
            new Track { Type = ClipType.video, Clips = [transparentExact] },
            new Track { Type = ClipType.video, Clips = [transparentFadeIn] },
            new Track { Type = ClipType.video, Clips = [emptyText] },
            new Track { Type = ClipType.video, Clips = [nullText] },
            new Track { Type = ClipType.video, Clips = [fullyCroppedH] },
            new Track { Type = ClipType.video, Clips = [fullyCroppedV] },
            new Track { Type = ClipType.video, Clips = [visible] });

        Assert.Equal("visible-bottom", PreviewHitTester.HitTest(timeline, 10, 500, 500, 1000, 1000));

        // Verify TryGetOverlayBox returns null for every skipped clip.
        Assert.Null(PreviewHitTester.TryGetOverlayBox(timeline, "audio", 10, 1000, 1000));
        Assert.Null(PreviewHitTester.TryGetOverlayBox(timeline, "hidden", 10, 1000, 1000));
        Assert.Null(PreviewHitTester.TryGetOverlayBox(timeline, "locked", 10, 1000, 1000));
        Assert.Null(PreviewHitTester.TryGetOverlayBox(timeline, "transparent-001", 10, 1000, 1000));
        Assert.Null(PreviewHitTester.TryGetOverlayBox(timeline, "fade-in-0", 10, 1000, 1000));
        Assert.Null(PreviewHitTester.TryGetOverlayBox(timeline, "empty-text", 10, 1000, 1000));
        Assert.Null(PreviewHitTester.TryGetOverlayBox(timeline, "null-text", 10, 1000, 1000));
        Assert.Null(PreviewHitTester.TryGetOverlayBox(timeline, "cropped-h", 10, 1000, 1000));
        Assert.Null(PreviewHitTester.TryGetOverlayBox(timeline, "cropped-v", 10, 1000, 1000));
        Assert.NotNull(PreviewHitTester.TryGetOverlayBox(timeline, "visible-bottom", 10, 1000, 1000));
    }

    [Fact]
    public void HitTest_SkipsLockedTextTrackAndFallsThroughToUnlockedMedia()
    {
        var lockedText = MakeClip("locked-text", ClipType.text, textContent: "Watermark");
        var unlockedVideo = MakeClip("bg-video", ClipType.video);
        var timeline = MakeTimeline(1000, 1000, 30,
            new Track { Type = ClipType.video, Locked = true, Clips = [lockedText] },
            new Track { Type = ClipType.video, Clips = [unlockedVideo] });

        Assert.Equal("bg-video", PreviewHitTester.HitTest(timeline, 10, 500, 500, 1000, 1000));
        Assert.Null(PreviewHitTester.TryGetOverlayBox(timeline, "locked-text", 10, 1000, 1000));
    }

    [Fact]
    public void HitTest_SkipsSameTrackOccludedClip_MatchingTimelineFrameResolverOverlapRule()
    {
        // Clip A [0, 100) sits on the left half; Clip B [50, 150) overlaps A on the same track and sits on the right half.
        // Per TimelineFrameResolver.VisibleClipAt, B starts before A ends so B is occluded/skipped completely!
        var clipA = MakeClip("clip-a", startFrame: 0, durationFrames: 100,
            transform: new Transform { CenterX = 0.25, CenterY = 0.5, Width = 0.4, Height = 0.8 });
        var clipB = MakeClip("clip-b", startFrame: 50, durationFrames: 100,
            transform: new Transform { CenterX = 0.75, CenterY = 0.5, Width = 0.4, Height = 0.8 });
        var timeline = MakeTimeline(1000, 1000, 30,
            new Track { Type = ClipType.video, Clips = [clipB, clipA] }); // intentionally unsorted list order

        // At frame 60: A is visible on left; B is occluded on right.
        Assert.Equal("clip-a", PreviewHitTester.HitTest(timeline, 60, 250, 500, 1000, 1000));
        Assert.Null(PreviewHitTester.HitTest(timeline, 60, 750, 500, 1000, 1000));
        Assert.Null(PreviewHitTester.TryGetOverlayBox(timeline, "clip-b", 60, 1000, 1000));

        // Even at frame 120 (after A ends), TimelineFrameResolver still skips B because B.StartFrame < A.EndFrame.
        Assert.Null(PreviewHitTester.HitTest(timeline, 120, 750, 500, 1000, 1000));
        Assert.Null(PreviewHitTester.TryGetOverlayBox(timeline, "clip-b", 120, 1000, 1000));
    }

    [Fact]
    public void HitTest_SkipsClipOutsidePlayheadFrame_HalfOpenEndExclusive()
    {
        var clip = MakeClip("c1", startFrame: 10, durationFrames: 20); // [10, 30)
        var timeline = MakeTimeline(1000, 1000, 30, new Track { Type = ClipType.video, Clips = [clip] });

        Assert.Null(PreviewHitTester.HitTest(timeline, 9, 500, 500, 1000, 1000));
        Assert.Equal("c1", PreviewHitTester.HitTest(timeline, 10, 500, 500, 1000, 1000));
        Assert.Equal("c1", PreviewHitTester.HitTest(timeline, 29, 500, 500, 1000, 1000));
        Assert.Null(PreviewHitTester.HitTest(timeline, 30, 500, 500, 1000, 1000));
        Assert.Null(PreviewHitTester.TryGetOverlayBox(timeline, "c1", 30, 1000, 1000));
    }

    // ------------------------------------------------------------------ Aspect-fitted media (ClipPlacement.FitInBox)

    [Fact]
    public void HitTest_UsesClipPlacementFitInBox_ForPortraitMediaInLandscapeCanvas()
    {
        // Portrait 1080×1920 image placed with full-canvas 1×1 box on 1920×1080 canvas.
        // FitInBox shrinks rendered width to (1080 * (1080/1920)) / 1920 = 0.31640625, centered at 0.5 -> X in [0.3418, 0.6582].
        var portrait = MakeClip("portrait", ClipType.image, mediaRef: "asset-portrait");
        var bg = MakeClip("bg", ClipType.video, mediaRef: "asset-bg");
        var timeline = MakeTimeline(1920, 1080, 30,
            new Track { Type = ClipType.video, Clips = [portrait] },
            new Track { Type = ClipType.video, Clips = [bg] });

        var manifest = new MediaManifest
        {
            Entries =
            [
                new MediaManifestEntry { Id = "asset-portrait", Type = ClipType.image, SourceWidth = 1080, SourceHeight = 1920 },
                new MediaManifestEntry { Id = "asset-bg", Type = ClipType.video, SourceWidth = 1920, SourceHeight = 1080 },
            ],
        };
        var sourceSize = PreviewHitTester.CreateSourceSizeResolver(manifest);

        // Center (x=960) hits portrait; left margin (x=200, normalized 0.104 < 0.3418) misses portrait and hits bg!
        Assert.Equal("portrait", PreviewHitTester.HitTest(timeline, 10, 960, 540, 1920, 1080, sourceSize));
        Assert.Equal("bg", PreviewHitTester.HitTest(timeline, 10, 200, 540, 1920, 1080, sourceSize));

        var box = PreviewHitTester.TryGetOverlayBox(timeline, "portrait", 10, 1920, 1080, sourceSize);
        Assert.NotNull(box);
        var expectedNormW = 1080.0 * (1080.0 / 1920.0) / 1920.0;
        Assert.Equal(expectedNormW, box.Value.EffectiveWidth, precision: 6);
        Assert.Equal(1.0, box.Value.EffectiveHeight, precision: 6);
        Assert.Equal(expectedNormW * 1920.0, box.Value.Width, precision: 4);
        Assert.Equal(1080.0, box.Value.Height, precision: 4);
    }

    // ------------------------------------------------------------------ Rotation, Flips, and Crop

    [Fact]
    public void HitTest_Rotation_UsesInverseRotatedLocalCheck()
    {
        // Wide horizontal bar: 0.6 × 0.1 centered at (0.5, 0.5), rotated 90° clockwise -> becomes vertical 0.1 × 0.6!
        var rotated = MakeClip("bar", transform: new Transform
        {
            CenterX = 0.5,
            CenterY = 0.5,
            Width = 0.6,
            Height = 0.1,
            Rotation = 90.0,
        });
        var timeline = MakeTimeline(1000, 1000, 30, new Track { Type = ClipType.video, Clips = [rotated] });

        // Point at (700, 500) would hit unrotated horizontal bar, but misses when rotated 90°.
        Assert.Null(PreviewHitTester.HitTest(timeline, 10, 700, 500, 1000, 1000));
        // Point at (500, 700) misses unrotated horizontal bar, but hits when rotated 90°.
        Assert.Equal("bar", PreviewHitTester.HitTest(timeline, 10, 500, 700, 1000, 1000));

        var box = PreviewHitTester.TryGetOverlayBox(timeline, "bar", 10, 1000, 1000);
        Assert.NotNull(box);
        Assert.Equal(90.0, box.Value.RotationDegrees, precision: 6);
        Assert.False(box.Value.ContainsViewPoint(700, 500));
        Assert.True(box.Value.ContainsViewPoint(500, 700));
    }

    [Fact]
    public void HitTest_CropWithoutFlip_OnlyHitsVisibleCroppedRegion()
    {
        // Full-frame clip cropped 50% from left -> visible region is right half [0.5, 1.0].
        var cropped = MakeClip("cropped", crop: new Crop { Left = 0.5 });
        var timeline = MakeTimeline(1000, 1000, 30, new Track { Type = ClipType.video, Clips = [cropped] });

        Assert.Null(PreviewHitTester.HitTest(timeline, 10, 250, 500, 1000, 1000));
        Assert.Equal("cropped", PreviewHitTester.HitTest(timeline, 10, 750, 500, 1000, 1000));

        var box = PreviewHitTester.TryGetOverlayBox(timeline, "cropped", 10, 1000, 1000);
        Assert.NotNull(box);
        Assert.Equal(750.0, box.Value.CenterX, precision: 4);
        Assert.Equal(500.0, box.Value.Width, precision: 4);
        Assert.Equal(0.25, box.Value.VisualCenterOffsetX, precision: 6);
        Assert.Equal(0.0, box.Value.VisualCenterOffsetY, precision: 6);
    }

    [Fact]
    public void HitTest_HorizontalAndVerticalFlips_MirrorCroppedRegion_MatchingWindowsCompositor()
    {
        // Source crop keeps right-bottom quadrant: Left=0.5, Top=0.5 -> source [0.5..1.0] × [0.5..1.0].
        // With FlipHorizontal=true and FlipVertical=true, visible pixels draw in the TOP-LEFT quadrant [0.0..0.5] × [0.0..0.5]!
        var flipped = MakeClip("flipped-cropped",
            transform: new Transform { FlipHorizontal = true, FlipVertical = true },
            crop: new Crop { Left = 0.5, Top = 0.5 });
        var timeline = MakeTimeline(1000, 1000, 30, new Track { Type = ClipType.video, Clips = [flipped] });

        // Top-left hits; bottom-right, top-right, bottom-left all miss.
        Assert.Equal("flipped-cropped", PreviewHitTester.HitTest(timeline, 10, 250, 250, 1000, 1000));
        Assert.Null(PreviewHitTester.HitTest(timeline, 10, 750, 750, 1000, 1000));
        Assert.Null(PreviewHitTester.HitTest(timeline, 10, 750, 250, 1000, 1000));
        Assert.Null(PreviewHitTester.HitTest(timeline, 10, 250, 750, 1000, 1000));

        // Verify exact agreement with ClipPlacement.VisibleRegion when source dimensions are known.
        var boxWithDims = PreviewHitTester.TryGetOverlayBox(
            timeline, "flipped-cropped", 10, 1000, 1000, _ => (1000, 1000));
        Assert.NotNull(boxWithDims);
        Assert.Equal(250.0, boxWithDims.Value.CenterX, precision: 4);
        Assert.Equal(250.0, boxWithDims.Value.CenterY, precision: 4);
        Assert.Equal(500.0, boxWithDims.Value.Width, precision: 4);
        Assert.Equal(500.0, boxWithDims.Value.Height, precision: 4);
        Assert.True(boxWithDims.Value.ContainsViewPoint(250, 250));
        Assert.False(boxWithDims.Value.ContainsViewPoint(750, 750));
    }

    [Fact]
    public void HitTest_RotationWithFlipAndCrop_RotatesMirroredRegionClockwise()
    {
        // Crop.Left = 0.5 keeps right half; FlipHorizontal mirrors it to left half (-0.25 X before rotation).
        // Rotating +90° clockwise maps (-0.25, 0) to (0, -0.25) -> TOP half of canvas!
        var clip = MakeClip("rot-flip-crop",
            transform: new Transform { Rotation = 90.0, FlipHorizontal = true },
            crop: new Crop { Left = 0.5 });
        var timeline = MakeTimeline(1000, 1000, 30, new Track { Type = ClipType.video, Clips = [clip] });

        Assert.Equal("rot-flip-crop", PreviewHitTester.HitTest(timeline, 10, 500, 250, 1000, 1000));
        Assert.Null(PreviewHitTester.HitTest(timeline, 10, 500, 750, 1000, 1000));
    }

    [Fact]
    public void HitTest_TextClipSupportsRotationAndCrop()
    {
        var text = MakeClip("rot-text", ClipType.text,
            transform: new Transform { CenterX = 0.5, CenterY = 0.5, Width = 0.6, Height = 0.1, Rotation = 90.0 },
            crop: new Crop { Left = 0.5 }, // right half before rotation -> bottom half after +90° CW rotation
            textContent: "Rotated Title");
        var timeline = MakeTimeline(1000, 1000, 30, new Track { Type = ClipType.video, Clips = [text] });

        // Bottom arm of the rotated text hits; top arm (cropped off) and horizontal arm miss.
        Assert.Equal("rot-text", PreviewHitTester.HitTest(timeline, 10, 500, 650, 1000, 1000));
        Assert.Null(PreviewHitTester.HitTest(timeline, 10, 500, 350, 1000, 1000));
        Assert.Null(PreviewHitTester.HitTest(timeline, 10, 650, 500, 1000, 1000));
    }

    // ------------------------------------------------------------------ Keyframed TransformAt / CropAt / OpacityAt

    [Fact]
    public void HitTest_AccountsForKeyframedPositionScaleRotationAndCrop()
    {
        var clip = MakeClip("anim", startFrame: 0, durationFrames: 100,
            transform: new Transform { CenterX = 0.2, CenterY = 0.5, Width = 0.2, Height = 0.2 });

        // PositionTrack stores top-left: at frame 0 -> (0.1, 0.4) [center 0.2, 0.5]; at frame 100 -> (0.7, 0.4) [center 0.8, 0.5].
        clip.PositionTrack = new KeyframeTrack<AnimPair>
        {
            Keyframes =
            [
                new Keyframe<AnimPair> { Frame = 0, Value = new AnimPair(0.1, 0.4), InterpolationOut = Interpolation.linear },
                new Keyframe<AnimPair> { Frame = 100, Value = new AnimPair(0.7, 0.4), InterpolationOut = Interpolation.linear },
            ],
        };
        // OpacityTrack drops to 0 at frame 100.
        clip.OpacityTrack = new KeyframeTrack<double>
        {
            Keyframes =
            [
                new Keyframe<double> { Frame = 0, Value = 1.0, InterpolationOut = Interpolation.linear },
                new Keyframe<double> { Frame = 90, Value = 1.0, InterpolationOut = Interpolation.linear },
                new Keyframe<double> { Frame = 99, Value = 0.0, InterpolationOut = Interpolation.linear },
            ],
        };

        var timeline = MakeTimeline(1000, 1000, 30, new Track { Type = ClipType.video, Clips = [clip] });

        // Frame 0: centered at (200, 500).
        Assert.Equal("anim", PreviewHitTester.HitTest(timeline, 0, 200, 500, 1000, 1000));
        Assert.Null(PreviewHitTester.HitTest(timeline, 0, 500, 500, 1000, 1000));

        // Frame 50: halfway -> centered at (500, 500).
        Assert.Null(PreviewHitTester.HitTest(timeline, 50, 200, 500, 1000, 1000));
        Assert.Equal("anim", PreviewHitTester.HitTest(timeline, 50, 500, 500, 1000, 1000));

        // Frame 99: opacity == 0 -> skipped.
        Assert.Null(PreviewHitTester.HitTest(timeline, 99, 794, 500, 1000, 1000));
    }

    [Fact]
    public void HitTest_AccountsForKeyframedScaleRotationAndCropTracks()
    {
        var clip = MakeClip("anim-all", startFrame: 0, durationFrames: 100,
            transform: new Transform { CenterX = 0.5, CenterY = 0.5, Width = 0.6, Height = 0.1, Rotation = 0 });

        // ScaleTrack: at frame 0 -> (0.6, 0.1), at frame 100 -> (0.8, 0.2).
        clip.ScaleTrack = new KeyframeTrack<AnimPair>
        {
            Keyframes =
            [
                new Keyframe<AnimPair> { Frame = 0, Value = new AnimPair(0.6, 0.1), InterpolationOut = Interpolation.linear },
                new Keyframe<AnimPair> { Frame = 100, Value = new AnimPair(0.8, 0.2), InterpolationOut = Interpolation.linear },
            ],
        };
        // RotationTrack: 0° at frame 0 -> 90° CW at frame 50.
        clip.RotationTrack = new KeyframeTrack<double>
        {
            Keyframes =
            [
                new Keyframe<double> { Frame = 0, Value = 0.0, InterpolationOut = Interpolation.linear },
                new Keyframe<double> { Frame = 50, Value = 90.0, InterpolationOut = Interpolation.linear },
            ],
        };
        // CropTrack: uncropped at frame 0 -> Left=0.5 at frame 50 -> fully cropped at frame 90.
        clip.CropTrack = new KeyframeTrack<Crop>
        {
            Keyframes =
            [
                new Keyframe<Crop> { Frame = 0, Value = new Crop(), InterpolationOut = Interpolation.linear },
                new Keyframe<Crop> { Frame = 50, Value = new Crop { Left = 0.5 }, InterpolationOut = Interpolation.linear },
                new Keyframe<Crop> { Frame = 90, Value = new Crop { Left = 0.5, Right = 0.5 }, InterpolationOut = Interpolation.linear },
            ],
        };

        var timeline = MakeTimeline(1000, 1000, 30, new Track { Type = ClipType.video, Clips = [clip] });

        // Frame 0: horizontal 0.6×0.1 uncropped -> left arm (300, 500) hits; bottom arm (500, 700) misses.
        Assert.Equal("anim-all", PreviewHitTester.HitTest(timeline, 0, 300, 500, 1000, 1000));
        Assert.Null(PreviewHitTester.HitTest(timeline, 0, 500, 700, 1000, 1000));

        // Frame 50: size (0.7, 0.15), rotated 90° CW, Left=0.5 keeps source right half -> bottom vertical arm [500..850] hits, top arm misses!
        Assert.Equal("anim-all", PreviewHitTester.HitTest(timeline, 50, 500, 700, 1000, 1000));
        Assert.Null(PreviewHitTester.HitTest(timeline, 50, 500, 300, 1000, 1000));
        Assert.Null(PreviewHitTester.HitTest(timeline, 50, 300, 500, 1000, 1000));

        // Frame 90: Left=0.5, Right=0.5 -> fully cropped -> skipped!
        Assert.Null(PreviewHitTester.HitTest(timeline, 90, 500, 500, 1000, 1000));
        Assert.Null(PreviewHitTester.TryGetOverlayBox(timeline, "anim-all", 90, 1000, 1000));
    }

    // ------------------------------------------------------------------ Nested sequences

    [Fact]
    public void HitTest_NestedSequence_ResolvesDimensionsViaTimelineLookupAndFitsAspect()
    {
        var nested = new Timeline { Id = "seq-portrait", Width = 1080, Height = 1920, Fps = 30 };
        var seqClip = MakeClip("seq-clip", ClipType.sequence, mediaRef: "seq-portrait",
            transform: new Transform { CenterX = 0.5, CenterY = 0.5, Width = 1.0, Height = 1.0 });
        var parent = MakeTimeline(1920, 1080, 30, new Track { Type = ClipType.video, Clips = [seqClip] });

        var manifest = new MediaManifest();
        var resolver = new MediaResolver(() => manifest, () => null);
        var sourceSize = PreviewHitTester.CreateSourceSizeResolver(
            resolver,
            id => id == nested.Id ? nested : null);

        // Inside fitted 9:16 strip at center -> hit; outside in horizontal pillar area -> miss.
        Assert.Equal("seq-clip", PreviewHitTester.HitTest(parent, 10, 960, 540, 1920, 1080, sourceSize));
        Assert.Null(PreviewHitTester.HitTest(parent, 10, 200, 540, 1920, 1080, sourceSize));

        var box = PreviewHitTester.TryGetOverlayBox(parent, "seq-clip", 10, 1920, 1080, sourceSize);
        Assert.NotNull(box);
        Assert.Equal(1080.0 * (1080.0 / 1920.0) / 1920.0, box.Value.EffectiveWidth, precision: 6);
        Assert.Equal(1.0, box.Value.EffectiveHeight, precision: 6);
    }

    [Fact]
    public void HitTest_NestedSequence_WorksEvenWhenOnlyMediaTypeIsSequence()
    {
        // Regression guard: ClipRefit.SourceSize only checks SourceClipType == sequence,
        // while TimelineFrameRenderer checks MediaType == sequence; our resolver handles both.
        var nested = new Timeline { Id = "seq-square", Width = 1000, Height = 1000, Fps = 30 };
        var seqClip = new Clip
        {
            Id = "seq-only-mediatype",
            MediaType = ClipType.sequence,
            SourceClipType = ClipType.video, // deliberately differs
            MediaRef = "seq-square",
            StartFrame = 0,
            DurationFrames = 60,
        };
        var parent = MakeTimeline(2000, 1000, 30, new Track { Type = ClipType.video, Clips = [seqClip] });

        var sourceSize = PreviewHitTester.CreateSourceSizeResolver(
            (MediaManifest?)null,
            id => id == nested.Id ? nested : null);

        // 1:1 square inside 2:1 landscape canvas -> centered width 0.5 -> X in [500, 1500].
        Assert.Equal("seq-only-mediatype", PreviewHitTester.HitTest(parent, 10, 1000, 500, 2000, 1000, sourceSize));
        Assert.Null(PreviewHitTester.HitTest(parent, 10, 200, 500, 2000, 1000, sourceSize));
    }

    [Fact]
    public void HitTest_AndTryGetOverlayBox_AgreeAtEverySamplePoint()
    {
        // Complex clip: letterboxed viewport + aspect-fitted portrait media + crop + flip + rotation.
        var clip = MakeClip("complex", ClipType.image, mediaRef: "p",
            transform: new Transform
            {
                CenterX = 0.45,
                CenterY = 0.55,
                Width = 0.7,
                Height = 0.7,
                Rotation = 33.0,
                FlipHorizontal = true,
            },
            crop: new Crop { Left = 0.2, Top = 0.1, Right = 0.1, Bottom = 0.25 });
        var timeline = MakeTimeline(1920, 1080, 30, new Track { Type = ClipType.video, Clips = [clip] });
        Func<Clip, (int Width, int Height)?> sourceSize = _ => (1080, 1920);

        var box = PreviewHitTester.TryGetOverlayBox(timeline, "complex", 10, 1200, 900, sourceSize);
        Assert.NotNull(box);

        for (var y = 0; y <= 900; y += 30)
        for (var x = 0; x <= 1200; x += 30)
        {
            var hitId = PreviewHitTester.HitTest(timeline, 10, x, y, 1200, 900, sourceSize);
            var expected = box.Value.Letterbox.Contains(x, y) && box.Value.ContainsViewPoint(x, y)
                ? "complex"
                : null;
            Assert.Equal(expected, hitId);
        }
    }
}
