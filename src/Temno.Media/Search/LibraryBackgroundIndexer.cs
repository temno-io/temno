namespace Temno.Media.Search;

public enum LibraryIndexingState
{
    Idle,
    Indexing,
    Paused,
}

public sealed record LibraryIndexingSnapshot(
    LibraryIndexingState State,
    int CompletedAssets,
    int TotalAssets,
    int NewlyIndexedAssets,
    string? CurrentAssetName = null)
{
    public static LibraryIndexingSnapshot Idle { get; } = new(LibraryIndexingState.Idle, 0, 0, 0);

    public bool IsActive => State is LibraryIndexingState.Indexing or LibraryIndexingState.Paused;
}

/// <summary>
/// Low-priority background library indexer for on-device visual search (and optional transcript
/// cache warming). Pauses immediately whenever playback or an export is active so interactive
/// editing and export throughput stay uncontended, and shares <see cref="VisualSearchCache"/> with
/// <see cref="VisualSearchService"/> so subsequent searches return from disk cache.
/// </summary>
public sealed class LibraryBackgroundIndexer : IDisposable
{
    private readonly Func<VisualSearchService?> _serviceFactory;
    private readonly Func<bool> _isBusy;
    private readonly Func<VisualSearchAsset, CancellationToken, Task>? _warmTranscriptAsync;
    private readonly TimeSpan _pausePollInterval;
    private readonly object _gate = new();
    private readonly Queue<(string Scope, VisualSearchAsset Asset)> _queue = new();
    private readonly HashSet<string> _queuedKeys = new(StringComparer.Ordinal);
    private CancellationTokenSource? _cts;
    private Task? _workerTask;
    private int _generation;
    private int _batchTotal;
    private int _batchCompleted;
    private int _newlyIndexed;
    private bool _disposed;
    private LibraryIndexingSnapshot _snapshot = LibraryIndexingSnapshot.Idle;

    public LibraryBackgroundIndexer(
        Func<VisualSearchService?> serviceFactory,
        Func<bool>? isBusy = null,
        Func<VisualSearchAsset, CancellationToken, Task>? warmTranscriptAsync = null,
        TimeSpan? pausePollInterval = null)
    {
        _serviceFactory = serviceFactory ?? throw new ArgumentNullException(nameof(serviceFactory));
        _isBusy = isBusy ?? (() => false);
        _warmTranscriptAsync = warmTranscriptAsync;
        _pausePollInterval = pausePollInterval ?? TimeSpan.FromMilliseconds(200);
    }

    public event EventHandler<LibraryIndexingSnapshot>? StatusChanged;

    public LibraryIndexingSnapshot Snapshot
    {
        get { lock (_gate) return _snapshot; }
    }

    /// <summary>
    /// Enqueues any visual (or transcript-warmable) assets in <paramref name="assets"/> for
    /// background indexing under <paramref name="cacheScope"/>. Safe to call repeatedly as media
    /// is imported; already-queued items are deduplicated.
    /// </summary>
    public void EnqueueProject(string cacheScope, IReadOnlyList<VisualSearchAsset> assets)
    {
        if (string.IsNullOrWhiteSpace(cacheScope) || assets is null || assets.Count == 0)
            return;

        lock (_gate)
        {
            if (_disposed)
                return;

            var added = 0;
            foreach (var asset in assets)
            {
                if (string.IsNullOrWhiteSpace(asset.SourcePath) || !File.Exists(asset.SourcePath))
                    continue;
                if (!asset.IsVisual && _warmTranscriptAsync is null)
                    continue;
                var key = cacheScope + "\u001f" + asset.MediaRef;
                if (!_queuedKeys.Add(key))
                    continue;
                _queue.Enqueue((cacheScope, asset));
                _batchTotal++;
                added++;
            }

            if (added > 0)
                EnsureWorkerLocked();
        }
    }

    /// <summary>Cancels any active background indexing pass and clears pending items.</summary>
    public async Task CancelAndResetAsync()
    {
        Task? running;
        CancellationTokenSource? cts;
        lock (_gate)
        {
            _generation++;
            cts = _cts;
            _cts = null;
            running = _workerTask;
            _workerTask = null;
            _queue.Clear();
            _queuedKeys.Clear();
            _batchTotal = 0;
            _batchCompleted = 0;
            _newlyIndexed = 0;
            UpdateSnapshotLocked(LibraryIndexingSnapshot.Idle);
        }

        if (cts is not null)
        {
            try { cts.Cancel(); } catch (ObjectDisposedException) { }
            cts.Dispose();
        }

        if (running is not null)
        {
            try { await running.ConfigureAwait(false); }
            catch (OperationCanceledException) { }
            catch (ObjectDisposedException) { }
        }
    }

    public void Dispose()
    {
        CancellationTokenSource? cts;
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            _generation++;
            cts = _cts;
            _cts = null;
            _queue.Clear();
            _queuedKeys.Clear();
            _snapshot = LibraryIndexingSnapshot.Idle;
        }

        if (cts is not null)
        {
            try { cts.Cancel(); } catch (ObjectDisposedException) { }
            cts.Dispose();
        }
    }

    private void EnsureWorkerLocked()
    {
        if (_workerTask is { IsCompleted: false })
            return;

        var gen = ++_generation;
        _cts?.Dispose();
        _cts = new CancellationTokenSource();
        var ct = _cts.Token;
        _workerTask = Task.Run(() => WorkerLoopAsync(gen, ct), ct);
    }

    private async Task WorkerLoopAsync(int generation, CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested)
            {
                (string Scope, VisualSearchAsset Asset) work;
                lock (_gate)
                {
                    if (_disposed || generation != _generation || _queue.Count == 0)
                    {
                        if (generation == _generation)
                        {
                            _batchTotal = 0;
                            _batchCompleted = 0;
                            _newlyIndexed = 0;
                            UpdateSnapshotLocked(LibraryIndexingSnapshot.Idle);
                        }
                        return;
                    }
                    work = _queue.Dequeue();
                }

                await WaitWhileBusyAsync(generation, work.Asset.Name, ct).ConfigureAwait(false);

                var service = _serviceFactory();
                if (service is null || !service.UsesSemanticModel)
                {
                    lock (_gate)
                    {
                        if (generation == _generation)
                        {
                            _queue.Clear();
                            _queuedKeys.Clear();
                            _batchTotal = 0;
                            _batchCompleted = 0;
                            _newlyIndexed = 0;
                            UpdateSnapshotLocked(LibraryIndexingSnapshot.Idle);
                        }
                    }
                    return;
                }

                lock (_gate)
                {
                    if (generation != _generation) return;
                    UpdateSnapshotLocked(new LibraryIndexingSnapshot(
                        LibraryIndexingState.Indexing,
                        _batchCompleted,
                        _batchTotal,
                        _newlyIndexed,
                        work.Asset.Name));
                }

                var indexed = false;
                if (work.Asset.IsVisual)
                {
                    indexed = await service.EnsureAssetIndexedAsync(
                        work.Scope,
                        work.Asset,
                        shouldPause: () => CheckBusyAndReportPaused(generation, work.Asset.Name),
                        pausePollInterval: _pausePollInterval,
                        cancellationToken: ct).ConfigureAwait(false);
                }

                if (_warmTranscriptAsync is not null && !ct.IsCancellationRequested)
                {
                    await WaitWhileBusyAsync(generation, work.Asset.Name, ct).ConfigureAwait(false);
                    try
                    {
                        await _warmTranscriptAsync(work.Asset, ct).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException)
                    {
                        throw;
                    }
                    catch
                    {
                        // Background transcript warming is strictly best-effort.
                    }
                }

                lock (_gate)
                {
                    if (generation != _generation) return;
                    _queuedKeys.Remove(work.Scope + "\u001f" + work.Asset.MediaRef);
                    _batchCompleted++;
                    if (indexed) _newlyIndexed++;
                    UpdateSnapshotLocked(new LibraryIndexingSnapshot(
                        _queue.Count > 0 ? LibraryIndexingState.Indexing : LibraryIndexingState.Idle,
                        _batchCompleted,
                        _batchTotal,
                        _newlyIndexed,
                        _queue.Count > 0 ? work.Asset.Name : null));
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Expected on project switch / clear / disable.
        }
        catch (ObjectDisposedException)
        {
            // Expected if the backing search service was swapped during reset.
        }
    }

    private bool CheckBusyAndReportPaused(int generation, string assetName)
    {
        var busy = _isBusy();
        lock (_gate)
        {
            if (generation != _generation)
                return false;
            var desiredState = busy ? LibraryIndexingState.Paused : LibraryIndexingState.Indexing;
            if (_snapshot.State != desiredState)
            {
                UpdateSnapshotLocked(new LibraryIndexingSnapshot(
                    desiredState,
                    _batchCompleted,
                    _batchTotal,
                    _newlyIndexed,
                    assetName));
            }
        }
        return busy;
    }

    private async Task WaitWhileBusyAsync(int generation, string assetName, CancellationToken ct)
    {
        var delay = _pausePollInterval < TimeSpan.FromMilliseconds(5)
            ? TimeSpan.FromMilliseconds(5)
            : _pausePollInterval;

        while (CheckBusyAndReportPaused(generation, assetName))
        {
            ct.ThrowIfCancellationRequested();
            await Task.Delay(delay, ct).ConfigureAwait(false);
        }
    }

    private void UpdateSnapshotLocked(LibraryIndexingSnapshot next)
    {
        if (next == _snapshot)
            return;
        _snapshot = next;
        var handler = StatusChanged;
        if (handler is not null)
            _ = Task.Run(() => handler(this, next));
    }
}
