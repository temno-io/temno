using System.Globalization;
using System.Runtime.InteropServices;
using System.Text.Json.Serialization;
using Temno.Core.Models;

namespace Temno.Media.Audio;

public sealed record AudioAnalysisSpan(
    [property: JsonPropertyName("startFrame")] int StartFrame,
    [property: JsonPropertyName("endFrame")] int EndFrame);

public sealed record AudioAnalysisResult(
    [property: JsonPropertyName("integratedLufs")] double? IntegratedLufs,
    [property: JsonPropertyName("shortTermMaxLufs")] double? ShortTermMaxLufs,
    [property: JsonPropertyName("momentaryMaxLufs")] double? MomentaryMaxLufs,
    [property: JsonPropertyName("loudnessRangeLu")] double? LoudnessRangeLu,
    [property: JsonPropertyName("rmsDbfs")] double? RmsDbfs,
    [property: JsonPropertyName("truePeakDbtp")] double? TruePeakDbtp,
    [property: JsonPropertyName("clippedSamples")] long ClippedSamples,
    [property: JsonPropertyName("clippingSpans")] IReadOnlyList<AudioAnalysisSpan> ClippingSpans,
    [property: JsonPropertyName("silenceSpans")] IReadOnlyList<AudioAnalysisSpan> SilenceSpans,
    [property: JsonPropertyName("dialogueToBedDb")] double? DialogueToBedDb,
    [property: JsonPropertyName("clippingSpansTruncated")] bool ClippingSpansTruncated,
    [property: JsonPropertyName("silenceSpansTruncated")] bool SilenceSpansTruncated);

public static class AudioAnalyzer
{
    private const int SampleRate = TimelineAudioDecoder.DefaultSampleRate;
    private const int Channels = TimelineAudioDecoder.DefaultChannelCount;
    private const int MaxSpans = 128;
    private const double SilenceMeanSquare = 1e-6; // −60 dBFS.
    private const double DialogueMeanSquare = 1e-5; // −50 dBFS.

    public static async Task<AudioAnalysisResult> AnalyzeSourceAsync(string path, MediaProbeResult info,
        FrameRate rate, int startFrame, int endFrame, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ArgumentOutOfRangeException.ThrowIfNegative(startFrame);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(endFrame, startFrame);
        if (!info.HasAudio) throw new InvalidOperationException("Source has no audio stream.");
        long first = rate.SampleOffset(startFrame, SampleRate);
        long count = rate.SampleOffset(endFrame, SampleRate) - first;
        var plan = FfmpegAudioSource.PlanRead(info.AudioStartSeconds, first / (double)SampleRate, count / (double)SampleRate, SampleRate);
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        using var decoder = plan.DecodeSeconds > 0
            ? FfmpegAudioSource.StartDecoder(path, SampleRate, Channels, plan.SeekSeconds, plan.DecodeSeconds) : null;
        using var kill = decoder == null ? default : ProcessCancellation.KillOnCancellation(decoder, lifetime.Token);
        var errors = decoder?.StandardError.ReadToEndAsync();
        long leading = Math.Min(count, plan.LeadFrames);

        float[] Read(int start, int frames)
        {
            int length = checked((int)(rate.SampleOffset(start + frames, SampleRate) - rate.SampleOffset(start, SampleRate)));
            int prefix = (int)Math.Min(length, leading);
            leading -= prefix;
            var block = new float[checked(length * Channels)];
            if (decoder != null && prefix < length)
            {
                var bytes = MemoryMarshal.AsBytes(block.AsSpan(prefix * Channels));
                int written = decoder.StandardOutput.BaseStream.ReadAtLeast(bytes, bytes.Length, throwOnEndOfStream: false);
                if (written % (Channels * sizeof(float)) != 0) throw new InvalidDataException("Incomplete audio sample frame.");
                // A shorter stream or the last fractional timeline frame ends with silence.
            }
            return block;
        }

        try
        {
            var analysis = await AnalyzeAsync(rate, startFrame, endFrame, Read, cancellationToken: cancellationToken)
                .ConfigureAwait(false);
            if (decoder != null)
            {
                await decoder.StandardOutput.BaseStream.CopyToAsync(Stream.Null, cancellationToken).ConfigureAwait(false);
                await decoder.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
                if (decoder.ExitCode != 0)
                {
                    var errorText = await errors!.ConfigureAwait(false);
                    throw new InvalidOperationException($"Audio decode failed ({decoder.ExitCode}): {errorText}");
                }
            }
            return analysis;
        }
        finally
        {
            lifetime.Cancel();
            if (decoder != null)
            {
                await decoder.WaitForExitAsync().ConfigureAwait(false);
                await errors!.ConfigureAwait(false);
            }
        }
    }

    /// <summary>Readers supply unclamped 48 kHz stereo PCM for (absolute start frame, frame count).
    /// Meter state spans all reads. Returned spans use the same absolute, half-open frame clock.</summary>
    public static async Task<AudioAnalysisResult> AnalyzeAsync(FrameRate rate, int startFrame, int endFrame,
        Func<int, int, float[]> readMix, Func<int, int, float[]>? readBed = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(readMix);
        ArgumentOutOfRangeException.ThrowIfNegative(startFrame);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(endFrame, startFrame);
        var firstSample = rate.SampleOffset(startFrame, SampleRate);
        var sampleCount = (rate.SampleOffset(endFrame, SampleRate) - firstSample) * Channels;
        var clipping = new SpanCollector();
        var silence = new SpanCollector();
        var comparison = readBed == null ? null : new DialogueComparison();
        long clippedSamples = 0;
        double sumSquares = 0;
        int? quietStart = null;
        double? maxMomentary = null, maxShort = null;
        var rangeWindows = new List<double>();
        int meterTicks = 0;

        void CloseSilence(int end)
        {
            if (quietStart is not int begin) return;
            if (rate.SampleOffset(end, SampleRate) - rate.SampleOffset(begin, SampleRate) >= SampleRate / 2)
                silence.Add(begin, end);
            quietStart = null;
        }

        async Task WritePcm(Stream stream, CancellationToken ct)
        {
            // Mix about a second at a time. Absolute sample boundaries keep fractional frame
            // rates aligned even when a frame block changes width within a chunk.
            for (int start = startFrame; start < endFrame;)
            {
                ct.ThrowIfCancellationRequested();
                int count = Math.Min(Math.Max(1, rate.Nominal), endFrame - start);
                var chunkSample = rate.SampleOffset(start, SampleRate);
                var length = checked((int)((rate.SampleOffset(start + count, SampleRate) - chunkSample) * Channels));
                var mix = readMix(start, count);
                var bed = readBed?.Invoke(start, count);
                if (mix.Length != length || (readBed != null && bed?.Length != length))
                    throw new InvalidDataException("Audio inspection requires aligned stereo PCM for the requested frame range.");
                int index = 0;
                for (int frame = start; frame < start + count; frame++)
                {
                    var next = checked((int)((rate.SampleOffset(frame + 1, SampleRate) - chunkSample) * Channels));
                    int frameSamples = next - index;
                    double energy = 0;
                    long clipsBefore = clippedSamples;
                    for (; index < next; index++)
                    {
                        double value = mix[index];
                        if (!double.IsFinite(value)) throw new InvalidDataException("Audio inspection received non-finite PCM.");
                        double square = value * value;
                        energy += square;
                        if (Math.Abs(value) >= 1) clippedSamples++;
                        if (bed != null) comparison!.Add(square, bed[index]);
                    }
                    sumSquares += energy;
                    if (clippedSamples != clipsBefore) clipping.Add(frame, frame + 1);
                    if (energy <= SilenceMeanSquare * frameSamples) quietStart ??= frame;
                    else CloseSilence(frame);
                }
                var bytes = new byte[checked(mix.Length * sizeof(float))];
                Buffer.BlockCopy(mix, 0, bytes, 0, bytes.Length);
                await stream.WriteAsync(bytes, ct).ConfigureAwait(false);
                start += count;
            }
            CloseSilence(endFrame);
        }

        bool ReadWindow(string line)
        {
            if (!line.StartsWith("[Parsed_ametadata_", StringComparison.Ordinal)) return false;
            // Metadata has 0.001 LU precision. Ignore FFmpeg's startup placeholders until
            // the whole 400 ms / 3 s window is present; each M/S pair is one 100 ms hop.
            const string prefix = "] lavfi.r128.";
            int key = line.IndexOf(prefix, StringComparison.Ordinal);
            if (key < 0) return true; // Frame timestamp.
            var field = line.AsSpan(key + prefix.Length);
            if (field.Length < 3 || !double.TryParse(field[2..], CultureInfo.InvariantCulture, out var value))
                return true;
            if (field[0] == 'M' && ++meterTicks >= 4)
                maxMomentary = Math.Max(maxMomentary ?? double.NegativeInfinity, value);
            if (field[0] == 'S' && meterTicks >= 30)
            {
                maxShort = Math.Max(maxShort ?? double.NegativeInfinity, value);
                if (value >= -70) rangeWindows.Add(value);
            }
            return true;
        }

        var log = await ExportAudioMaster.ScanAsync(FFmpegResolver.GetFFmpegPath(),
            new ExportAudioSettings { SampleRate = SampleRate, Channels = Channels }, null, WritePcm, cancellationToken, ReadWindow)
            .ConfigureAwait(false);
        var measured = ExportAudioMaster.ReadMeasurement(log);
        double? rms = sumSquares > 0 ? 10 * Math.Log10(sumSquares / sampleCount) : null;
        return new(measured.IntegratedLufs, rms.HasValue ? maxShort : null, rms.HasValue ? maxMomentary : null,
            LoudnessRange(rangeWindows), rms, measured.TruePeakDbtp, clippedSamples, clipping.Spans, silence.Spans, comparison?.Median(),
            clipping.Truncated, silence.Truncated);
    }

    // EBU Tech 3342, using only full 3-second windows. The FFmpeg summary can report
    // an artificial 20 LU spread for a constant tone with very few short-term windows.
    private static double? LoudnessRange(List<double> windows)
    {
        if (windows.Count == 0) return null;
        var gate = 10 * Math.Log10(windows.Average(db => Math.Pow(10, db / 10))) - 20;
        windows.RemoveAll(db => db < gate);
        windows.Sort();
        int Percentile(double fraction) => (int)Math.Round((windows.Count - 1) * fraction, MidpointRounding.AwayFromZero);
        return windows[Percentile(0.95)] - windows[Percentile(0.10)];
    }

    private sealed class SpanCollector
    {
        public List<AudioAnalysisSpan> Spans { get; } = [];
        public bool Truncated { get; private set; }

        public void Add(int start, int end)
        {
            if (Spans.Count > 0 && Spans[^1].EndFrame == start)
                Spans[^1] = Spans[^1] with { EndFrame = end };
            else if (Spans.Count < MaxSpans)
                Spans.Add(new(start, end));
            else
                Truncated = true;
        }
    }

    private sealed class DialogueComparison
    {
        private const int Window = SampleRate / 10 * Channels;
        private readonly List<double> _differences = [];
        private int _samples;
        private double _voiceEnergy;
        private double _bedEnergy;

        public void Add(double voiceSquare, double bed)
        {
            if (!double.IsFinite(bed)) throw new InvalidDataException("Comparison audio contains non-finite PCM.");
            _voiceEnergy += voiceSquare;
            _bedEnergy += bed * bed;
            if (++_samples != Window) return;
            if (_voiceEnergy > Window * DialogueMeanSquare && _bedEnergy > 0)
                _differences.Add(10 * Math.Log10(_voiceEnergy / _bedEnergy));
            _samples = 0;
            _voiceEnergy = _bedEnergy = 0;
        }

        public double? Median()
        {
            if (_differences.Count == 0) return null;
            _differences.Sort();
            int mid = _differences.Count / 2;
            return (_differences[mid] + _differences[(_differences.Count - 1) / 2]) / 2;
        }
    }
}
