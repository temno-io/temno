using Temno.Core.IO;
using Temno.Core.Models;

namespace Temno.Media.Export;

/// <summary>
/// Export <see cref="IFrameSource"/>: long-lived ffmpeg pipes at the
/// source's own rate (<see cref="DecodeRate"/>), instead of a process-per-frame seek. Export
/// walks frames in monotonically increasing timeline order, so each clip's source time is also
/// monotonic.
///
/// A pipe is (re)started when the requested source time moves backward or jumps forward
/// (a later occurrence of the same clip, or a retime). Forward drift inside one clip reads
/// forward through the pipe. Idle pipes are bounded; least-recently-used evicted.
///
/// <para>
/// Frames are read into recycled buffers (<see cref="FrameBufferPool"/>): a 4K RGBA frame is
/// 31.6 MB, and allocating one per frame cost a gen-2 collection every few frames. A pipe keeps its
/// own handle on the last frame it read, to answer duplicate timestamps and end of stream, and every
/// caller gets a handle of its own (<see cref="VideoFrame.Share"/>). A buffer goes back to the pool
/// only when the pipe and every caller have disposed theirs, so disposing a returned frame can
/// never recycle pixels the pipe will hand out again. Returned frames are read-only: a duplicate
/// timestamp shares pixels with the frame before it. Callers must not write into
/// <see cref="VideoFrame.Data"/>.
/// </para>
/// <para>
/// Distinct media paths decode concurrently, so a composite's layers overlap their reads. A brief
/// table lock covers the pipe map, eviction and the probe cache; each pipe has its own gate around
/// its reads and restarts. A dissolve can keep a second cursor on the same recording. Both
/// participate in the same eviction, reset and buffer limits.
/// </para>
/// </summary>
public sealed class ExportFrameSource : IFrameSource, IDisposable
{
    /// <summary>Forward jump beyond this many source seconds restarts the pipe instead of reading through.</summary>
    public const double RestartThresholdSeconds = 2.0;

    /// <summary>
    /// Idle ffmpeg pipes retained across calls. Covers a multi-layer composite. A pipe that is
    /// reading is never evicted, and nor is one read within the last few rounds of a composite with
    /// more paths than this (<see cref="RecentRentsPerPipe"/>): trimming it would restart it on the
    /// next frame, every frame.
    /// </summary>
    public const int MaxLivePipes = 4;

    /// <summary>
    /// An idle pipe read within this many requests per pipe in the table is still part of the
    /// composite being exported. A frame requests each of its layers' paths about once, so this
    /// spans a few frames; once a pipe falls out of it, the table trims back to
    /// <see cref="MaxLivePipes"/>.
    /// </summary>
    internal const int RecentRentsPerPipe = 4;

    /// <summary>Pipes the table keeps at most, however recently read, beyond those in use.</summary>
    internal const int MaxRecentPipes = 16;

    /// <summary>
    /// Idle decoded buffers kept for reuse. Six 3840x2160 frames: in steady state each live pipe
    /// returns one buffer as it reads the next, and the exporter's frames ahead return theirs as
    /// they are written. Buffers in use do not count against it.
    /// </summary>
    internal const long PoolBudgetBytes = 6L * 3840 * 2160 * 4;

    /// <summary>Fresh pipes a request tries when <see cref="Reset"/> keeps retiring the one it holds.</summary>
    private const int MaxRetiredAttempts = 3;

    /// <summary>Forward skip longer than this many source frames restarts instead of reading through.</summary>
    public const int CatchUpRestartFrames = 90;

    /// <summary>
    /// Overrides the frame transport without a rebuild: <c>named</c> or <c>stdout</c>, in the
    /// shape of <c>TEMNO_COMPOSITOR</c>. The sized transport is the default because it measured
    /// <b>84.9 to 16.0 ms/frame</b> at 4K against the threshold fixed in
    /// §S1.5, and is byte-identical by construction —
    /// it changes which handle the same ffmpeg output lands in, nothing about the ffmpeg command.
    /// </summary>
    public const string TransportOverrideVariable = "TEMNO_EXPORT_TRANSPORT";

    /// <summary>
    /// Asks ffmpeg for <c>-hwaccel d3d11va</c> on the export decode path. <b>Off by
    /// default and deliberately so</b>: measured on an RTX 3090 against a 16-core Zen 4 it is a
    /// <i>regression</i> — 8.38 ms/frame against software's 4.65, because the surface has to come
    /// back down to system memory to reach this process at all (DECISION.md §R1, C2). It exists
    /// because a thin CPU with a modern iGPU is a real Temno machine and the answer there is not
    /// this machine's answer; it is not exposed as a user preference, because a setting that is a
    /// regression on the hardware it was measured on does not belong in a dialog.
    /// </summary>
    public const string HardwareDecodeVariable = "TEMNO_EXPORT_HW_DECODE";

    /// <summary>
    /// Decoder starts used to be serialized by the source-wide gate, and the transport log's
    /// rotation (check size, delete, append) still assumes they are. Held only around
    /// <see cref="ExportTransportDiagnostics.RecordDecoder"/>, never with the table lock.
    /// </summary>
    private static readonly object DiagnosticsGate = new();

    private readonly IMediaProbe _probe;
    private readonly FrameBufferPool _framePool = new(PoolBudgetBytes);
    // The table lock: the map, use counts, eviction and the probe cache. Never held across an await
    // or while an ffmpeg process is stopped.
    private readonly List<Pipe> _pipes = [];
    private readonly Dictionary<string, MediaProbeResult> _probeCache = new(StringComparer.OrdinalIgnoreCase);
    private long _useCounter;
    private long _generation;
    private int _restartCount;
    private volatile bool _disposed;

    public ExportFrameSource(IMediaProbe? probe = null)
    {
        _probe = probe ?? new FfmpegMediaProbe();
    }

    /// <summary>Decoder restarts (probe + ffmpeg spawn) since construction or <see cref="Reset"/>.</summary>
    public int RestartCount
    {
        get { lock (_pipes) return _restartCount; }
    }

    /// <summary>The pool decoded frames are read into. Diagnostic hook for the allocation tests.</summary>
    internal FrameBufferPool FramePool => _framePool;

    /// <summary>Pipes in the table now, reading or idle. Diagnostic hook for the eviction tests.</summary>
    internal int PipeCount
    {
        get { lock (_pipes) return _pipes.Count; }
    }

    public Task<VideoFrame> GetFrameAsync(string path, double sourceSeconds, CancellationToken cancellationToken = default)
        => GetFrameAsync(path, sourceSeconds, null, null, cancellationToken);

    internal async Task<VideoFrame> GetFrameAsync(string path, double sourceSeconds, string? clipId,
        string? oppositeId, CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        if (!File.Exists(path))
            throw new FileNotFoundException("Media file not found.", path);
        // Before renting: a request that was already cancelled must not open a pipe, which could
        // trim a pipe another layer is about to read.
        cancellationToken.ThrowIfCancellationRequested();

        var t = Math.Max(0, sourceSeconds);
        for (var attempt = 1; ; attempt++)
        {
            var pipe = RentPipe(path, clipId, oppositeId, out var evicted);
            try
            {
                // Outside the table lock: stopping ffmpeg waits up to two seconds for it to exit,
                // and the other layers' pipes must not wait on that.
                DisposeAll(evicted);
                await pipe.Gate.WaitAsync(cancellationToken).ConfigureAwait(false);
                try
                {
                    return await ReadForwardAsync(pipe, path, t, allowRestartRetry: true, cancellationToken)
                        .ConfigureAwait(false);
                }
                finally
                {
                    pipe.Gate.Release();
                }
            }
            catch (PipeRetiredException)
            {
                // Reset took this pipe from the table while the request held or awaited it. The
                // table already starts a fresh one for the path; after Dispose there is none.
                // Bounded: a pipe retired on every attempt must fail the frame, not spin the export.
                ObjectDisposedException.ThrowIf(_disposed, this);
                if (attempt >= MaxRetiredAttempts)
                    throw new InvalidOperationException("The export decoder was reset on every attempt to read this frame.");
            }
            finally
            {
                ReleasePipe(pipe);
            }
        }
    }

    public void Reset()
    {
        var stopped = new List<Pipe>();
        var idle = new List<Pipe>();
        lock (_pipes)
        {
            foreach (var pipe in _pipes)
            {
                pipe.Retired = true;
                (pipe.UseCount == 0 ? idle : stopped).Add(pipe);
            }

            _pipes.Clear();
            _useCounter = 0;
            _generation++;
            _probeCache.Clear();
            _restartCount = 0;
        }

        // A pipe still in use keeps its last frame and its decoder reference: the request holding it
        // may be sharing the frame this moment. A start in progress is cancelled, its ffmpeg stops
        // now, and ReleasePipe disposes the rest. Outside the lock: cancellation runs callbacks.
        foreach (var pipe in stopped)
        {
            pipe.CancelStart();
            pipe.StopDecoder();
        }
        DisposeAll(idle);
        _framePool.Clear();
    }

    public void Dispose()
    {
        lock (_pipes)
        {
            if (_disposed) return;
            _disposed = true;
        }

        Reset();
        // Frames still held by callers come back after this; drop them rather than keep them.
        _framePool.MaxRetainedBytes = 0;
    }

    /// <summary>
    /// Takes a use on the path's pipe, creating it if needed, so eviction cannot take it while this
    /// request reads; pair every rent with <see cref="ReleasePipe"/>. Trims idle pipes the table no
    /// longer needs, which the caller disposes outside the lock.
    /// </summary>
    private Pipe RentPipe(string path, string? clipId, string? oppositeId, out List<Pipe>? evicted)
    {
        lock (_pipes)
        {
            // Checked under the table lock so no pipe is created after the final Reset.
            ObjectDisposedException.ThrowIf(_disposed, this);
            // Export visits A then B. The most recent cursor flows into A from the lead-in
            // and out of B into the following clip. Excluding the opposite cursor also works
            // when the range begins inside a dissolve or the next cut jumps backwards.
            // Exclude at most one, even for duplicate clip IDs. Two slots per path suffice.
            Pipe? pipe = null;
            var excluded = false;
            foreach (var candidate in _pipes)
            {
                if (!StringComparer.OrdinalIgnoreCase.Equals(path, candidate.Path)) continue;
                if (oppositeId is not null && candidate.ClipId == oppositeId && !excluded)
                {
                    excluded = true;
                    continue;
                }
                if (pipe is null || candidate.LastUsed > pipe.LastUsed) pipe = candidate;
            }
            if (pipe is null)
            {
                pipe = new Pipe(path);
                _pipes.Add(pipe);
            }
            pipe.ClipId = clipId;

            // The use is taken before trimming: a new pipe is otherwise the idlest of all and
            // would evict itself.
            pipe.UseCount++;
            pipe.LastUsed = ++_useCounter;
            evicted = TakeExcessIdlePipes();
            return pipe;
        }
    }

    private void ReleasePipe(Pipe pipe)
    {
        bool orphaned;
        List<Pipe>? evicted;
        lock (_pipes)
        {
            pipe.UseCount--;
            orphaned = pipe.UseCount == 0 && pipe.Retired;
            evicted = TakeExcessIdlePipes();
        }

        // Retired while in use: the table no longer holds it and nobody else will dispose it.
        if (orphaned) pipe.Dispose();
        DisposeAll(evicted);
    }

    /// <summary>
    /// Caller holds the table lock. Removes the least recently used idle pipes while more than
    /// <see cref="MaxLivePipes"/> remain, stopping at one read recently enough to belong to the
    /// composite being exported, unless the table holds more than <see cref="MaxRecentPipes"/>. A
    /// pipe in use is never taken: its reader holds its gate.
    /// </summary>
    private List<Pipe>? TakeExcessIdlePipes()
    {
        List<Pipe>? taken = null;
        while (_pipes.Count > MaxLivePipes)
        {
            Pipe? oldest = null;
            foreach (var candidate in _pipes)
            {
                if (candidate.UseCount != 0) continue;
                if (oldest is not null && candidate.LastUsed >= oldest.LastUsed) continue;
                oldest = candidate;
            }

            if (oldest is null) break;
            var recent = _useCounter - oldest.LastUsed < (long)RecentRentsPerPipe * _pipes.Count;
            if (recent && _pipes.Count <= MaxRecentPipes) break;
            _pipes.Remove(oldest);
            oldest.Retired = true;
            (taken ??= []).Add(oldest);
        }

        return taken;
    }

    private static void DisposeAll(List<Pipe>? pipes)
    {
        if (pipes is null) return;
        foreach (var pipe in pipes)
            pipe.Dispose();
    }

    /// <summary>Caller holds <paramref name="pipe"/>'s gate.</summary>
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
            if (pipe.LastFrame is { } held &&
                (target == pipe.NextFrame - 1 || (pipe.AtEndOfStream && target >= pipe.NextFrame)))
                return held.Share();

            var skip = target - pipe.NextFrame;
            if (pipe.Decoder is null || skip < 0 || skip > CatchUpRestartFrames
                || pipe.Rate.SecondsForFrames(skip) > RestartThresholdSeconds)
            {
                await RestartAsync(pipe, path, t, cancellationToken).ConfigureAwait(false);
                target = pipe.NextFrame;
            }

            while (pipe.NextFrame < target)
            {
                await pipe.Decoder!.DiscardFrameAsync(cancellationToken).ConfigureAwait(false);
                pipe.NextFrame++;
            }

            var frame = await pipe.Decoder!.ReadFrameAsync(cancellationToken).ConfigureAwait(false);
            pipe.Keep(frame);
            pipe.NextFrame++;
            // A whole frame is a correct frame even if Reset retired the pipe meanwhile; the last
            // user disposes the pipe. The caller's own handle. Returning the pipe's would let the caller's Dispose put the
            // buffer back in the pool while the pipe still answers duplicates from it.
            return frame.Share();
        }
        catch (Exception ex) when (pipe.Retired && ex is not PipeRetiredException)
        {
            // Reset stopped this pipe's ffmpeg mid-read. Its closed pipe reads as end of stream or an
            // I/O failure; answering that with the held frame or a restart would be wrong.
            throw new PipeRetiredException();
        }
        catch (EndOfStreamException)
        {
            if (pipe.LastFrame is { } last)
            {
                pipe.AtEndOfStream = true;
                return last.Share();
            }

            pipe.Dispose();
            throw new InvalidOperationException("No video frame was available at the requested position.");
        }
        catch (OperationCanceledException)
        {
            pipe.Dispose();
            throw;
        }
        catch (Exception ex) when (allowRestartRetry && ex is not PipeRetiredException)
        {
            pipe.Dispose();
            await RestartAsync(pipe, path, t, cancellationToken).ConfigureAwait(false);
            return await ReadForwardAsync(pipe, path, t, allowRestartRetry: false, cancellationToken)
                .ConfigureAwait(false);
        }
    }

    /// <summary>Caller holds <paramref name="pipe"/>'s gate.</summary>
    private async Task RestartAsync(Pipe pipe, string path, double t, CancellationToken cancellationToken = default)
    {
        pipe.ThrowIfRetired();
        pipe.Dispose();
        long generation;
        lock (_pipes)
            generation = _generation;
        // Reset cancels a start in progress, so a retired pipe neither waits on its probe nor
        // launches ffmpeg after Reset or Dispose has returned.
        using var start = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, pipe.StartCancelled);
        var info = await ProbeAsync(path, start.Token).ConfigureAwait(false);
        pipe.ThrowIfRetired();
        if (!info.HasVideo || info.Width is not int sw || info.Height is not int sh)
            throw new InvalidOperationException("The media file does not contain a valid video stream.");

        // Decode at native size; the compositor scales to output. Source fps drives the pipe so
        // a 24 fps clip is not upsampled to the timeline rate before compositing.
        var (rateNumerator, rateDenominator) = DecodeRate(info.Fps is > 0 ? info.Fps.Value : 30);
        pipe.Rate = new FrameRate(rateNumerator, rateDenominator);
        // RGBA, not the preview's BGRA: it is the compositor canvas format AND the encoder pipe
        // format, so a full-frame clip needs no channel swap and no composite at all.
        // Decode at the shown size; ffmpeg emits the turned coded size, and a non-square pixel
        // aspect is scaled out here so the compositor gets square pixels.
        var (dw, dh) = info.DecodedSize ?? (sw, sh);
        var decoder = await FfmpegPlaybackDecoder.StartAsync(
                path, t, rateNumerator, sw, sh, dw, dh, start.Token,
                pixelFormat: "rgba",
                preferHardware: UseHardwareDecode(),
                sizedTransport: UseSizedTransport(),
                framePool: _framePool,
                outputFpsDenominator: rateDenominator, sourceInfo: info)
            .ConfigureAwait(false);
        pipe.Adopt(decoder);
        pipe.NextFrame = FfmpegPlaybackDecoder.NearestFrame(pipe.Rate, t);
        pipe.AtEndOfStream = false;
        lock (_pipes)
        {
            // A start that straddles a Reset belongs to the count Reset cleared.
            if (generation == _generation)
                _restartCount++;
        }

        lock (DiagnosticsGate)
        {
            ExportTransportDiagnostics.RecordDecoder(
                decoder.Transport, decoder.TransportDetail, decoder.TransportFellBack);
        }
    }

    /// <summary>
    /// The rate a pipe asks ffmpeg for, which is also the rate its cursor steps by. ffmpeg's
    /// fps filter emits frames on the requested rate's own grid, so a cursor stepping by any other
    /// rate drifts: asking for 60 while stepping by 59.94 put the picture 0.6 s behind the sound
    /// after ten minutes.
    /// <para>
    /// A 1001-family rate (23.976, 29.97, 59.94) is asked for exactly, so every source frame comes
    /// through once and the timeline gets the nearest one. Any other rate is rounded to a whole
    /// number, including a variable-rate phone clip's average, whose frames the filter then lays on
    /// that constant grid. Never below 1: a sub-0.5 fps source used to round to 0, which the
    /// decoder refuses.
    /// </para>
    /// </summary>
    internal static (int Numerator, int Denominator) DecodeRate(double sourceFps)
    {
        var ntscBase = Math.Round(sourceFps * 1.001);
        if (ntscBase is >= 1 and <= int.MaxValue / 1000
            && Math.Abs(sourceFps - ntscBase * 1000 / 1001) <= sourceFps * 1e-4)
            return ((int)ntscBase * 1000, 1001);
        return (Math.Max(1, (int)Math.Round(sourceFps)), 1);
    }

    /// <summary>
    /// Whether a restarted pipe asks for the sized transport. Reads the override every time rather
    /// than caching it: a decoder pipe is restarted at clip boundaries, and a cached answer would
    /// make the override untestable without a process restart.
    /// </summary>
    public static bool UseSizedTransport()
        => !string.Equals(EnvCompat.Get(TransportOverrideVariable), "stdout", StringComparison.OrdinalIgnoreCase);

    /// <summary>Whether a restarted pipe asks ffmpeg for hardware decode. Off unless asked for.</summary>
    public static bool UseHardwareDecode()
    {
        var value = EnvCompat.Get(HardwareDecodeVariable);
        return bool.TryParse(value, out var parsed) ? parsed : value == "1";
    }

    private async Task<MediaProbeResult> ProbeAsync(string path, CancellationToken cancellationToken)
    {
        // Pipes for different paths probe at once; the cache is shared. A dissolve can reuse the
        // outgoing probe for the incoming reader. The miss and the generation are read together, so
        // a Reset between them cannot let this result into the cache Reset cleared.
        long generation;
        lock (_pipes)
        {
            if (_probeCache.TryGetValue(path, out var cached))
                return cached;
            generation = _generation;
        }

        var info = await _probe.ProbeAsync(path, cancellationToken).ConfigureAwait(false);
        lock (_pipes)
        {
            // A probe that began before a Reset does not repopulate the cache it cleared.
            if (generation == _generation)
                _probeCache[path] = info;
        }
        return info;
    }

    /// <summary>Reset took a pipe from the table while a request held it. Never leaves this class.</summary>
    private sealed class PipeRetiredException() : Exception("The export decoder pipe was reset.");

    /// <summary>
    /// One media path's live ffmpeg pipe plus its forward-read position. Everything below
    /// <see cref="Gate"/> belongs to whoever holds it, except <see cref="StopDecoder"/>, which
    /// <see cref="Reset"/> calls on a pipe in use.
    /// </summary>
    private sealed class Pipe(string path) : IDisposable
    {
        public string Path { get; } = path;
        // Dissolve side identity, under the table lock. Ordinary reads clear the association.
        public string? ClipId;
        public readonly SemaphoreSlim Gate = new(1, 1);
        private readonly CancellationTokenSource _retirement = new();
        /// <summary>Rents outstanding, under the table lock. Eviction only takes pipes at zero.</summary>
        public int UseCount;
        /// <summary>Under the table lock.</summary>
        public long LastUsed;
        /// <summary>Out of the table. Set under the table lock; never cleared.</summary>
        public volatile bool Retired;

        public FfmpegPlaybackDecoder? Decoder;
        /// <summary>The pipe's own handle on the last frame read. Never handed out: callers get shares.</summary>
        public VideoFrame? LastFrame;
        public FrameRate Rate = 30;
        public long NextFrame;
        public bool AtEndOfStream;

        /// <summary>Cancelled by <see cref="CancelStart"/>: a probe or decoder start in progress stops.</summary>
        public CancellationToken StartCancelled => _retirement.Token;

        public void ThrowIfRetired()
        {
            if (Retired) throw new PipeRetiredException();
        }

        /// <summary>Called after <see cref="Retired"/> is set, outside the table lock.</summary>
        public void CancelStart() => _retirement.Cancel();

        /// <summary>Holds <paramref name="frame"/> as the last frame and lets go of the one it replaces.</summary>
        public void Keep(VideoFrame frame)
        {
            var superseded = LastFrame;
            LastFrame = frame;
            superseded?.Dispose();
        }

        /// <summary>
        /// Installs a started decoder. The exchange is a full fence and <see cref="Reset"/> sets
        /// <see cref="Retired"/> before it reads <see cref="Decoder"/>, so either Reset sees this
        /// decoder and stops it, or this sees the pipe retired and stops it here: no ffmpeg outlives
        /// a pipe that left the table.
        /// </summary>
        public void Adopt(FfmpegPlaybackDecoder decoder)
        {
            Interlocked.Exchange(ref Decoder, decoder);
            if (Retired)
            {
                decoder.Dispose();
                throw new PipeRetiredException();
            }
        }

        /// <summary>
        /// Stops ffmpeg and leaves the reference, so a reader mid-call fails on a disposed decoder
        /// rather than on null. The last user's <see cref="Dispose"/> clears the rest.
        /// </summary>
        public void StopDecoder()
        {
            Thread.MemoryBarrier();
            Volatile.Read(ref Decoder)?.Dispose();
        }

        /// <summary>Caller holds the gate, or the pipe has no users.</summary>
        public void Dispose()
        {
            Interlocked.Exchange(ref Decoder, null)?.Dispose();
            LastFrame?.Dispose();
            LastFrame = null;
            NextFrame = 0;
            AtEndOfStream = false;
        }
    }
}
