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
        BeginTransitionPass(timeline);
        _stripPassUsedFallback = false;
        DrawRuler(timeline.Fps);
        SyncLanes(timeline);
        FindPendingMedia();
        _waveformViews.Clear();

        long filmTicks = 0, waveTicks = 0;
        for (var ti = 0; ti < timeline.Tracks.Count; ti++)
        {
            var (film, wave) = DrawTrackLane(timeline, ti);
            filmTicks += film;
            waveTicks += wave;
        }

        SettleWaveformViews();
        DrawLaneMarkGuides(timeline);
        RedrawTransitionTabs();
        RefreshEdgeIndicators();
        RefreshHover();
        SettleStripPreference();
        TimelineTrace.Mark("dlf", filmTicks, waveTicks);
        TimelineTrace.Mark("dlc", 0, System.Diagnostics.Stopwatch.GetTimestamp() - dlT0);
    }

    /// <summary>
    /// Updates the tracks that hold the dragged clips and leaves the ruler, the other
    /// tracks and the headers alone. A trim that extends the timeline widens the content;
    /// the ruler and a shrink wait for the release <see cref="Rebuild"/>.
    /// </summary>
    private void RedrawTrimTracks()
    {
        if (_session?.ActiveTimeline is not { } timeline) return;
        RefreshTransitionIndex(timeline);
        _stripPassUsedFallback = false;
        SyncLanes(timeline);
        FindPendingMedia();
        var dlT0 = System.Diagnostics.Stopwatch.GetTimestamp();
        long filmTicks = 0, waveTicks = 0;
        foreach (var ti in TrimTrackIndexes())
        {
            if ((uint)ti >= (uint)timeline.Tracks.Count) continue;
            var (film, wave) = DrawTrackLane(timeline, ti);
            filmTicks += film;
            waveTicks += wave;
        }
        ScheduleWaveformTiles();
        GrowContentExtent(timeline);
        UpdateClipTrimEdgeIndicators();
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

    /// <summary>The library items a generation is still producing, or failed to; most passes find none.</summary>
    private readonly Dictionary<string, MediaManifestEntry> _pendingMedia = new(StringComparer.Ordinal);

    private void FindPendingMedia()
    {
        _pendingMedia.Clear();
        if (_session is null) return;
        foreach (var entry in _session.Manifest.Entries)
        {
            if (MediaGenerationPresentation.Classify(entry) != MediaGenerationState.None)
                _pendingMedia[entry.Id] = entry;
        }
    }

    private void SettleStripPreference()
    {
        if (_preferCachedStrip && _stripInflight == 0 && !_stripPassUsedFallback)
            _preferCachedStrip = false;
    }

    private (long Film, long Wave) DrawTrackLane(Timeline timeline, int ti)
    {
        const double clipOverscan = 64;
        var lane = _lanes[ti];
        var track = timeline.Tracks[ti];
        var firstAudio = track.Type == ClipType.audio && ti == timeline.Tracks.FindIndex(static t => t.Type == ClipType.audio);
        var y = _geo.TrackYAt(ti);
        var h = _geo.TrackHeightAt(ti);
        var color = TrackColor(track.Type);
        var viewRight = _viewLeft + _viewWidth;
        var mode = EditorEditContext.Current.ToolMode;
        long filmTicks = 0, waveTicks = 0;

        lane.SetTint(BrushOf(Color.FromArgb(track.Locked ? (byte)14 : (byte)28, color.R, color.G, color.B)));
        lane.Tint.Size(_viewWidth, h);
        lane.Tint.Place(0, y);
        lane.Divider.Size(_viewWidth, 1);
        lane.Divider.Place(0, y + h - 1);

        _visibleClips.Clear();
        foreach (var clip in track.Clips)
        {
            var (cx, cy, cw, ch) = _geo.ClipRect(clip, ti);
            if (TimelineGeometry.IntersectHorizontal(cx, cw, _viewLeft - clipOverscan, viewRight + clipOverscan) is { } vis)
                _visibleClips.Add((clip, cx, cy, cw, ch, vis.X, vis.Width));
        }

        var clips = ClaimClipVisuals(lane);
        var handles = 0;
        for (var i = 0; i < clips.Count; i++)
        {
            var visual = clips[i];
            var (clip, cx, cy, cw, ch, vx, vw) = _visibleClips[i];
            var selected = !track.Locked && _selectedClipIds.Contains(clip.Id);
            var disabled = !clip.Enabled;
            var pending = string.IsNullOrEmpty(clip.MediaRef) ? null : _pendingMedia.GetValueOrDefault(clip.MediaRef);
            var state = pending is null ? MediaGenerationState.None : MediaGenerationPresentation.Classify(pending);
            var laneOpacity = track.Hidden ? 0.4 : track.Locked ? 0.62 : 0.92;
            var clipOpacity = disabled ? Math.Min(laneOpacity, AppTheme.Opacity.Medium) : laneOpacity;

            var fT0 = System.Diagnostics.Stopwatch.GetTimestamp();
            visual.BeginStrip();
            var hasStrip = !clip.IsAdjustmentLayer && state == MediaGenerationState.None
                && DrawClipFilmstrip(visual, clip, cx, cw, cy, ch, vx, vw, clipOpacity);
            visual.EndStrip();
            filmTicks += System.Diagnostics.Stopwatch.GetTimestamp() - fT0;

            var label = ClipLabel(clip);
            var stateLabel = state switch
            {
                MediaGenerationState.Generating => MediaGenerationPresentation.PhaseLabel(pending!.GenerationStatus) ?? "Generating…",
                MediaGenerationState.Failed => MediaGenerationPresentation.FormatFailedLabel(pending!.GenerationStatus),
                _ => null,
            };
            ApplyClipLook(visual, new ClipLook(
                clip.Id, ti, label, state, stateLabel, color, laneOpacity, selected, disabled, track.Locked, clip.IsAdjustmentLayer, hasStrip));
            visual.Body.Size(Math.Max(2, vw), Math.Max(4, ch));
            visual.Body.Place(LocalX(vx), cy);

            if (state == MediaGenerationState.Generating)
            {
                var inset = selected ? AppTheme.BorderWidth.Thick : AppTheme.BorderWidth.Thin;
                var overlay = visual.ShowGenerating();
                overlay.Size(Math.Max(1, vw - inset * 2), Math.Max(1, ch - inset * 2));
                overlay.Place(LocalX(vx) + inset, cy + inset);
                overlay.Fade(clipOpacity);
                overlay.Element.Label = stateLabel!;
                overlay.Element.StartedAt = GeneratingOverlayControl.ResolveAnchor(
                    pending!.Id, MediaGenerationPresentation.AnchorTimestamp(pending));
                overlay.Element.OverlayCornerRadius = new CornerRadius(AppTheme.Radius.Concentric(AppTheme.Radius.XsSm, inset));
            }
            else
            {
                visual.EndGenerating();
            }

            var wave = (Bars: false, Note: false);
            if (clip.MediaType == ClipType.audio && state == MediaGenerationState.None)
            {
                var wT0 = System.Diagnostics.Stopwatch.GetTimestamp();
                wave = DrawClipWaveform(visual, clip, timeline.Rate.FramesPerSecond, cx, cw, vx, cy, vw, ch, disabled ? clipOpacity : 1, firstAudio);
                waveTicks += System.Diagnostics.Stopwatch.GetTimestamp() - wT0;
            }
            visual.KeepWave(wave.Bars, wave.Note);

            // The name sits between the head and tail blocks, so neither covers it.
            visual.Span = (vx, vw, cx, cw, cy);
            PlaceClipName(clip, visual);

            // Blade must not present trim handles; an edge click would start TrimLeft/TrimRight.
            if (track.Locked
                || mode == EditorToolMode.Blade
                || !(mode == EditorToolMode.Trim || (selected && cw >= TimelineGeometry.MinSelectTrimClipWidth)))
                continue;
            var handleW = TimelineGeometry.TrimHandleVisualWidth(
                cw,
                AppTheme.Spacing.Sm,
                trimToolActive: mode == EditorToolMode.Trim);
            if (handleW <= 0) continue;
            if (cx + handleW >= _viewLeft - 8 && cx <= viewRight + 8 && !EdgeHasCut(clip, left: true))
                DrawEdgeHandle(lane, handles++, LocalX(cx), cy, handleW, ch, clip.Id, label, ti, left: true);
            var rightHandleX = cx + cw - handleW;
            if (rightHandleX + handleW >= _viewLeft - 8 && rightHandleX <= viewRight + 8 && !EdgeHasCut(clip, left: false))
                DrawEdgeHandle(lane, handles++, LocalX(rightHandleX), cy, handleW, ch, clip.Id, label, ti, left: false);
        }
        SyncOrder(lane.ClipHost.Children, lane.Clips, clips);
        ReleaseUnclaimedClips();
        for (var i = handles; i < lane.Handles.Count; i++) lane.Handles[i].Show(false);

        DrawTransitionBlocks(ti);
        DrawLockScrim(lane, track.Locked, y, h);
        return (filmTicks, waveTicks);
    }

    private void DrawLockScrim(TrackLane lane, bool locked, double y, double h)
    {
        if (lane.LockScrim is null)
        {
            if (!locked) return;
            lane.LockScrim = new(new Border
            {
                Background = new SolidColorBrush(Color.FromArgb(38, 0, 0, 0)),
                BorderBrush = new SolidColorBrush(Color.FromArgb(
                    72, AppTheme.Accent.Primary.R, AppTheme.Accent.Primary.G, AppTheme.Accent.Primary.B)),
                BorderThickness = new Thickness(0, 1, 0, 1),
                IsHitTestVisible = false,
            });
            lane.Root.Children.Add(lane.LockScrim.Element);
        }
        lane.LockScrim.Show(locked);
        if (!locked) return;
        lane.LockScrim.Size(_viewWidth, Math.Max(1, h - 1));
        lane.LockScrim.Place(0, y);
    }

    private void DrawEdgeHandle(
        TrackLane lane, int index, double x, double y, double w, double h, string clipId, string clipLabel, int trackIndex, bool left)
    {
        if (index == lane.Handles.Count)
        {
            var added = new EdgeHandle();
            added.Element.PointerPressed += Edge_PointerPressed;
            lane.Handles.Add(added);
            lane.HandleHost.Children.Add(added.Element);
        }
        var handle = lane.Handles[index];
        var height = Math.Max(AppTheme.Spacing.SmMd, h);
        handle.SetLook(clipId, trackIndex, clipLabel, left);
        handle.SetGrip(w, height);
        handle.Size(w, height);
        handle.Place(x, y);
        handle.Show(true);
    }

    private RulerVisuals? _ruler;

    private void DrawRuler(int fps)
    {
        _ruler ??= new RulerVisuals(RulerCanvas.Children);
        var ruler = _ruler;
        var timeline = _session?.ActiveTimeline;
        var rulerH = Theme.Layout.RulerHeight;
        DrawRulerMarkSpan(ruler, timeline, rulerH);

        ruler.BeginScale();
        var major = TimelineGeometry.MajorTickIntervalFrames(_pixelsPerFrame, fps);
        if (major > 0) DrawRulerScale(ruler, timeline, fps, major, rulerH);
        ruler.EndScale();

        // Marker glyphs on the ruler — a small diamond in the marker's colour at its
        // frame, clipped to the visible range like the ticks, tooltip "name · timecode".
        DrawRulerMarkers(ruler, major > 0 ? timeline : null, fps);
        DrawRulerMarkHandles(ruler, major > 0 ? timeline : null, fps, rulerH);
    }

    private void DrawRulerScale(RulerVisuals ruler, Timeline? timeline, int fps, int major, double rulerH)
    {
        var minors = TimelineGeometry.MinorSubdivisions(major, _pixelsPerFrame);
        var minorStep = minors > 0 ? major / minors : 0;
        var (startFrame, endFrame) = TimelineGeometry.VisibleTickFrames(
            _viewLeft, _viewLeft + _viewWidth, _pixelsPerFrame, major);

        const double rulerOverscan = 64;
        if (minorStep > 0)
        {
            var minorBrush = BrushOf(Color.FromArgb(100, 255, 255, 255));
            var f = startFrame / minorStep * minorStep;
            for (; f <= endFrame; f += minorStep)
            {
                if (f % major == 0) continue;
                var x = LocalX(f * _pixelsPerFrame);
                if (x < -rulerOverscan || x > _viewWidth + rulerOverscan) continue;
                var mid = minors % 2 == 0 && major / 2 > 0 && f % (major / 2) == 0;
                ruler.NextTick(minorBrush, x, rulerH - (mid ? 6 : 4), mid ? 6 : 4);
            }
        }

        var majorFrame = startFrame / major * major;
        var majorPx = major * _pixelsPerFrame;
        for (var f = majorFrame; f <= endFrame; f += major)
        {
            var x = LocalX(f * _pixelsPerFrame);
            if (x < -rulerOverscan || x > _viewWidth + rulerOverscan) continue;
            ruler.NextTick(AppTheme.Text.MutedBrush, x, rulerH - 8, 8);
            if (x < -1 || x > _viewWidth + 1) continue;
            // Abbreviate by available spacing — the tighter of the next tick and the
            // viewport edge — instead of overlapping or dropping labels. Empty means tick only.
            var availablePx = Math.Min(majorPx, _viewWidth - x)
                - (TimelineGeometry.RulerLabelOffsetPx + TimelineGeometry.RulerLabelGapPx);
            var text = TimelineGeometry.RulerLabel(f, fps, availablePx, timeline?.UsesDropFrame == true);
            if (text.Length > 0) ruler.NextLabel(text, x + TimelineGeometry.RulerLabelOffsetPx, 2);
        }
    }

    private (int? InFrame, int? OutFrame) EffectiveMarks(Timeline timeline)
    {
        var inFrame = _markDragKind == MarkDragKind.In ? _markDragPreviewFrame : timeline.InFrame;
        var outFrame = _markDragKind == MarkDragKind.Out ? _markDragPreviewFrame : timeline.OutFrame;
        return (inFrame, outFrame);
    }

    private void DrawRulerMarkSpan(RulerVisuals ruler, Timeline? timeline, double rulerH)
    {
        var (inMark, outMark) = timeline is null ? (null, null) : EffectiveMarks(timeline);
        var start = Math.Max(0, inMark ?? 0);
        var end = outMark ?? Math.Max(timeline?.TotalFrames ?? 0, start);
        const double overscan = 64;
        var vis = (inMark.HasValue || outMark.HasValue) && end > start
            ? TimelineGeometry.IntersectHorizontal(
                start * _pixelsPerFrame, (end - start) * _pixelsPerFrame, _viewLeft - overscan, _viewLeft + _viewWidth + overscan)
            : null;
        ruler.ShowSpan(vis is not null);
        if (vis is not { } span) return;
        ruler.Band.Size(Math.Max(1, span.Width), rulerH);
        ruler.Band.Place(LocalX(span.X), 0);
        ruler.BandTop.Size(Math.Max(1, span.Width), 2);
        ruler.BandTop.Place(LocalX(span.X), 0);
    }

    private void DrawRulerMarkHandles(RulerVisuals ruler, Timeline? timeline, int fps, double rulerH)
    {
        var (inMark, outMark) = timeline is null ? (null, null) : EffectiveMarks(timeline);
        DrawMarkHandle(ruler.In, inMark, "In", fps, timeline?.UsesDropFrame == true, rulerH);
        DrawMarkHandle(ruler.Out, outMark, "Out", fps, timeline?.UsesDropFrame == true, rulerH);
    }

    private void DrawMarkHandle(MarkHandleVisual handle, int? mark, string label, int fps, bool dropFrame, double rulerH)
    {
        var x = LocalX((mark ?? 0) * _pixelsPerFrame);
        var shown = mark.HasValue && x >= -16 && x <= _viewWidth + 16;
        handle.Show(shown);
        if (!shown) return;
        if (!handle.Wired)
        {
            handle.Hit.Element.PointerPressed += MarkHandle_PointerPressed;
            handle.Wired = true;
        }
        handle.Place(x, rulerH);
        handle.Describe(label, TimelineGeometry.FormatTimecodeFull(mark!.Value, fps, dropFrame));
    }

    private Retained<Rectangle>? _inGuide;
    private Retained<Rectangle>? _outGuide;

    private void DrawLaneMarkGuides(Timeline timeline)
    {
        var (inMark, outMark) = EffectiveMarks(timeline);
        var height = Math.Max(_geo.ContentHeight, BodyContent.Height);
        _inGuide = DrawGuide(_inGuide, inMark);
        _outGuide = DrawGuide(_outGuide, outMark);

        Retained<Rectangle>? DrawGuide(Retained<Rectangle>? guide, int? mark)
        {
            var x = LocalX((mark ?? 0) * _pixelsPerFrame);
            var shown = mark.HasValue && height > 0 && x >= -2 && x <= _viewWidth + 2;
            if (!shown)
            {
                guide?.Show(false);
                return guide;
            }
            if (guide is null)
            {
                guide = new(new Rectangle
                {
                    Fill = BrushOf(Color.FromArgb(
                        84, AppTheme.Accent.Readable.R, AppTheme.Accent.Readable.G, AppTheme.Accent.Readable.B)),
                    IsHitTestVisible = false,
                });
                Canvas.SetZIndex(guide.Element, 1);
                LaneCanvas.Children.Add(guide.Element);
            }
            guide.Size(1, height);
            guide.Place(x, 0);
            guide.Show(true);
            return guide;
        }
    }

    private void DrawRulerMarkers(RulerVisuals ruler, Timeline? timeline, int fps)
    {
        // (Premiere pass) + + marker diamond head + stem, and a duration bar for a
        // range marker, filtered by MarkerPalette.ActiveFilter. every duration bar goes under
        // every head; heads go down in kind order (shot cuts first, manual last) with a ruler-coloured
        // outline, so neighbours read as overlapping marks rather than one blot. A head almost on top of
        // a later-drawn one (closer than half a head) is left out: only a sliver of it would show. Its
        // stem stays, so a cluster shows as one head over several stems. A hovered head grows and
        // comes to the top.
        var rulerH = Theme.Layout.RulerHeight;
        // The head sits between the timecode labels (top 2) and the 8 px major ticks, as in
        // Premiere. Drawn at the top, it painted over the label digit at its frame.
        var headTop = rulerH - 8 - 1 - MarkerPalette.HeadHalfPx * 2;
        var headMid = headTop + MarkerPalette.HeadHalfPx;
        var visible = timeline is null || timeline.Markers.Count == 0
            ? []
            : timeline.Markers
                .Where(MarkerPalette.MatchesActiveFilter)
                .OrderBy(MarkerPalette.DrawOrder)
                .ThenBy(m => m.Frame)
                .ToList();

        ruler.BeginRanges();
        foreach (var marker in visible)
        {
            if (marker.EndFrame is not int endFrame || endFrame <= marker.Frame) continue;
            var startPx = marker.Frame * _pixelsPerFrame;
            var widthPx = (endFrame - marker.Frame) * _pixelsPerFrame;
            var vis = TimelineGeometry.IntersectHorizontal(startPx, widthPx, _viewLeft - 8, _viewLeft + _viewWidth + 8);
            if (vis is not { } span) continue;
            ruler.NextRange(
                BrushOf(MarkerPalette.Resolve(marker)),
                LocalX(span.X),
                headMid - MarkerPalette.RangeBarHeightPx / 2,
                Math.Max(MarkerPalette.RangeBarHeightPx, span.Width));
        }
        ruler.EndRanges();

        var hidden = CoveredHeads(visible);
        var onScreen = new List<(Marker Marker, double X, bool Covered)>();
        for (var index = 0; index < visible.Count; index++)
        {
            var x = LocalX(visible[index].Frame * _pixelsPerFrame);
            if (x >= -8 && x <= _viewWidth + 8) onScreen.Add((visible[index], x, hidden[index]));
        }

        var wanted = ruler.ClaimMarkers(onScreen.Select(entry => entry.Marker.Id), () =>
        {
            var added = new MarkerVisual(headTop, headMid, rulerH);
            added.Hit.Element.PointerPressed += RulerMarker_PointerPressed;
            added.Hit.Element.DoubleTapped += RulerMarker_DoubleTapped;
            return added;
        });
        for (var i = 0; i < wanted.Count; i++)
        {
            var (marker, x, covered) = onScreen[i];
            var visual = wanted[i];
            visual.Place(x);
            visual.SetFill(BrushOf(MarkerPalette.Resolve(marker)));
            visual.SetCovered(covered);
            var words = new MarkerWords(
                marker.Id, marker.Frame, marker.EndFrame, marker.Name, marker.Color, marker.Note, marker.Kind, marker.Score, fps, timeline!.UsesDropFrame);
            if (visual.Words == words) continue;
            visual.Words = words;
            visual.Hit.Element.Tag = marker.Id;
            var name = string.IsNullOrWhiteSpace(marker.Name) ? "Marker" : marker.Name;
            var timecode = MarkerPalette.FormatTimeRange(marker, fps, timeline.UsesDropFrame, full: false);
            ToolTipService.SetToolTip(visual.Hit.Element, MarkerPalette.FormatTooltip(marker, fps, timeline.UsesDropFrame));
            AutomationProperties.SetName(visual.Hit.Element, MarkerPalette.IsDetectedKind(marker.Kind)
                ? $"{name}, {MarkerPalette.KindDisplayName(marker.Kind)}{(MarkerPalette.FormatScore(marker.Score) is { } sc ? $", {sc}" : "")} at {timecode}"
                : $"{name} at {timecode}");
        }
        ruler.SyncMarkers(wanted);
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
