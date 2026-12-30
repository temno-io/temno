namespace Temno.Media.Audio;

/// <summary>Short lived, per-edit cache. Never hands a mutable cached array to a DSP stage.</summary>
internal sealed class PreviewAudioSource(IAudioSource inner, int budget = 32 * 1024 * 1024) : IAudioSource
{
    private sealed record Range(WaveformFileIdentity File, double Start, AudioBuffer Buffer);
    private readonly LinkedList<Range> _ranges = [];
    private int _bytes;

    public async Task<AudioBuffer> ReadAudioAsync(string path, int sampleRate, int channelCount,
        double startSeconds = 0, double? durationSeconds = null, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var file = WaveformFileIdentity.Capture(path);
        if (file == WaveformFileIdentity.Missing) throw new FileNotFoundException("Media file not found.", path);
        var frames = durationSeconds is { } duration
            ? (long)Math.Round(duration * sampleRate, MidpointRounding.AwayFromZero)
            : long.MaxValue;
        if (frames <= budget / sizeof(float) / channelCount)
        {
            lock (_ranges)
            {
                for (var node = _ranges.First; node is not null; node = node.Next)
                {
                    var range = node.Value;
                    var b = range.Buffer;
                    if (file != range.File || sampleRate != b.SampleRate || channelCount != b.ChannelCount) continue;
                    var position = (startSeconds - range.Start) * sampleRate;
                    var offset = Math.Round(position);
                    if (offset < 0 || offset + frames > b.SampleFrameCount || Math.Abs(offset - position) > 1e-5) continue;
                    _ranges.Remove(node);
                    _ranges.AddFirst(node);
                    return new AudioBuffer(b.Samples.AsSpan((int)offset * channelCount, (int)frames * channelCount).ToArray(),
                        sampleRate, channelCount);
                }
            }
        }
        var decoded = await inner.ReadAudioAsync(path, sampleRate, channelCount, startSeconds, durationSeconds,
            cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        if (!file.Matches(path)) throw new IOException("Audio source changed during decode.");
        var size = decoded.Samples.LongLength * sizeof(float);
        if (size > 0 && size <= budget)
        {
            var item = new Range(file, startSeconds,
                new AudioBuffer((float[])decoded.Samples.Clone(), decoded.SampleRate, decoded.ChannelCount));
            lock (_ranges)
            {
                _ranges.AddFirst(item);
                _bytes += (int)size;
                while (_bytes > budget || _ranges.Count > 96)
                {
                    _bytes -= _ranges.Last!.Value.Buffer.Samples.Length * sizeof(float);
                    _ranges.RemoveLast();
                }
            }
        }
        return decoded;
    }
}
