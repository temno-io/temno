namespace Temno.Media.Playback;

/// <summary>
/// One owner per decoded still or stopped seek. A hit lends a read-only handle. Eviction retires
/// the cache owner only after all waiting readers have taken their own leases.
/// </summary>
internal sealed class PreviewStillCache(
    long capacity, Func<string, int, double, CancellationToken, Task<VideoFrame>> decode) : IDisposable
{
    public PreviewStillCache(long capacity, Func<string, int, CancellationToken, Task<VideoFrame>> still)
        : this(capacity, (path, size, _, token) => still(path, size, token)) { }

    internal readonly record struct Version(long Length, long Modified, long Created)
    {
        public static Version Capture(FileInfo file) => file.Exists
            ? new(file.Length, file.LastWriteTimeUtc.Ticks, file.CreationTimeUtc.Ticks)
            : default;
    }

    private readonly record struct Key(string Path, Version Source, int MaxDimension, double Seconds)
    {
        private static StringComparer Paths => OperatingSystem.IsWindows()
            ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

        public bool Equals(Key other)
            => Paths.Equals(Path, other.Path) && Source == other.Source
               && MaxDimension == other.MaxDimension && Seconds.Equals(other.Seconds);

        public override int GetHashCode() => HashCode.Combine(Paths.GetHashCode(Path), Source, MaxDimension, Seconds);

        public static Key Capture(string path, int dimension, double seconds)
        {
            var file = new FileInfo(path);
            var version = Version.Capture(file);
            if (version == default) throw new FileNotFoundException("Media file not found.", path);
            return new(file.FullName, version, dimension, seconds);
        }
    }

    private sealed class Entry(Key key)
    {
        public readonly Key Identity = key;
        public readonly CancellationTokenSource Stop = new();
        public readonly TaskCompletionSource Ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public LinkedListNode<Entry>? Node;
        public VideoFrame? Frame;
        public int Readers;
        public Task? Cancelling;
        public bool Retired;
    }

    private readonly Dictionary<Key, Entry> _entries = [];
    private readonly LinkedList<Entry> _lru = [];
    private readonly SemaphoreSlim _workers = new(4);
    private bool _disposed;
    private int _generation;
    private long _bytes;
    public long Bytes { get { lock (_entries) return _bytes; } }
    public Action? Hit;
    public Action? Evicted;

    public async Task<VideoFrame> ReadAsync(string path, int dimension, CancellationToken token, double seconds = 0)
    {
        token.ThrowIfCancellationRequested();
        var generation = Volatile.Read(ref _generation);
        var key = Key.Capture(path, dimension, seconds);
        Entry entry;
        bool launch;
        lock (_entries)
        {
            if (_disposed || generation != _generation) throw new OperationCanceledException("Playback has ended.");
            launch = !_entries.TryGetValue(key, out entry!);
            if (launch)
            {
                entry = new Entry(key);
                _entries.Add(key, entry);
            }
            else if (entry.Node is not null)
            {
                _lru.Remove(entry.Node);
                _lru.AddFirst(entry.Node);
            }
            entry.Readers++;
        }

        try
        {
            if (launch)
                _ = LoadAsync(entry);
            else
                Hit?.Invoke();
            await entry.Ready.Task.WaitAsync(token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            lock (_entries)
            {
                if (entry.Frame is null || generation != _generation) throw new OperationCanceledException("Playback has ended.");
                return entry.Frame.Share();
            }
        }
        finally
        {
            lock (_entries)
            {
                if (--entry.Readers == 0)
                {
                    if (!entry.Retired && entry.Frame is null) Retire(entry);
                    if (entry.Retired) entry.Frame?.Dispose();
                }
            }
        }
    }

    private async Task LoadAsync(Entry entry)
    {
        var key = entry.Identity;
        var token = entry.Stop.Token;
        VideoFrame? decoded = null;
        try
        {
            await _workers.WaitAsync(token).ConfigureAwait(false);
            try
            {
                decoded = await decode(key.Path, key.MaxDimension, key.Seconds, token).ConfigureAwait(false);
            }
            finally { _workers.Release(); }
            token.ThrowIfCancellationRequested();
            if (Key.Capture(key.Path, key.MaxDimension, key.Seconds) != key)
                throw new IOException("Source file changed during decode.");

            lock (_entries)
            {
                if (entry.Retired) return;
                entry.Frame = decoded;
                decoded = null;
                entry.Node = _lru.AddFirst(entry);
                _bytes += entry.Frame.Data.LongLength;
                entry.Ready.TrySetResult();
                while (_bytes > capacity && _lru.Last is { } oldest)
                {
                    Retire(oldest.Value);
                    Evicted?.Invoke();
                }
            }
        }
        catch (Exception ex)
        {
            lock (_entries)
            {
                if (entry.Retired) return;
                if (ex is OperationCanceledException)
                    entry.Ready.TrySetCanceled();
                else
                {
                    entry.Ready.TrySetException(ex);
                    _ = entry.Ready.Task.Exception; // The last waiter may have left.
                }
                Retire(entry);
            }
        }
        finally
        {
            decoded?.Dispose();
            if (entry.Cancelling is { } stopping) await stopping.ConfigureAwait(false);
            entry.Stop.Dispose();
        }
    }

    // All table and lease transitions occur under the same short lock. Never run a decoder
    // cancellation callback on this thread: it may synchronously wait for a child process.
    private void Retire(Entry entry)
    {
        _entries.Remove(entry.Identity);
        entry.Retired = true;
        if (entry.Node is not null)
        {
            _lru.Remove(entry.Node);
            _bytes -= entry.Frame!.Data.LongLength;
            if (entry.Readers == 0) entry.Frame.Dispose();
        }
        else if (entry.Ready.TrySetCanceled())
        {
            entry.Cancelling = entry.Stop.CancelAsync();
        }
    }

    public void Clear()
    {
        lock (_entries)
        {
            _generation++;
            foreach (var entry in _entries.Values) Retire(entry);
        }
    }

    public void Dispose()
    {
        lock (_entries)
        {
            _disposed = true;
            Clear();
        }
    }
}
