using Temno.Core.Models;
using Temno.Media.Audio;
using Xunit;

namespace Temno.Core.Tests;

public sealed class TimelineAudioPreviewTests : IDisposable
{
    private readonly string _path = Path.GetTempFileName();
    public void Dispose() => File.Delete(_path);

    [Theory]
    [InlineData(60, 1, 8000, TransitionType.ConstantPower)]
    [InlineData(60000, 1001, 44100, TransitionType.EqualGain)]
    [InlineData(30000, 1001, 48000, TransitionType.ConstantPower)]
    public async Task AdjacentWindowsPreserveImpulsesRetimingAndBothSidesOfCrossfades(
        int numerator, int denominator, int hz, TransitionType curve)
    {
        var rate = new FrameRate(numerator, denominator);
        var cut = denominator == 1 ? 1920 : 203;
        var a = Audio(7, cut - 7, 29, 1.25);
        var b = Audio(cut, cut - 11, 63, 0.75);
        var music = Audio(0, cut * 2, 15);
        a.TrimEndFrame = 50;
        a.FadeInFrames = 29;
        b.FadeOutFrames = 33;
        b.FadeOutInterpolation = Interpolation.smooth;
        music.Volume = 0.25;
        music.VolumeTrack = new();
        music.VolumeTrack.Upsert(new() { Frame = 15, Value = -3 });
        music.VolumeTrack.Upsert(new() { Frame = cut + 51, Value = -13 });
        var timeline = new Timeline
        {
            Rate = rate, Tracks = [Lane(a, b), Lane(music)],
            Transitions = [new() { ClipIdA = a.Id, ClipIdB = b.Id, Type = curve, DurationFrames = 21 }]
        };
        var transition = Assert.Single(timeline.ResolvedTransitions);
        var boundaries = new[] { 0, 2, 7, 9, 80, transition.StartFrame, cut - 3, cut, cut + 4,
            transition.EndFrame, b.EndFrame - 5, b.EndFrame, timeline.TotalFrames }
            .Concat(Enumerable.Range(1, timeline.TotalFrames / 83).Select(i => i * 83));
        await CompareWindows(timeline, new Signal(), hz, boundaries);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(1.5)]
    [InlineData(0.5)]
    public async Task NestedSubmixKeepsItsOwnClockHeadroomAndSilencePastTheEnd(double speed)
    {
        var child = new Timeline
        {
            Rate = new FrameRate(24000, 1001),
            Tracks = [Lane(Audio(3, 228, 27)), Lane(Audio(3, 228, 27))]
        };
        var item = Carrier(child, 5, 387, 14, speed);
        item.Volume = 0.35;
        item.FadeInFrames = 31;
        var parent = new Timeline { Rate = new FrameRate(30000, 1001), Tracks = [Video(item)] };
        await CompareWindows(parent, new Signal(), 44100,
            [0, 4, 6, 17, 69, 122, 163, 204, 271, 313, 387, 392], _ => child);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(0.75)]
    public async Task ShortStreamHasSilenceAtTheSameSamplesEvenInsideRetimedWindows(double speed)
    {
        var timeline = new Timeline { Fps = 24, Tracks = [Lane(Audio(0, 264, 1, speed))] };
        await CompareWindows(timeline, new Signal { EndSample = 190_007 }, 44100,
            [0, 31, 67, 99, 105, 142, 176, 235, 264]);
    }

    [Fact]
    public async Task HalfSampleTrimDoesNotChangeRoundingWhenSeekingByWholeSeconds()
    {
        var timeline = new Timeline { Fps = 24, Tracks = [Lane(Audio(0, 400, 29))] };
        await CompareWindows(timeline, new Signal(), 44100, [0, 48, 49, 71, 100, 400]);
    }

    [Fact]
    public async Task EarlyPacketEndsAndJitterySeeksDoNotBreakShortClipContinuity()
    {
        var source = new Signal { PacketJitter = true };
        var timeline = new Timeline { Fps = 60, Tracks = [Lane(Audio(0, 900))] };
        await CompareWindows(timeline, source, 48000, [0, 180, 360, 540, 720, 900]);
        Assert.All(source.Reads, read => Assert.Equal(0, read.First));
        Assert.Equal(720000, source.Reads[^1].Count);

        source.Reads.Clear();
        timeline.Tracks[0].Clips[0].DurationFrames++;
        await new TimelineAudioDecoder(source).DecodePreviewAsync(timeline, _ => _path, 540, 720);
        var read = Assert.Single(source.Reads);
        Assert.Equal(8 * 48000, read.First);
        Assert.Equal(4 * 48000 + 2400, read.Count);
    }

    [Fact]
    public async Task DenoiseUsesTheWholeProfileOnceWithBoundedReadsAndExactBlockPhase()
    {
        const int hz = 8000;
        var clip = Audio(0, 1883, 17, 1.25);
        var amount = new EffectParam { Value = 0.75 };
        var effect = new Effect { Type = Clip.DenoiseEffectType, Enabled = true, Params = new() { ["amount"] = amount } };
        clip.Effects = [effect];
        var timeline = new Timeline { Rate = new FrameRate(30000, 1001), Tracks = [Lane(clip)] };
        var source = new Signal { Noise = true };
        var decoder = new TimelineAudioDecoder(source);
        var full = (await decoder.DecodeAsync(timeline, _ => _path, hz)).Mix(timeline);
        source.Reads.Clear();
        async Task Check(int start)
        {
            var result = await decoder.DecodePreviewAsync(timeline, _ => _path, start, start + 43, sampleRate: hz);
            Assert.Empty(result.Diagnostics);
            Assert.Equal(TimelineAudioEffectState.Applied, Assert.Single(result.Effects).State);
            var actual = AudioMixer.Mix(result.Segments, start, 43, timeline.Rate, hz, 2);
            Assert.True(full.Samples.AsSpan(full.InterleavedSampleOffsetForFrame(start), actual.Length).SequenceEqual(actual));
        }
        await Check(707); // straddles a profile read boundary
        Assert.Equal(3, source.Reads.Count);
        Assert.All(source.Reads, read => Assert.InRange(read.Count, 1, hz * 33));
        source.Reads.Clear();
        await Check(1101);
        Assert.InRange(Assert.Single(source.Reads).Count, 1, hz * 4);
        source.Reads.Clear();
        File.AppendAllText(_path, "replacement");
        await Check(1201);
        Assert.Equal(3, source.Reads.Count);
        source.Reads.Clear();
        amount.Value = 0;
        var bypassed = await decoder.DecodePreviewAsync(timeline, _ => _path, 1411, 1454, sampleRate: hz);
        Assert.Equal(TimelineAudioEffectState.Bypassed, Assert.Single(bypassed.Effects).State);
        Assert.InRange(Assert.Single(source.Reads).Count, 1, hz * 4);
    }

    [Theory]
    [InlineData(60, 1)]
    [InlineData(28800, 1)]
    [InlineData(86400, 1)]
    [InlineData(28800, 2)]
    public async Task ReadAndAllocationDependOnWindowEvenBeyondInt32Samples(int seconds, int speed)
    {
        var source = new Signal();
        var clip = Audio(0, 60 * seconds, 13, speed);
        var timeline = new Timeline { Fps = 60, Tracks = [Lane(clip)] };
        var start = clip.EndFrame - 300;
        // The synthetic reader completes synchronously, so the counter covers decode and fitting.
        var before = GC.GetAllocatedBytesForCurrentThread();
        var result = await new TimelineAudioDecoder(source).DecodePreviewAsync(timeline, _ => _path, start, start + 180);
        Assert.InRange(GC.GetAllocatedBytesForCurrentThread() - before, 1, 8 * 1024 * 1024);
        Assert.Empty(result.Diagnostics);
        var segment = Assert.Single(result.Segments);
        Assert.Equal(288000, segment.Samples.Length);
        Assert.Equal(start, segment.StartFrame);
        Assert.Equal(start + 180, segment.EndFrame);
        var read = Assert.Single(source.Reads);
        Assert.InRange(read.Count, speed * 3 * 48000, (speed * 3 + 2) * 48000 + 2);
        Assert.True(read.First > (long)(seconds - 8) * speed * 48000);
        if (speed == 1)
        {
            var first = timeline.Rate.SampleOffset(start + 13, 48000);
            Assert.Equal(Signal.Value(first, 0, 48000), segment.Samples[0]);
            Assert.Equal(Signal.Value(first + 143999, 1, 48000), segment.Samples[^1]);
        }
    }

    [Fact]
    public async Task StackedEightHourCarriersReadOnlyOneChildWindow()
    {
        const int hours = 8;
        var source = new Signal();
        var child = new Timeline { Fps = 24, Tracks = [Lane(Audio(0, 24 * hours * 3600))] };
        var carrier = Carrier(child, 0, 60 * hours * 3600, 0, 1);
        var parent = new Timeline { Fps = 60, Tracks = [Video(carrier), Video(Carrier(child, 0, carrier.EndFrame, 0, 1))] };
        var result = await new TimelineAudioDecoder(source).DecodePreviewAsync(parent, _ => _path,
            carrier.EndFrame - 400, carrier.EndFrame - 220, timelineLookup: _ => child);
        Assert.Empty(result.Diagnostics);
        Assert.Equal(2, result.Segments.Count);
        Assert.InRange(Assert.Single(source.Reads).Count, 144000, 246000);
        Assert.Equal(288000, result.Segments[0].Samples.Length);
        Assert.True(result.Segments[0].Samples.AsSpan().SequenceEqual(result.Segments[1].Samples));
    }

    [Fact]
    public async Task SkipsUnrelatedMediaAndStopsOnCancellation()
    {
        var source = new Signal();
        var decoder = new TimelineAudioDecoder(source);
        var timeline = new Timeline { Fps = 30, Tracks = [Lane(Audio(0, 30), Audio(8, 7), Audio(51, 0), Audio(90, 30))] };
        var empty = await decoder.DecodePreviewAsync(timeline, _ => throw new InvalidOperationException(), 30, 90);
        Assert.Empty(empty.Segments);
        Assert.Empty(empty.Diagnostics);
        var offline = await decoder.DecodePreviewAsync(timeline, _ => null, 90, 120);
        Assert.Contains("offline", Assert.Single(offline.Diagnostics).Reason);
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            decoder.DecodePreviewAsync(timeline, _ => _path, 1, 15, cts.Token));
        Assert.Empty(source.Reads);
    }

    private async Task CompareWindows(Timeline timeline, Signal source, int hz, IEnumerable<int> boundaries,
        Func<string, Timeline?>? lookup = null)
    {
        var decoder = new TimelineAudioDecoder(source);
        var full = await decoder.DecodeAsync(timeline, _ => _path, hz, 2, timelineLookup: lookup);
        Assert.Empty(full.Diagnostics);
        var program = full.Mix(timeline);
        var ordered = boundaries.Distinct().Order().ToList();
        for (var i = 1; i < ordered.Count; i++)
        {
            var start = ordered[i - 1];
            var end = ordered[i];
            var window = await decoder.DecodePreviewAsync(timeline, _ => _path, start, end,
                timelineLookup: lookup, sampleRate: hz);
            Assert.Empty(window.Diagnostics);
            var samples = AudioMixer.Mix(window.Segments, start, end - start, timeline.Rate, hz, 2);
            var offset = program.InterleavedSampleOffsetForFrame(start);
            Assert.Equal(program.InterleavedSampleOffsetForFrame(end) - offset, samples.Length);
            Assert.True(program.Samples.AsSpan(offset, samples.Length).SequenceEqual(samples),
                $"Samples changed in [{start}, {end}) at {timeline.Rate.Expression} fps.");
        }
    }

    private static Track Lane(params Clip[] clips) => new() { Type = ClipType.audio, Clips = [.. clips] };
    private static Track Video(Clip clip) => new() { Type = ClipType.video, Clips = [clip] };

    private static Clip Audio(int start, int duration, int trim = 0, double speed = 1) => new()
    {
        MediaType = ClipType.audio, SourceClipType = ClipType.audio, MediaRef = "signal",
        StartFrame = start, DurationFrames = duration, TrimStartFrame = trim, Speed = speed
    };

    private static Clip Carrier(Timeline child, int start, int duration, int trim, double speed) => new()
    {
        MediaType = ClipType.sequence, SourceClipType = ClipType.sequence, MediaRef = child.Id,
        StartFrame = start, DurationFrames = duration, TrimStartFrame = trim, Speed = speed
    };

    // Reproducible seekable stereo ramp, with a single-sample impulse each second.
    private sealed class Signal : IAudioSource
    {
        public long EndSample { get; init; } = long.MaxValue;
        public bool Noise { get; init; }
        public bool PacketJitter { get; init; }
        public List<(long First, int Count)> Reads { get; } = [];
        public static float Value(long sample, int channel, int hz)
            => sample % hz == 0 ? 0.9f : ((sample * (channel + 1)) % 1021 - 510) / 2048f;

        public Task<AudioBuffer> ReadAudioAsync(string path, int sampleRate, int channelCount,
            double startSeconds = 0, double? durationSeconds = null, CancellationToken cancellationToken = default)
        {
            var first = (long)Math.Round(startSeconds * sampleRate, MidpointRounding.AwayFromZero);
            var wanted = checked((int)Math.Round(durationSeconds!.Value * sampleRate, MidpointRounding.AwayFromZero));
            Reads.Add((first, wanted));
            if (PacketJitter)
            {
                if (first > 0) first -= 139;
                wanted -= 133;
            }
            var count = (int)Math.Clamp(EndSample - first, 0, wanted);
            var data = new float[checked(count * channelCount)];
            for (var i = 0; i < count; i++)
                for (var channel = 0; channel < channelCount; channel++)
                    data[i * channelCount + channel] = Value(first + i, channel, sampleRate) *
                        (Noise && (first + i) / sampleRate % 3 == 0 ? 0.05f : 1f);
            return Task.FromResult(new AudioBuffer(data, sampleRate, channelCount));
        }
    }
}
