using Temno.Core.Editing;
using Temno.Core.IO;
using Temno.Core.Models;

namespace Temno.Core.Preview;

/// <summary>Axis-aligned rectangle in preview view space (DIPs, top-left origin).</summary>
public readonly record struct PreviewRect(double X, double Y, double Width, double Height)
{
    public static PreviewRect Empty => default;

    public double Right => X + Width;
    public double Bottom => Y + Height;
    public double CenterX => X + Width / 2.0;
    public double CenterY => Y + Height / 2.0;

    public bool IsEmpty => !(Width > 0) || !(Height > 0)
        || !double.IsFinite(X) || !double.IsFinite(Y)
        || !double.IsFinite(Width) || !double.IsFinite(Height);

    public bool Contains(double x, double y)
        => !IsEmpty
            && double.IsFinite(x) && double.IsFinite(y)
            && x >= X && x <= Right
            && y >= Y && y <= Bottom;
}

/// <summary>
/// Resolved view-space bounding box and normalized snapping extents for one visible clip at a frame.
/// Produced by the exact same geometry path as <see cref="PreviewHitTester.HitTest"/>, so the
/// rendered selection overlay and pointer hit-testing always agree.
/// </summary>
public readonly record struct PreviewOverlayBox(
    string ClipId,
    double CenterX,
    double CenterY,
    double Width,
    double Height,
    double RotationDegrees,
    PreviewRect Letterbox,
    double EffectiveWidth,
    double EffectiveHeight,
    double VisualCenterOffsetX,
    double VisualCenterOffsetY,
    double PlacedWidth = 0,
    double PlacedHeight = 0)
{
    public double Left => CenterX - Width / 2.0;
    public double Top => CenterY - Height / 2.0;

    /// <summary>
    /// Uncropped aspect-fitted normalized width (before <see cref="Crop"/>). Falls back to
    /// <see cref="EffectiveWidth"/> when constructed without explicit placed dimensions.
    /// </summary>
    public double BaseWidth => PlacedWidth > 0 && double.IsFinite(PlacedWidth) ? PlacedWidth : EffectiveWidth;

    /// <summary>
    /// Uncropped aspect-fitted normalized height (before <see cref="Crop"/>). Falls back to
    /// <see cref="EffectiveHeight"/> when constructed without explicit placed dimensions.
    /// </summary>
    public double BaseHeight => PlacedHeight > 0 && double.IsFinite(PlacedHeight) ? PlacedHeight : EffectiveHeight;

    /// <summary>
    /// True when (<paramref name="viewX"/>, <paramref name="viewY"/>) lies inside this rotated box.
    /// Positive <see cref="RotationDegrees"/> is clockwise in Y-down view space.
    /// </summary>
    public bool ContainsViewPoint(double viewX, double viewY)
    {
        if (!(Width > 0) || !(Height > 0)
            || !double.IsFinite(viewX) || !double.IsFinite(viewY)
            || !double.IsFinite(CenterX) || !double.IsFinite(CenterY))
        {
            return false;
        }

        var dx = viewX - CenterX;
        var dy = viewY - CenterY;
        double lx, ly;
        if (Math.Abs(RotationDegrees) > 1e-6 && double.IsFinite(RotationDegrees))
        {
            var rad = RotationDegrees * Math.PI / 180.0;
            var cos = Math.Cos(rad);
            var sin = Math.Sin(rad);
            lx = dx * cos + dy * sin;
            ly = -dx * sin + dy * cos;
        }
        else
        {
            lx = dx;
            ly = dy;
        }

        return Math.Abs(lx) <= Width / 2.0 && Math.Abs(ly) <= Height / 2.0;
    }
}

/// <summary>
/// Pure-math preview hit-testing and letterbox/clip-overlay geometry matching Windows
/// <c>TimelineFrameRenderer</c> draw order and <see cref="ClipPlacement"/> placement semantics.
/// </summary>
public static class PreviewHitTester
{
    /// <summary>Clips at or below this opacity are treated as invisible for hit-testing (Mac parity).</summary>
    public const double MinimumVisibleOpacity = 0.01;

    /// <summary>
    /// Computes where a Uniform-stretched canvas of <paramref name="canvasAspect"/> lands inside a
    /// preview viewport of <paramref name="viewWidth"/> × <paramref name="viewHeight"/>.
    /// Single source of truth shared with <c>PreviewHostControl</c>.
    /// </summary>
    public static PreviewRect LetterboxRect(double viewWidth, double viewHeight, double canvasAspect)
    {
        if (!(viewWidth > 0) || !(viewHeight > 0) || !(canvasAspect > 0)
            || !double.IsFinite(viewWidth) || !double.IsFinite(viewHeight) || !double.IsFinite(canvasAspect))
        {
            return PreviewRect.Empty;
        }

        if (viewWidth / viewHeight > canvasAspect)
        {
            var contentW = viewHeight * canvasAspect;
            return new PreviewRect((viewWidth - contentW) / 2.0, 0, contentW, viewHeight);
        }

        var contentH = viewWidth / canvasAspect;
        return new PreviewRect(0, (viewHeight - contentH) / 2.0, viewWidth, contentH);
    }

    /// <summary>
    /// Computes the letterbox rectangle for an integer canvas of
    /// <paramref name="canvasWidth"/> × <paramref name="canvasHeight"/>.
    /// </summary>
    public static PreviewRect LetterboxRect(double viewWidth, double viewHeight, int canvasWidth, int canvasHeight)
    {
        if (canvasWidth <= 0 || canvasHeight <= 0)
            return PreviewRect.Empty;
        return LetterboxRect(viewWidth, viewHeight, (double)canvasWidth / canvasHeight);
    }

    /// <summary>
    /// Builds a source-dimension lookup covering library media entries and nested sequences
    /// (matching both <see cref="Clip.MediaType"/> and <see cref="Clip.SourceClipType"/>).
    /// </summary>
    public static Func<Clip, (int Width, int Height)?> CreateSourceSizeResolver(
        MediaManifest? manifest,
        Func<string, Timeline?>? timelineLookup = null)
        => clip => ResolveSourceSize(
            clip,
            manifest is null
                ? null
                : id => manifest.Entries.FirstOrDefault(e => string.Equals(e.Id, id, StringComparison.Ordinal)),
            timelineLookup);

    /// <summary>
    /// Builds a live source-dimension lookup backed by <see cref="MediaResolver"/> and an optional
    /// nested-sequence lookup (such as <c>SessionTimelineLookup.For(session)</c>).
    /// </summary>
    public static Func<Clip, (int Width, int Height)?> CreateSourceSizeResolver(
        MediaResolver? resolver,
        Func<string, Timeline?>? timelineLookup = null)
        => clip => ResolveSourceSize(
            clip,
            resolver is null ? null : resolver.Entry,
            timelineLookup);

    /// <summary>
    /// Returns the clip id of the topmost visible, unlocked visual clip under
    /// (<paramref name="viewX"/>, <paramref name="viewY"/>) at <paramref name="frame"/>,
    /// or <c>null</c> when nothing is hit.
    /// </summary>
    public static string? HitTest(
        Timeline timeline,
        int frame,
        double viewX,
        double viewY,
        double viewWidth,
        double viewHeight,
        Func<Clip, (int Width, int Height)?>? sourceSize = null)
    {
        ArgumentNullException.ThrowIfNull(timeline);
        var letterbox = LetterboxRect(viewWidth, viewHeight, timeline.Width, timeline.Height);
        if (letterbox.IsEmpty || !letterbox.Contains(viewX, viewY))
            return null;

        // Pass 1: text layers draw above all media in TimelineFrameRenderer.AppendTextLayers.
        // Windows draws tracks from Tracks.Count-1 down to 0, and clips forward within a track,
        // so Tracks[0] is topmost and later clips in track.Clips draw above earlier ones.
        for (var trackIndex = 0; trackIndex < timeline.Tracks.Count; trackIndex++)
        {
            var track = timeline.Tracks[trackIndex];
            if (!IsInteractiveVisualTrack(track)) continue;

            for (var clipIndex = track.Clips.Count - 1; clipIndex >= 0; clipIndex--)
            {
                var clip = track.Clips[clipIndex];
                if (!IsVisibleTextClip(clip, frame)) continue;
                if (TryComputeClipBox(clip, isTextPass: true, timeline, frame, letterbox, sourceSize: null) is { } box
                    && box.ContainsViewPoint(viewX, viewY))
                {
                    return clip.Id;
                }
            }
        }

        // Pass 2: media/image/sequence/lottie layers. TimelineFrameResolver.Resolve draws
        // Tracks.Count-1 down to 0, using VisibleClipAt (overlap-occlusion rule) per track.
        for (var trackIndex = 0; trackIndex < timeline.Tracks.Count; trackIndex++)
        {
            var track = timeline.Tracks[trackIndex];
            if (!IsInteractiveVisualTrack(track)) continue;

            var clip = VisibleClipAt(track, frame);
            if (clip is null || !IsVisibleMediaClip(clip, frame)) continue;

            if (TryComputeClipBox(clip, isTextPass: false, timeline, frame, letterbox, sourceSize) is { } box
                && box.ContainsViewPoint(viewX, viewY))
            {
                return clip.Id;
            }
        }

        return null;
    }

    /// <summary>
    /// Computes the view-space overlay box for <paramref name="clipId"/> at <paramref name="frame"/>,
    /// or <c>null</c> if the clip is missing, on an audio/hidden/locked track, outside the frame,
    /// occluded on its track, empty text, fully cropped, or at or below <see cref="MinimumVisibleOpacity"/>.
    /// </summary>
    public static PreviewOverlayBox? TryGetOverlayBox(
        Timeline timeline,
        string? clipId,
        int frame,
        double viewWidth,
        double viewHeight,
        Func<Clip, (int Width, int Height)?>? sourceSize = null)
    {
        ArgumentNullException.ThrowIfNull(timeline);
        if (string.IsNullOrEmpty(clipId))
            return null;

        var letterbox = LetterboxRect(viewWidth, viewHeight, timeline.Width, timeline.Height);
        if (letterbox.IsEmpty)
            return null;

        foreach (var track in timeline.Tracks)
        {
            var clip = track.Clips.FirstOrDefault(c => string.Equals(c.Id, clipId, StringComparison.Ordinal));
            if (clip is null) continue;

            if (!IsInteractiveVisualTrack(track))
                return null;

            if (IsTextClipCandidate(clip))
            {
                if (!IsVisibleTextClip(clip, frame))
                    return null;
                return TryComputeClipBox(clip, isTextPass: true, timeline, frame, letterbox, sourceSize: null);
            }

            if (!IsVisibleMediaClip(clip, frame))
                return null;
            if (!ReferenceEquals(VisibleClipAt(track, frame), clip))
                return null;

            return TryComputeClipBox(clip, isTextPass: false, timeline, frame, letterbox, sourceSize);
        }

        return null;
    }

    private static (int Width, int Height)? ResolveSourceSize(
        Clip clip,
        Func<string, MediaManifestEntry?>? entryLookup,
        Func<string, Timeline?>? timelineLookup)
    {
        ArgumentNullException.ThrowIfNull(clip);
        if (clip.MediaType is ClipType.text or ClipType.audio or ClipType.subtitle)
            return null;

        if ((clip.MediaType == ClipType.sequence || clip.SourceClipType == ClipType.sequence)
            && !string.IsNullOrEmpty(clip.MediaRef)
            && timelineLookup?.Invoke(clip.MediaRef) is { Width: > 0, Height: > 0 } nested)
        {
            return (nested.Width, nested.Height);
        }

        if (!string.IsNullOrEmpty(clip.MediaRef)
            && entryLookup?.Invoke(clip.MediaRef) is { SourceWidth: > 0 and var w, SourceHeight: > 0 and var h })
        {
            return (w, h);
        }

        return null;
    }

    private static bool IsInteractiveVisualTrack(Track track)
        => track.Type is not (ClipType.audio or ClipType.subtitle)
            && !track.Hidden
            && !track.Locked;

    private static bool IsTextClipCandidate(Clip clip)
        => clip.MediaType is not (ClipType.audio or ClipType.subtitle)
            && (clip.MediaType == ClipType.text || !string.IsNullOrEmpty(clip.TextContent));

    private static bool IsVisibleTextClip(Clip clip, int frame)
    {
        if (!clip.Enabled) return false;
        if (!IsTextClipCandidate(clip)) return false;
        if (string.IsNullOrEmpty(clip.TextContent)) return false;
        if (!clip.Contains(frame)) return false;
        return IsVisibleOpacity(clip.OpacityAt(frame));
    }

    private static bool IsVisibleMediaClip(Clip clip, int frame)
    {
        if (!clip.Enabled || clip.IsAdjustmentLayer) return false;
        if (clip.MediaType is not (ClipType.video or ClipType.image or ClipType.sequence or ClipType.lottie))
            return false;
        if (!clip.Contains(frame)) return false;
        return IsVisibleOpacity(clip.OpacityAt(frame));
    }

    private static bool IsVisibleOpacity(double opacity)
        => double.IsFinite(opacity) && opacity > MinimumVisibleOpacity;

    /// <summary>
    /// Mirrors <c>TimelineFrameResolver.VisibleClipAt</c> (Mac overlap rule): clips are scanned in
    /// stable ascending <see cref="Clip.StartFrame"/> order and any clip starting before the
    /// previous accepted clip ends is occluded and skipped entirely.
    /// </summary>
    private static Clip? VisibleClipAt(Track track, int frame)
    {
        var previousEnd = int.MinValue;
        foreach (var clip in track.Clips.OrderBy(c => c.StartFrame))
        {
            if (!clip.Enabled) continue;
            if (clip.StartFrame < previousEnd) continue;
            previousEnd = clip.EndFrame;
            if (clip.Contains(frame)) return clip;
            if (clip.StartFrame > frame) return null;
        }

        return null;
    }

    private static PreviewOverlayBox? TryComputeClipBox(
        Clip clip,
        bool isTextPass,
        Timeline timeline,
        int frame,
        PreviewRect letterbox,
        Func<Clip, (int Width, int Height)?>? sourceSize)
    {
        var transform = clip.TransformAt(frame);
        if (!IsValidBox(transform))
            return null;

        var crop = clip.CropAt(frame);
        if (CropHidesPicture(crop))
            return null;

        var canvasW = timeline.Width;
        var canvasH = timeline.Height;
        if (canvasW <= 0 || canvasH <= 0)
            return null;

        (int Width, int Height)? dims = null;
        var placed = transform;
        if (!isTextPass && sourceSize is not null)
        {
            var resolved = sourceSize(clip);
            if (resolved is { Width: > 0, Height: > 0 } validDims)
            {
                dims = validDims;
                placed = ClipPlacement.FitInBox(transform, validDims.Width, validDims.Height, canvasW, canvasH);
            }
        }

        Transform visible;
        if (crop.IsIdentity)
        {
            visible = placed;
        }
        else if (dims is { Width: > 0, Height: > 0 } picDims)
        {
            var region = ClipPlacement.VisibleRegion(placed, picDims.Width, picDims.Height, crop, canvasW, canvasH);
            if (region is null)
                return null;
            visible = region.Placement;
        }
        else
        {
            if (ApplyContinuousCrop(placed, crop, canvasW, canvasH) is not { } cropped)
                return null;
            visible = cropped;
        }

        if (!IsValidBox(visible))
            return null;

        var viewCenterX = letterbox.X + visible.CenterX * letterbox.Width;
        var viewCenterY = letterbox.Y + visible.CenterY * letterbox.Height;
        var viewW = visible.Width * letterbox.Width;
        var viewH = visible.Height * letterbox.Height;

        return new PreviewOverlayBox(
            ClipId: clip.Id,
            CenterX: viewCenterX,
            CenterY: viewCenterY,
            Width: viewW,
            Height: viewH,
            RotationDegrees: visible.Rotation,
            Letterbox: letterbox,
            EffectiveWidth: visible.Width,
            EffectiveHeight: visible.Height,
            VisualCenterOffsetX: visible.CenterX - transform.CenterX,
            VisualCenterOffsetY: visible.CenterY - transform.CenterY,
            PlacedWidth: placed.Width,
            PlacedHeight: placed.Height);
    }

    private static Transform? ApplyContinuousCrop(Transform placed, Crop crop, int canvasWidth, int canvasHeight)
    {
        var u0 = Math.Clamp(crop.Left, 0.0, 1.0);
        var u1 = Math.Clamp(1.0 - crop.Right, 0.0, 1.0);
        var v0 = Math.Clamp(crop.Top, 0.0, 1.0);
        var v1 = Math.Clamp(1.0 - crop.Bottom, 0.0, 1.0);
        if (u1 <= u0 || v1 <= v0)
            return null;

        // Mirrors ClipPlacement.VisibleRegion: source-space crop offsets flip before clockwise rotation.
        var dx = ((u0 + u1) / 2.0 - 0.5) * placed.Width * canvasWidth * (placed.FlipHorizontal ? -1.0 : 1.0);
        var dy = ((v0 + v1) / 2.0 - 0.5) * placed.Height * canvasHeight * (placed.FlipVertical ? -1.0 : 1.0);

        var radians = placed.Rotation * Math.PI / 180.0;
        var cos = Math.Cos(radians);
        var sin = Math.Sin(radians);
        var rx = dx * cos - dy * sin;
        var ry = dx * sin + dy * cos;

        var result = placed.Clone();
        result.CenterX = placed.CenterX + rx / canvasWidth;
        result.CenterY = placed.CenterY + ry / canvasHeight;
        result.Width = placed.Width * (u1 - u0);
        result.Height = placed.Height * (v1 - v0);
        return result;
    }

    private static bool CropHidesPicture(Crop crop)
        => !double.IsFinite(crop.Left) || !double.IsFinite(crop.Right)
            || !double.IsFinite(crop.Top) || !double.IsFinite(crop.Bottom)
            || crop.Left + crop.Right >= 1.0
            || crop.Top + crop.Bottom >= 1.0;

    private static bool IsValidBox(Transform t)
        => t.Width > 0 && t.Height > 0
            && double.IsFinite(t.CenterX) && double.IsFinite(t.CenterY)
            && double.IsFinite(t.Width) && double.IsFinite(t.Height)
            && double.IsFinite(t.Rotation);
}
