using Temno.Core.Models;
using Temno.Media.Cache;
using Temno.Media.Playback;

namespace Temno.Media;

/// <summary>
/// Preview <see cref="IFrameSource"/>: sequential ffmpeg pipes while requests walk forward in time,
/// process-per-frame seek only on reverse / large jumps (scrub).
///
/// Pipes are kept by media path and position (bounded by <see cref="MaxLivePipes"/>, least-recently-used
/// evicted). A composited timeline frame asks for one path per visible layer, so a single-pipe
/// source restarted ffmpeg — probe, spawn, kill — once per layer on every clock tick.
///
/// Returned frames are read-only: a pipe keeps the last decoded frame to answer duplicate
/// timestamps and end-of-stream. Callers must not write into <see cref="VideoFrame.Data"/>.
///
/// Decoded frames are pooled (<see cref="FrameBufferPool"/>). Every frame returned is the
/// caller's own handle — the pipe keeps a separate one as its last frame — so the caller disposes
/// it when done, and the buffer is reused once both have let go.
///
/// Pipes are per-path concurrent. A composited frame decodes one path per visible layer,
/// so the old single global gate serialized the layers back-to-back (~17 ms each on the owner
/// project). Each pipe now has its own gate; only same-path requests serialize. The pipe table
/// itself is still a short lock, and eviction never takes a pipe that is in use.
///
/// A pipe is chosen by position, not only by path, so one file can have more than one
/// pipe — the one playing now and one <see cref="PrerollAsync(string, double, CancellationToken)"/> started at the next cut. A cold
/// start (probe, spawn, D3D11 init, seek) at every clip boundary held the picture for 377–685 ms
/// in the running app while audio played on.
/// </summary>
public sealed class SequentialFrameSource : IFrameSource, IDisposable
{
    public const int CatchUpRestartFrames = 45;

    /// <summary>Live ffmpeg pipes retained across calls. Covers a multi-layer composite plus scrub.</summary>
    public const int MaxLivePipes = 7;

    private const long StillBudgetBytes = 128L * 1024 * 1024;
    private const long SeekBudgetBytes = 384L * 1024 * 1024;
    private readonly PreviewStillCache _stills;
    private readonly PreviewStillCache _seeks;
    private int _stillDecodeCount;

    public long StillCacheBytes => _stills.Bytes;
    public long SeekCacheBytes => _seeks.Bytes;
    public Action? SeekCacheHit;
    public Action? SeekCacheEvicted;
    public int StillDecodeCount => Volatile.Read(ref _stillDecodeCount);
    public Action? StillCacheHit;
    public Action? StillCacheEvicted;

    /// <summary>
    /// A pipe read within this window belongs to a layer that is playing now. A preroll may
    /// only evict a pipe colder than this, or it would trade the next cut's stall for one mid-clip.
    /// </summary>
    internal const long HotPipeMilliseconds = 500;

    // Keep short pauses and scrubs cheap, but don't park whole decoder processes
    // for as long as the editor stays open. A pending cut has its own reserve.
    internal const int IdlePipeMilliseconds = 3000;

    /// <summary>
    /// How long a prerolled pipe that nobody has read yet is protected from another
    /// preroll. Past it the preroll was for a cut that never came (pause, seek, edit).
    /// </summary>
    internal const long PrerollReserveMilliseconds = 5000;

    /// <summary>
    /// A pipe this close to a preroll's position already covers it. Further than this and
    /// the cut would read forward through the gap on demand, which is the stall a preroll is for.
    /// </summary>
    internal const int PrerollToleranceFrames = 2;

    private readonly FfmpegFrameSource _seek;
    private readonly IMediaProbe _probe;
    private readonly ProxySourceSelector? _proxies;
    private int _maxDimension;
    private readonly bool _preferHardware;
    private readonly List<Pipe> _pipes = [];
    private Timer? _idleSweep;
    private readonly FrameBufferPool _framePool = new();
    private readonly Dictionary<string, (MediaProbeResult Info, PreviewStillCache.Version Version)> _probeCache = new(StringComparer.OrdinalIgnoreCase);
    private long _useCounter;
    private FrameRate _outputFps = 30;
    private int _restartCount;
    private int _prerollCount;
    private volatile bool _disposed;

    /// <param name="proxies">
    /// When supplied, a heavy source decodes through its cached scrub proxy instead of the
    /// original. Null keeps the pre- behaviour exactly. Only the preview frame source takes
    /// one: <c>ExportFrameSource</c> has no such parameter, which is what keeps proxies out of
    /// export.
    /// </param>
    public SequentialFrameSource(
        FfmpegFrameSource? seek = null,
        IMediaProbe? probe = null,
        int maxDimension = PreviewRaster.DefaultMaxDimension,
        ProxySourceSelector? proxies = null,
        bool preferHardware = false)
    {
        _stills = new PreviewStillCache(StillBudgetBytes, DecodeStillAsync)
        {
            Hit = () => StillCacheHit?.Invoke(),
            Evicted = () => StillCacheEvicted?.Invoke(),
        };
        _seeks = new PreviewStillCache(SeekBudgetBytes, (path, _, seconds, token) => GetFrameAsync(path, seconds, token))
        {
            Hit = () => SeekCacheHit?.Invoke(),
            Evicted = () => SeekCacheEvicted?.Invoke(),
        };
        _seek = seek ?? new FfmpegFrameSource(probe);
        _probe = probe ?? new FfmpegMediaProbe();
        if (maxDimension <= 0) throw new ArgumentOutOfRangeException(nameof(maxDimension));
        _maxDimension = maxDimension;
        _framePool.MaxRetainedBytes = PoolBudgetFor(maxDimension);
        _proxies = proxies;
        _preferHardware = preferHardware;
    }

    /// <summary>The proxy selector this source decodes through, or null when proxies are off.</summary>
    public ProxySourceSelector? Proxies => _proxies;

    /// <summary>
    /// Longest-edge limit for preview decode. Updating it resets live pipes and clears idle
    /// frame buffers so subsequent frames decode immediately at the new resolution.
    /// </summary>
    public int MaxDimension
    {
        get => Volatile.Read(ref _maxDimension);
        set
        {
            if (value <= 0) throw new ArgumentOutOfRangeException(nameof(value));
            if (Interlocked.Exchange(ref _maxDimension, value) == value) return;
            _framePool.MaxRetainedBytes = PoolBudgetFor(value);
            Reset();
            _framePool.Clear();
        }
    }

    internal long IdlePoolBudget => PoolBudgetFor(MaxDimension);

    private static long PoolBudgetFor(int maxDimension)
        => maxDimension > 1920 ? 192L * 1024 * 1024 : FrameBufferPool.DefaultMaxRetainedBytes;

    public FrameRate OutputFps
    {
        get => _outputFps;
        set
        {
            if (value.Numerator <= 0) throw new ArgumentOutOfRangeException(nameof(value));
            if (_outputFps == value) return;
            _outputFps = value;
            Reset();
        }
    }

    /// <summary>Live decoder pipes right now. Diagnostic hook for the restart-thrash regression.</summary>
    public int LivePipeCount
    {
        get
        {
            lock (_pipes)
            {
                var count = 0;
                foreach (var pipe in _pipes)
                {
                    if (pipe.Decoder is not null) count++;
                }

                return count;
            }
        }
    }

    /// <summary>The pool decoded frames are read into. Diagnostic hook for the allocation tests.</summary>
    public FrameBufferPool FramePool => _framePool;

    /// <summary>Prerolls that started a decoder, since construction or the last <see cref="Reset"/>.</summary>
    public int PrerollCount => _prerollCount;

    /// <summary>
    /// Demand decoder restarts (probe + ffmpeg spawn) since construction or the last
    /// <see cref="Reset"/>. Prerolls are counted in <see cref="PrerollCount"/> instead.
    /// </summary>
    public int RestartCount => _restartCount;

    /// <summary>
    /// Invoked each time a pipe restarts (probe + ffmpeg spawn), on the caller's thread
    /// while that path's pipe gate is held — the handler must not block or call back into this instance.
    /// Diagnostic hook for the restart-thrash measurement; null by default.
    /// </summary>
    public Action? DecoderRestarted;

    /// <summary>Same contract as <see cref="DecoderRestarted"/>, for a start made by <see cref="PrerollAsync(string, double, CancellationToken)"/>.</summary>
    public Action? DecoderPrerolled;

    public async Task<VideoFrame> GetFrameAsync(string path, double sourceSeconds, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ArgumentException.ThrowIfNullOrWhiteSpace(path);

        var t = Math.Max(0, sourceSeconds);
        if (t == 0 && ProxyPolicy.IsStillImagePath(path))
            return await GetStillFrameAsync(path, cancellationToken).ConfigureAwait(false);
        var pipe = RentPipe(path, t, out var reserved, out var evicted);
        try
        {
            // The first reader owns the gate before publishing the position.
            // Parallel layers requesting that same picture join the cold open.
            if (!reserved) await pipe.Gate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                evicted?.Dispose();
                cancellationToken.ThrowIfCancellationRequested();
                return await ReadForwardAsync(pipe, path, t, allowRestartRetry: true, cancellationToken)
                    .ConfigureAwait(false);
            }
            finally
            {
                if (reserved)
                {
                    lock (_pipes) pipe.PendingSeconds = null;
                }
                pipe.Gate.Release();
            }
        }
        finally
        {
            ReleasePipe(pipe);
        }
    }

    /// <summary>Read-only source pixels for paused timeline requests. Never populated by continuous playback.</summary>
    internal async Task<VideoFrame> GetSeekFrameAsync(string path, double sourceSeconds, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (_disposed) throw new OperationCanceledException("Playback has ended.");
        var file = new FileInfo(path);
        path = file.FullName;
        var version = PreviewStillCache.Version.Capture(file);
        lock (_pipes)
        {
            // A new cache key alone is insufficient if the old pipe still holds this timestamp.
            if (_probeCache.TryGetValue(path, out var previous) && previous.Version != version)
            {
                _probeCache.Remove(path);
                _seek.ClearProbeCache();
                for (var i = _pipes.Count - 1; i >= 0; i--)
                {
                    var pipe = _pipes[i];
                    if (!IsPath(pipe, path)) continue;
                    _pipes.RemoveAt(i);
                    Retire(pipe);
                }
            }
        }
        if (version == default) throw new FileNotFoundException("Media file not found.", path);
        if (_proxies is not null)
        {
            var info = await ProbeAsync(path, token).ConfigureAwait(false);
            if (_proxies.Cache.Policy.ShouldProxyForPreview(
                    info.Width, info.Height, info.VideoCodecName, _proxies.PreviewMaxDimension))
                return await GetFrameAsync(path, sourceSeconds, token).ConfigureAwait(false);
        }
        return await _seeks.ReadAsync(path, MaxDimension, token, Math.Max(0, sourceSeconds)).ConfigureAwait(false);
    }

    /// <summary>Give public callers their own writable pixels, separate from the cache.</summary>
    public async Task<VideoFrame> GetStillFrameAsync(string path, CancellationToken cancellationToken = default)
    {
        using var cached = await ShareStillFrameAsync(path, cancellationToken).ConfigureAwait(false);
        var copy = _framePool.Rent(cached.Width, cached.Height, cached.PixelFormat);
        cached.Data.AsSpan().CopyTo(copy.Data);
        return copy;
    }

    /// <summary>For the renderer only. Its effect and crop paths never mutate the original.</summary>
    internal Task<VideoFrame> ShareStillFrameAsync(string path, CancellationToken cancellationToken = default)
        => _stills.ReadAsync(path, MaxDimension, cancellationToken);

    private async Task<VideoFrame> DecodeStillAsync(string path, int maxDimension, CancellationToken token)
    {
        // Probe this version of the file, not a cached video header from a former occupant.
        var info = await _probe.ProbeAsync(path, token).ConfigureAwait(false);
        if (!info.HasVideo || info.Width is not int sw || info.Height is not int sh)
            throw new InvalidOperationException("The media file does not contain a valid video stream.");
        var (dw, dh) = info.DecodedSize ?? (sw, sh);
        var (w, h) = PreviewRaster.Fit(sw, sh, maxDimension);
        var (numerator, denominator) = info.Fps is > 0 ? Export.ExportFrameSource.DecodeRate(info.Fps.Value)
            : (_outputFps.Numerator, _outputFps.Denominator);
        using var decoder = await FfmpegPlaybackDecoder.StartPreviewAsync(
            // PNG has no D3D11VA decoder. Device creation can stall the compositor at a cut.
            path, 0, new FrameRate(numerator, denominator), w, h, dw, dh, token,
            preferHardware: _preferHardware && info.VideoCodecName != "png",
            sizedTransport: OperatingSystem.IsWindows() && (long)w * h >= 1920L * 1080L,
            framePool: _framePool, sourceInfo: info).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        Interlocked.Increment(ref _stillDecodeCount);
        Interlocked.Increment(ref _restartCount);
        DecoderRestarted?.Invoke();
        return await decoder.ReadFrameAsync(token).ConfigureAwait(false);
    }

    public Task PrerollAsync(PrerollTarget target, CancellationToken cancellationToken = default)
        => target.IsStill ? WarmStillAsync(target.MediaPath, cancellationToken)
            : PrerollAsync(target.MediaPath, target.SourceSeconds, cancellationToken);

    private async Task WarmStillAsync(string path, CancellationToken token)
    {
        try
        {
            using var warm = await ShareStillFrameAsync(path, token).ConfigureAwait(false);
        }
        catch (Exception) { /* Advisory. Demand retries and reports decode failures. */ }
    }

    /// <summary>
    /// Starts a decoder positioned at <paramref name="sourceSeconds"/> in the background, so
    /// the <see cref="GetFrameAsync"/> that reaches that position finds a pipe with its first frame
    /// already decoded. Advisory: it does nothing when a pipe can already serve the position, when
    /// room could only be made by evicting a pipe that is playing, or after disposal; and a start
    /// that fails is dropped here and left to the demand path, which reports it.
    /// </summary>
    public async Task PrerollAsync(string path, double sourceSeconds, CancellationToken cancellationToken = default)
    {
        if (_disposed || string.IsNullOrWhiteSpace(path)) return;

        var t = Math.Max(0, sourceSeconds);
        if (t == 0 && ProxyPolicy.IsStillImagePath(path))
        {
            await WarmStillAsync(path, cancellationToken).ConfigureAwait(false);
            return;
        }
        Pipe pipe;
        Pipe? evicted = null;
        lock (_pipes)
        {
            if (_disposed) return;
            // Stricter than a demand read: a pipe that could reach t only by discarding up to
            // CatchUpRestartFrames would still stall the cut for that many decodes.
            foreach (var existing in _pipes)
            {
                if (IsPath(existing, path) && CanServe(existing, t, out var lead)
                    && lead <= PrerollToleranceFrames * existing.Rate.SecondsForFrames(1))
                {
                    if (existing.UseCount == 0 || existing.PrerolledAtTicks is not null)
                    {
                        existing.PrerollOwner = cancellationToken;
                        existing.PrerolledAtTicks = Environment.TickCount64;
                    }
                    return;
                }
            }

            if (_pipes.Count > MaxLivePipes) return;
            if (_pipes.Count == MaxLivePipes)
            {
                evicted = ColdestEvictablePipe();
                if (evicted is null) return;
                _pipes.Remove(evicted);
            }

            // Reserve the gate before publishing. A demand following immediately must join
            // this decoder, even if closing the evicted process takes a whole frame period.
            pipe = new Pipe(path, _outputFps, t, preroll: true) { UseCount = 1, LastUsed = ++_useCounter };
            _pipes.Add(pipe);
        }

        try
        {
            // The victim was idle and removed under the lock. Never wait for ffmpeg to exit
            // while holding up reads from all the other pipes.
            evicted?.Dispose();
            cancellationToken.ThrowIfCancellationRequested();
            if (!pipe.Retired)
            {
                await RestartAsync(pipe, path, t, cancellationToken, preroll: true).ConfigureAwait(false);
                lock (_pipes)
                {
                    pipe.PrerolledAtTicks = Environment.TickCount64;
                    pipe.PrerollOwner = cancellationToken;
                }
            }
        }
        catch (Exception)
        {
            pipe.Dispose();
        }
        finally
        {
            lock (_pipes) pipe.PendingSeconds = null;
            pipe.Gate.Release();
            ReleasePipe(pipe, demand: false);
        }
    }

    public void Reset()
    {
        lock (_pipes)
        {
            _idleSweep?.Dispose();
            _idleSweep = null;
            foreach (var pipe in _pipes)
                Retire(pipe);
            _pipes.Clear();
            _useCounter = 0;
            _probeCache.Clear();
        }

        _stills.Clear();
        _seeks.Clear();
        Interlocked.Exchange(ref _stillDecodeCount, 0);
        Interlocked.Exchange(ref _restartCount, 0);
        Interlocked.Exchange(ref _prerollCount, 0);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _stills.Dispose();
        _seeks.Dispose();
        Reset();
    }

    /// <summary>
    /// Caller does NOT hold the pipe-table lock. Takes a use on the pipe for this path that is
    /// positioned to serve <paramref name="t"/> — the nearest one when several are — so eviction
    /// cannot take it mid-decode; pair every return with <see cref="ReleasePipe"/>. A distant
    /// seek needs a different pipe. Reusing the only idle pipe for a path can kill the decoder
    /// supplying the other side of a same-source dissolve on every frame.
    /// </summary>
    private Pipe RentPipe(string path, double t, out bool reserved, out Pipe? evicted)
    {
        lock (_pipes)
        {
            // A nested decode queued before session close may reach us afterwards.
            // Check under the table lock so it cannot create a pipe after the final reset.
            if (_disposed) throw new OperationCanceledException("Playback has ended.");
            Pipe? best = null;
            var bestLead = double.MaxValue;
            foreach (var candidate in _pipes)
            {
                if (!IsPath(candidate, path)) continue;
                if (!CanServe(candidate, t, out var lead) || lead >= bestLead) continue;
                // A simultaneous layer at another position needs its own forward
                // reader. Joining an unfinished demand would serialize both layers.
                if (candidate.PendingSeconds is not null && !candidate.StartedForPreroll && lead != 0) continue;
                best = candidate;
                bestLead = lead;
            }

            var pipe = best;
            reserved = pipe is null;
            if (pipe is null)
            {
                pipe = new Pipe(path, _outputFps, t, preroll: false);
                _pipes.Add(pipe);
            }

            pipe.UseCount++;
            pipe.LastUsed = ++_useCounter;
            pipe.LastUsedTicks = Environment.TickCount64;
            pipe.PrerolledAtTicks = null;
            evicted = reserved ? TakeExcessPipe() : null;
            return pipe;
        }
    }

    private void ReleasePipe(Pipe pipe, bool demand = true)
    {
        Pipe? evicted;
        lock (_pipes)
        {
            pipe.UseCount--;
            if (demand)
            {
                pipe.PrerollOwner = default;
                pipe.PrerolledAtTicks = null;
                pipe.LastUsedTicks = Environment.TickCount64;
            }
            // Retired while in use (Reset, eviction race): whatever a restart put back in it is
            // owned by nobody now, and would otherwise outlive the table as an orphan ffmpeg.
            evicted = pipe.UseCount == 0 && pipe.Retired ? pipe : TakeExcessPipe();
            if (_pipes.Count > 0 && !_disposed)
                _idleSweep ??= new Timer(static owner => ((SequentialFrameSource)owner!).SweepIdlePipes(),
                    this, HotPipeMilliseconds, HotPipeMilliseconds);
        }
        evicted?.Dispose();
    }

    // Pausing the transport stops frame requests, so trimming only on the
    // next demand would leave every decoder, thread pool and buffer alive.
    private void SweepIdlePipes()
    {
        List<Pipe>? expired = null;
        lock (_pipes)
        {
            var now = Environment.TickCount64;
            for (var i = _pipes.Count - 1; i >= 0; i--)
            {
                var pipe = _pipes[i];
                if (pipe.UseCount != 0 || IsProtected(pipe, now)) continue;
                if (now - pipe.LastUsedTicks < IdlePipeMilliseconds && !HasNewerCopy(pipe)) continue;
                _pipes.RemoveAt(i);
                (expired ??= []).Add(pipe);
            }
            if (_pipes.Count == 0)
            {
                _idleSweep?.Dispose();
                _idleSweep = null;
            }
        }
        if (expired is not null)
            foreach (var pipe in expired) pipe.Dispose();
    }

    // Two readers can converge after a rewind. Compare their current positions,
    // never just their opening seeks: a dissolve may still need both positions.
    private bool HasNewerCopy(Pipe pipe)
    {
        if (pipe.LastFrame is null) return false;
        foreach (var other in _pipes)
        {
            if (other.UseCount == 0 && other.LastUsed > pipe.LastUsed && other.LastFrame is not null
                && other.Rate == pipe.Rate && other.NextFrame == pipe.NextFrame && IsPath(other, pipe.Path))
                return true;
        }
        return false;
    }

    // Caller holds the table lock. Each rent or release can introduce at
    // most one excess idle pipe. Never wait for process exit under the lock.
    private Pipe? TakeExcessPipe()
    {
        if (_pipes.Count <= MaxLivePipes) return null;
        Pipe? oldest = null;
        foreach (var candidate in _pipes)
        {
            if (candidate.UseCount != 0) continue;
            if (oldest is null || candidate.LastUsed < oldest.LastUsed) oldest = candidate;
        }
        if (oldest is not null) _pipes.Remove(oldest);
        return oldest;
    }

    /// <summary>
    /// Caller holds the pipe-table lock. A pipe in use (only <see cref="Reset"/> retires one) has
    /// its ffmpeg stopped now, as before, but keeps its last frame: the request holding the pipe
    /// may be sharing it this moment. <see cref="ReleasePipe"/> disposes the rest when it leaves.
    /// </summary>
    private static void Retire(Pipe pipe)
    {
        pipe.Retired = true;
        if (pipe.UseCount == 0)
            pipe.Dispose();
        else
            pipe.Decoder?.Dispose(); // Leave the reference intact until the reader exits.
    }

    /// <summary>
    /// Caller holds the pipe-table lock. The least recently used pipe a preroll may displace: idle,
    /// not read within <see cref="HotPipeMilliseconds"/> (a layer playing now), and not itself a
    /// preroll still waiting for its cut. Null when there is none, and the preroll is skipped.
    /// </summary>
    private Pipe? ColdestEvictablePipe()
    {
        var now = Environment.TickCount64;
        Pipe? coldest = null;
        foreach (var pipe in _pipes)
        {
            if (pipe.UseCount > 0) continue;
            if (IsProtected(pipe, now)) continue;
            if (coldest is not null && pipe.LastUsed >= coldest.LastUsed) continue;
            coldest = pipe;
        }

        return coldest;
    }

    // A seek can abandon a whole lookahead window. Its parked decoders are still useful
    // for a matching position but must release their reserved slots for the new owner.
    private static bool IsProtected(Pipe pipe, long now)
        => pipe.Decoder is not null &&
            (pipe.LastFrame is not null && now - pipe.LastUsedTicks <= HotPipeMilliseconds ||
             pipe.PrerolledAtTicks is { } started && !pipe.PrerollOwner.IsCancellationRequested
                 && now - started <= PrerollReserveMilliseconds);

    private static bool IsPath(Pipe pipe, string path)
        => string.Equals(pipe.Path, path, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Caller holds the pipe-table lock. True when <paramref name="pipe"/> would answer
    /// <paramref name="t"/> without a restart: by reusing its last frame, or by reading forward at
    /// most <see cref="CatchUpRestartFrames"/>. A pipe still being prerolled is judged by the
    /// position it is starting at. <paramref name="lead"/> is how far it would read forward.
    /// Read under the table lock while a reader may be advancing the pipe, so this is a choice,
    /// not a guarantee: <see cref="ReadForwardAsync"/> re-checks and restarts if it was wrong.
    /// </summary>
    private static bool CanServe(Pipe pipe, double t, out double lead)
    {
        lead = double.MaxValue;
        if (pipe.Retired) return false;
        var rate = pipe.Rate;
        var target = FfmpegPlaybackDecoder.NearestFrame(rate, t);
        var pending = pipe.PendingSeconds;
        if (pending is null && pipe.Decoder is null) return false;
        var next = pending is { } start ? FfmpegPlaybackDecoder.NearestFrame(rate, start) : pipe.NextFrame;
        var skip = target - next;
        if (pending is null && pipe.LastFrame is not null && skip == -1)
            skip = 0;
        if (skip < 0 || skip > CatchUpRestartFrames) return false;
        lead = rate.SecondsForFrames(skip);
        return true;
    }

    private async Task<VideoFrame> ReadForwardAsync(
        Pipe pipe,
        string path,
        double t,
        bool allowRestartRetry,
        CancellationToken cancellationToken)
    {
        try
        {
            pipe.ThrowIfRetired();
            var target = FfmpegPlaybackDecoder.NearestFrame(pipe.Rate, t);
            if (pipe.LastFrame is { } held && target == pipe.NextFrame - 1)
                return held.Share();

            if (pipe.Decoder is null || target < pipe.NextFrame || target - pipe.NextFrame > CatchUpRestartFrames)
            {
                await RestartAsync(pipe, path, t, cancellationToken).ConfigureAwait(false);
                target = pipe.NextFrame;
            }

            while (pipe.NextFrame < target)
            {
                if (pipe.Ahead is not null)
                    (await pipe.TakeAheadAsync(cancellationToken).ConfigureAwait(false)).Dispose();
                else
                    await pipe.Decoder!.DiscardFrameAsync(cancellationToken).ConfigureAwait(false);
                pipe.NextFrame++;
            }

            var frame = pipe.Ahead is not null
                ? await pipe.TakeAheadAsync(cancellationToken).ConfigureAwait(false)
                : await pipe.Decoder!.ReadFrameAsync(cancellationToken).ConfigureAwait(false);
            pipe.LastFrame?.Dispose();
            pipe.LastFrame = frame;
            pipe.NextFrame++;
            pipe.ThrowIfRetired();
            // A full BGRA transfer can consume a whole frame period. Read just the next
            // picture while this one is being composited. The pipe owns that read until
            // the next demand or retirement, independent of this caller's cancellation.
            if (pipe.Decoder!.FrameSize is >= 1280 * 720 * 4 and <= 4096 * 2160 * 4)
                pipe.Ahead = pipe.Decoder.ReadFrameAsync();
            return frame.Share();
        }
        catch (Exception ex) when (pipe.Retired && ex is IOException or ObjectDisposedException)
        {
            throw new OperationCanceledException("Playback has ended.", cancellationToken);
        }
        catch (EndOfStreamException)
        {
            if (pipe.LastFrame is { } last)
                return last.Share();

            pipe.Dispose();
            if (t > 0)
                throw new InvalidOperationException("No video frame was available at the requested position.");
            return await _seek.GetPreviewFrameAsync(path, t, Volatile.Read(ref _maxDimension), cancellationToken)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            pipe.Dispose();
            throw;
        }
        catch (Exception ex) when (allowRestartRetry)
        {
            // When this pipe was reading a proxy, the proxy is what just failed - evicted,
            // deleted, or unreadable. Retire it before retrying, or the retry opens the same broken
            // file and the second failure escapes as an offline-media error.
            if (pipe.ProxyPathInUse is not null)
                _proxies?.ReportProxyUnusable(path, ex.Message);
            pipe.Dispose();
            await RestartAsync(pipe, path, t, cancellationToken).ConfigureAwait(false);
            return await ReadForwardAsync(pipe, path, t, allowRestartRetry: false, cancellationToken)
                .ConfigureAwait(false);
        }
    }

    /// <param name="preroll">
    /// Counted and reported apart from demand restarts. A demand restart is a stall the
    /// viewer sees; a preroll is the same work done before anyone is waiting for it.
    /// </param>
    private async Task RestartAsync(
        Pipe pipe, string path, double t, CancellationToken cancellationToken, bool preroll = false)
    {
        pipe.ThrowIfRetired();
        pipe.Dispose();
        var info = await ProbeAsync(path, cancellationToken).ConfigureAwait(false);
        if (!info.HasVideo || info.Width is not int sw || info.Height is not int sh)
            throw new InvalidOperationException("The media file does not contain a valid video stream.");

        // The raster is fitted to the shown size; ffmpeg emits the decoded (turned) size, so that
        // is what the scale filter is compared against.
        var (dw, dh) = info.DecodedSize ?? (sw, sh);
        var (decodePath, proxyInfo) = await SelectDecodeSourceAsync(path, info, cancellationToken)
            .ConfigureAwait(false);
        if (proxyInfo is { Width: int pw, Height: int ph })
        {
            (sw, sh) = (pw, ph);
            (dw, dh) = proxyInfo.DecodedSize ?? (pw, ph);
        }

        var maxDimension = Volatile.Read(ref _maxDimension);
        var (w, h) = PreviewRaster.Fit(sw, sh, maxDimension);
        // Named-pipe 1 MiB transport cuts 4K frame read overhead from ~85 ms to ~16 ms
        // on Windows while falling back cleanly to stdout if ffmpeg cannot open the pipe.
        var useSizedTransport = OperatingSystem.IsWindows() && (long)w * h >= 1920L * 1080L;
        pipe.ThrowIfRetired();
        var decodeInfo = proxyInfo ?? info;
        var outputRate = _outputFps;
        if (decodeInfo.Fps is > 0)
        {
            var (num, den) = Export.ExportFrameSource.DecodeRate(decodeInfo.Fps.Value);
            outputRate = new FrameRate(num, den);
        }
        pipe.Rate = outputRate;
        pipe.Decoder = await FfmpegPlaybackDecoder.StartPreviewAsync(
                decodePath, t, outputRate, w, h, dw, dh, cancellationToken, _preferHardware,
                useSizedTransport, _framePool, decodeInfo)
            .ConfigureAwait(false);
        pipe.ProxyPathInUse = proxyInfo is null ? null : decodePath;
        pipe.ThrowIfRetired();
        pipe.NextFrame = FfmpegPlaybackDecoder.NearestFrame(outputRate, t);
        if (preroll)
        {
            Interlocked.Increment(ref _prerollCount);
            DecoderPrerolled?.Invoke();
            return;
        }

        Interlocked.Increment(ref _restartCount);
        DecoderRestarted?.Invoke();
    }

    /// <summary>
    /// Resolves the file this restart should actually open. A proxy is adopted only once
    /// its own dimensions are known: they replace the source dimensions for the raster fit, which
    /// is what lets <see cref="FfmpegVideoFilter.Convert"/> drop the scale filter entirely - the
    /// proxy is already the size preview wants. A proxy that cannot be probed is retired.
    /// </summary>
    private async Task<(string DecodePath, MediaProbeResult? ProxyInfo)> SelectDecodeSourceAsync(
        string path, MediaProbeResult info, CancellationToken cancellationToken)
    {
        if (_proxies is null)
            return (path, null);

        var selected = _proxies.SelectDecodePath(path, info);
        if (string.Equals(selected, path, StringComparison.OrdinalIgnoreCase))
            return (path, null);

        try
        {
            var proxyInfo = await ProbeAsync(selected, cancellationToken).ConfigureAwait(false);
            if (proxyInfo.HasVideo && proxyInfo.Width is int pw && proxyInfo.Height is int ph
                && pw > 0 && ph > 0)
                return (selected, proxyInfo);

            _proxies.ReportProxyUnusable(path, "the proxy has no readable video stream");
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _proxies.ReportProxyUnusable(path, ex.Message);
        }

        return (path, null);
    }

    private async Task<MediaProbeResult> ProbeAsync(string path, CancellationToken cancellationToken)
    {
        // Concurrent pipes probe different paths at once; the cache is shared.
        lock (_pipes)
        {
            if (_probeCache.TryGetValue(path, out var cached))
                return cached.Info;
        }
        var version = PreviewStillCache.Version.Capture(new FileInfo(path));
        var info = await _probe.ProbeAsync(path, cancellationToken).ConfigureAwait(false);
        lock (_pipes)
        {
            _probeCache.TryAdd(path, (info, version));
        }
        return info;
    }

    /// <summary>One media path live ffmpeg pipe plus its forward-read position.</summary>
    private sealed class Pipe(string path, FrameRate rate, double start, bool preroll) : IDisposable
    {
        public readonly string Path = path;
        public readonly bool StartedForPreroll = preroll;
        /// <summary>The opener owns the gate until its first read or preroll completes.</summary>
        public readonly SemaphoreSlim Gate = new(0, 1);
        /// <summary>Rents outstanding. Eviction only takes pipes at zero.</summary>
        public int UseCount;
        public FfmpegPlaybackDecoder? Decoder;
        public VideoFrame? LastFrame;
        public Task<VideoFrame>? Ahead;
        public FrameRate Rate = rate;
        public long NextFrame;
        public long LastUsed;
        /// <summary><see cref="Environment.TickCount64"/> of the last demand read.</summary>
        public long LastUsedTicks = Environment.TickCount64;
        /// <summary>The reserved position during cold startup. Cleared before releasing the gate.</summary>
        public double? PendingSeconds = start;
        /// <summary>When a preroll finished starting this pipe; null once a demand read it.</summary>
        public long? PrerolledAtTicks;
        public CancellationToken PrerollOwner;
        /// <summary>Removed from the table; disposed by its last user.</summary>
        public volatile bool Retired;

        public void ThrowIfRetired()
        {
            if (Retired) throw new OperationCanceledException("Playback has ended.");
        }

        /// <summary>The proxy this pipe is reading, or null when it is on the original.</summary>
        public string? ProxyPathInUse;

        public async Task<VideoFrame> TakeAheadAsync(CancellationToken token)
        {
            var result = await Ahead!.WaitAsync(token).ConfigureAwait(false);
            Ahead = null;
            return result;
        }

        public void StopDecoder()
        {
            Decoder?.Dispose();
            Decoder = null;
            if (Ahead is { } abandoned)
            {
                Ahead = null;
                _ = ReleaseAsync(abandoned);
            }
        }

        private static async Task ReleaseAsync(Task<VideoFrame> read)
        {
            try { (await read.ConfigureAwait(false)).Dispose(); }
            catch (Exception) { /* Normal on cancellation, EOF or a pipe stopped during reset. */ }
        }

        /// <summary>Caller holds this pipe's gate, or the pipe has no users.</summary>
        public void Dispose()
        {
            StopDecoder();
            LastFrame?.Dispose();
            LastFrame = null;
            NextFrame = 0;
            ProxyPathInUse = null;
        }
    }
}
