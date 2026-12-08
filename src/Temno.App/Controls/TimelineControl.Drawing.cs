using System.Runtime.InteropServices;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Microsoft.UI.Xaml.Shapes;
using Temno.App.Controls.Shared;
using Temno.App.Services;
using Temno.App.Theme;
using Temno.Core.Audio;
using Temno.Core.Editing;
using Temno.Core.Models;
using Temno.Core.Session;
using Temno.Core.Ui;
using Temno.Media.Audio;
using Temno.Media.Cache;
using Windows.ApplicationModel.DataTransfer;
using Windows.Foundation;
using Windows.System;
using Windows.UI;
using Windows.UI.Core;
using Windows.UI.Text;
using Colors = Microsoft.UI.Colors;

namespace Temno.App.Controls;

public sealed partial class TimelineControl : UserControl
{
    private void DrawLanes(Timeline timeline)
    {
        // Count lane redraws inside the playback trace window. Unconditional (env-gated
        // inside): this control cannot see the clock, so the analyzer windows by tick lines.
        PreviewHostControl.PlaybackTrace("lanes", _playheadFrame);
        var dlT0 = System.Diagnostics.Stopwatch.GetTimestamp(); // Trim probe (TEMNO_TIMELINE_TRACE)
        StopGeneratingOverlaysInCollection(LaneCanvas.Children);
        LaneCanvas.Children.Clear();
        _laneByTrack.Clear();
        var dlClear = System.Diagnostics.Stopwatch.GetTimestamp() - dlT0;
        BeginTransitionPass(timeline);
        _stripPassUsedFallback = false;

        RulerCanvas.Children.Clear();
        DrawRuler(timeline.Fps);

        long filmTicks = 0, waveTicks = 0;
        for (var ti = 0; ti < timeline.Tracks.Count; ti++)
        {
            var (film, wave) = DrawTrackLane(timeline, ti);
            filmTicks += film;
            waveTicks += wave;
        }

        DrawLaneMarkGuides(timeline);
        RedrawTransitionTabs();
        SettleStripPreference();
        TimelineTrace.Mark("dlf", filmTicks, waveTicks);
        TimelineTrace.Mark("dlc", dlClear, System.Diagnostics.Stopwatch.GetTimestamp() - dlT0);
    }

    /// <summary>
    /// Replaces the tracks that hold the dragged clips and leaves the ruler, the other
    /// tracks and the headers in place. A trim that extends the timeline widens the content;
    /// the ruler and a shrink wait for the release <see cref="Rebuild"/>.
    /// </summary>
    private void RedrawTrimTracks()
    {
        if (_session?.ActiveTimeline is not { } timeline) return;
        RefreshTransitionIndex(timeline);
        _stripPassUsedFallback = false;
        var dlT0 = System.Diagnostics.Stopwatch.GetTimestamp();
        long filmTicks = 0, waveTicks = 0;
        foreach (var ti in TrimTrackIndexes())
        {
            if ((uint)ti >= (uint)timeline.Tracks.Count) continue;
            var (film, wave) = DrawTrackLane(timeline, ti);
            filmTicks += film;
            waveTicks += wave;
        }
        GrowContentExtent(timeline);
        SettleStripPreference();
        TimelineTrace.Mark("dlf", filmTicks, waveTicks);
        TimelineTrace.Mark("dlc", 0, System.Diagnostics.Stopwatch.GetTimestamp() - dlT0);
    }

    private List<int> TrimTrackIndexes()
    {
        var seen = new HashSet<int>();
        var tracks = new List<int>();
        foreach (var snapshot in _dragSnapshots)
        {
            if (seen.Add(snapshot.TrackIndex))
                tracks.Add(snapshot.TrackIndex);
        }
        return tracks;
    }

    private void RefreshTransitionIndex(Timeline timeline)
    {
        _transitionIndex = new TransitionIndex(timeline);
        _transitionBlocks = TransitionBlocks.ForTimeline(_transitionIndex);
    }

    private void GrowContentExtent(Timeline timeline)
    {
        var contentW = TimelineZoom.ContentWidth(timeline.TotalFrames, _pixelsPerFrame, LiveViewportWidth());
        if (contentW > BodyContent.Width + 0.5)
            BodyContent.Width = contentW;
    }

    private void RemoveTrackLane(int ti)
    {
        if (!_laneByTrack.TryGetValue(ti, out var old)) return;
        foreach (var element in old)
        {
            if (element is GeneratingOverlayControl gen)
                gen.Stop();
            LaneCanvas.Children.Remove(element);
        }
        _laneByTrack.Remove(ti);
    }

    private static void StopGeneratingOverlaysInCollection(UIElementCollection children)
    {
        foreach (var element in children)
        {
            if (element is GeneratingOverlayControl gen)
                gen.Stop();
        }
    }

    private void ForgetTrackLabels(int ti)
    {
        if (_session is null) return;
        var tracks = _session.ActiveTimeline.Tracks;
        if ((uint)ti >= (uint)tracks.Count) return;
        foreach (var clip in tracks[ti].Clips)
            _clipLabels.Remove(clip.Id);
    }

    private void AddLaneChild(UIElement element)
    {
        LaneCanvas.Children.Add(element);
        _laneBucket?.Add(element);
    }

    private void SettleStripPreference()
    {
        if (_preferCachedStrip && _stripInflight == 0 && !_stripPassUsedFallback)
            _preferCachedStrip = false;
    }

    private (long Film, long Wave) DrawTrackLane(Timeline timeline, int ti)
    {
        RemoveTrackLane(ti);
        ForgetTrackLabels(ti);
        var bucket = new List<UIElement>();
        _laneBucket = bucket;
        long filmTicks = 0, waveTicks = 0;
        try
        {
            var track = timeline.Tracks[ti];
            var y = _geo.TrackYAt(ti);
            var h = _geo.TrackHeightAt(ti);
            var color = TrackColor(track.Type);
            var viewRight = _viewLeft + _viewWidth;
            const double clipOverscan = 64;
            var mode = EditorEditContext.Current.ToolMode;

            var laneBg = new Rectangle
            {
                Width = _viewWidth,
                Height = h,
                Fill = new SolidColorBrush(Color.FromArgb(track.Locked ? (byte)14 : (byte)28, color.R, color.G, color.B)),
            };
            Canvas.SetLeft(laneBg, 0); Canvas.SetTop(laneBg, y);
            AddLaneChild(laneBg);

            var line = new Rectangle { Width = _viewWidth, Height = 1, Fill = AppTheme.Border.SubtleBrush };
            Canvas.SetLeft(line, 0); Canvas.SetTop(line, y + h - 1);
            AddLaneChild(line);

            var edgeHandles = new List<(double X, double Y, double H, string ClipId, bool Left)>();
            Dictionary<string, MediaManifestEntry>? pendingEntries = null;
            if (_session is not null)
            {
                foreach (var manifestEntry in _session.Manifest.Entries)
                {
                    if (MediaGenerationPresentation.Classify(manifestEntry) != MediaGenerationState.None)
                    {
                        pendingEntries ??= new Dictionary<string, MediaManifestEntry>(StringComparer.Ordinal);
                        pendingEntries[manifestEntry.Id] = manifestEntry;
                    }
                }
            }

            foreach (var clip in track.Clips)
            {
                var (cx, cy, cw, ch) = _geo.ClipRect(clip, ti);
                var vis = TimelineGeometry.IntersectHorizontal(cx, cw, _viewLeft - clipOverscan, viewRight + clipOverscan);
                if (vis is null) continue;
                var (vx, vw) = vis.Value;
                var selected = !track.Locked && _selectedClipIds.Contains(clip.Id);
                var disabled = !clip.Enabled;

                MediaManifestEntry? pendingEntry = null;
                var genState = MediaGenerationState.None;
                if (pendingEntries is not null && !string.IsNullOrEmpty(clip.MediaRef)
                    && pendingEntries.TryGetValue(clip.MediaRef, out pendingEntry))
                {
                    genState = MediaGenerationPresentation.Classify(pendingEntry);
                }

                var laneOpacity = track.Hidden ? 0.4 : track.Locked ? 0.62 : 0.92;
                var clipOpacity = disabled ? Math.Min(laneOpacity, AppTheme.Opacity.Medium) : laneOpacity;
                // The strip goes down first and `body` sits on top of it, transparent, so the
                // border, corner radius and selection ring still belong to one element and the clip
                // keeps a single hit target. A Transparent brush is hit-testable in WinUI; null is not.
                var fT0 = System.Diagnostics.Stopwatch.GetTimestamp();
                var hasStrip = genState == MediaGenerationState.None
                    && AddClipFilmstrip(clip, cx, cw, cy, ch, vx, vw, clipOpacity);
                filmTicks += System.Diagnostics.Stopwatch.GetTimestamp() - fT0;
                Brush background;
                if (hasStrip)
                {
                    background = new SolidColorBrush(Colors.Transparent);
                }
                else if (genState == MediaGenerationState.Failed && !selected)
                {
                    background = AppTheme.Status.ErrorFillBrush;
                }
                else if (disabled)
                {
                    var fillColor = selected ? AppTheme.Accent.Selected : color;
                    background = new SolidColorBrush(Color.FromArgb(
                        (byte)Math.Round(clipOpacity * 255), fillColor.R, fillColor.G, fillColor.B));
                }
                else
                {
                    background = selected ? AppTheme.Accent.SelectedBrush : new SolidColorBrush(color);
                }

                var clipLabelText = ClipLabel(clip);
                var genLabel = genState == MediaGenerationState.Generating && pendingEntry is not null
                    ? (MediaGenerationPresentation.PhaseLabel(pendingEntry.GenerationStatus) ?? "Generating…")
                    : null;
                var body = new Border
                {
                    Width = Math.Max(2, vw),
                    Height = Math.Max(4, ch),
                    Background = background,
                    BorderBrush = selected
                        ? AppTheme.Accent.BrandBrush
                        : genState == MediaGenerationState.Failed
                            ? AppTheme.Status.ErrorBrush
                            : AppTheme.Border.SubtleBrush,
                    BorderThickness = new Thickness(selected ? AppTheme.BorderWidth.Thick : AppTheme.BorderWidth.Thin),
                    CornerRadius = new CornerRadius(AppTheme.Radius.XsSm),
                    Opacity = disabled
                        ? (selected ? AppTheme.Opacity.High : AppTheme.Opacity.Opaque)
                        : laneOpacity,
                    IsHitTestVisible = !track.Locked,
                    Tag = new ClipTag(clip.Id, ti),
                };
                var a11yName = genState == MediaGenerationState.Generating
                    ? $"{clipLabelText}, {genLabel}"
                    : genState == MediaGenerationState.Failed
                        ? $"{clipLabelText}, generation failed"
                        : clipLabelText;
                AutomationProperties.SetName(body, disabled ? $"{a11yName} (disabled)" : a11yName);
                if (disabled)
                    ToolTipService.SetToolTip(body, $"{clipLabelText} — disabled (Shift+E to enable)");
                else if (genState == MediaGenerationState.Failed && pendingEntry is not null)
                    ToolTipService.SetToolTip(body, $"{clipLabelText} — {MediaGenerationPresentation.FormatFailedLabel(pendingEntry.GenerationStatus)}");
                if (!track.Locked)
                    body.PointerPressed += Clip_PointerPressed;
                Canvas.SetLeft(body, LocalX(vx));
                Canvas.SetTop(body, cy);
                AddLaneChild(body);

                if (genState == MediaGenerationState.Generating && pendingEntry is not null)
                {
                    var borderInset = selected ? AppTheme.BorderWidth.Thick : AppTheme.BorderWidth.Thin;
                    var overlayW = Math.Max(1, vw - borderInset * 2);
                    var overlayH = Math.Max(1, ch - borderInset * 2);
                    var genOverlay = new GeneratingOverlayControl
                    {
                        Width = overlayW,
                        Height = overlayH,
                        Density = GeneratingOverlayDensity.TimelineClip,
                        Label = genLabel!,
                        StartedAt = GeneratingOverlayControl.ResolveAnchor(
                            pendingEntry.Id, MediaGenerationPresentation.AnchorTimestamp(pendingEntry)),
                        OverlayCornerRadius = new CornerRadius(AppTheme.Radius.Concentric(AppTheme.Radius.XsSm, borderInset)),
                        Opacity = clipOpacity,
                        IsHitTestVisible = false,
                    };
                    Canvas.SetLeft(genOverlay, LocalX(vx) + borderInset);
                    Canvas.SetTop(genOverlay, cy + borderInset);
                    AddLaneChild(genOverlay);
                }

                if (clip.MediaType == ClipType.audio && genState == MediaGenerationState.None)
                {
                    var waveStart = bucket.Count;
                    var wT0 = System.Diagnostics.Stopwatch.GetTimestamp();
                    AddClipWaveform(clip, timeline.Rate.FramesPerSecond, vx, cy, vw, ch);
                    waveTicks += System.Diagnostics.Stopwatch.GetTimestamp() - wT0;
                    if (disabled)
                    {
                        for (var wi = waveStart; wi < bucket.Count; wi++)
                            bucket[wi].Opacity = clipOpacity;
                    }
                }

                var label = new Border
                {
                    Background = new SolidColorBrush(Color.FromArgb(120, 0, 0, 0)),
                    CornerRadius = AppTheme.CornerRadius.Xxs,
                    Padding = AppTheme.Padding.HXs,
                    Height = AppTheme.Spacing.Lg,
                    HorizontalAlignment = HorizontalAlignment.Left,
                    VerticalAlignment = VerticalAlignment.Top,
                    MaxWidth = Math.Max(2, vw - AppTheme.Spacing.Xs),
                    Opacity = disabled ? AppTheme.Opacity.Strong : AppTheme.Opacity.Opaque,
                    IsHitTestVisible = false,
                    Child = new TextBlock
                    {
                        Text = clipLabelText,
                        FontSize = AppTheme.FontSize.Xs,
                        Foreground = disabled ? AppTheme.Text.TertiaryBrush : AppTheme.Text.PrimaryBrush,
                        TextDecorations = disabled ? TextDecorations.Strikethrough : TextDecorations.None,
                        VerticalAlignment = VerticalAlignment.Center,
                        TextTrimming = TextTrimming.CharacterEllipsis,
                    },
                };
                // The name sits between the head and tail blocks, so neither covers it.
                var slot = new ClipLabelSlot(label, vx, vw, cx, cw);
                _clipLabels[clip.Id] = slot;
                PlaceClipLabel(clip, slot);
                Canvas.SetTop(label, cy + 2);
                AddLaneChild(label);

                // Blade must not present trim handles; an edge click would start TrimLeft/TrimRight.
                // They are added after the track's transition blocks, so they stay on top.
                if (!track.Locked && (selected || mode == EditorToolMode.Trim) && mode != EditorToolMode.Blade)
                {
                    if (cx >= _viewLeft - 8 && cx <= viewRight + 8 && !EdgeHasCut(clip, left: true))
                        edgeHandles.Add((LocalX(cx), cy, ch, clip.Id, true));
                    if (cx + cw - 4 >= _viewLeft - 8 && cx + cw - 4 <= viewRight + 8 && !EdgeHasCut(clip, left: false))
                        edgeHandles.Add((LocalX(cx + cw - 4), cy, ch, clip.Id, false));
                }
            }

            DrawTransitionBlocks(ti);
            foreach (var (hx, hy, hh, clipId, left) in edgeHandles)
                AddEdgeHandle(hx, hy, hh, clipId, ti, left);

            if (track.Locked)
            {
                var lockScrim = new Border
                {
                    Width = _viewWidth,
                    Height = Math.Max(1, h - 1),
                    Background = new SolidColorBrush(Color.FromArgb(38, 0, 0, 0)),
                    BorderBrush = new SolidColorBrush(Color.FromArgb(
                        72, AppTheme.Accent.Primary.R, AppTheme.Accent.Primary.G, AppTheme.Accent.Primary.B)),
                    BorderThickness = new Thickness(0, 1, 0, 1),
                    IsHitTestVisible = false,
                };
                Canvas.SetLeft(lockScrim, 0);
                Canvas.SetTop(lockScrim, y);
                Canvas.SetZIndex(lockScrim, EdgeHandleZIndex + 1);
                AddLaneChild(lockScrim);
            }
        }
        finally
        {
            _laneBucket = null;
            _laneByTrack[ti] = bucket;
        }
        return (filmTicks, waveTicks);
    }

    private void AddEdgeHandle(double x, double y, double h, string clipId, int trackIndex, bool left)
    {
        var handle = new Border
        {
            Width = 6,
            Height = Math.Max(8, h),
            Background = AppTheme.Accent.TimecodeBrush,
            Opacity = 0.85,
            Tag = new EdgeTag(clipId, trackIndex, left),
        };
        handle.PointerPressed += Edge_PointerPressed;
        Canvas.SetLeft(handle, x);
        Canvas.SetTop(handle, y);
        Canvas.SetZIndex(handle, EdgeHandleZIndex);
        AddLaneChild(handle);
    }

    private void DrawRuler(int fps)
    {
        var timeline = _session?.ActiveTimeline;
        var rulerH = Theme.Layout.RulerHeight;
        if (timeline is not null)
            DrawRulerMarkSpan(timeline, rulerH);

        var major = TimelineGeometry.MajorTickIntervalFrames(_pixelsPerFrame, fps);
        if (major <= 0) return;
        var minors = TimelineGeometry.MinorSubdivisions(major, _pixelsPerFrame);
        var minorStep = minors > 0 ? major / minors : 0;
        var (startFrame, endFrame) = TimelineGeometry.VisibleTickFrames(
            _viewLeft, _viewLeft + _viewWidth, _pixelsPerFrame, major);

        const double rulerOverscan = 64;
        if (minorStep > 0)
        {
            var f = startFrame / minorStep * minorStep;
            for (; f <= endFrame; f += minorStep)
            {
                if (f % major == 0) continue;
                var x = LocalX(f * _pixelsPerFrame);
                if (x < -rulerOverscan || x > _viewWidth + rulerOverscan) continue;
                var mid = minors % 2 == 0 && major / 2 > 0 && f % (major / 2) == 0;
                var tick = new Rectangle
                {
                    Width = 1,
                    Height = mid ? 6 : 4,
                    Fill = new SolidColorBrush(Color.FromArgb(100, 255, 255, 255)),
                };
                Canvas.SetLeft(tick, x);
                Canvas.SetTop(tick, rulerH - (mid ? 6 : 4));
                RulerCanvas.Children.Add(tick);
            }
        }

        var majorFrame = startFrame / major * major;
        var majorPx = major * _pixelsPerFrame;
        for (var f = majorFrame; f <= endFrame; f += major)
        {
            var x = LocalX(f * _pixelsPerFrame);
            if (x < -rulerOverscan || x > _viewWidth + rulerOverscan) continue;
            var tick = new Rectangle { Width = 1, Height = 8, Fill = AppTheme.Text.MutedBrush };
            Canvas.SetLeft(tick, x);
            Canvas.SetTop(tick, rulerH - 8);
            RulerCanvas.Children.Add(tick);
            if (x < -1 || x > _viewWidth + 1) continue;
            // Abbreviate by available spacing — the tighter of the next tick and the
            // viewport edge — instead of overlapping or dropping labels. Empty means tick only.
            var availablePx = Math.Min(majorPx, _viewWidth - x)
                - (TimelineGeometry.RulerLabelOffsetPx + TimelineGeometry.RulerLabelGapPx);
            var text = TimelineGeometry.RulerLabel(f, fps, availablePx, timeline?.UsesDropFrame == true);
            if (text.Length == 0) continue;
            var label = new TextBlock
            {
                Text = text,
                FontSize = AppTheme.FontSize.Xs,
                Foreground = AppTheme.Text.TertiaryBrush,
                FontFamily = AppTheme.FontFamily.Mono,
            };
            Canvas.SetLeft(label, x + TimelineGeometry.RulerLabelOffsetPx);
            Canvas.SetTop(label, 2);
            RulerCanvas.Children.Add(label);
        }

        // Marker glyphs on the ruler — a small diamond in the marker's colour at its
        // frame, clipped to the visible range like the ticks, tooltip "name · timecode".
        if (timeline is not null)
        {
            DrawRulerMarkers(timeline, fps);
            DrawRulerMarkHandles(timeline, fps, rulerH);
        }
    }

    private (int? InFrame, int? OutFrame) EffectiveMarks(Timeline timeline)
    {
        var inFrame = _markDragKind == MarkDragKind.In ? _markDragPreviewFrame : timeline.InFrame;
        var outFrame = _markDragKind == MarkDragKind.Out ? _markDragPreviewFrame : timeline.OutFrame;
        return (inFrame, outFrame);
    }

    private void DrawRulerMarkSpan(Timeline timeline, double rulerH)
    {
        var (inMark, outMark) = EffectiveMarks(timeline);
        if (!inMark.HasValue && !outMark.HasValue) return;

        var start = Math.Max(0, inMark ?? 0);
        var end = outMark ?? Math.Max(timeline.TotalFrames, start);
        if (end <= start) return;

        var startPx = start * _pixelsPerFrame;
        var widthPx = (end - start) * _pixelsPerFrame;
        const double overscan = 64;
        var vis = TimelineGeometry.IntersectHorizontal(startPx, widthPx, _viewLeft - overscan, _viewLeft + _viewWidth + overscan);
        if (vis is null) return;
        var (vx, vw) = vis.Value;
        var localX = LocalX(vx);

        var band = new Rectangle
        {
            Width = Math.Max(1, vw),
            Height = rulerH,
            Fill = new SolidColorBrush(Color.FromArgb(48, AppTheme.Accent.Brand.R, AppTheme.Accent.Brand.G, AppTheme.Accent.Brand.B)),
            IsHitTestVisible = false,
        };
        Canvas.SetLeft(band, localX);
        Canvas.SetTop(band, 0);
        RulerCanvas.Children.Add(band);

        var topBar = new Rectangle
        {
            Width = Math.Max(1, vw),
            Height = 2,
            Fill = AppTheme.Accent.ReadableBrush,
            IsHitTestVisible = false,
        };
        Canvas.SetLeft(topBar, localX);
        Canvas.SetTop(topBar, 0);
        RulerCanvas.Children.Add(topBar);
    }

    private void DrawRulerMarkHandles(Timeline timeline, int fps, double rulerH)
    {
        var (inMark, outMark) = EffectiveMarks(timeline);
        if (inMark is int inFrame)
            AddMarkHandle(inFrame, isIn: true, fps, timeline.UsesDropFrame, rulerH);
        if (outMark is int outFrame)
            AddMarkHandle(outFrame, isIn: false, fps, timeline.UsesDropFrame, rulerH);
    }

    private void AddMarkHandle(int frame, bool isIn, int fps, bool dropFrame, double rulerH)
    {
        var x = LocalX(frame * _pixelsPerFrame);
        if (x < -16 || x > _viewWidth + 16) return;

        var brush = AppTheme.Accent.ReadableBrush;
        const double stemW = 2;
        const double serifW = 7;
        const double topSerifH = 4;
        const double bottomSerifH = 2;
        var stemLeft = isIn ? x : x - stemW;
        var serifLeft = isIn ? x : x - serifW;

        var stem = new Rectangle
        {
            Width = stemW,
            Height = rulerH,
            Fill = brush,
            IsHitTestVisible = false,
        };
        Canvas.SetLeft(stem, stemLeft);
        Canvas.SetTop(stem, 0);
        RulerCanvas.Children.Add(stem);

        var topSerif = new Rectangle
        {
            Width = serifW,
            Height = topSerifH,
            Fill = brush,
            IsHitTestVisible = false,
        };
        Canvas.SetLeft(topSerif, serifLeft);
        Canvas.SetTop(topSerif, 0);
        RulerCanvas.Children.Add(topSerif);

        var bottomSerif = new Rectangle
        {
            Width = serifW,
            Height = bottomSerifH,
            Fill = brush,
            IsHitTestVisible = false,
        };
        Canvas.SetLeft(bottomSerif, serifLeft);
        Canvas.SetTop(bottomSerif, Math.Max(0, rulerH - bottomSerifH - 1));
        RulerCanvas.Children.Add(bottomSerif);

        var label = isIn ? "In" : "Out";
        var tc = TimelineGeometry.FormatTimecodeFull(frame, fps, dropFrame);
        const double hitW = 12;
        var hit = new Rectangle
        {
            Width = hitW,
            Height = rulerH,
            Fill = new SolidColorBrush(Colors.Transparent),
            Tag = isIn ? MarkDragKind.In : MarkDragKind.Out,
        };
        Canvas.SetLeft(hit, x - hitW / 2);
        Canvas.SetTop(hit, 0);
        AutomationProperties.SetName(hit, $"{label} mark at {tc}");
        ToolTipService.SetToolTip(hit, $"{label} · {tc} (drag to adjust, right-click for mark options)");
        hit.PointerPressed += MarkHandle_PointerPressed;
        RulerCanvas.Children.Add(hit);
    }

    private void DrawLaneMarkGuides(Timeline timeline)
    {
        var (inMark, outMark) = EffectiveMarks(timeline);
        if (!inMark.HasValue && !outMark.HasValue) return;

        var height = Math.Max(_geo.ContentHeight, BodyContent.Height);
        if (height <= 0) return;

        var guideBrush = new SolidColorBrush(Color.FromArgb(
            84, AppTheme.Accent.Readable.R, AppTheme.Accent.Readable.G, AppTheme.Accent.Readable.B));

        void AddGuide(int frame)
        {
            var x = LocalX(frame * _pixelsPerFrame);
            if (x < -2 || x > _viewWidth + 2) return;
            var guide = new Rectangle
            {
                Width = 1,
                Height = height,
                Fill = guideBrush,
                IsHitTestVisible = false,
            };
            Canvas.SetLeft(guide, x);
            Canvas.SetTop(guide, 0);
            Canvas.SetZIndex(guide, EdgeHandleZIndex + 2);
            LaneCanvas.Children.Add(guide);
        }

        if (inMark is int inFrame) AddGuide(inFrame);
        if (outMark is int outFrame) AddGuide(outFrame);
    }

    private void DrawRulerMarkers(Timeline timeline, int fps)
    {
        // (Premiere pass) + + marker diamond head + stem, and a duration bar for a
        // range marker, filtered by MarkerPalette.ActiveFilter. every duration bar goes under
        // every head; heads go down in kind order (shot cuts first, manual last) with a ruler-coloured
        // outline, so neighbours read as overlapping marks rather than one blot. A head almost on top of
        // a later-drawn one (closer than half a head) is left out: only a sliver of it would show. Its
        // stem stays, so a cluster shows as one head over several stems. A hovered head grows and
        // comes to the top.
        if (timeline.Markers.Count == 0) return;
        var rulerH = Theme.Layout.RulerHeight;
        // The head sits between the timecode labels (top 2) and the 8 px major ticks, as in
        // Premiere. Drawn at the top, it painted over the label digit at its frame.
        var headTop = rulerH - 8 - 1 - MarkerPalette.HeadHalfPx * 2;
        var headMid = headTop + MarkerPalette.HeadHalfPx;
        var visible = timeline.Markers
            .Where(MarkerPalette.MatchesActiveFilter)
            .OrderBy(MarkerPalette.DrawOrder)
            .ThenBy(m => m.Frame)
            .ToList();
        if (visible.Count == 0) return;

        foreach (var marker in visible)
        {
            if (marker.EndFrame is not int endFrame || endFrame <= marker.Frame) continue;
            var startPx = marker.Frame * _pixelsPerFrame;
            var widthPx = (endFrame - marker.Frame) * _pixelsPerFrame;
            var vis = TimelineGeometry.IntersectHorizontal(startPx, widthPx, _viewLeft - 8, _viewLeft + _viewWidth + 8);
            if (vis is not { } span) continue;
            var rangeBar = new Rectangle
            {
                Width = Math.Max(MarkerPalette.RangeBarHeightPx, span.Width),
                Height = MarkerPalette.RangeBarHeightPx,
                RadiusX = MarkerPalette.RangeBarHeightPx / 2,
                RadiusY = MarkerPalette.RangeBarHeightPx / 2,
                Fill = MarkerPalette.BrushFor(marker),
                Opacity = AppTheme.Opacity.Strong,
                IsHitTestVisible = false,
            };
            Canvas.SetLeft(rangeBar, LocalX(span.X));
            Canvas.SetTop(rangeBar, headMid - MarkerPalette.RangeBarHeightPx / 2);
            RulerCanvas.Children.Add(rangeBar);
        }

        var hidden = CoveredHeads(visible);
        for (var index = 0; index < visible.Count; index++)
        {
            var marker = visible[index];
            // A local, not the loop index: the hover handlers run after the loop has moved on.
            var restVisibility = hidden[index] ? Visibility.Collapsed : Visibility.Visible;
            var x = LocalX(marker.Frame * _pixelsPerFrame);
            if (x < -8 || x > _viewWidth + 8) continue;
            var fill = MarkerPalette.BrushFor(marker);
            var scale = new ScaleTransform { CenterX = x, CenterY = headMid };
            var head = new Polygon
            {
                Points = new PointCollection
                {
                    new(x, headTop),
                    new(x + MarkerPalette.HeadHalfPx, headMid),
                    new(x, headTop + MarkerPalette.HeadHalfPx * 2),
                    new(x - MarkerPalette.HeadHalfPx, headMid),
                },
                Fill = fill,
                Stroke = AppTheme.Background.RaisedBrush,
                StrokeThickness = AppTheme.BorderWidth.Thin,
                StrokeLineJoin = PenLineJoin.Round,
                RenderTransform = scale,
                Visibility = restVisibility,
                IsHitTestVisible = false,
            };
            var stemTop = headTop + MarkerPalette.HeadHalfPx * 2;
            var stem = new Rectangle
            {
                Width = MarkerPalette.StemPx,
                Height = Math.Max(0, rulerH - stemTop - 1),
                Fill = fill,
                Opacity = AppTheme.Opacity.High,
                IsHitTestVisible = false,
            };
            Canvas.SetLeft(stem, x - MarkerPalette.StemPx / 2);
            Canvas.SetTop(stem, stemTop);
            var name = string.IsNullOrWhiteSpace(marker.Name) ? "Marker" : marker.Name;
            var timecode = MarkerPalette.FormatTimeRange(marker, fps, timeline.UsesDropFrame, full: false);
            // A generous transparent hit target: the head is 10 px wide and hard to click.
            var hit = new Rectangle
            {
                Width = MarkerPalette.HitPx,
                Height = rulerH,
                Fill = new SolidColorBrush(Colors.Transparent),
                Tag = marker.Id,
            };
            hit.PointerPressed += RulerMarker_PointerPressed;
            hit.DoubleTapped += RulerMarker_DoubleTapped;
            hit.PointerEntered += (_, _) =>
            {
                scale.ScaleX = scale.ScaleY = MarkerPalette.HoverScale;
                head.Stroke = AppTheme.Text.PrimaryBrush;
                head.Visibility = Visibility.Visible;
                stem.Opacity = AppTheme.Opacity.Opaque;
                Canvas.SetZIndex(stem, RulerMarkerHoverZIndex);
                Canvas.SetZIndex(head, RulerMarkerHoverZIndex);
            };
            hit.PointerExited += (_, _) =>
            {
                scale.ScaleX = scale.ScaleY = 1;
                head.Stroke = AppTheme.Background.RaisedBrush;
                head.Visibility = restVisibility;
                stem.Opacity = AppTheme.Opacity.High;
                Canvas.SetZIndex(stem, 0);
                Canvas.SetZIndex(head, 0);
            };
            Canvas.SetLeft(hit, x - MarkerPalette.HitPx / 2);
            Canvas.SetTop(hit, 0);
            ToolTipService.SetToolTip(hit, MarkerPalette.FormatTooltip(marker, fps, timeline.UsesDropFrame));
            var a11yName = MarkerPalette.IsDetectedKind(marker.Kind)
                ? $"{name}, {MarkerPalette.KindDisplayName(marker.Kind)}{(MarkerPalette.FormatScore(marker.Score) is { } sc ? $", {sc}" : "")} at {timecode}"
                : $"{name} at {timecode}";
            AutomationProperties.SetName(hit, a11yName);
            RulerCanvas.Children.Add(stem);
            RulerCanvas.Children.Add(head);
            RulerCanvas.Children.Add(hit);
        }
    }

    /// <summary>
    /// Which heads, in draw order, sit within half a head of a head drawn after them. Sorted by
    /// position and compared with neighbours only, so a few thousand markers stay cheap on every redraw.
    /// </summary>
    private bool[] CoveredHeads(IReadOnlyList<Marker> drawOrder)
    {
        var covered = new bool[drawOrder.Count];
        var byX = Enumerable.Range(0, drawOrder.Count)
            .Select(i => (Index: i, X: drawOrder[i].Frame * _pixelsPerFrame))
            .OrderBy(p => p.X)
            .ToArray();
        var reach = MarkerPalette.HeadHalfPx;
        for (var i = 0; i < byX.Length; i++)
        {
            for (var j = i + 1; j < byX.Length && byX[j].X - byX[i].X < reach; j++)
            {
                // The later-drawn head of the two covers the earlier one.
                if (byX[j].Index > byX[i].Index) covered[byX[i].Index] = true;
                else covered[byX[j].Index] = true;
            }
        }
        return covered;
    }

    /// <summary>A hovered ruler marker draws over its neighbours (and below its hit targets' order).</summary>
    private const int RulerMarkerHoverZIndex = 1;

    private void RulerMarker_PointerPressed(object sender, PointerRoutedEventArgs e)
    {
        // Click a ruler marker = seek to it. Handled so the lane does not start a scrub.
        if (sender is not FrameworkElement { Tag: string id }) return;
        var marker = _session?.ActiveTimeline.Markers.FirstOrDefault(m => m.Id == id);
        if (marker is null) return;
        PlayheadFrame = marker.Frame;
        e.Handled = true;
    }

    private void RulerMarker_DoubleTapped(object sender, DoubleTappedRoutedEventArgs e)
    {
        if (sender is not FrameworkElement { Tag: string id }) return;
        var timeline = _session?.ActiveTimeline;
        var marker = timeline?.Markers.FirstOrDefault(m => m.Id == id);
        if (marker is null || timeline is null) return;
        _ = EditRulerMarkerAsync(
            marker.Id,
            marker.Name,
            marker.Color,
            marker.Note,
            marker.Frame,
            timeline.Fps,
            timeline.UsesDropFrame,
            marker.Kind,
            marker.Score,
            marker.EndFrame);
        e.Handled = true;
    }

    /// <summary>
    /// (Premiere pass): the ruler's Edit Marker path. One <see cref="EditCommands.UpdateMarker"/>
    /// commit, then <see cref="NotifyEdited"/> redraws the ruler and refreshes the Index list.
    /// </summary>
    private async Task EditRulerMarkerAsync(
        string id,
        string? name,
        string? color,
        string? note,
        int frame,
        int fps,
        bool dropFrame,
        string? kind = null,
        double? score = null,
        int? endFrame = null)
    {
        if (_session is null) return;
        var edit = await MarkerPalette.ShowEditDialogAsync(XamlRoot, name, color, note, frame, fps, dropFrame, kind, score, endFrame);
        if (edit is null) return;
        var result = EditCommands.UpdateMarker(_session, id, frame: null, edit.Name, edit.ColorHex, edit.Note);
        if (!result.Ok) return;
        NotifyEdited();
    }

}
