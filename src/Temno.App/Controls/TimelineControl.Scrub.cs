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
using Colors = Microsoft.UI.Colors;

namespace Temno.App.Controls;

public sealed partial class TimelineControl : UserControl
{
    /// <summary>Raised when the user starts scrubbing the playhead (so preview can pause).</summary>
    public event EventHandler? ScrubStarted;

    /// <summary>Raised when playhead scrub ends.</summary>
    public event EventHandler? ScrubEnded;

    private void Playhead_PointerPressed(object sender, PointerRoutedEventArgs e)
    {
        if (_dragKind != DragKind.None || _marqueeSelecting || _draggingPlayhead || _seeking || _markDragKind != MarkDragKind.None) return;
        if (!e.GetCurrentPoint(RulerHost).Properties.IsLeftButtonPressed) return;
        ClearBladeIndication();
        ClearClipTrimHover();
        _draggingPlayhead = true;
        ScrubStarted?.Invoke(this, EventArgs.Empty);
        if ((sender as UIElement)?.CapturePointer(e.Pointer) != true)
        {
            _draggingPlayhead = false;
            PersistPlayhead();
            ScrubEnded?.Invoke(this, EventArgs.Empty);
        }
        e.Handled = true;
    }

    private void Playhead_PointerMoved(object sender, PointerRoutedEventArgs e)
    {
        if (!_draggingPlayhead) return;
        var viewX = e.GetCurrentPoint(RulerHost).Position.X;
        SeekFromViewportX(viewX);
        MaybeAutoScrollViewportX(viewX);
        e.Handled = true;
    }

    private void Playhead_PointerReleased(object sender, PointerRoutedEventArgs e)
    {
        if (!_draggingPlayhead) return;
        _draggingPlayhead = false;
        PersistPlayhead();
        ScrubEnded?.Invoke(this, EventArgs.Empty);
        (sender as UIElement)?.ReleasePointerCapture(e.Pointer);
        e.Handled = true;
    }

    private void Playhead_PointerCaptureLost(object sender, PointerRoutedEventArgs e)
    {
        if (!_draggingPlayhead) return;
        _draggingPlayhead = false;
        PersistPlayhead();
        ScrubEnded?.Invoke(this, EventArgs.Empty);
    }

    private void RulerCanvas_PointerPressed(object sender, PointerRoutedEventArgs e)
    {
        if (_dragKind != DragKind.None || _marqueeSelecting || _draggingPlayhead || _seeking || _markDragKind != MarkDragKind.None) return;
        var current = e.GetCurrentPoint(RulerHost);
        if (current.Properties.IsRightButtonPressed)
        {
            ShowRulerContextMenu(RulerHost, current.Position);
            e.Handled = true;
            return;
        }
        if (!current.Properties.IsLeftButtonPressed) return;
        ClearBladeIndication();
        ClearClipTrimHover();
        _seeking = true;
        ScrubStarted?.Invoke(this, EventArgs.Empty);
        SeekFromViewportX(current.Position.X);
        if (!RulerHost.CapturePointer(e.Pointer))
        {
            _seeking = false;
            PersistPlayhead();
            ScrubEnded?.Invoke(this, EventArgs.Empty);
        }
        e.Handled = true;
    }

    private void RulerCanvas_PointerMoved(object sender, PointerRoutedEventArgs e)
    {
        if (_markDragKind != MarkDragKind.None)
        {
            HandleMarkDragMoved(e);
            return;
        }
        if (!_seeking) return;
        var point = e.GetCurrentPoint(RulerHost).Position;
        SeekFromViewportX(point.X);
        MaybeAutoScrollViewportX(point.X);
        e.Handled = true;
    }

    private void RulerCanvas_PointerReleased(object sender, PointerRoutedEventArgs e)
    {
        if (_markDragKind != MarkDragKind.None)
        {
            HandleMarkDragReleased(e);
            return;
        }
        if (!_seeking) return;
        _seeking = false;
        PersistPlayhead();
        ScrubEnded?.Invoke(this, EventArgs.Empty);
        RulerHost.ReleasePointerCapture(e.Pointer);
        e.Handled = true;
    }

    private void RulerCanvas_PointerCaptureLost(object sender, PointerRoutedEventArgs e)
    {
        if (_markDragKind != MarkDragKind.None)
        {
            _markDragKind = MarkDragKind.None;
            _markDragPreviewFrame = null;
            _markDragGrabOffsetPx = 0;
            Rebuild();
            return;
        }
        if (!_seeking) return;
        _seeking = false;
        PersistPlayhead();
        ScrubEnded?.Invoke(this, EventArgs.Empty);
    }

    private void MarkHandle_PointerPressed(object sender, PointerRoutedEventArgs e)
    {
        if (_session is null || _dragKind != DragKind.None || _marqueeSelecting || _draggingPlayhead || _seeking) return;
        if (sender is not FrameworkElement { Tag: MarkDragKind kind } || kind == MarkDragKind.None) return;
        var current = e.GetCurrentPoint(RulerHost);
        if (current.Properties.IsRightButtonPressed)
        {
            ShowRulerContextMenu(RulerHost, current.Position);
            e.Handled = true;
            return;
        }
        if (!current.Properties.IsLeftButtonPressed) return;

        ClearBladeIndication();
        ClearClipTrimHover();
        _markDragKind = kind;
        var timeline = _session.ActiveTimeline;
        _markDragPreviewFrame = kind == MarkDragKind.In ? timeline.InFrame : timeline.OutFrame;
        _markDragGrabOffsetPx = _markDragPreviewFrame is int startFrame
            ? current.Position.X - (startFrame * _pixelsPerFrame - BodyScroll.HorizontalOffset)
            : 0;
        // Capture on RulerHost (not the transient handle rect) so redrawing RulerCanvas during drag keeps capture.
        if (!RulerHost.CapturePointer(e.Pointer))
        {
            _markDragKind = MarkDragKind.None;
            _markDragPreviewFrame = null;
            _markDragGrabOffsetPx = 0;
        }
        e.Handled = true;
    }

    private void HandleMarkDragMoved(PointerRoutedEventArgs e)
    {
        if (_session is null) return;
        var viewX = e.GetCurrentPoint(RulerHost).Position.X;
        var rawFrame = TimelineGeometry.FrameAtViewportX(viewX - _markDragGrabOffsetPx, BodyScroll.HorizontalOffset, _pixelsPerFrame);
        var clamped = ClampDraggedMarkFrame(_session.ActiveTimeline, _markDragKind, rawFrame);
        if (clamped != _markDragPreviewFrame)
        {
            _markDragPreviewFrame = clamped;
            RedrawRulerMarksOnly();
        }
        MaybeAutoScrollViewportX(viewX);
        e.Handled = true;
    }

    private void HandleMarkDragReleased(PointerRoutedEventArgs e)
    {
        var kind = _markDragKind;
        var previewFrame = _markDragPreviewFrame;
        _markDragKind = MarkDragKind.None;
        _markDragPreviewFrame = null;
        _markDragGrabOffsetPx = 0;
        RulerHost.ReleasePointerCapture(e.Pointer);
        if (_session is not null && previewFrame is int targetFrame)
        {
            var result = kind == MarkDragKind.In
                ? EditCommands.SetInMark(_session, targetFrame)
                : EditCommands.SetOutMark(_session, targetFrame);
            if (result.Ok) NotifyEdited();
            else Rebuild();
        }
        else
        {
            Rebuild();
        }
        e.Handled = true;
    }

    private static int ClampDraggedMarkFrame(Timeline timeline, MarkDragKind kind, int rawFrame)
    {
        var maxFrame = Math.Max(1, timeline.TotalFrames);
        if (kind == MarkDragKind.In)
        {
            var upper = timeline.OutFrame is int outF ? Math.Max(0, outF - 1) : maxFrame;
            return Math.Clamp(rawFrame, 0, upper);
        }
        var lower = timeline.InFrame is int inF ? inF + 1 : 1;
        return Math.Clamp(rawFrame, lower, Math.Max(lower, maxFrame));
    }

    private void RedrawRulerMarksOnly()
    {
        if (_session?.ActiveTimeline is not { } timeline) return;
        DrawRuler(timeline.Fps);
    }

    private void ShowRulerContextMenu(FrameworkElement anchor, Point at)
    {
        var timeline = _session?.ActiveTimeline;
        var hasIn = timeline?.InFrame.HasValue == true;
        var hasOut = timeline?.OutFrame.HasValue == true;
        var hasMarks = timeline?.HasMarks == true;
        var hasSelectionOrClip = timeline is not null && (_selectedClipIds.Count > 0 || FindClipIdUnderPlayhead(timeline, _playheadFrame) is not null);

        var flyout = new MenuFlyout();
        void Add(string text, string action, string? accelerator = null, bool enabled = true)
        {
            var item = new MenuFlyoutItem { Text = text, IsEnabled = enabled };
            if (accelerator is not null) item.KeyboardAcceleratorTextOverride = accelerator;
            item.Click += (_, _) => ContextActionRequested?.Invoke(this, action);
            flyout.Items.Add(item);
        }

        Add("Mark In", "mark-in", "I", timeline is not null);
        Add("Mark Out", "mark-out", "O", timeline is not null && _playheadFrame > 0);
        Add("Mark Clip", "mark-clip", "X", hasSelectionOrClip);
        if (timeline is not null)
            AddAdjustmentMenuItems(flyout, FrameAtContentX(BodyScroll.HorizontalOffset + at.X));
        flyout.Items.Add(new MenuFlyoutSeparator());
        Add("Clear In", "clear-in", enabled: hasIn);
        Add("Clear Out", "clear-out", enabled: hasOut);
        Add("Clear In and Out", "clear-marks", "Shift+X", hasMarks);
        flyout.Items.Add(new MenuFlyoutSeparator());
        Add("Go to In", "go-to-in", "Shift+I", hasIn);
        Add("Go to Out", "go-to-out", "Shift+O", hasOut);
        flyout.Items.Add(new MenuFlyoutSeparator());
        Add("Export Marked Range…", "export-range", "Ctrl+M", hasMarks);
        WindowPopout.ShowContextMenuAt(flyout, anchor, at);
    }

    private void SeekFromViewportX(double viewX)
        => PlayheadFrame = TimelineGeometry.FrameAtViewportX(viewX, BodyScroll.HorizontalOffset, _pixelsPerFrame);
    private int FrameAtContentX(double contentX)
        => TimelineGeometry.FrameAtViewportX(contentX, horizontalOffset: 0, _pixelsPerFrame);
    private int FrameAt(double laneX) => FrameAtContentX(ContentX(laneX));
    private int DropFrameAtViewportX(double viewX)
        => TimelineGeometry.DropFrameAtViewportX(viewX, BodyScroll.HorizontalOffset, _pixelsPerFrame);

    private Clip? FindClip(string id)
    {
        if (_session is null) return null;
        foreach (var t in _session.ActiveTimeline.Tracks)
        {
            var c = t.Clips.FirstOrDefault(x => x.Id == id);
            if (c is not null) return c;
        }
        return null;
    }

    private bool TryClipAt(Point lanePoint, out Clip clip, out int trackIndex)
    {
        clip = null!;
        trackIndex = -1;
        if (_session is null)
            return false;
        var contentX = ContentX(lanePoint.X);
        var tracks = _session.ActiveTimeline.Tracks;
        for (var ti = tracks.Count - 1; ti >= 0; ti--)
        {
            foreach (var candidate in tracks[ti].Clips)
            {
                var (clipX, clipY, clipW, clipH) = _geo.ClipRect(candidate, ti);
                if (contentX < clipX || contentX >= clipX + clipW || lanePoint.Y < clipY || lanePoint.Y >= clipY + clipH)
                    continue;
                clip = candidate;
                trackIndex = ti;
                return true;
            }
        }
        return false;
    }

    private int TrackIndexOf(string clipId)
    {
        if (_session is null)
            return -1;
        var tracks = _session.ActiveTimeline.Tracks;
        for (var i = 0; i < tracks.Count; i++)
        {
            if (tracks[i].Clips.Any(clip => string.Equals(clip.Id, clipId, StringComparison.Ordinal)))
                return i;
        }
        return -1;
    }
}
