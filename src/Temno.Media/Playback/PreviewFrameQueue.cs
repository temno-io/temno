using System.Threading.Channels;
using Temno.Core.IO;
using Temno.Core.Models;

namespace Temno.Media.Playback;

/// <summary>Render ahead of the playhead, never ahead of a bounded number of frame leases.</summary>
public sealed class PreviewFrameQueue : IDisposable
{
    internal const long Budget = 480L * 1024 * 1024;
    // Several native video layers can consume more than a period per picture for
    // a short stretch. Borrow extra lead only on a large machine with ample headroom.
    internal static long BufferBudget(Timeline timeline, long available, long headroom)
    {
        if (available < (32L << 30) || headroom < (8L << 30) || (long)timeline.Width * timeline.Height < 3840L * 2160)
            return Budget;
        var active = 0;
        var edges = timeline.Tracks.Where(t => !t.Hidden && t.Type != ClipType.audio)
            .SelectMany(t => t.Clips).Where(c => c.Enabled && c.MediaType == ClipType.video && c.DurationFrames > 0)
            .SelectMany(c => new[] { (At: c.StartFrame, Delta: 1), (At: c.EndFrame, Delta: -1) });
        foreach (var edge in edges.OrderBy(e => e.At).ThenBy(e => e.Delta))
        {
            active += edge.Delta;
            if (active >= 3) return 1536L << 20;
        }
        return Budget;
    }

    private readonly Channel<ReadyFrame> _frames;
    private readonly CancellationTokenSource _stop = new();
    private readonly TaskCompletionSource _first = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _primed = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _buffered = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly int _recoveryFrames;
    private int _desired;
    private int _disposed;
    private readonly record struct ReadyFrame(int Number, VideoFrame? Picture);

    /// <summary>The requested position can be displayed, or production has ended.</summary>
    public Task FirstReady => _first.Task;
    /// <summary>A short run of consecutive pictures, not just a cached seek result.</summary>
    public Task Primed => _primed.Task;
    /// <summary>Extra lead for a cold start, including the parked first frame.</summary>
    public Task Buffered => _buffered.Task;
    public Task Completion { get; }
    public int Capacity { get; }

    internal PreviewFrameQueue(int start, int end, int width, int height, int fps,
        Func<int, CancellationToken, Task<VideoFrame?>> render,
        Action<int, CancellationToken>? preroll = null, Action<int>? reserve = null)
        : this(start, end, width, height, fps, (n, _, token) => render(n, token), preroll, reserve)
    {
    }

    internal PreviewFrameQueue(int start, int end, int width, int height, int fps,
        Func<int, Action, CancellationToken, Task<VideoFrame?>> render,
        Action<int, CancellationToken>? preroll, Action<int>? reserve, long budget = Budget)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(start);
        ArgumentOutOfRangeException.ThrowIfLessThan(end, start);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(width);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(height);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(fps);
        ArgumentNullException.ThrowIfNull(render);
        _desired = start;
        // At most two 30 fps periods, including the equivalent at 60 fps.
        _recoveryFrames = Math.Clamp(fps / 15, 1, 4);
        var bytes = checked((long)width * height * 4);
        Capacity = (int)Math.Clamp(budget / bytes, 1, budget > Budget ? 60 : Math.Min(60, fps));
        _frames = Channel.CreateBounded<ReadyFrame>(new BoundedChannelOptions(Capacity)
        {
            SingleWriter = true, FullMode = BoundedChannelFullMode.Wait
        });
        var token = _stop.Token;
        Completion = Task.Run(async () =>
        {
            Task<VideoFrame?>? queued = null;
            TaskCompletionSource? layers = null;
            try
            {
                token.ThrowIfCancellationRequested();
                reserve?.Invoke(Capacity);
                // Short bursts of incoming layers can take several frame periods each.
                // The transport can start sooner on a warm seek or a slow machine.
                var prepare = Math.Min(Capacity, Math.Clamp(fps / 10, 2, 6));
                var lead = Math.Min(Capacity, Math.Clamp(fps / 2, 3, 18));
                var published = 0;
                var next = start;
                int CatchUp(int nextFrame)
                {
                    var due = Volatile.Read(ref _desired);
                    // A forward skip still transfers every intervening source frame.
                    // Bound that work per picture instead of amplifying each stall into
                    // a longer one. A jump beyond the decoder window starts a new pipe.
                    if (due - nextFrame > SequentialFrameSource.CatchUpRestartFrames) return due;
                    return due > nextFrame + 1 ? nextFrame + 1 : nextFrame;
                }

                void Start()
                {
                    preroll?.Invoke(next, token);
                    var signal = layers = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                    queued = render(next, () => signal.TrySetResult(), token);
                }

                while (next < end && await _frames.Writer.WaitToWriteAsync(token).ConfigureAwait(false))
                {
                    token.ThrowIfCancellationRequested();
                    if (queued is null)
                    {
                        next = CatchUp(next);
                        if (next >= end) break;
                        Start();
                    }
                    var number = next++;
                    var current = queued!;
                    // Once the inputs have been consumed in source order the next frame can
                    // start its reads and masking while the GPU finishes the previous canvas.
                    if (next < end && _frames.Reader.Count + 1 < Capacity && !current.IsCompleted)
                    {
                        await Task.WhenAny(current, layers!.Task).ConfigureAwait(false);
                        if (!current.IsCompleted && !token.IsCancellationRequested)
                        {
                            // The renderer may stay pipelined for an entire scene. Catch up
                            // here too, or one slow read can leave every following frame late.
                            next = CatchUp(next);
                            if (next < end) Start();
                        }
                    }
                    if (ReferenceEquals(queued, current)) queued = null;
                    var picture = await current.ConfigureAwait(false);
                    if (!_frames.Writer.TryWrite(new ReadyFrame(number, picture)))
                    {
                        picture?.Dispose();
                        break;
                    }
                    if (++published == 1) _first.TrySetResult();
                    if (published == prepare) _primed.TrySetResult();
                    if (published == lead) _buffered.TrySetResult();
                }
            }
            catch (Exception) when (token.IsCancellationRequested) { }
            finally
            {
                if (queued is not null)
                {
                    try { (await queued.ConfigureAwait(false))?.Dispose(); }
                    catch { /* An earlier failure takes priority. */ }
                }
                _frames.Writer.TryComplete();
                ReleaseStartupWaiters();
            }
        });
    }

    private void ReleaseStartupWaiters()
    {
        _first.TrySetResult();
        _primed.TrySetResult();
        _buffered.TrySetResult();
    }

    /// <summary>Return at most one picture per display callback, never ahead of the clock.</summary>
    public bool TryTake(int clockFrame, out int frame, out VideoFrame? picture)
    {
        Volatile.Write(ref _desired, clockFrame);
        var reader = _frames.Reader;
        frame = -1;
        picture = null;
        // The display timer samples four times per picture. If the UI missed a
        // short interval but the whole run is ready, let those callbacks recover
        // in order. A seek or a starved producer still skips obsolete pictures.
        while (reader.TryPeek(out var head) && head.Number <= clockFrame && reader.TryRead(out var item))
        {
            picture?.Dispose();
            var first = frame < 0;
            (frame, picture) = (item.Number, item.Picture);
            var lag = clockFrame - frame;
            if (lag <= 1 || (first && lag <= _recoveryFrames && reader.Count >= lag)) break;
        }
        return frame >= 0;
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        _frames.Writer.TryComplete();
        var cancellation = _stop.CancelAsync();
        while (_frames.Reader.TryRead(out var item)) item.Picture?.Dispose();
        ReleaseStartupWaiters();
        _ = FinishAsync(cancellation);
    }

    private async Task FinishAsync(Task cancellation)
    {
        try { await Task.WhenAll(cancellation, Completion).ConfigureAwait(false); }
        catch (Exception) { /* Completion propagates the render failure to the transport. */ }
        finally { _stop.Dispose(); }
    }
}

/// <summary>At most one outstanding warm-up per target. Retry skipped starts while there is time.</summary>
public sealed class PreviewPreroll(SequentialFrameSource source, Timeline timeline, MediaResolver resolver,
    Func<string, Timeline?> lookup)
{
    private readonly Dictionary<PrerollTarget, Task> _running = [];
    // A nested graphic can introduce a whole set of images at the same cut.
    // Leave cache workers free for the current frame while preparing the set.
    private readonly SemaphoreSlim _stillWarmers = new(2, 2);
    private int _nextPlan = -1;

    public void Advance(int frame, CancellationToken token)
    {
        if (frame < _nextPlan) return;
        // Prioritize the initial demand. Simultaneous high-resolution panels can require
        // several independent seek windows, so prepare them further ahead during playback.
        var lead = _nextPlan < 0 ? PlaybackPreroll.LeadFrames(timeline.Rate.FramesPerSecond)
            : timeline.Fps * (timeline.Fps <= 30 ? 4 : 2);
        _nextPlan = frame + (_nextPlan < 0 ? 1 : Math.Max(1, timeline.Fps / 8));
        foreach (var pair in _running)
            if (pair.Value.IsCompleted) _running.Remove(pair.Key);
        foreach (var target in PlaybackPreroll.Plan(timeline, frame,
            lead, resolver, lookup))
        {
            if (!_running.ContainsKey(target)) _running.Add(target, WarmAsync(target, token));
        }
    }

    internal async Task WarmAsync(PrerollTarget target, CancellationToken token)
    {
        try
        {
            if (target.IsStill) await _stillWarmers.WaitAsync(token).ConfigureAwait(false);
            try
            {
                await Task.Run(() => source.PrerollAsync(target, token), token).ConfigureAwait(false);
            }
            finally
            {
                if (target.IsStill) _stillWarmers.Release();
            }
        }
        catch (Exception) { /* Advisory only. Demand reports failures. */ }
    }
}
