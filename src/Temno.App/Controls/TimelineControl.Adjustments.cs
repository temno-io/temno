using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Temno.Core.Models;
using Temno.Core.Session;
using Windows.Foundation;

namespace Temno.App.Controls;

public sealed partial class TimelineControl
{
    public void AddAdjustmentLayerAtPlayhead()
    {
        if (_session is null) return;
        var result = MediaLibraryCommands.AddAdjustmentLayerAtPlayhead(_session, _playheadFrame, out var layer);
        if (result.Ok && layer is not null) SelectAdjustment(layer);
    }

    private void AddAdjustmentMenuItems(MenuFlyout menu, int frame)
    {
        if (_session is not { } session) return;
        var timeline = session.ActiveTimeline;
        var selected = _selectedClipIds.ToHashSet(StringComparer.Ordinal);
        if (timeline.Tracks.Any(t => t.Type == ClipType.video && t.Clips.Any(c => selected.Contains(c.Id))))
        {
            var selection = new MenuFlyoutItem { Text = "Add adjustment layer over selection" };
            AutomationProperties.SetName(selection, selection.Text);
            ToolTipService.SetToolTip(selection, "Cover the selected picture clips from the first start to the last end.");
            selection.Click += (_, _) =>
            {
                if (_session?.ActiveTimeline != timeline) return;
                var result = MediaLibraryCommands.AddAdjustmentOverSelection(session, selected, out var layer);
                if (result.Ok && layer is not null) SelectAdjustment(layer);
            };
            menu.Items.Add(selection);
        }
        var here = new MenuFlyoutItem { Text = "Add adjustment layer here" };
        AutomationProperties.SetName(here, here.Text);
        ToolTipService.SetToolTip(here, "Start at the clicked frame, regardless of In and Out marks.");
        here.Click += (_, _) =>
        {
            if (_session?.ActiveTimeline != timeline) return;
            var result = MediaLibraryCommands.AddAdjustmentLayerHere(session, frame, out var layer);
            if (result.Ok && layer is not null) SelectAdjustment(layer);
        };
        menu.Items.Add(here);
    }

    private void SelectAdjustment(Clip layer)
    {
        var track = _session?.ActiveTimeline.Tracks.FirstOrDefault(t => t.Clips.Contains(layer));
        SetSelectedClip(layer.Id);
        PlayheadFrame = layer.StartFrame;
        TimelineEdited?.Invoke(this, EventArgs.Empty);
        EnsurePlayheadVisible();
        if (track is not null)
            DispatcherQueue.TryEnqueue(() => ScrollTrackIntoView(track.Id));
    }

    private (int Frame, int? Track) AdjustmentTarget(Point position)
    {
        if (ActiveTimelineHasNoClips()) return (0, null);
        var frame = DropFrameAtViewportX(position.X);
        return (frame, position.Y < 0 ? null : _geo.TrackAtY(position.Y + BodyScroll.VerticalOffset));
    }

    private bool InsertAdjustmentAsset(string mediaRef, int frame, int? track)
    {
        if (_session is null) return false;
        var result = MediaLibraryCommands.PlaceAdjustmentAsset(_session, mediaRef, frame, track, out var layer);
        if (!result.Ok || layer is null) return false;
        SelectAdjustment(layer);
        return true;
    }
}
