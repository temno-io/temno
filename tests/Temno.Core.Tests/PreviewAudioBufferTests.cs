using Temno.Core.Models;
using Temno.Media;
using Temno.Media.Audio;
using Xunit;

namespace Temno.Core.Tests;

public sealed class PreviewAudioBufferTests : IDisposable
{
    private readonly string _path = Path.GetTempFileName();
    public void Dispose() => File.Delete(_path);

    private static Timeline Sequence(int length = 1200) => new()
    {
        Rate = new FrameRate(60),
        Tracks = [new Track { Type = ClipType.audio, Clips = [
            new Clip { MediaRef = "a", MediaType = ClipType.audio, DurationFrames = length }
        ] }]
    };

    private sealed class Signal : IAudioSource
    {
        public int Calls;
        public static float At(long frame) => (frame % 104729) / 104729f;
        public Task<AudioBuffer> ReadAudioAsync(string path, int sampleRate, int channelCount,
            double startSeconds = 0, double? durationSeconds = null, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref Calls);
            var start = (long)Math.Round(startSeconds * sampleRate);
            var count = (int)Math.Round(durationSeconds!.Value * sampleRate);
            var data = new float[count * channelCount];
            for (var i = 0; i < count; i++)
            {
                data[i * 2] = At(start + i);
                data[i * 2 + 1] = -data[i * 2];
            }
            return Task.FromResult(new AudioBuffer(data, sampleRate, channelCount));
        }
    }

    [Fact]
    public async Task CallbackCrossesAbsoluteWindowBoundariesWithoutGapsOrDuplicatedSamples()
    {
        var signal = new Signal();
        var buffer = new PreviewAudioBuffer(Sequence(), _ => _path, source: signal);
        var stream = await buffer.OpenAsync(37, false, default);
        await stream.FillAsync(issue => Assert.Fail(issue.Reason), default);
        var data = new float[2 * 997];
        long count = 0;
        while (stream.Read(data) is > 0 and var read)
        {
            for (var i = 0; i < read; i += 2, count++)
            {
                var expected = Signal.At(37 * 800 + count);
                if (data[i] != expected || data[i + 1] != -expected)
                    Assert.Fail($"Sample {count} was discontinuous.");
            }
        }
        Assert.Equal((1200 - 37) * 800, count);
        Assert.Equal(0, stream.MissingFrames);
        Assert.Equal(4, signal.Calls);
        Assert.True(buffer.PeakAtFrame(432).Left > 0);
    }

    [Fact]
    public async Task WarmSeekReusesTheMixAndScrubIsLimitedToEightyMilliseconds()
    {
        var signal = new Signal();
        var buffer = new PreviewAudioBuffer(Sequence(), _ => _path, source: signal);
        await buffer.OpenAsync(200, false, default);
        var scrub = await buffer.OpenAsync(233, true, default);
        var data = new float[8192];
        Assert.Equal(7680, scrub.Read(data));
        Assert.Equal(Signal.At(233 * 800), data[0]);
        Assert.Equal(0, scrub.Read(data));
        Assert.Equal(1, signal.Calls);
        File.AppendAllText(_path, "changed");
        await buffer.OpenAsync(233, true, default);
        Assert.Equal(2, signal.Calls);
    }

    [Fact]
    public async Task NearBoundarySeekHasTheNextBlockBeforeTheFirstCallback()
    {
        var buffer = new PreviewAudioBuffer(Sequence(), _ => _path, source: new Signal());
        await buffer.OpenAsync(0, false, default);
        var seek = await buffer.OpenAsync(179, false, default);
        var data = new float[4096];
        Assert.Equal(data.Length, seek.Read(data));
        Assert.Equal(Signal.At(180 * 800), data[1600]);
        Assert.Equal(0, seek.MissingFrames);
    }

    [Fact]
    public async Task DenseMontagePublishesTheNextCutsBeforeDecodingTheWholeLookahead()
    {
        var timeline = Sequence();
        var clips = timeline.Tracks[0].Clips;
        clips.Clear();
        for (var i = 0; i < 18; i++)
            clips.Add(new Clip { MediaRef = "a", MediaType = ClipType.audio, StartFrame = i * 30,
                TrimStartFrame = i * 65, DurationFrames = 30 });
        var buffer = new PreviewAudioBuffer(timeline, _ => _path, source: new Signal());
        var next = await buffer.GetAsync(180, 6, default);
        Assert.Equal(270, next.End);
        Assert.Equal(90 * 800 * 2, next.Pcm.Length);
        var after = await buffer.GetAsync(next.End, 6, default);
        Assert.Equal(Signal.At(9 * 65 * 800), after.Pcm[0]);
        Assert.Equal(next.Origin + next.Pcm.Length / 2, after.Origin);
    }

    [Fact]
    public async Task StarvationIsCountedAndLateSamplesCannotReplay()
    {
        var buffer = new PreviewAudioBuffer(Sequence(420), _ => _path, source: new Signal());
        var stream = await buffer.OpenAsync(0, false, default);
        var data = new float[144500 * 2];
        Assert.Equal(data.Length, stream.Read(data));
        Assert.Equal(500, stream.MissingFrames);
        Assert.True(data.AsSpan(288000).IndexOfAnyExcept(0f) < 0);
        await stream.FillAsync(issue => Assert.Fail(issue.Reason), default);
        stream.Read(data);
        Assert.Equal(Signal.At(144500), data[0]);
    }

    [Fact]
    public async Task CancellationInterruptsPrefetchWithoutInvalidatingAnotherTransport()
    {
        var buffer = new PreviewAudioBuffer(Sequence(6000), _ => _path, source: new Signal());
        var stream = await buffer.OpenAsync(0, false, default);
        using var cts = new CancellationTokenSource();
        var run = stream.FillAsync(issue => Assert.Fail(issue.Reason), cts.Token);
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run.WaitAsync(TimeSpan.FromSeconds(3)));
        var next = await buffer.OpenAsync(5100, false, default);
        var data = new float[2];
        Assert.Equal(data.Length, next.Read(data));
        Assert.Equal(Signal.At(5100 * 800), data[0]);
    }

    [Fact]
    public async Task OfflineSourcesAreRetriedAndReplacedFilesDoNotReusePcm()
    {
        string? path = null;
        var signal = new Signal();
        var buffer = new PreviewAudioBuffer(Sequence(), _ => path, source: signal);
        var offline = await buffer.OpenAsync(45, false, default);
        Assert.Single(offline.Diagnostics);
        path = _path;
        Assert.Empty((await buffer.OpenAsync(45, false, default)).Diagnostics);
        Assert.Equal(1, signal.Calls);
        path = null;
        Assert.Single((await buffer.OpenAsync(45, false, default)).Diagnostics);
    }

    [Fact]
    public async Task SharedReadReusesContainedRangesWithoutSharingMutableArrays()
    {
        var signal = new Signal();
        var source = new PreviewAudioSource(signal, 1_000_000);
        var first = await source.ReadAudioAsync(_path, 48000, 2, 2, 2);
        first.Samples[96000] = -1;
        var second = await source.ReadAudioAsync(_path, 48000, 2, 3, 1);
        Assert.Equal(Signal.At(144000), second.Samples[0]);
        Assert.Equal(1, signal.Calls);
        await source.ReadAudioAsync(_path, 48000, 2, 5, 2);
        await source.ReadAudioAsync(_path, 48000, 2, 3, 1);
        Assert.Equal(3, signal.Calls);
    }

    private sealed class Probe : IMediaProbe
    {
        public int Calls;
        public readonly TaskCompletionSource<MediaProbeResult> Gate = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task<MediaProbeResult> ProbeAsync(string path, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref Calls);
            return Gate.Task.WaitAsync(cancellationToken);
        }
    }

    [Fact]
    public async Task ProbeSurvivesOneReaderCancellingAndRechecksFileVersion()
    {
        var probe = new Probe();
        var cache = new AudioProbeCache(probe);
        using var cts = new CancellationTokenSource();
        var wave = cache.GetAsync(_path, cts.Token);
        var play = cache.GetAsync(_path, default);
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => wave);
        probe.Gate.SetResult(new(5, null, null, null, true, false));
        Assert.True((await play).HasAudio);
        await cache.GetAsync(_path, default);
        Assert.Equal(1, probe.Calls);
        File.AppendAllText(_path, "changed");
        await cache.GetAsync(_path, default);
        Assert.Equal(2, probe.Calls);
    }

    [Fact]
    public async Task LastCancelledProbeDoesNotPoisonRetry()
    {
        var probe = new Probe();
        var cache = new AudioProbeCache(probe);
        using var cts = new CancellationTokenSource();
        var first = cache.GetAsync(_path, cts.Token);
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first);
        probe.Gate.SetResult(new(5, null, null, null, true, false));
        Assert.True((await cache.GetAsync(_path, default)).HasAudio);
        Assert.Equal(2, probe.Calls);
    }
}
