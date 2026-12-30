namespace Temno.Media.Audio;

/// <summary>One probe for simultaneous waveform and preview reads of the same file version.</summary>
internal sealed class AudioProbeCache(IMediaProbe probe)
{
    private const int Capacity = 256;
    private readonly Dictionary<WaveformFileIdentity, Entry> _entries = [];

    private sealed class Entry
    {
        public readonly CancellationTokenSource Cancellation = new();
        public Lazy<Task<MediaProbeResult>> Work { get; }
        public int Waiters;

        public Entry(IMediaProbe probe, string path)
            => Work = new(() => probe.ProbeAsync(path, Cancellation.Token));
    }

    public async Task<MediaProbeResult> GetAsync(string path, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var key = WaveformFileIdentity.Capture(path);
        if (key == WaveformFileIdentity.Missing) throw new FileNotFoundException("Media file not found.", path);
        Entry entry;
        lock (_entries)
        {
            if (!_entries.TryGetValue(key, out entry!))
            {
                if (_entries.Count >= Capacity)
                {
                    var victim = _entries.FirstOrDefault(p => p.Value.Waiters == 0);
                    if (victim.Value is not null) _entries.Remove(victim.Key);
                }
                entry = new Entry(probe, path);
                _entries.Add(key, entry);
            }
            entry.Waiters++;
        }

        Task<MediaProbeResult>? work = null;
        try
        {
            work = entry.Work.Value;
            return await work.WaitAsync(token).ConfigureAwait(false);
        }
        finally
        {
            bool cancel;
            lock (_entries)
            {
                cancel = --entry.Waiters == 0 && work?.IsCompletedSuccessfully != true;
                if (cancel) _entries.Remove(key);
            }
            if (cancel) await entry.Cancellation.CancelAsync().ConfigureAwait(false);
        }
    }
}
