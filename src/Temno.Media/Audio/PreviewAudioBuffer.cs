using Temno.Core.Models;

namespace Temno.Media.Audio;

/// <summary>One immutable edit revision. Windows are mixed on demand, never by the render callback.</summary>
public sealed class PreviewAudioBuffer
{
    public const int SampleRate = TimelineAudioDecoder.DefaultSampleRate;
    public const int Channels = TimelineAudioDecoder.DefaultChannelCount;
    private const int MaxCachedBytes = 64 * 1024 * 1024;
    private readonly Timeline _timeline;
    private readonly Func<string, string?> _path;
    private readonly Func<string, Timeline?>? _lookup;
    private readonly TimelineAudioDecoder _decoder;
    private readonly LinkedList<Block> _cached = [];
    private readonly SemaphoreSlim _decode = new(1);
    private int _bytes;

    public PreviewAudioBuffer(Timeline timeline, Func<string, string?> resolvePath,
        Func<string, Timeline?>? lookup = null, IAudioSource? source = null)
    {
        _timeline = timeline;
        _path = resolvePath;
        _lookup = lookup;
        _decoder = new TimelineAudioDecoder(new PreviewAudioSource(source ?? new FfmpegAudioSource()));
        End = Math.Max(timeline.Fps, timeline.TotalFrames);
    }

    internal int End { get; }
    internal long Offset(int frame) => _timeline.Rate.SampleOffset(frame, SampleRate);

    public async Task<PreviewAudioStream> OpenAsync(int frame, bool scrub, CancellationToken token)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(frame);
        var first = Math.Min(frame, End - 1);
        var block = await GetAsync(first, scrub ? 1 : 3, token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        var stream = new PreviewAudioStream(this, first, block, scrub);
        // A buffered seek can land a single sample before a cache boundary.
        if (!scrub && block.End < End && block.End - first < _timeline.Fps)
            await stream.PrimeAsync(token).ConfigureAwait(false);
        return stream;
    }

    internal sealed record Block(int Start, int End, long Origin, float[] Pcm,
        Dictionary<string, WaveformFileIdentity> Inputs,
        IReadOnlyList<TimelineAudioDiagnostic> Diagnostics, IReadOnlyList<TimelineAudioEffectStatus> Effects);

    private bool Current(Dictionary<string, WaveformFileIdentity> inputs)
    {
        foreach (var (id, file) in inputs)
            if (_path(id) is not { } path || !file.Matches(path)) return false;
        return true;
    }

    internal async Task<Block> GetAsync(int frame, int seconds, CancellationToken token)
    {
        await _decode.WaitAsync(token).ConfigureAwait(false);
        try { return await GetCoreAsync(frame, seconds, token).ConfigureAwait(false); }
        finally { _decode.Release(); }
    }

    private async Task<Block> GetCoreAsync(int frame, int seconds, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        Block? cached;
        lock (_cached)
        {
            cached = _cached.FirstOrDefault(b => b.Start <= frame && frame < b.End);
        }
        if (cached is not null && Current(cached.Inputs)) return cached;

        var end = (int)Math.Min(End, (long)frame + seconds * _timeline.Fps);
        if (seconds > 3)
        {
            // Each jump in the recording can start another decoder. Publish a shorter block
            // before those seeks consume the whole lead, especially in a montage of short cuts.
            var cuts = _timeline.Tracks.Where(t => !t.Muted && !t.Hidden)
                .SelectMany(t => t.Clips.Where(c => c.Enabled && c.StartFrame > frame && c.StartFrame < end &&
                    (t.Type == ClipType.audio || c.MediaType == ClipType.sequence || c.SourceClipType == ClipType.sequence)))
                .Select(c => c.StartFrame).Distinct().Order().Take(3).ToArray();
            if (cuts.Length == 3)
                end = (int)Math.Min(end, Math.Max((long)frame + _timeline.Fps, cuts[2]));
        }
        var inputs = new Dictionary<string, WaveformFileIdentity>(StringComparer.Ordinal);
        string? Resolve(string id)
        {
            var path = _path(id);
            if (path is not null) inputs.TryAdd(id, WaveformFileIdentity.Capture(path));
            return path;
        }
        var decoded = await _decoder.DecodePreviewAsync(_timeline, Resolve, frame, end, token, _lookup)
            .ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        if (decoded.Diagnostics.Count == 0 && !Current(inputs))
            throw new IOException("Audio source changed during playback.");
        var pcm = AudioMixer.Mix(decoded.Segments, frame, end - frame, _timeline.Rate, SampleRate, Channels);
        var block = new Block(frame, end, Offset(frame), pcm, inputs, decoded.Diagnostics, decoded.Effects);
        token.ThrowIfCancellationRequested();
        if (decoded.Diagnostics.Count == 0)
        {
            lock (_cached)
            {
                _cached.AddFirst(block);
                _bytes += pcm.Length * sizeof(float);
                while (_bytes > MaxCachedBytes || _cached.Count > 96)
                {
                    _bytes -= _cached.Last!.Value.Pcm.Length * sizeof(float);
                    _cached.RemoveLast();
                }
            }
        }
        return block;
    }

    public (float Left, float Right) PeakAtFrame(int frame)
    {
        if (frame < 0 || frame >= End) return default;
        Block? found;
        lock (_cached) found = _cached.FirstOrDefault(b => b.Start <= frame && frame < b.End);
        if (found is null) return default;
        var first = checked((int)(Offset(frame) - found.Origin) * Channels);
        var end = checked((int)(Offset(frame + 1) - found.Origin) * Channels);
        float l = 0, r = 0;
        for (var i = first; i < end; i += Channels)
        {
            l = Math.Max(l, Math.Abs(found.Pcm[i]));
            r = Math.Max(r, Math.Abs(found.Pcm[i + 1]));
        }
        return (l, r);
    }
}

/// <summary>Single producer, single consumer. A render read only copies published PCM or emits silence.</summary>
public sealed class PreviewAudioStream
{
    private const int Channels = PreviewAudioBuffer.Channels;
    private readonly PreviewAudioBuffer _owner;
    private readonly PreviewAudioBuffer.Block?[] _queue = new PreviewAudioBuffer.Block?[4];
    private readonly long _start, _end;
    private long _position;
    private int _read, _write, _next;
    private long _missing;
    private readonly bool _scrub;

    internal PreviewAudioStream(PreviewAudioBuffer owner, int frame, PreviewAudioBuffer.Block first, bool scrub)
    {
        _owner = owner;
        _start = _position = owner.Offset(frame);
        _end = scrub ? Math.Min(owner.Offset(owner.End), _start + PreviewAudioBuffer.SampleRate * 80 / 1000)
                     : owner.Offset(owner.End);
        _scrub = scrub;
        Diagnostics = first.Diagnostics;
        Effects = first.Effects;
        _queue[0] = first;
        _write = 1;
        _next = first.End;
    }

    public IReadOnlyList<TimelineAudioDiagnostic> Diagnostics { get; private set; }
    public IReadOnlyList<TimelineAudioEffectStatus> Effects { get; }
    public long MissingFrames => Interlocked.Read(ref _missing);
    public long Length => _end - _start;

    public async Task FillAsync(Action<TimelineAudioDiagnostic> report, CancellationToken token)
    {
        if (_scrub) return;
        while (_next < _owner.End)
        {
            token.ThrowIfCancellationRequested();
            if (_write - Volatile.Read(ref _read) >= _queue.Length)
            {
                await Task.Delay(40, token).ConfigureAwait(false);
                continue;
            }
            if (await AppendAsync(token).ConfigureAwait(false) is { } issue) report(issue);
        }
    }

    internal async Task PrimeAsync(CancellationToken token)
    {
        if (await AppendAsync(token).ConfigureAwait(false) is { } issue)
            Diagnostics = [.. Diagnostics, issue];
    }

    private async Task<TimelineAudioDiagnostic?> AppendAsync(CancellationToken token)
    {
        var block = await _owner.GetAsync(_next, 6, token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        _next = block.End;
        _queue[_write % _queue.Length] = block;
        Volatile.Write(ref _write, _write + 1);
        return block.Diagnostics.FirstOrDefault();
    }

    public int Read(Span<float> output)
    {
        var wanted = (int)Math.Min(_end - _position, output.Length / Channels);
        var written = 0;
        while (written < wanted)
        {
            if (_read == Volatile.Read(ref _write))
            {
                // Keep the absolute clock fixed through starvation. Never replay late speech.
                output.Slice(written * Channels, (wanted - written) * Channels).Clear();
                Interlocked.Add(ref _missing, wanted - written);
                _position += wanted - written;
                break;
            }
            var index = _read % _queue.Length;
            var block = _queue[index]!;
            var available = block.Pcm.Length / Channels - (_position - block.Origin);
            if (available > 0)
            {
                var count = (int)Math.Min(available, wanted - written);
                block.Pcm.AsSpan(checked((int)(_position - block.Origin) * Channels), count * Channels)
                    .CopyTo(output[(written * Channels)..]);
                written += count;
                _position += count;
                available -= count;
            }
            if (available <= 0)
            {
                _queue[index] = null;
                Volatile.Write(ref _read, _read + 1);
            }
        }
        return wanted * Channels;
    }
}
