namespace Temno.Media.Audio;

/// <summary>
/// Fixed, source-aligned chunks shared by all timeline consumers. A waiter leaving cancels
/// only its own subscription unless the last user of the underlying decoder has gone.
/// </summary>
public sealed class WaveformTileCache
{
    // Leave room for picture, audio and thumbnail decoders on the same machine.
    public static int WorkerCount { get; } = Math.Clamp(Environment.ProcessorCount / 4, 2, 8);
    internal const int PeaksPerTile = (int)WaveformExtractor.EnvelopeChunkSeconds * WaveformEnvelope.DefaultPeaksPerSecond;
    public static WaveformTileCache Shared { get; } = new(new WaveformExtractor(), new WaveformDiskCache());

    private readonly WaveformExtractor _extractor;
    private readonly WaveformDiskCache _disk;
    private readonly SemaphoreSlim _workers = new(WorkerCount, WorkerCount);
    private readonly Dictionary<(WaveformFileIdentity Source, long Index), Request> _pending = [];

    internal WaveformTileCache(WaveformExtractor extractor, WaveformDiskCache disk)
    {
        _extractor = extractor;
        _disk = disk;
    }

    private sealed class Request
    {
        public readonly CancellationTokenSource Stop = new();
        public Task<WaveformEnvelope> Result = null!;
        public Task? Cancelling;
        public int Readers;
    }

    public async Task<WaveformEnvelope> ReadAsync(WaveformFileIdentity source, long index, CancellationToken token)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(index);
        var key = (source, index);
        while (true)
        {
            token.ThrowIfCancellationRequested();
            Request request;
            lock (_pending)
            {
                if (!_pending.TryGetValue(key, out request!))
                {
                    request = new Request();
                    _pending.Add(key, request);
                    request.Result = Task.Run(() => LoadAsync(source, index, request));
                }
                request.Readers++;
            }

            try
            {
                return await request.Result.WaitAsync(token).ConfigureAwait(false);
            }
            catch (Exception) when (request.Cancelling is not null && !token.IsCancellationRequested)
            {
                // Another view already cancelled the last reader. Wait for that decoder to
                // exit before retrying this demand, even on a quick scroll away and back.
            }
            finally
            {
                lock (_pending)
                {
                    if (--request.Readers == 0 && _pending.GetValueOrDefault(key) == request)
                        request.Cancelling ??= request.Stop.CancelAsync();
                }
            }
        }
    }

    private async Task<WaveformEnvelope> LoadAsync(WaveformFileIdentity source, long index, Request request)
    {
        var token = request.Stop.Token;
        try
        {
            await _workers.WaitAsync(token).ConfigureAwait(false);
            try
            {
                if (!source.Matches(source.FullPath)) throw new IOException("Source changed before decoding.");
                if (!_disk.TryLoadTile(source, index, out var envelope) || envelope is null)
                {
                    envelope = await _extractor.ExtractTileAsync(source.FullPath, index, token).ConfigureAwait(false);
                    token.ThrowIfCancellationRequested();
                    _disk.Save(source, index, envelope);
                }
                token.ThrowIfCancellationRequested();
                if (!source.Matches(source.FullPath)) throw new IOException("Source changed while loading its waveform.");
                return envelope;
            }
            finally
            {
                _workers.Release();
            }
        }
        finally
        {
            lock (_pending) _pending.Remove((source, index));
            if (request.Cancelling is not null) await request.Cancelling.ConfigureAwait(false);
            request.Stop.Dispose();
        }
    }
}
