using Temno.Core.Models;
using Temno.Media;
using Temno.Media.Audio;
using Xunit;

namespace Temno.Core.Tests;

public sealed class AudioAnalyzerTests
{
    private const int Hz = TimelineAudioDecoder.DefaultSampleRate;

    private static Func<int, int, float[]> Stereo(FrameRate rate, Func<long, double> value)
        => (frame, count) =>
        {
            long first = rate.SampleOffset(frame, Hz);
            int samples = (int)(rate.SampleOffset(frame + count, Hz) - first);
            var result = new float[samples * 2];
            for (int i = 0; i < samples; i++)
                result[i * 2] = result[i * 2 + 1] = (float)value(first + i);
            return result;
        };

    private static void Near(double expected, double? actual, double tolerance = 0.1)
    {
        Assert.NotNull(actual);
        Assert.InRange(Math.Abs(actual.Value - expected), 0, tolerance + 1e-8);
    }

    [Theory]
    [InlineData(3)]
    [InlineData(6)]
    public async Task StereoReferenceToneMeasuresAtMinus23Lufs(int seconds)
    {
        const int fps = 25;
        var read = Stereo(fps, i => Math.Pow(10, -23 / 20.0) * Math.Sin(2 * Math.PI * 1000 * i / Hz));
        var meter = await AudioAnalyzer.AnalyzeAsync(fps, 0, fps * seconds, read);
        Near(-23, meter.IntegratedLufs);
        Near(-23, meter.MomentaryMaxLufs);
        Near(-23, meter.ShortTermMaxLufs);
        Near(-23, meter.TruePeakDbtp);
        Near(-26.0103, meter.RmsDbfs, .0001);
        Near(0, meter.LoudnessRangeLu);
        Assert.Empty(meter.SilenceSpans);
        Assert.Empty(meter.ClippingSpans);
    }

    [Fact]
    public async Task GatedSpeechVectorMatchesBs1770AndSilenceBoundaries()
    {
        const int fps = 30;
        var read = Stereo(fps, i =>
        {
            double t = (double)i / Hz;
            if (t < 1 || t >= 5) return 0;
            double phase = 2 * Math.PI * 180 * t;
            var harmonics = Math.Sin(phase) + .5 * Math.Sin(2 * phase)
                + .3 * Math.Sin(4 * phase) + .2 * Math.Sin(8 * phase);
            return .10278955785568744 * (.6 + .4 * Math.Sin(2 * Math.PI * 4 * t)) * harmonics;
        });
        var meter = await AudioAnalyzer.AnalyzeAsync(fps, 0, 6 * fps, read);
        // Independent BS.1770-4 reference: filter both channels at 48 kHz, take
        // 400 ms blocks at a 100 ms hop, then apply the −70 LUFS and relative gates.
        Near(-23, meter.IntegratedLufs);
        Near(-22.0296, meter.MomentaryMaxLufs);
        Near(-22.7806, meter.ShortTermMaxLufs);
        Near(1.4, meter.LoudnessRangeLu);
        Assert.Equal([new(0, fps), new(5 * fps, 6 * fps)], meter.SilenceSpans);
    }

    [Fact]
    public async Task InterSamplePeakAtMinusOneDbtpIsHigherThanEveryPcmSample()
    {
        // The 12 kHz sine reaches its peak halfway between 48 kHz samples.
        // Taper both ends so the known analytical peak wins over a boundary transient.
        var read = Stereo(24, i =>
        {
            var ramp = Math.Min(1, Math.Min(i, 4 * Hz - 1 - i) / 480d);
            return ramp * Math.Pow(10, -1 / 20d) * Math.Sin(Math.PI / 2 * i + Math.PI / 4);
        });
        var meter = await AudioAnalyzer.AnalyzeAsync(24, 0, 96, read);
        Near(-1, meter.TruePeakDbtp);
        Near(-4.0103, 20 * Math.Log10(read(24, 1).Max()), .0001);
        Assert.Equal(0, meter.ClippedSamples);
    }

    [Fact]
    public async Task DiagnosticRangesKeepFractionalClockAndSpanAcrossReadBoundaries()
    {
        var rate = new FrameRate(30000, 1001);
        const int start = 72, end = 150;
        long clipStart = rate.SampleOffset(101, Hz), clipEnd = rate.SampleOffset(103, Hz);
        var read = Stereo(rate, i => i >= clipStart && i < clipEnd ? -1 : 0);
        var meter = await AudioAnalyzer.AnalyzeAsync(rate, start, end, read);
        Assert.Equal(2 * (clipEnd - clipStart), meter.ClippedSamples);
        Assert.Equal([new(101, 103)], meter.ClippingSpans);
        Assert.Equal([new(start, 101), new(103, end)], meter.SilenceSpans);
        Assert.Null(meter.ShortTermMaxLufs);
        Assert.Null(meter.LoudnessRangeLu);
        Assert.False(meter.ClippingSpansTruncated);
        Assert.False(meter.SilenceSpansTruncated);
    }

    [Fact]
    public async Task DialogueRatioUsesOnlyConcurrentActiveWindows()
    {
        var rate = new FrameRate(30);
        var voice = Stereo(rate, i => i < Hz ? 0 : .125);
        var bed = Stereo(rate, i => i < Hz ? 1 : i / (Hz / 10) % 5 == 0 ? .5 : .03125);
        var meter = await AudioAnalyzer.AnalyzeAsync(rate, 0, 90, voice, bed);
        Near(20 * Math.Log10(4), meter.DialogueToBedDb, 1e-10);
        var silent = await AudioAnalyzer.AnalyzeAsync(rate, 0, 6, Stereo(rate, _ => 0), bed);
        Assert.Null(silent.DialogueToBedDb);
        Assert.Null(silent.RmsDbfs);
        Assert.Null(silent.TruePeakDbtp);
        Assert.Null(silent.MomentaryMaxLufs);
        Assert.Null(silent.IntegratedLufs);
    }

    [Fact]
    public async Task ClippingSpanLimitPreservesExactChannelSampleCount()
    {
        const int fps = 60, frames = 300;
        var meter = await AudioAnalyzer.AnalyzeAsync(fps, 0, frames, (start, count) =>
        {
            var block = new float[count * Hz / fps * 2];
            for (int frame = start; frame < start + count; frame++)
                if (frame % 2 == 0) block[(frame - start) * (Hz / fps) * 2 + 1] = 1.2f;
            return block;
        });
        Assert.Equal(frames / 2, meter.ClippedSamples);
        Assert.Equal(128, meter.ClippingSpans.Count);
        Assert.Equal(new(254, 255), meter.ClippingSpans[^1]);
        Assert.True(meter.ClippingSpansTruncated);
    }

    [Fact]
    public async Task SequentialSourceAtFractionalRateMatchesOneContinuousDecodeWithLeadAndTailSilence()
    {
        var dir = FfmpegFixture.CreateTempDirectory();
        try
        {
            var path = Path.Combine(dir, "delayed.mkv");
            await FfmpegFixture.RunAsync("-hide_banner", "-loglevel", "error", "-f", "lavfi", "-i",
                "color=c=black:s=16x16:r=25:d=4", "-itsoffset", "0.651", "-f", "lavfi", "-i",
                "sine=frequency=997:sample_rate=44100:duration=2.751", "-c:v", "ffv1", "-c:a", "pcm_s16le", path);
            var rate = new FrameRate(30000, 1001);
            const int begin = 1, end = 120;
            long first = rate.SampleOffset(begin, Hz), length = rate.SampleOffset(end, Hz) - first;
            var info = await new FfmpegMediaProbe().ProbeAsync(path);
            var samples = (await new FfmpegAudioSource().ReadAudioAsync(path, Hz, 2,
                first / (double)Hz, length / (double)Hz)).Samples;
            Array.Resize(ref samples, checked((int)length * 2));
            var reference = await AudioAnalyzer.AnalyzeAsync(rate, begin, end, (start, count) =>
                samples[(int)((rate.SampleOffset(start, Hz) - first) * 2)..(int)((rate.SampleOffset(start + count, Hz) - first) * 2)]);
            var streamed = await AudioAnalyzer.AnalyzeSourceAsync(path, info, rate, begin, end);
            Assert.Equal(reference.IntegratedLufs, streamed.IntegratedLufs);
            Assert.Equal(reference.TruePeakDbtp, streamed.TruePeakDbtp);
            Assert.Equal(reference.RmsDbfs, streamed.RmsDbfs);
            Assert.Equal(reference.SilenceSpans, streamed.SilenceSpans);
            Assert.Equal(2, streamed.SilenceSpans.Count);
            Assert.Equal(begin, streamed.SilenceSpans[0].StartFrame);
            Assert.Equal(end, streamed.SilenceSpans[1].EndFrame);
        }
        finally { FfmpegFixture.DeleteTempDirectory(dir); }
    }
}
