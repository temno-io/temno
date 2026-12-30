using Temno.Core.Models;

namespace Temno.Media.Audio;

public sealed partial class TimelineAudioDecoder
{
    /// <summary>
    /// Decodes segments intersecting [startFrame, endFrame) for AudioMixer.Mix over the same
    /// range. Segment bounds are clipped, but the clip, its envelope and source phase stay on
    /// their original clocks. DecodeAsync retains whole segments for export and analysis.
    /// </summary>
    public Task<TimelineAudioDecodeResult> DecodePreviewAsync(
        Timeline timeline,
        Func<string, string?> resolvePath,
        int startFrame,
        int endFrame,
        CancellationToken cancellationToken = default,
        Func<string, Timeline?>? timelineLookup = null,
        int sampleRate = DefaultSampleRate,
        int channelCount = DefaultChannelCount)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(startFrame);
        ArgumentOutOfRangeException.ThrowIfLessThan(endFrame, startFrame);
        return DecodeCoreAsync(timeline, resolvePath, sampleRate, channelCount, cancellationToken,
            timelineLookup, 0, null, null, null, new FrameWindow(startFrame, endFrame));
    }

    private async Task<float[]> ReadSamplesAsync(string path, SampleLayout layout, SampleRange? window,
        int sampleRate, int channels, CancellationToken cancellationToken)
    {
        var input = window is { } slice ? layout.SourceFor(slice) : new SampleRange(0, checked((int)layout.SourceCount));
        // Uneven packet timestamps can move an independent seek relative to continuous PCM.
        // Keep the original trim anchor up to 15 s of source. Longer clips bound history
        // to one or two seconds on the trim's phase and can still reflect timestamp jitter.
        var skipSeconds = layout.SourceCount <= 15L * sampleRate ? 0 : Math.Max(0, input.Start / sampleRate - 1);
        // A timestamp-limited decode can end a packet early. Read 50 ms past interior
        // boundaries, never past the full decode's endpoint, and mix only the requested span.
        var end = Math.Min(layout.SourceCount, input.End + sampleRate / 20);
        var skipped = skipSeconds * sampleRate;
        var start = layout.SourceStartSeconds + skipSeconds;
        // Adding an integral second to a half-sample trim can round it to the other side
        // of the tie (e.g. 29 frames at 24 fps and 44.1 kHz). Preserve the trim's rounding.
        var expected = Math.Round(layout.SourceStartSeconds * sampleRate, MidpointRounding.AwayFromZero) + skipped;
        var actual = Math.Round(start * sampleRate, MidpointRounding.AwayFromZero);
        if (actual < expected) start = Math.BitIncrement(start);
        if (actual > expected) start = Math.BitDecrement(start);
        var decoded = await _source.ReadAudioAsync(path, sampleRate, channels, start,
            (end - skipped) / (double)sampleRate, cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        return layout.FitAndResample(decoded, channels, window, skipped);
    }

    private readonly record struct ProfileKey(WaveformFileIdentity File, SampleLayout Layout, int Rate, int Channels);
    private readonly Dictionary<ProfileKey, float> _profiles = [];

    // The noise floor depends on the whole dry clip. Scan it once in bounded, block-aligned
    // pieces, retaining one RMS per 10 ms only during analysis. Strength affects the gain,
    // not this profile. Reuse the scalar for the next windows and after a strength change.
    private async Task<(float[] Dry, float Floor)> ReadProfiledAsync(string path, SampleLayout layout,
        SampleRange window, int sampleRate, int channels, double speed, CancellationToken cancellationToken)
    {
        var key = new ProfileKey(WaveformFileIdentity.Capture(path), layout, sampleRate, channels);
        float floor;
        bool cached;
        lock (_profiles) cached = _profiles.TryGetValue(key, out floor);
        if (cached)
            return (await ReadSamplesAsync(path, layout, window, sampleRate, channels,
                cancellationToken).ConfigureAwait(false), floor);

        var block = DenoiseProcessor.BlockFrames(sampleRate);
        var stride = (long)block * Math.Max(1, (int)(3000 / Math.Max(1, speed)));
        var requested = new float[checked(window.Count * channels)];
        var rms = new List<float>();
        for (long start = 0; start < layout.OutputCount; start += stride)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var part = new SampleRange(start, Math.Min(start + stride, layout.OutputCount));
            var samples = await ReadSamplesAsync(path, layout, part, sampleRate, channels, cancellationToken)
                .ConfigureAwait(false);
            rms.AddRange(DenoiseProcessor.MeasureBlocks(samples, block, channels));
            var first = Math.Max(start, window.Start);
            var end = Math.Min(part.End, window.End);
            if (first < end)
                Array.Copy(samples, (first - start) * channels, requested, (first - window.Start) * channels,
                    (end - first) * channels);
        }
        cancellationToken.ThrowIfCancellationRequested();
        floor = DenoiseProcessor.EstimateFloor(rms);
        if (!key.File.Matches(path))
            throw new IOException("Audio source changed while measuring noise.");
        lock (_profiles)
        {
            if (_profiles.Count >= 128) _profiles.Remove(_profiles.Keys.First());
            _profiles[key] = floor;
        }
        return (requested, floor);
    }

    private readonly record struct FrameWindow(int Start, int End)
    {
        public bool IsEmpty => End <= Start;

        public FrameWindow Intersect(DecodeWindow placement)
            => new(Math.Max(Start, placement.StartFrame), Math.Min(End, placement.EndFrame));

        public SampleRange RelativeTo(DecodeWindow placement, FrameRate rate, int sampleRate)
        {
            var origin = rate.SampleOffset(placement.StartFrame, sampleRate);
            return new(rate.SampleOffset(Start, sampleRate) - origin, rate.SampleOffset(End, sampleRate) - origin);
        }

        public static FrameWindow Enclose(SampleRange input, long trim, Timeline child, int sampleRate)
        {
            var rate = child.Rate;
            var end = child.TotalFrames;
            double FrameAt(long sample) => Math.Min(end, rate.FramesForSeconds((trim + sample) / (double)sampleRate));
            return new((int)Math.Floor(FrameAt(input.Start)), (int)Math.Ceiling(FrameAt(input.End)));
        }
    }

    private readonly record struct SampleRange(long Start, long End)
    {
        public int Count => checked((int)(End - Start));

        public SampleRange Align(int block, long limit)
            => new(Start / block * block, Math.Min(limit, (End + block - 1) / block * block));
    }

    // Counts for a whole recording can exceed Int32. Only the arrays for actual reads and
    // the requested output have to fit in memory. Handles and body have independent phase.
    private readonly record struct SampleLayout(
        double SourceStartSeconds, long SourceLead, long SourceBody, long SourceTail,
        long Lead, long Body, long Tail)
    {
        public long SourceCount => checked(SourceLead + SourceBody + SourceTail);
        public long OutputCount => checked(Lead + Body + Tail);

        public SampleRange SourceFor(SampleRange output) => output.End <= output.Start
            ? default
            : new(SourceBound(output.Start, false), SourceBound(output.End - 1, true));

        private long SourceBound(long sample, bool exclusiveEnd)
        {
            if (sample < Lead) return Bound(sample, SourceLead, Lead);
            if (sample < Lead + Body) return SourceLead + Bound(sample - Lead, SourceBody, Body);
            return SourceLead + SourceBody + Bound(sample - Lead - Body, SourceTail, Tail);

            long Bound(long index, long length, long count)
            {
                if (length == count) return exclusiveEnd ? index + 1 : index;
                if (length == 0) return 0;
                var lower = (long)Math.Floor(Position(index, length, count));
                // Linear interpolation can read the following sample across a buffer edge.
                return exclusiveEnd ? Math.Min(length, lower + 2) : lower;
            }
        }

        private static double Position(long index, long length, long count)
            => count == 1 ? 0 : index * (length - 1.0) / (count - 1.0);

        public float[] FitAndResample(AudioBuffer decoded, int channels, SampleRange? window, long decodedOrigin)
        {
            if (decoded.ChannelCount != channels)
                throw new InvalidOperationException("Decoded audio channel count does not match the requested mix format.");
            if (window is null && decodedOrigin == 0)
                decoded = FitToSampleFrames(decoded, checked((int)SourceCount));
            var range = window ?? new SampleRange(0, OutputCount);
            var output = new float[checked(range.Count * channels)];
            var available = decoded.SampleFrameCount;
            Resample(0, SourceLead, 0, Lead);
            Resample(SourceLead, SourceBody, Lead, Body);
            Resample(SourceLead + SourceBody, SourceTail, Lead + Body, Tail);
            return output;

            void Resample(long source, long length, long target, long count)
            {
                var start = Math.Max(range.Start, target);
                var end = Math.Min(range.End, target + count);
                if (end <= start || length == 0) return;
                var origin = source - decodedOrigin;
                var destination = checked((int)(start - range.Start) * channels);
                if (length == count)
                {
                    var first = origin + (start - target);
                    var copy = Math.Min(end - start, available - first);
                    if (copy > 0)
                        Array.Copy(decoded.Samples, first * channels, output, destination, copy * channels);
                    return;
                }

                for (var i = start; i < end; i++)
                {
                    var position = Position(i - target, length, count);
                    var lower = (long)Math.Floor(position);
                    var upper = Math.Min(lower + 1, length - 1);
                    var fraction = position - lower;
                    // Preserve the ideal sample positions past EOF. Only the missing values are zero.
                    if (origin + lower >= available) break;
                    for (var ch = 0; ch < channels; ch++)
                    {
                        var a = decoded.Samples[(origin + lower) * channels + ch];
                        var b = origin + upper >= available ? 0f : decoded.Samples[(origin + upper) * channels + ch];
                        output[destination++] = (float)(a + (b - a) * fraction);
                    }
                }
            }
        }
    }
}
