using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Temno.App.Theme;
using Temno.App.Views.Editor;
using Temno.Core.Session;

namespace Temno.App.Controls.TimelineChrome;

/// <summary>
/// Full-height 32 px stereo peak meter beside the timeline lanes (Mac AudioMeterView).
/// </summary>
public sealed partial class AudioLevelMeterControl : UserControl, IEditorPanelSurface
{
    public bool IsLiveGestureActive => false;

    public AudioLevelMeterControl()
    {
        InitializeComponent();
        Unloaded += OnUnloaded;
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
        => UpdateLevels(0, 0);

    public void BindSession(ProjectSession? session)
    {
        if (session is null)
            UpdateLevels(0, 0);
    }

    public void RefreshFromSession() { }
    public void SetPlayheadFrame(int frame) { }
    public void FlushPendingEdits() { }

    public void Sample(TimelineAudioLevelSampler sampler, int playheadFrame, bool isPlaying, bool force = false)
    {
        var (left, right) = sampler.ReadLevels(playheadFrame, isPlaying, force);
        UpdateLevels(left, right);
    }

    public void UpdateLevels(float left, float right)
    {
        // Full-height meter column (Mac AudioMeterView); fall back if not laid out yet.
        var maxH = Math.Max(24, (MeterLeft.Parent as FrameworkElement)?.ActualHeight ?? 80) - 4;
        MeterLeft.Height = Math.Clamp(left, 0, 1) * maxH;
        MeterRight.Height = Math.Clamp(right, 0, 1) * maxH;
        MeterLeft.Fill = left > 0.9 ? AppTheme.Status.ErrorBrush
            : left > 0.7 ? AppTheme.Status.WarningBrush
            : AppTheme.Status.SuccessBrush;
        MeterRight.Fill = right > 0.9 ? AppTheme.Status.ErrorBrush
            : right > 0.7 ? AppTheme.Status.WarningBrush
            : AppTheme.Status.SuccessBrush;
    }
}

/// <summary>
/// Reads stereo peak levels for the active timeline playhead via an injected audio level delegate,
/// keeping <see cref="AudioLevelMeterControl"/> decoupled from preview/playback hosts.
/// </summary>
public sealed class TimelineAudioLevelSampler(
    Func<bool> hasSession,
    Func<int, (float Left, float Right)> readLevels)
{
    public (float Left, float Right) ReadLevels(int playheadFrame, bool isPlaying, bool force = false)
        => hasSession() && (isPlaying || force)
            ? readLevels(playheadFrame)
            : (0f, 0f);
}
