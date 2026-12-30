using System.Runtime.InteropServices;
using System.Runtime.InteropServices.WindowsRuntime;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Temno.App.Audio;
using Temno.App.Controls.Shared;
using Temno.App.Services;
using Temno.App.Theme;
using Temno.Core.Captions;
using Temno.Core.Editing;
using Temno.Core.IO;
using Temno.Core.Lottie;
using Temno.Core.Models;
using Temno.Core.Preview;
using Temno.Core.Session;
using Temno.Core.Ui;
using Temno.Media;
using Temno.Media.Cache;
using Temno.Media.Audio;
using Temno.Media.Lottie;
using Temno.Media.Playback;
using Windows.Foundation;
using Windows.Media.Playback;
using NativeMediaSource = Windows.Media.Core.MediaSource;

using Temno.App.ViewModels;

namespace Temno.App.Controls;

public sealed partial class PreviewHostControl : UserControl
{
    private bool CanPlayActiveTab()
    {
        if (_tabs.IsTimeline) return true;
        var type = _tabs.Active.MediaType;
        if (!SourceMonitorPlayback.CanPlay(type)) return false;
        return (type is not ClipType.video and not ClipType.lottie) || ActiveSourceFileExists();
    }

    private bool ActiveSourceFileExists()
    {
        var mediaRef = _tabs.Active.MediaRef;
        if (mediaRef is null) return false;
        var path = _session?.Resolver.ResolvePath(mediaRef);
        return !string.IsNullOrWhiteSpace(path) && File.Exists(path);
    }

    private void CancelPrerolls()
    {
        var queue = _previewQueue;
        _previewQueue = null;
        queue?.Dispose();
    }

    private long _queueStarted;

    private void BeginPreviewQueue(int start)
    {
        CancelPrerolls();
        var provider = _provider;
        var session = _session;
        if (provider is null || session is null || _resourcesDisposed || !_tabs.IsTimeline || UsesNativeVideo) return;
        var timeline = session.ActiveTimeline;
        var end = timeline.TotalFrames;
        if (start >= end) return;

        // Join an in-flight paused render at the same position. Only its waiter is superseded.
        _decodeGeneration++;
        _decodeCts?.Cancel();
        _decodeBusy = false;
        _pendingFrame = null;
        var preroll = new PreviewPreroll(_playbackFrames, timeline, session.Resolver, SessionTimelineLookup.For(session));
        _queueStarted = System.Diagnostics.Stopwatch.GetTimestamp();
        var queue = provider.StartQueue(timeline, start, preroll, _displayPool,
            string.IsNullOrEmpty(PlaybackTracePath) ? null : PlaybackTrace);
        _previewQueue = queue;
        ObserveDecode(WatchQueueAsync(queue));
    }

    private async Task WatchQueueAsync(PreviewFrameQueue queue)
    {
        try { await queue.Completion.ConfigureAwait(true); }
        catch (Exception ex)
        {
            if (_resourcesDisposed || _previewQueue != queue) return;
            CancelPrerolls();
            if (ex is not OperationCanceledException)
                await ShowDecodeErrorAsync(ShortStatus(ex.Message)).ConfigureAwait(true);
        }
    }

    private async Task AwaitPreviewAsync(int frame, CancellationToken token)
    {
        if (_previewQueue is not { } queue) return;
        var started = _queueStarted;
        TimeSpan Elapsed() => System.Diagnostics.Stopwatch.GetElapsedTime(started);
        // Several cold readers may need to seek together. Keep the device clock
        // parked until we have their first composite, with a deadline for broken media.
        var deadline = TimeSpan.FromSeconds(5);
        try
        {
            var remaining = deadline - Elapsed();
            if (remaining > TimeSpan.Zero)
                await queue.FirstReady.WaitAsync(remaining, token).ConfigureAwait(true);
            token.ThrowIfCancellationRequested();
            if (_previewQueue != queue) return;
            PresentDueFrame(frame);

            // A stopped seek may supply just one cached picture while frame two
            // still needs a new decoder. Only a run of pictures proves a warm start.
            var first = Elapsed();
            remaining = deadline - first;
            if (remaining > TimeSpan.Zero)
                await queue.Primed.WaitAsync(remaining, token).ConfigureAwait(true);

            // A warm producer can keep filling during the device's silent lead-in.
            // A cached first picture can precede the decoder by a whole seek.
            // Count the extra lead from when the decoder actually started moving.
            var elapsed = Elapsed();
            if (elapsed < TimeSpan.FromMilliseconds(100) || queue.Buffered.IsCompleted) return;
            var limit = elapsed + TimeSpan.FromMilliseconds(500);
            remaining = (limit < deadline ? limit : deadline) - elapsed;
            if (remaining > TimeSpan.Zero)
                await queue.Buffered.WaitAsync(remaining, token).ConfigureAwait(true);
        }
        catch (TimeoutException)
        {
            PlaybackTrace(queue.Primed.IsCompleted ? "video-lead-limit" : "video-timeout", frame);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex)
        {
            if (!token.IsCancellationRequested && _previewQueue == queue)
                await ShowDecodeErrorAsync(ShortStatus(ex.Message)).ConfigureAwait(true);
        }
    }

    private void PresentDueFrame(int due)
    {
        if (_previewQueue is not { } queue || !_followPlayhead || UsesNativeVideo) return;
        if (!queue.TryTake(due, out var frame, out var video)) return;
        if (video is null)
        {
            ShowEmptyTimelineFrame(frame, frame);
            return;
        }
        using (video)
        {
            PresentBgraBuffer(video.Data, checked(video.Width * video.Height * 4), video.Width, video.Height, frame, null);
        }
    }

    private void ResetTransportState()
    {
        PlaybackTrace("lifecycle-reset-frame", PlayheadFrame);
        _decodeGeneration++;
        _decodeCts?.Cancel();
        CancelPrerolls();
        CancelAudio();
        _audioBuffer = null;
        _scrubbing = false;
        _resumeAfterScrub = false;
        _decodeBusy = false;
        _pendingFrame = null;
        StopTimer();
        _sourcePlayer.Pause();
        if (_clock?.IsPlaying == true)
            _clock.Pause();
        SetPlayIcon(isPlaying: false);
        SetAudioStatus(null);
        _displayFrame = -1;
    }

    private void EnsureClock(bool reset = false)
    {
        var fps = MonitorRate;
        var dur = MonitorDurationFrames;
        _playbackFrames.OutputFps = fps;
        if (_clock is null || reset)
        {
            _clock = new PlaybackClock(_audioPlayback, fps, dur);
            _clock.FrameChanged += OnClockFrame;
            _clock.IsPlayingChanged += OnClockPlayingChanged;
        }
        else
        {
            _clock.Fps = fps;
            _clock.DurationFrames = dur;
        }
    }

    private void OnClockFrame(int frame)
    {
        // The scrub setter already publishes this seek. Enqueuing it again would
        // bypass the gesture throttle and decode intermediate positions twice.
        if (_scrubbing && DispatcherQueue.HasThreadAccess) return;
        var generation = _transportGeneration;
        if (_previewQueue is not null && DispatcherQueue.HasThreadAccess)
            Publish();
        else
            DispatcherQueue.TryEnqueue(Publish);

        void Publish()
        {
            if (_resourcesDisposed || generation != _transportGeneration) return;
            StorePlayhead(frame);
            UpdateLabels(frame);
            if (TracingPlaybackTicks)
            {
                PlaybackTrace("tick", frame);
                TraceGcPause();
            }
            if (_followPlayhead && !UsesNativeVideo && _previewQueue is null) RequestFrame(frame);
            RaisePlayheadChanged(frame);
        }
    }

    private void OnClockPlayingChanged(bool isPlaying)
    {
        DispatcherQueue.TryEnqueue(() =>
        {
            if (isPlaying || _resourcesDisposed || IsPlaying || _scrubbing) return;
            StopTimer();
            CancelPrerolls();
            _pendingNativePlay = false;
            if (UsesNativeVideo)
                _sourcePlayer.Pause();
            CancelAudio();
            SetPlayIcon(isPlaying: false);
            PlaybackStateChanged?.Invoke(this, EventArgs.Empty);
        });
    }

    private bool _reportedAudioGap;

    private void CancelAudio()
    {
        var previous = _audioCts;
        _audioCts = null;
        if (previous is not null)
        {
            _ = CancelAsync(previous);
            if (TracingPlaybackTicks || _audioPlayback.IsReady)
                PlaybackTrace("audio-underrun-samples", (int)Math.Min(int.MaxValue, _audioPlayback.MissingFrames));
        }
        _audioPlayback.Clear();
        _reportedAudioGap = false;
        _preparingAudio = false;
        SetAudioPreparingUi(false);
        SetAudioStatus(null);

        static async Task CancelAsync(CancellationTokenSource source)
        {
            try { await source.CancelAsync().ConfigureAwait(false); }
            catch (Exception ex) { System.Diagnostics.Debug.WriteLine(ex); }
            finally { source.Dispose(); }
        }
    }

    private async Task PrepareAudioForScrubAsync()
    {
        if (UsesNativeSourceVideo || !_scrubbing) return;
        CancelAudio();
        var request = _audioCts = new CancellationTokenSource();
        await PrepareAudioAsync(PlayheadFrame, scrub: true, request.Token).ConfigureAwait(true);
    }

    private async Task StartPlaybackAsync()
    {
        if (IsPlaying || _resourcesDisposed) return;
        EnsureClock();
        var frame = _clock!.CurrentFrame;
        if (frame >= MonitorDurationFrames)
        {
            PlayheadFrame = 0;
            frame = 0;
        }
        PlaybackTrace("lifecycle-start-frame", frame);
        PlaybackTrace("fps", MonitorFps);
        PlaybackTrace("dur", MonitorDurationFrames);
        if (_tabs.IsTimeline) ConfigureTimelineNative(frame);
        var useNative = UsesNativeVideo;
        var mixWasapi = _tabs.IsTimeline || !useNative;
        CancelAudio();
        var request = _audioCts = new CancellationTokenSource();
        var token = request.Token;
        _preparingAudio = mixWasapi;
        if (_tabs.IsTimeline && !useNative)
        {
            PlaybackTimerResolution.Acquire();
            BeginPreviewQueue(frame);
        }
        SetPlayIcon(isPlaying: true);
        if (mixWasapi)
        {
            PlaybackStateChanged?.Invoke(this, EventArgs.Empty);
            await PrepareAudioAsync(frame, scrub: false, token).ConfigureAwait(true);
            if (token.IsCancellationRequested) return;
            _preparingAudio = false;
        }
        if (_audioPlayback.StartSeconds is { } start)
            _clock!.PlayAt(start);
        else
            _clock!.Play();
        if (useNative)
        {
            RouteNativeAudio();
            SeekNativeToMonitorFrame(frame);
            _pendingNativePlay = true;
            if (_nativeSourceOpened)
            {
                _pendingNativePlay = false;
                _sourcePlayer.Play();
            }
        }
        PresentDueFrame(frame);
        StartTimer();
        PlaybackStateChanged?.Invoke(this, EventArgs.Empty);
    }

    private void PauseTransport()
    {
        PlaybackTrace("lifecycle-pause-frame", PlayheadFrame);
        _transportGeneration++;
        CancelPrerolls();
        _pendingNativePlay = false;
        if (UsesNativeVideo)
        {
            var frame = NativeMonitorFrame();
            _sourcePlayer.Pause();
            _clock?.SeekToFrame(frame);
        }
        _clock?.Pause();
        CancelAudio();
        StopTimer();
        SetPlayIcon(isPlaying: false);
        PlaybackStateChanged?.Invoke(this, EventArgs.Empty);
    }

    private void SetPlayIcon(bool isPlaying)
    {
        PlayIcon.Icon = isPlaying ? Temno.App.Controls.Shared.Icons.Pause : Temno.App.Controls.Shared.Icons.Play;
    }

    private async Task PrepareAudioAsync(int frame, bool scrub, CancellationToken token)
    {
        var session = _session;
        var timeline = _tabs.IsTimeline ? session?.ActiveTimeline : _sourceAudioTimeline;
        if (session is null || timeline is null) return;
        var pictureReady = Task.CompletedTask;
        try
        {
            if (scrub)
                await Task.Delay(40, token).ConfigureAwait(true);
            token.ThrowIfCancellationRequested();
            SetAudioStatus("Preparing audio…");
            SetAudioPreparingUi(true);
            if (!scrub) pictureReady = AwaitPreviewAsync(frame, token);
            if (_audioBuffer is null || _audioRevision != session.Revision)
            {
                _audioRevision = session.Revision;
                _audioBuffer = PreviewAudioSnapshot.Create(session, timeline);
            }
            if (_audioBuffer is null)
            {
                if (!pictureReady.IsCompleted) SetAudioStatus("Preparing preview…");
                await pictureReady.ConfigureAwait(true);
                token.ThrowIfCancellationRequested();
                SetAudioStatus(TimelineHasRepairableVideo(session, timeline)
                    ? "Audio unavailable: clips lack linked audio. Edit > Restore Linked Audio"
                    : "No active audio clips");
                return;
            }

            var buffer = _audioBuffer;
            var stream = await Task.Run(() => buffer.OpenAsync(frame, scrub, token), token).ConfigureAwait(true);
            token.ThrowIfCancellationRequested();
            using var deviceFailed = !scrub ? new CancellationTokenSource() : null;
            var reportedWarning = false;
            if (deviceFailed is not null)
            {
                // Start the next large PCM allocations before the first tick.
                // The bounded producer can fill while the decoder and device open.
                _ = BufferAheadAsync(stream, token, deviceFailed.Token, reason =>
                {
                    reportedWarning = true;
                    SetAudioStatus($"Audio warning: {ShortStatus(reason)}");
                });
                if (!pictureReady.IsCompleted) SetAudioStatus("Preparing preview…");
            }
            try
            {
                await _audioPlayback.PlayAsync(stream, scrub, pictureReady, token).ConfigureAwait(true);
            }
            catch (Exception ex) when (!token.IsCancellationRequested)
            {
                deviceFailed?.Cancel();
                await pictureReady.ConfigureAwait(true);
                token.ThrowIfCancellationRequested();
                SetAudioStatus($"Audio device unavailable: {ShortStatus(ex.Message)}");
                return;
            }
            token.ThrowIfCancellationRequested();
            if (stream.Diagnostics.Count > 0)
                SetAudioStatus($"Audio warning: {stream.Diagnostics.Count} skipped. {ShortStatus(stream.Diagnostics[0].Reason)}");
            else if (!reportedWarning)
            {
                var status = new List<string> { "Audio ready" };
                foreach (var group in stream.Effects.GroupBy(effect => effect.State))
                    status.Add($"{group.Count()} effect(s) {group.Key.ToString().ToLowerInvariant()}");
                SetAudioStatus(string.Join(" · ", status));
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex)
        {
            await pictureReady.ConfigureAwait(true);
            if (!token.IsCancellationRequested)
                SetAudioStatus($"Audio unavailable: {ShortStatus(ex.Message)}");
        }
        finally
        {
            if (!token.IsCancellationRequested)
                SetAudioPreparingUi(false);
        }
    }

    private async Task BufferAheadAsync(PreviewAudioStream stream, CancellationToken playback,
        CancellationToken deviceFailed, Action<string> onWarning)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(playback, deviceFailed);
        var token = stop.Token;
        void Report(string reason) => DispatcherQueue.TryEnqueue(() =>
        {
            if (!playback.IsCancellationRequested && !deviceFailed.IsCancellationRequested) onWarning(reason);
        });
        try
        {
            await Task.Run(() => stream.FillAsync(issue => Report(issue.Reason), token), token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex) { Report(ex.Message); }
    }


    /// <summary>
    /// Reflects one media file's proxy state into the preview status line. Only the file
    /// the playhead is actually decoding matters, so the newest non-trivial state wins rather than
    /// the control keeping a per-file list: the label is one line of transport chrome, not a
    /// manifest. "Proxy" tells the owner the picture is coming from the optimised copy; "building"
    /// says the original is still being decoded and the frame rate will improve on its own.
    /// </summary>
    private void OnProxyStateChanged(ProxyStatus status)
    {
        _ = status;
        // Derived from the whole set, not from the event that woke us: a timeline can mix a heavy
        // source with one that needs no proxy, and taking the newest event would let a
        // NotWarranted layer erase the label while a proxy is genuinely in use. Building outranks
        // ready outranks failed, because that is the order the owner cares about.
        var states = _proxies?.Statuses ?? [];
        string? text = null;
        if (states.Any(s => s.State == ProxyState.Generating)) text = "Proxy building…";
        else if (states.Any(s => s.State == ProxyState.Ready)) text = "Proxy";
        else if (states.Any(s => s.State == ProxyState.Failed)) text = "Proxy unavailable";

        if (_proxyStatus == text) return;
        _proxyStatus = text;
        // Repaint the label without waiting for the next decode, so a proxy that lands during a
        // pause is still visible.
        RefreshStatusLabel();
    }

    private void SetStatusText(string? message)
    {
        _statusMessage = string.IsNullOrWhiteSpace(message) ? null : message;
        RefreshStatusLabel();
    }

    private void RefreshStatusLabel()
    {
        if (StatusLabel is null) return;
        var text = ComposeStatusText();
        StatusLabel.Text = text;
        StatusLabel.Visibility = _showStatusLabel && !string.IsNullOrEmpty(text)
            ? Visibility.Visible
            : Visibility.Collapsed;
    }

    private string ComposeStatusText()
    {
        if (_statusMessage is null)
            return _lastPresentedSize is not null && _tabs.IsTimeline ? (_proxyStatus ?? string.Empty) : string.Empty;
        if (!_tabs.IsTimeline && _lastPresentedSize is not null && _proxyStatus is not null)
            return $"{_statusMessage} · {_proxyStatus}";
        return _statusMessage;
    }

    private void SetAudioStatus(string? status)
    {
        AudioStatusLabel.Text = status ?? string.Empty;
        AudioStatusLabel.Visibility = string.IsNullOrWhiteSpace(status) ? Visibility.Collapsed : Visibility.Visible;
    }

    /// <summary>
    /// Diagnostics-only mirror of <c>EditCommands.RestoreLinkedAudio</c>'s predicate: is there a video
    /// clip on a video track whose media has audio but which has no audio-track partner yet? Lets the
    /// empty-mix message name the fix instead of stating a technically-true useless fact.
    /// </summary>
    private static bool TimelineHasRepairableVideo(ProjectSession session, Timeline timeline)
    {
        foreach (var track in timeline.Tracks)
        {
            if (track.Muted || track.Hidden || track.Type != ClipType.video) continue;
            foreach (var clip in track.Clips)
            {
                if (clip.MediaType != ClipType.video) continue;
                if (session.Manifest.Entries.FirstOrDefault(e => e.Id == clip.MediaRef)?.HasAudio != true)
                    continue;
                if (!string.IsNullOrEmpty(clip.LinkGroupId)
                    && timeline.Tracks.Any(t => t.Type == ClipType.audio
                        && t.Clips.Any(c => c.LinkGroupId == clip.LinkGroupId)))
                    continue;
                return true;
            }
        }
        return false;
    }

    private void SetAudioPreparingUi(bool preparing)
    {
        if (AudioPrepareRing is null) return;
        AudioPrepareRing.IsActive = preparing;
        AudioPrepareRing.Visibility = preparing ? Visibility.Visible : Visibility.Collapsed;
    }

    private static string ShortStatus(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return "unknown error";
        return value.Length > 52 ? value[..52] + "…" : value;
    }

    private bool _ticking;

    private void StartTimer()
    {
        StopTimer();
        PlaybackTimerResolution.Acquire();
        _timer = DispatcherQueue.CreateTimer();
        // Sample the clock more often than frames are due; dispatcher jitter must not skip frames.
        // PlaybackClock only emits FrameChanged when the logical frame actually advances.
        _timer.Interval = TimeSpan.FromMilliseconds(1000.0 / (4 * Math.Max(30, MonitorRate.FramesPerSecond)));
        _timer.Tick += (timer, _) =>
        {
            // WinUI can pump another timer callback while crossing a COM boundary.
            if (_ticking || !ReferenceEquals(_timer, timer)) return;
            _ticking = true;
            try
            {
                TickTransport();
                if (_previewQueue is not null) PresentDueFrame(PlayheadFrame);
            }
            finally { _ticking = false; }
        };
        _timer.Start();
    }

    private void StopTimer()
    {
        if (_timer is null)
        {
            PlaybackTimerResolution.Release();
            return;
        }
        _timer.Stop();
        _timer = null;
        PlaybackTimerResolution.Release();
    }

    /// <summary>
    /// (step c). The 30 Hz transport timer fired on a steady ~47 ms grid (73% of
    /// intervals in 45–50 ms on traces with and without decode load) — the repeating
    /// <c>DispatcherQueueTimer</c> due time quantizes up to the process timer tick, so the
    /// preview could never be asked for more than ~21 demands/s whatever the decode cost.
    /// Holding 1 ms resolution while the transport runs restores the 33 ms cadence; every
    /// start path funnels through <see cref="StartTimer"/> and every stop through
    /// <see cref="StopTimer"/>, so the request is strictly scoped to active playback.
    /// Standard media-player practice; the export path never touches it.
    /// </summary>
    private static class PlaybackTimerResolution
    {
        private static int _held;
        [System.Runtime.InteropServices.DllImport("winmm.dll")]
        private static extern uint timeBeginPeriod(uint period);

        [System.Runtime.InteropServices.DllImport("winmm.dll")]
        private static extern uint timeEndPeriod(uint period);

        public static void Acquire()
        {
            if (Interlocked.Exchange(ref _held, 1) != 0) return;
            timeBeginPeriod(1);
        }

        public static void Release()
        {
            if (Interlocked.Exchange(ref _held, 0) != 1) return;
            timeEndPeriod(1);
        }
    }

    private int _decodingFrame = -1;

    private void RequestFrame(int frame, bool force = false)
    {
        if (_resourcesDisposed) return;
        if (UsesNativeVideo)
        {
            _pendingFrame = null;
            return;
        }

        if (!force && frame == _displayFrame)
            return;

        // A released scrub takes priority over a slow intermediate sample.
        if (_decodeBusy && force && !_scrubbing && _decodingFrame != frame)
        {
            _decodeCts?.Cancel();
            _decodeBusy = false;
            _pendingFrame = null;
        }

        if (_decodeBusy)
        {
            if (TracingPlayback)
                PlaybackTrace("coalesce", frame);
            _pendingFrame = frame;
            return;
        }

        if (TracingPlayback)
            PlaybackTrace("request", frame);
        ObserveDecode(RefreshFrameAsync(frame));
    }

    /// <summary>
    /// Env-gated playback trace: one line per clock tick, decode request, UI marshal,
    /// presented frame and coalesced frame — only when <c>TEMNO_PLAYBACK_TRACE</c> names a file,
    /// and only while the timeline is playing (scrubbing and native playback leave their own
    /// shapes: scrub has no ticks, native has ticks but no decode lines). Same measurement seam
    /// as <c>TEMNO_REFRESH_TRACE</c>: a dropped-frame claim that cannot be counted
    /// from outside the process is unfalsifiable. Timestamps are Stopwatch ticks; the file opens
    /// with a <c>freq</c> line. <c>TimelineControl</c> feeds lane redraws and strip extractions
    /// into the same file through this method. A diagnostic must never break playback, so every
    /// write is guarded.
    /// </summary>
    internal static void PlaybackTrace(string evt, int value)
    {
        if (string.IsNullOrEmpty(PlaybackTracePath)) return;
        // Restart events arrive on pool threads from concurrent pipes; the UI-thread
        // sites never contend, but two restarts racing must not interleave one line.
        lock (_traceLock)
        {
            try
            {
                if (_traceWriter is null)
                {
                    _traceWriter = new StreamWriter(new FileStream(PlaybackTracePath, FileMode.Append, FileAccess.Write,
                        FileShare.ReadWrite | FileShare.Delete)) { AutoFlush = true };
                    _traceWriter.WriteLine($"freq {System.Diagnostics.Stopwatch.Frequency}");
                }
                _traceWriter.WriteLine($"{System.Diagnostics.Stopwatch.GetTimestamp()} {evt} {value}");
            }
            catch { /* a diagnostic must never break playback */ }
        }
    }

    /// <summary>
    /// Cumulative GC pause and gen-2 count, written only when they move, so a UI-thread
    /// stall in the trace can be told apart from a GC suspending every thread.
    /// </summary>
    private static void TraceGcPause()
    {
        var pause = (int)GC.GetTotalPauseDuration().TotalMilliseconds;
        if (pause != _tracedGcPauseMs)
        {
            _tracedGcPauseMs = pause;
            PlaybackTrace("gcpause", pause);
        }

        var gen2 = GC.CollectionCount(2);
        if (gen2 != _tracedGen2)
        {
            _tracedGen2 = gen2;
            PlaybackTrace("gen2", gen2);
        }
    }

    private static int _tracedGcPauseMs = -1;
    private static int _tracedGen2 = -1;

    private static readonly object _traceLock = new();

    private static readonly string? PlaybackTracePath =
        EnvCompat.Get("TEMNO_PLAYBACK_TRACE");

    private static StreamWriter? _traceWriter;

    /// <summary>True while a playback trace is being recorded on the timeline.</summary>
    internal bool TracingPlayback =>
        !string.IsNullOrEmpty(PlaybackTracePath)
        && _clock?.IsPlaying == true
        && _tabs.IsTimeline
        && !UsesNativeVideo;

    /// <summary>True while a playback trace is being recorded, native path included (ticks only).</summary>
    internal bool TracingPlaybackTicks =>
        !string.IsNullOrEmpty(PlaybackTracePath)
        && _clock?.IsPlaying == true
        && _tabs.IsTimeline;

    /// <summary>
    /// The decode task is deliberately not awaited, so a fault in it is invisible until the finalizer
    /// rethrows it as an unobserved task exception. That is how stayed hidden: every scrub that
    /// superseded an in-flight decode threw <c>RPC_E_WRONG_THREAD</c> into this task and dropped the
    /// pending frame, and nothing said so.
    /// </summary>
    private static void ObserveDecode(Task task)
    {
        _ = task.ContinueWith(
            static t => CrashLog.Write("PreviewHostControl decode", t.Exception),
            CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
    }

    private async Task RefreshFrameAsync(int frame)
    {
        if (UsesNativeVideo)
        {
            _pendingFrame = null;
            return;
        }

        if (_session is null)
        {
            ShowPlaceholder();
            return;
        }

        if (frame == _displayFrame
            && (PreviewImage.Source is not null
                || Placeholder.Visibility == Visibility.Visible
                || PreviewGeneratingOverlay.Visibility == Visibility.Visible))
        {
            DrainPendingFrame();
            return;
        }

        _decodeBusy = true;
        _decodingFrame = frame;
        var decodeId = ++_decodeGeneration;
        if (!IsPlaying || _scrubbing)
            _decodeCts?.Cancel();
        _decodeCts = new CancellationTokenSource();
        var ct = _decodeCts.Token;
        if (PreviewImage.Source is null
            && Placeholder.Visibility != Visibility.Visible
            && PreviewGeneratingOverlay.Visibility != Visibility.Visible)
            SetStatusText("Decoding…");

        try
        {
            if (!_tabs.IsTimeline)
            {
                await RefreshSourceFrameAsync(frame, ct).ConfigureAwait(true);
                return;
            }

            if (_provider is null)
            {
                ShowPlaceholder();
                return;
            }

            // The transport parks on the exclusive out-point, which no clip contains.
            var picture = TimelineGeometry.MonitorPictureFrame(frame, _session.ActiveTimeline.TotalFrames);
            // Keep the initial and settled samples. A drag can cross hundreds of
            // throwaway frames and should not evict recently visited positions.
            var intermediate = _scrubbing && _lastScrubRefreshTicks != 0;
            using var video = await (IsPlaying || intermediate
                ? _provider.GetCompositedFrameAsync(_session.ActiveTimeline, picture, ct)
                : _provider.GetSeekFrameAsync(_session.ActiveTimeline, picture, ct)).ConfigureAwait(false);
            if (ct.IsCancellationRequested) return;

            if (video is null)
            {
                await EnqueueUiAsync(() =>
                {
                    if (ct.IsCancellationRequested || UsesNativeVideo) return;
                    ShowEmptyTimelineFrame(frame, picture);
                }).ConfigureAwait(true);
                return;
            }

            await PresentSoftwareFrameAsync(video, frame, ct).ConfigureAwait(true);
        }
        catch (OperationCanceledException)
        {
            // superseded
        }
        catch (Exception ex)
        {
            // Runs on whichever thread the fault surfaced on -- the compositor await below resumes on
            // the pool. Touching StatusLabel here directly replaced the decoder's message with a
            // wrong-thread COM error, so the status bar could never say why a frame failed.
            await ShowDecodeErrorAsync(
                ex.Message.Length > 48 ? ex.Message[..48] + "…" : ex.Message).ConfigureAwait(false);
        }
        finally
        {
            CompleteDecode(decodeId);
        }
    }

    private void ShowEmptyTimelineFrame(int frame, int picture)
    {
        _lastPresentedSize = null;
        FindTimelinePendingEntryAtFrame(picture, out var generatingEntry, out var failedEntry);
        if (generatingEntry is not null)
        {
            ShowGeneratingPreview(generatingEntry);
            SetStatusText(MediaGenerationPresentation.PhaseLabel(generatingEntry.GenerationStatus) ?? "Generating…");
        }
        else if (failedEntry is not null)
        {
            ShowPlaceholder(MediaGenerationPresentation.FormatFailedLabel(failedEntry.GenerationStatus), isError: true);
            SetStatusText(failedEntry.Name);
        }
        else
        {
            ShowPlaceholder();
            SetStatusText("No media under playhead");
        }
        UpdatePreviewResolutionLabel();
        _displayFrame = frame;
    }

    private async Task ShowDecodeErrorAsync(string message)
    {
        try
        {
            await EnqueueUiAsync(() =>
            {
                if (UsesNativeVideo) return;
                _lastPresentedSize = null;
                ShowPlaceholder();
                SetStatusText(message);
                UpdatePreviewResolutionLabel();
            }).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is TaskCanceledException or OperationCanceledException)
        {
            // Dispatcher queue shut down; the window is going away.
        }
    }

    /// <summary>
    /// The compositor await keeps <c>ConfigureAwait(false)</c> on purpose:
    /// <see cref="PresentSoftwareFrameAsync"/> runs <see cref="EncodeDisplayBgra"/> — a full-frame
    /// BGRA conversion, 14.7 MB at 2560×1440 — before it marshals, and resuming on the UI thread
    /// would move that copy onto it once per decoded frame. The cost of that choice is that a
    /// cancelled or faulted decode runs its <c>finally</c> on a pool thread, and
    /// <see cref="DrainPendingFrame"/> re-enters <see cref="RefreshFrameAsync"/>, which reads
    /// <c>PreviewImage.Source</c>. Reading a XAML member off-thread throws, the throw lands in an
    /// un-awaited task, and the pending frame dies with it — the preview stops updating exactly while
    /// the user is scrubbing. Marshalling here keeps both properties.
    /// </summary>
    private void CompleteDecode(int decodeId)
    {
        if (!DispatcherQueue.HasThreadAccess)
        {
            if (DispatcherQueue.TryEnqueue(() => CompleteDecode(decodeId))) return;
            if (decodeId == _decodeGeneration)
                _decodeBusy = false; // Queue is shut down; at least do not wedge the flag.
            return;
        }

        // A superseded/cancelled decode must not clear _decodeBusy for a newer in-flight decode.
        if (decodeId != _decodeGeneration) return;
        _decodeBusy = false;
        DrainPendingFrame();
    }

    private async Task RefreshSourceFrameAsync(int frame, CancellationToken ct)
    {
        var tab = _tabs.Active;
        var mediaRef = tab.MediaRef;
        if (mediaRef is null)
        {
            ShowPlaceholder("No source");
            _displayFrame = frame;
            return;
        }

        var type = tab.MediaType ?? ClipType.video;
        var entry = _session?.Resolver.Entry(mediaRef);
        var genState = MediaGenerationPresentation.Classify(entry);
        if (genState == MediaGenerationState.Generating && entry is not null)
        {
            _lastPresentedSize = null;
            ShowGeneratingPreview(entry);
            SetStatusText(tab.Title);
            UpdatePreviewResolutionLabel();
            _displayFrame = frame;
            return;
        }

        if (genState == MediaGenerationState.Failed && entry is not null)
        {
            _lastPresentedSize = null;
            ShowPlaceholder(MediaGenerationPresentation.FormatFailedLabel(entry.GenerationStatus), isError: true);
            SetStatusText(tab.Title);
            UpdatePreviewResolutionLabel();
            _displayFrame = frame;
            return;
        }

        var path = _session?.Resolver.ResolvePath(mediaRef);
        var fps = MonitorRate.FramesPerSecond;

        if (type is ClipType.audio)
        {
            _lastPresentedSize = null;
            ShowPlaceholder("Audio source");
            SetStatusText(tab.Title);
            UpdatePreviewResolutionLabel();
            _displayFrame = frame;
            return;
        }

        if (type is ClipType.text)
        {
            _lastPresentedSize = null;
            ShowPlaceholder("Text source");
            SetStatusText(tab.Title);
            UpdatePreviewResolutionLabel();
            _displayFrame = frame;
            return;
        }

        // This branch used to sit *after* the file-exists check and then composite
        // a nested timeline. A real sequence clip's mediaRef is a timeline id, which has no
        // manifest path, so that compositor never ran. A contract-invalid type=sequence
        // media entry would play picture (or a blank) with no audio and no status. The
        // surface now matches Lottie/text: honest placeholder, Play disabled, status set.
        if (type is ClipType.sequence)
        {
            _lastPresentedSize = null;
            ShowPlaceholder(SourceMonitorPlayback.SequencePlaceholder);
            SetStatusText(tab.Title);
            UpdatePreviewResolutionLabel();
            _displayFrame = frame;
            return;
        }

        if (string.IsNullOrEmpty(path) || !File.Exists(path))
        {
            _lastPresentedSize = null;
            ShowPlaceholder("Source offline");
            SetStatusText(tab.Title);
            UpdatePreviewResolutionLabel();
            _displayFrame = frame;
            return;
        }

        if (type is ClipType.image)
        {
            _lastPresentedSize = null;
            HideGeneratingPreview();
            ShowSoftwarePreview();
            if (_provider?.MatteOverride is { ClipId: null, Source: { } source } matte && matte.MediaRef == mediaRef)
            {
                // Keep the original aspect and soft edges while dragging the swatch.
                var scale = 128d / Math.Max(source.Width, source.Height);
                var w = Math.Max(1, (int)Math.Round(source.Width * scale));
                var h = Math.Max(1, (int)Math.Round(source.Height * scale));
                var solid = new WriteableBitmap(w, h);
                var pixels = new byte[w * h * 4];
                for (int y = 0; y < h; y++)
                for (int x = 0; x < w; x++)
                {
                    var a = source.AlphaAt(x * source.Width / w, y * source.Height / h);
                    var offset = (y * w + x) * 4;
                    pixels[offset] = (byte)(matte.B * a / 255);
                    pixels[offset + 1] = (byte)(matte.G * a / 255);
                    pixels[offset + 2] = (byte)(matte.R * a / 255);
                    pixels[offset + 3] = a;
                }
                using (var stream = solid.PixelBuffer.AsStream()) stream.Write(pixels);
                solid.Invalidate();
                PreviewImage.Source = solid;
            }
            else PreviewImage.Source = new BitmapImage(new Uri(path));
            Placeholder.Visibility = Visibility.Collapsed;
            SetStatusText(tab.Title);
            UpdatePreviewResolutionLabel();
            _displayFrame = frame;
            return;
        }

        if (type is ClipType.lottie)
        {
            var sourceSeconds = CaptionImporter.SecondsFromFrame(
                TimelineGeometry.MonitorPictureFrame(frame, _sourceDurationFrames), fps);
            var decodeCap = Math.Clamp(EffectiveDecodeMaxDimension(), 64, LottieTiming.MaxRenderDimension);
            using var rendered = await Task.Run(() =>
            {
                ct.ThrowIfCancellationRequested();
                var meta = ThorVgLottieEngine.Shared.Inspect(path);
                var (w, h) = LottieTiming.FitWithin(meta.Width, meta.Height, decodeCap);
                using var raw = ThorVgLottieEngine.Shared.RenderFrame(path, sourceSeconds, w, h);
                return ThorVgLottieEngine.Shared.CompositeOverSolidPooled(raw, 0x0B, 0x0B, 0x0D);
            }, ct).ConfigureAwait(false);
            if (ct.IsCancellationRequested) return;

            await PresentSoftwareFrameAsync(rendered, frame, ct, tab.Title).ConfigureAwait(true);
            return;
        }

        if (type is ClipType.video)
        {
            if (UsesNativeSourceVideo)
            {
                await EnqueueUiAsync(() =>
                {
                    if (ct.IsCancellationRequested) return;
                    _lastPresentedSize = null;
                    ShowNativeSource();
                    SetStatusText("Source playback");
                    UpdatePreviewResolutionLabel();
                    _displayFrame = frame;
                }).ConfigureAwait(true);
                return;
            }

            var sourceSeconds = CaptionImporter.SecondsFromFrame(
                TimelineGeometry.MonitorPictureFrame(frame, _sourceDurationFrames), fps);
            using var decoded = await _playbackFrames.GetFrameAsync(path, sourceSeconds, ct).ConfigureAwait(false);
            if (ct.IsCancellationRequested) return;

            await PresentSoftwareFrameAsync(decoded, frame, ct, tab.Title).ConfigureAwait(true);
            return;
        }

        var seconds = CaptionImporter.SecondsFromFrame(
            TimelineGeometry.MonitorPictureFrame(frame, _sourceDurationFrames), fps);
        using var video = await _playbackFrames.GetFrameAsync(path, seconds, ct).ConfigureAwait(false);
        if (ct.IsCancellationRequested) return;

        await PresentSoftwareFrameAsync(video, frame, ct).ConfigureAwait(true);
    }

    private void DrainPendingFrame()
    {
        if (UsesNativeVideo)
        {
            _pendingFrame = null;
            return;
        }

        if (_pendingFrame is not { } pending) return;
        if (pending == _displayFrame)
        {
            _pendingFrame = null;
            return;
        }
        _pendingFrame = null;
        _ = RefreshFrameAsync(pending);
    }

    private void ShowPlaceholder(string? message = null, bool isError = false)
    {
        HideGeneratingPreview();
        ShowSoftwarePreview();
        PreviewImage.Source = null;
        Placeholder.Visibility = Visibility.Visible;
        PlaceholderText.Text = string.IsNullOrWhiteSpace(message) ? "No frame at playhead" : message;
        PlaceholderText.Foreground = isError ? AppTheme.Status.ErrorBrush : AppTheme.Text.TertiaryBrush;
        PlaceholderText.Opacity = isError ? AppTheme.Opacity.Opaque : AppTheme.Opacity.Strong;
    }

    private void ShowGeneratingPreview(MediaManifestEntry entry)
    {
        ShowSoftwarePreview();
        PreviewImage.Source = null;
        Placeholder.Visibility = Visibility.Collapsed;
        PlaceholderText.Foreground = AppTheme.Text.TertiaryBrush;
        PlaceholderText.Opacity = AppTheme.Opacity.Strong;

        var label = MediaGenerationPresentation.PhaseLabel(entry.GenerationStatus) ?? "Generating…";
        var startedAt = GeneratingOverlayControl.ResolveAnchor(entry.Id, MediaGenerationPresentation.AnchorTimestamp(entry));
        PreviewGeneratingOverlay.Label = label;
        PreviewGeneratingOverlay.StartedAt = startedAt;
        PreviewGeneratingOverlay.IsActive = true;
        PreviewGeneratingOverlay.Visibility = Visibility.Visible;
        _previewGeneratingMediaRef = entry.Id;
        _previewGeneratingStatus = entry.GenerationStatus;

        var backdropPath = ResolvePreviewReferenceImagePath(entry);
        if (string.Equals(_previewGeneratingBackdropPath, backdropPath, StringComparison.OrdinalIgnoreCase))
            return;

        _previewGeneratingBackdropPath = backdropPath;
        var backdropGen = ++_previewBackdropGeneration;
        if (backdropPath is null)
        {
            PreviewGeneratingOverlay.ReferenceBackdrop = null;
            return;
        }

        if (GeneratingOverlayControl.TryGetCachedBlurredBackdrop(backdropPath) is { } cached)
        {
            PreviewGeneratingOverlay.ReferenceBackdrop = cached;
            return;
        }

        PreviewGeneratingOverlay.ReferenceBackdrop = null;
        _ = LoadPreviewBlurredBackdropAsync(backdropPath, backdropGen);
    }

    private void HideGeneratingPreview()
    {
        _previewBackdropGeneration++;
        _previewGeneratingMediaRef = null;
        _previewGeneratingStatus = null;
        _previewGeneratingBackdropPath = null;
        if (PreviewGeneratingOverlay is null) return;
        PreviewGeneratingOverlay.IsActive = false;
        PreviewGeneratingOverlay.Stop();
        PreviewGeneratingOverlay.ReferenceBackdrop = null;
        PreviewGeneratingOverlay.Visibility = Visibility.Collapsed;
    }

    private async Task LoadPreviewBlurredBackdropAsync(string path, int generation)
    {
        var backdrop = await GeneratingOverlayControl.LoadBlurredBackdropAsync(path).ConfigureAwait(true);
        if (backdrop is null || generation != _previewBackdropGeneration) return;
        if (PreviewGeneratingOverlay.Visibility != Visibility.Visible || !PreviewGeneratingOverlay.IsActive) return;
        PreviewGeneratingOverlay.ReferenceBackdrop = backdrop;
    }

    private string? ResolvePreviewReferenceImagePath(MediaManifestEntry entry)
    {
        var session = _session;
        if (session is null) return null;
        var refIds = MediaGenerationPresentation.ReferenceImageAssetIds(entry);
        foreach (var refId in refIds)
        {
            var refEntry = session.Resolver.Entry(refId);
            if (refEntry is null || refEntry.Type != ClipType.image) continue;
            if (MediaGenerationPresentation.IsFileNotExpectedYet(refEntry.GenerationStatus)) continue;
            if (session.Resolver.IsBlocked(refEntry)) continue;
            var path = session.Resolver.ResolvePath(refEntry);
            if (string.IsNullOrEmpty(path) || MediaLibraryQuery.IsNetworkPath(path)) continue;
            if (File.Exists(path))
                return path;
        }
        return null;
    }

    private void FindTimelinePendingEntryAtFrame(
        int pictureFrame,
        out MediaManifestEntry? generatingEntry,
        out MediaManifestEntry? failedEntry)
    {
        generatingEntry = null;
        failedEntry = null;
        var session = _session;
        if (session is null) return;

        foreach (var track in session.ActiveTimeline.Tracks)
        {
            if (track.Type == ClipType.audio || track.Hidden) continue;
            foreach (var clip in track.Clips)
            {
                if (!clip.Enabled || clip.MediaType == ClipType.text || string.IsNullOrEmpty(clip.MediaRef))
                    continue;
                if (!clip.Contains(pictureFrame) || clip.OpacityAt(pictureFrame) <= 0.01)
                    continue;
                var entry = session.Resolver.Entry(clip.MediaRef);
                var state = MediaGenerationPresentation.Classify(entry);
                if (state == MediaGenerationState.Generating)
                    generatingEntry ??= entry;
                else if (state == MediaGenerationState.Failed)
                    failedEntry ??= entry;
            }
        }
    }

    private Task EnqueueUiAsync(Action action)
    {
        // Already on the UI thread: run now. Posting would defer the work past the caller's own
        // `return`, which silently reorders every call site that is sometimes on-thread.
        if (DispatcherQueue.HasThreadAccess)
        {
            try
            {
                action();
                return Task.CompletedTask;
            }
            catch (Exception ex)
            {
                return Task.FromException(ex);
            }
        }

        var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!DispatcherQueue.TryEnqueue(() =>
            {
                try
                {
                    action();
                    tcs.TrySetResult();
                }
                catch (Exception ex)
                {
                    tcs.TrySetException(ex);
                }
            }))
        {
            tcs.TrySetCanceled();
        }

        return tcs.Task;
    }

    private async Task PresentSoftwareFrameAsync(VideoFrame video, int frame, CancellationToken ct, string? status = null)
    {
        var width = video.Width;
        var height = video.Height;
        var length = checked(width * height * 4);
        // Fast path: frames already decoded in BGRA can marshal straight from the caller's owned
        // VideoFrame without renting a second LOH buffer or copying 33 MB twice at 4K.
        if (string.Equals(video.PixelFormat, "bgra", StringComparison.OrdinalIgnoreCase))
        {
            if (video.Data.Length < length)
                throw new ArgumentException("A complete four-channel frame is required.");
            await PresentBgraBufferAsync(video.Data, length, width, height, frame, ct, status).ConfigureAwait(true);
            return;
        }

        // Rent an exact-sized pooled buffer per present so overlapping cancelled/superseded decodes
        // cannot tear a shared buffer and 4K frames never trigger 64 MiB ArrayPool Gen2 GC churn.
        using var converted = _displayPool.Rent(width, height, "bgra");
        PreviewPixels.CopyToBgra(video, converted.Data.AsSpan(0, length));
        await PresentBgraBufferAsync(converted.Data, length, width, height, frame, ct, status).ConfigureAwait(true);
    }

    private Task PresentBgraBufferAsync(byte[] bgra, int length, int width, int height, int frame, CancellationToken ct, string? status)
        => EnqueueUiAsync(() =>
        {
            if (ct.IsCancellationRequested || UsesNativeVideo) return;
            PresentBgraBuffer(bgra, length, width, height, frame, status);
        });

    private void PresentBgraBuffer(byte[] bgra, int length, int width, int height, int frame, string? status)
    {
        var tracing = TracingPlayback;
        if (tracing)
            PlaybackTrace("marshal", frame);
        // Only switch surfaces on a real transition. Reassigning the same XAML
        // properties and stopping a hidden overlay on each tick churns COM references.
        var unchanged = _previewQueue is not null && _lastPresentedSize == (width, height)
            && _displayBitmap is not null && ReferenceEquals(PreviewImage.Source, _displayBitmap)
            && _statusMessage == status && PreviewImage.Visibility == Visibility.Visible;
        var bitmap = BgraToBitmap(bgra, length, width, height);
        if (!unchanged)
        {
            HideGeneratingPreview();
            ShowSoftwarePreview();
            if (!ReferenceEquals(PreviewImage.Source, bitmap)) PreviewImage.Source = bitmap;
            Placeholder.Visibility = Visibility.Collapsed;
            _lastPresentedSize = (width, height);
            SetStatusText(status);
            UpdatePreviewResolutionLabel();
        }
        _displayFrame = frame;
        if (tracing)
            PlaybackTrace("present", frame);
        else if (_preparingAudio && _previewQueue is not null)
            PlaybackTrace("startup-picture", frame);
    }

    private static byte[] EncodeDisplayBgra(VideoFrame frame)
    {
        var bgra = new byte[checked(frame.Width * frame.Height * 4)];
        PreviewPixels.CopyToBgra(frame, bgra);
        return bgra;
    }
}
