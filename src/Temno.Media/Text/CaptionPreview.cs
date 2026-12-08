using Temno.Core.Models;
using Temno.Media.Compositing;
using Temno.Media.Playback;

namespace Temno.Media.Text;

/// <summary>
/// Builds a throwaway caption clip and renders it through the **real** timeline renderer, so a
/// preview is the render rather than an imitation of it. Port of Mac
/// <c>MediaPanel/CaptionsTab/CaptionPreviewRender.swift</c>.
/// <para>
/// This lives in Temno.Media, not Temno.App, so the clip construction and loop policy are unit
/// testable without WinUI. The App layer wraps <see cref="RenderAsync"/> in a <c>WriteableBitmap</c>.
/// </para>
/// </summary>
public static class CaptionPreview
{
    /// <summary>Mac CaptionTab.previewText — the string the placement preview shows.</summary>
    public const string SampleText = "Captions will look like this";

    /// <summary>Mac CaptionPresetCell.sample — short enough to read in a gallery tile.</summary>
    public const string GallerySample = "Aa Bb Cc";

    /// <summary>Mac CaptionPreviewRender.loopFrames.</summary>
    public const int EntranceLoopFrames = 28;

    /// <summary>Mac CaptionPreviewRender.loopFrames for per-word presets, which need longer to read.</summary>
    public const int PerWordLoopFrames = 54;

    /// <summary>How many frames one preview loop runs for before repeating.</summary>
    public static int LoopFrames(string? preset)
        => TextAnimation.ModeOf(preset) == TextAnimation.RenderMode.PerWord
            ? PerWordLoopFrames
            : EntranceLoopFrames;

    /// <summary>Mac CaptionPresetCell.previewClip transform — fills most of a gallery tile.</summary>
    public static Transform GalleryTransform() => new()
    {
        CenterX = 0.5,
        CenterY = 0.5,
        Width = 0.92,
        Height = 0.55,
    };

    /// <summary>
    /// A synthetic text clip carrying the caption's content, style, placement and animation. It is
    /// never added to a project — it exists only to be handed to the renderer.
    /// </summary>
    public static Clip BuildClip(
        string content,
        TextStyle style,
        Transform transform,
        TextAnimation? animation,
        IReadOnlyList<WordTiming>? wordTimings = null)
    {
        ArgumentNullException.ThrowIfNull(style);
        ArgumentNullException.ThrowIfNull(transform);

        var duration = LoopFrames(animation?.Preset);
        var clip = new Clip
        {
            MediaRef = "",
            MediaType = ClipType.text,
            SourceClipType = ClipType.text,
            StartFrame = 0,
            DurationFrames = duration,
            Opacity = 1,
            TextContent = content ?? "",
            Transform = transform,
            TextStyle = System.Text.Json.JsonSerializer.SerializeToElement(style, JsonOptions.ForProject),
        };

        if (animation is { } anim && anim.Preset is not (null or "" or "none" or "off"))
        {
            clip.TextAnimation =
                System.Text.Json.JsonSerializer.SerializeToElement(anim, JsonOptions.ForProject);
            // Per-word presets need timings; without them TextAnimator falls back to an even split
            // across the loop, which is exactly what a preview wants.
            clip.WordTimings = wordTimings?.Select(w => w.Clone()).ToList();
        }

        return clip;
    }

    /// <summary>Default maximum pixel dimension for caption preview rasterization.</summary>
    public const int MaxRenderDimension = 4096;

    /// <summary>
    /// Minimum effective long edge for the full-canvas caption overlay so small preview panes do
    /// not push DirectWrite into its 8 px font floor and change line wrapping relative to export.
    /// </summary>
    public const int MinOverlayEffectiveLongEdge = 1280;

    /// <summary>
    /// Fallback effective long edge when the preview host has not completed layout yet.
    /// </summary>
    public const int FallbackOverlayEffectiveLongEdge = 1920;

    /// <summary>
    /// Scales a requested logical pixel size by <paramref name="rasterizationScale"/> and fits
    /// the result uniformly inside <paramref name="maxDimension"/> so clamping a large canvas
    /// (e.g. 3840×2160 at 150 %/200 % DPI) never distorts its aspect ratio into a square.
    /// </summary>
    public static (int Width, int Height) ComputeRenderPixels(
        int logicalWidth,
        int logicalHeight,
        double rasterizationScale,
        int maxDimension = MaxRenderDimension)
    {
        var w = Math.Max(1, logicalWidth);
        var h = Math.Max(1, logicalHeight);
        var scale = rasterizationScale > 0 && double.IsFinite(rasterizationScale) ? rasterizationScale : 1.0;
        var cap = Math.Max(1, maxDimension);

        var scaledW = w * scale;
        var scaledH = h * scale;
        var longest = Math.Max(scaledW, scaledH);
        if (longest > cap)
        {
            var fit = cap / longest;
            scaledW *= fit;
            scaledH *= fit;
        }

        return (
            Math.Clamp((int)Math.Round(scaledW), 1, cap),
            Math.Clamp((int)Math.Round(scaledH), 1, cap));
    }

    /// <summary>
    /// Computes the logical (DIP) pixel size for the preview canvas caption overlay so that
    /// multiplying by <paramref name="rasterizationScale"/> preserves the exact
    /// <paramref name="canvasWidth"/>:<paramref name="canvasHeight"/> aspect ratio and targets
    /// native display pixels without allocating oversized 4K×DPI buffers.
    /// </summary>
    public static (int Width, int Height) ComputeOverlayLogicalSize(
        int canvasWidth,
        int canvasHeight,
        double contentWidth,
        double contentHeight,
        double rasterizationScale,
        int maxDimension = MaxRenderDimension)
    {
        var cw = Math.Max(16, canvasWidth);
        var ch = Math.Max(16, canvasHeight);
        var scale = rasterizationScale > 0 && double.IsFinite(rasterizationScale) ? rasterizationScale : 1.0;
        var cap = Math.Max(16, maxDimension);
        var canvasLong = Math.Max(cw, ch);

        double targetEffectiveLong;
        if (contentWidth >= 16 && contentHeight >= 16
            && double.IsFinite(contentWidth) && double.IsFinite(contentHeight))
        {
            var displayPhysicalLong = Math.Max(contentWidth, contentHeight) * scale;
            var floorLong = Math.Min(canvasLong, MinOverlayEffectiveLongEdge);
            var ceilLong = Math.Min(cap, Math.Max(canvasLong, displayPhysicalLong));
            targetEffectiveLong = Math.Clamp(displayPhysicalLong, floorLong, ceilLong);
        }
        else
        {
            targetEffectiveLong = Math.Min(cap, Math.Min(canvasLong, FallbackOverlayEffectiveLongEdge));
        }

        var logicalLong = targetEffectiveLong / scale;
        var ratio = logicalLong / canvasLong;
        return (
            Math.Clamp((int)Math.Round(cw * ratio), 1, cap),
            Math.Clamp((int)Math.Round(ch * ratio), 1, cap));
    }

    /// <summary>
    /// Converts a straight-alpha RGBA or BGRA <see cref="VideoFrame"/> into premultiplied BGRA8
    /// bytes for WinUI <c>WriteableBitmap</c> presentation so transparent areas stay clear and
    /// anti-aliased edges / shadows / fade animations composite without halos.
    /// </summary>
    public static int ToPremultipliedBgra(VideoFrame frame, byte[] destination)
    {
        ArgumentNullException.ThrowIfNull(frame);
        ArgumentNullException.ThrowIfNull(destination);

        var length = Math.Min(checked(frame.Width * frame.Height * 4), Math.Min(frame.Data.Length, destination.Length));
        Array.Clear(destination, 0, length);

        var isBgra = string.Equals(frame.PixelFormat, "bgra", StringComparison.OrdinalIgnoreCase);
        var src = frame.Data;
        for (var i = 0; i + 3 < length; i += 4)
        {
            var a = src[i + 3];
            if (a == 0)
                continue;

            var b = isBgra ? src[i] : src[i + 2];
            var g = src[i + 1];
            var r = isBgra ? src[i + 2] : src[i];
            if (a == 255)
            {
                destination[i] = b;
                destination[i + 1] = g;
                destination[i + 2] = r;
                destination[i + 3] = 255;
            }
            else
            {
                destination[i] = (byte)((b * a + 127) / 255);
                destination[i + 1] = (byte)((g * a + 127) / 255);
                destination[i + 2] = (byte)((r * a + 127) / 255);
                destination[i + 3] = a;
            }
        }

        return length;
    }

    /// <summary>
    /// Renders one preview frame through <see cref="TimelineFrameRenderer"/> onto a transparent
    /// canvas (matching Mac <c>CaptionPreviewRender</c>), so the preview shares the exact text
    /// rasterizer, animation evaluator and placement math as export while letting underlying
    /// preview media show through untouched.
    /// </summary>
    /// <param name="frame">Frame within the loop; callers should pass <c>n % LoopFrames(preset)</c>.</param>
    public static Task<VideoFrame?> RenderAsync(
        Clip clip,
        int frame,
        int pixelWidth,
        int pixelHeight,
        int fps = 30,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(clip);
        if (pixelWidth <= 0) throw new ArgumentOutOfRangeException(nameof(pixelWidth));
        if (pixelHeight <= 0) throw new ArgumentOutOfRangeException(nameof(pixelHeight));

        var timeline = new Timeline
        {
            Fps = Math.Max(1, fps),
            Width = pixelWidth,
            Height = pixelHeight,
            Tracks = [new Track { Type = ClipType.video, Clips = [clip] }],
        };
        return RenderOnceAsync(timeline, frame, pixelWidth, pixelHeight, cancellationToken);
    }

    /// <summary>
    /// Renders through <see cref="TimelineFrameRenderer"/> using a transparent-canvas CPU
    /// compositor so caption overlays and gallery tiles never paint an opaque black box over
    /// preview media and never spin up short-lived D3D11 devices per preview frame.
    /// </summary>
    private static async Task<VideoFrame?> RenderOnceAsync(
        Timeline timeline, int frame, int pixelWidth, int pixelHeight, CancellationToken cancellationToken)
    {
        using var renderer = new TimelineFrameRenderer(
            TextOnlyFrameSource.Instance,
            compositor: CompositorFactory.CreateTransparent());
        return await renderer
            .RenderAsync(timeline, frame, pixelWidth, pixelHeight, cancellationToken)
            .ConfigureAwait(false);
    }

    /// <summary>
    /// A preview timeline holds one text clip and nothing that decodes, so any request for media
    /// frames is a bug rather than a condition to handle.
    /// </summary>
    private sealed class TextOnlyFrameSource : IFrameSource
    {
        public static readonly TextOnlyFrameSource Instance = new();

        public Task<VideoFrame> GetFrameAsync(
            string path, double sourceSeconds, CancellationToken cancellationToken = default)
            => throw new InvalidOperationException(
                "Caption previews render text only; nothing should ask this source for media frames.");
    }
}
