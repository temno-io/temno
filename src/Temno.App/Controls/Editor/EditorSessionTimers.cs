using Temno.Core.IO;
using DispatcherQueue = Microsoft.UI.Dispatching.DispatcherQueue;
using DispatcherQueueTimer = Microsoft.UI.Dispatching.DispatcherQueueTimer;

namespace Temno.App.Controls.Editor;

/// <summary>
/// Owns debounced session-mutation refresh scheduling (with max-wait and live-edit quiet window)
/// and the 60-second editor autosave timer.
/// </summary>
public sealed class EditorSessionTimers
{
    private const int SessionRefreshDebounceMs = 250;
    private const int SessionRefreshMaxWaitMs = 1000;
    private const int LiveEditQuietMs = 400;
    private static readonly string? RefreshTracePath = EnvCompat.Get("TEMNO_REFRESH_TRACE");

    private readonly DispatcherQueue _dispatcher;
    private readonly Func<bool> _isGestureActive;
    private readonly Action _runRefresh;
    private readonly Action _runAutosave;

    private DispatcherQueueTimer? _refreshTimer;
    private DispatcherQueueTimer? _autosaveTimer;
    private long _refreshPendingSince;
    private long _lastLivePreview;
    private bool _refreshActive = true;

    public EditorSessionTimers(
        DispatcherQueue dispatcher,
        Func<bool> isGestureActive,
        Action runRefresh,
        Action runAutosave)
    {
        _dispatcher = dispatcher;
        _isGestureActive = isGestureActive;
        _runRefresh = runRefresh;
        _runAutosave = runAutosave;
    }

    public void MarkLivePreview() => _lastLivePreview = Environment.TickCount64;
    public void ClearLivePreview() => _lastLivePreview = 0;
    public void ResetPendingSince() => _refreshPendingSince = 0;
    public void ActivateRefresh() => _refreshActive = true;

    public void ScheduleRefresh()
    {
        if (!_refreshActive) return;
        var now = Environment.TickCount64;
        if (_refreshPendingSince == 0)
            _refreshPendingSince = now;
        else if (now - _refreshPendingSince >= SessionRefreshMaxWaitMs)
        {
            _refreshTimer?.Stop();
            TryExecuteRefresh();
            return;
        }

        _refreshTimer ??= _dispatcher.CreateTimer();
        _refreshTimer.Interval = TimeSpan.FromMilliseconds(SessionRefreshDebounceMs);
        _refreshTimer.IsRepeating = false;
        _refreshTimer.Tick -= RefreshTimer_Tick;
        _refreshTimer.Tick += RefreshTimer_Tick;
        _refreshTimer.Start();
    }

    public void StopRefresh()
    {
        _refreshActive = false;
        if (_refreshTimer is null) return;
        _refreshTimer.Stop();
        _refreshTimer.Tick -= RefreshTimer_Tick;
        _refreshTimer = null;
    }

    public void StartAutosave()
    {
        _autosaveTimer ??= _dispatcher.CreateTimer();
        _autosaveTimer.Interval = TimeSpan.FromSeconds(60);
        _autosaveTimer.IsRepeating = true;
        _autosaveTimer.Tick -= AutosaveTimer_Tick;
        _autosaveTimer.Tick += AutosaveTimer_Tick;
        _autosaveTimer.Start();
    }

    public void StopAutosave()
    {
        if (_autosaveTimer is null) return;
        _autosaveTimer.Stop();
        _autosaveTimer.Tick -= AutosaveTimer_Tick;
    }

    public static void TraceRefresh()
    {
        if (string.IsNullOrEmpty(RefreshTracePath)) return;
        try { File.AppendAllText(RefreshTracePath, $"{DateTime.UtcNow:HH:mm:ss.fff} RefreshAfterEdit{Environment.NewLine}"); }
        catch { }
    }

    private void RefreshTimer_Tick(DispatcherQueueTimer sender, object args)
    {
        try { TryExecuteRefresh(); }
        catch { /* control may be mid-unload */ }
    }

    private void TryExecuteRefresh()
    {
        if (_isGestureActive()
            || (_lastLivePreview != 0 && Environment.TickCount64 - _lastLivePreview < LiveEditQuietMs))
        {
            _refreshTimer?.Stop();
            _refreshTimer?.Start();
            return;
        }
        _refreshPendingSince = 0;
        _runRefresh();
    }

    private void AutosaveTimer_Tick(DispatcherQueueTimer sender, object args) => _runAutosave();
}
