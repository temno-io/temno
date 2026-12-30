using System.Collections.Concurrent;
using Temno.Core.Models;
using Temno.Core.Ui;
using Temno.Media.Audio;
using Xunit;

namespace Temno.Core.Tests;

public sealed class WaveformTileCacheTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("waveform-tiles-").FullName;
    private readonly string _path;
    private readonly WaveformFileIdentity _source;
    private readonly WaveformDiskCache _disk;
    private readonly Reader _reader = new();
    private readonly WaveformTileCache _cache;

    public WaveformTileCacheTests()
    {
        _path = Path.Combine(_root, "recording.wav");
        File.WriteAllBytes(_path, [1, 2, 3]);
        _source = WaveformFileIdentity.Capture(_path);
        _disk = new WaveformDiskCache(_root);
        _cache = NewCache();
    }

    public void Dispose() => Directory.Delete(_root, recursive: true);

    private WaveformTileCache NewCache() => new(new WaveformExtractor(_reader), _disk);

    private sealed class Reader : IAudioSource
    {
        public readonly ConcurrentQueue<double> Starts = new();
        public TaskCompletionSource? Hold;
        public readonly TaskCompletionSource Started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly TaskCompletionSource Cancelled = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int Active;
        public int Peak;
        public int Count = WaveformExtractor.SampleRate * (int)WaveformExtractor.EnvelopeChunkSeconds;

        public async Task<AudioBuffer> ReadAudioAsync(
            string path, int sampleRate, int channelCount, double startSeconds = 0,
            double? durationSeconds = null, CancellationToken cancellationToken = default)
        {
            Assert.Equal(WaveformExtractor.SampleRate, sampleRate);
            Assert.Equal(1, channelCount);
            Assert.Equal(WaveformExtractor.EnvelopeChunkSeconds, durationSeconds);
            Starts.Enqueue(startSeconds);
            var active = Interlocked.Increment(ref Active);
            lock (Starts) Peak = Math.Max(Peak, active);
            try
            {
                if (Hold is { } gate)
                {
                    Started.TrySetResult();
                    await gate.Task.WaitAsync(cancellationToken);
                }
                var samples = new float[Count];
                if (samples.Length > 0)
                {
                    samples[0] = 0.25f;
                    samples[^1] = 0.9f;
                }
                return new AudioBuffer(samples, sampleRate, channelCount);
            }
            catch (OperationCanceledException)
            {
                Cancelled.TrySetResult();
                throw;
            }
            finally
            {
                Interlocked.Decrement(ref Active);
            }
        }
    }

    [Fact]
    public async Task HoursIntoRecording_OneBoundedRead_AndReuseOnReopen()
    {
        var first = await _cache.ReadAsync(_source, 960, default);
        Assert.Equal(6000, first.Peaks.Length);
        Assert.Equal(0.25f, first.Peaks[0]);
        Assert.Equal(0.9f, first.Peaks[^1]);
        var reopened = await NewCache().ReadAsync(_source, 960, default);
        Assert.Equal(first.Peaks, reopened.Peaks);
        Assert.Equal(28800d, Assert.Single(_reader.Starts));
        Assert.False(_disk.TryLoad(_path, 200, out _));
    }

    [Fact]
    public async Task ExistingFullEnvelope_PagesCorrectRangeIncludingShortTail()
    {
        var peaks = new float[6000 * 50 + 3];
        peaks[^2] = 0.83f;
        _disk.Save(_path, new WaveformEnvelope(peaks));
        var tail = await _cache.ReadAsync(_source, 50, default);
        Assert.Equal(new[] { 0f, 0.83f, 0f }, tail.Peaks);
        Assert.Empty((await _cache.ReadAsync(_source, 51, default)).Peaks);
        Assert.Empty(_reader.Starts);
    }

    [Fact]
    public async Task ShortTail_UsesFullSizedBucketsUntilLastPartial_AndEmptyIsSilence()
    {
        _reader.Count = 41;
        var tail = await _cache.ReadAsync(_source, 11, default);
        Assert.Equal(new[] { 0.25f, 0.9f }, tail.Peaks);
        _reader.Count = 0;
        Assert.Empty((await _cache.ReadAsync(_source, 12, default)).Peaks);
        Assert.Empty((await NewCache().ReadAsync(_source, 12, default)).Peaks);
        Assert.Equal(2, _reader.Starts.Count);
    }

    [Fact]
    public async Task CacheCorruptionAndReplacement_ForceFreshReads()
    {
        await _cache.ReadAsync(_source, 2, default);
        var file = Assert.Single(Directory.GetFiles(_disk.CacheDirectory));
        File.WriteAllBytes(file, [0x55]);
        await _cache.ReadAsync(_source, 2, default);
        File.SetLastWriteTimeUtc(_path, File.GetLastWriteTimeUtc(_path).AddMinutes(2));
        await _cache.ReadAsync(WaveformFileIdentity.Capture(_path), 2, default);
        var relink = Path.Combine(_root, "new.wav");
        File.Copy(_path, relink);
        await _cache.ReadAsync(WaveformFileIdentity.Capture(relink), 2, default);
        Assert.Equal(4, _reader.Starts.Count);
    }

    [Fact]
    public async Task SourceChangesMidRead_NeverPublishesStalePeaks()
    {
        _reader.Hold = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var pending = _cache.ReadAsync(_source, 0, default);
        await _reader.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        File.WriteAllBytes(_path, [4, 3, 2, 1]);
        _reader.Hold.SetResult();
        await Assert.ThrowsAsync<IOException>(() => pending);
        var current = WaveformFileIdentity.Capture(_path);
        Assert.False(_disk.TryLoadTile(current, 0, out _));
        await _cache.ReadAsync(current, 0, default);
        Assert.Equal(2, _reader.Starts.Count);
    }

    [Fact]
    public async Task SharedDemand_OneCancellationKeepsOtherSubscriberAlive()
    {
        using var cts = new CancellationTokenSource();
        _reader.Hold = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var leaving = _cache.ReadAsync(_source, 8, cts.Token);
        await _reader.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var remaining = _cache.ReadAsync(_source, 8, default);
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => leaving);
        Assert.False(_reader.Cancelled.Task.IsCompleted);
        _reader.Hold.SetResult();
        Assert.Equal(0.9f, (await remaining).Peaks[^1]);
        Assert.Single(_reader.Starts);
    }

    [Fact]
    public async Task LastReaderCancels_RevisitWaitsForExit_ThenRetries()
    {
        using var cts = new CancellationTokenSource();
        _reader.Hold = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var first = _cache.ReadAsync(_source, 8, cts.Token);
        await _reader.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first);
        _reader.Hold = null;
        var revisit = _cache.ReadAsync(_source, 8, default);
        await _reader.Cancelled.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(0.9f, (await revisit.WaitAsync(TimeSpan.FromSeconds(5))).Peaks[^1]);
        Assert.Equal(2, _reader.Starts.Count);
        Assert.Equal(1, _reader.Peak);
        Assert.Equal(0, _reader.Active);
    }

    [Fact]
    public async Task DistinctRanges_BoundConcurrentDecoders()
    {
        _reader.Hold = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var reads = Enumerable.Range(0, 10).Select(i => _cache.ReadAsync(_source, i, default)).ToArray();
        await _reader.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        _reader.Hold.SetResult();
        await Task.WhenAll(reads);
        Assert.InRange(_reader.Peak, 1, WaveformTileCache.WorkerCount);
        Assert.Equal(10, _reader.Starts.Count);
        Assert.Equal(0, _reader.Active);
    }

    [Theory]
    [InlineData(30, 1.0)]
    [InlineData(60, 0.5)]
    [InlineData(30000.0 / 1001, 2.0)]
    public void TileGridMatchesFullSamplerAtCutsTrimsAndSourceBoundaries(double fps, double speed)
    {
        var random = new Random(7);
        var peaks = Enumerable.Range(0, 36000).Select(_ => random.NextSingle()).ToArray();
        peaks[5999] = 1;
        peaks[6000] = 0.99f;
        var full = new WaveformEnvelope(peaks);
        var tiles = peaks.Chunk(6000).Select(p => new WaveformEnvelope(p)).ToArray();
        var clip = new Clip { StartFrame = 160, DurationFrames = 1800, TrimStartFrame = 833, Speed = speed };
        const double ppf = 3.4;
        var bars = WaveformBars.Covering(clip.DurationFrames * ppf, 12, 3549, 3, 0);
        var span = WaveformSampler.VisibleTiles(clip, fps, ppf, bars)!.Value;
        var expected = WaveformSampler.SampleBars(clip, fps, full, ppf, bars);
        var actual = WaveformSampler.SampleTiledBars(clip, fps, i =>
        {
            Assert.InRange(i, span.First, span.Last);
            return tiles[i];
        }, ppf, bars);
        Assert.Equal(expected, actual);
    }

    [Fact]
    public void BarStraddlingTileBoundary_DoesNotDisplayIncompletePeakAsSilence()
    {
        var clip = new Clip { DurationFrames = 90, TrimStartFrame = 855 };
        var bars = new WaveformBars(0, 1, 90);
        var tile = new WaveformEnvelope(new float[6000]);
        var partial = WaveformSampler.SampleTiledBars(clip, 30, i => i == 0 ? tile : null, 1, bars);
        Assert.True(float.IsNaN(Assert.Single(partial)));
        var complete = WaveformSampler.SampleTiledBars(clip, 30, _ => tile, 1, bars);
        Assert.Equal(0f, Assert.Single(complete));
    }

    [Fact]
    public void PendingBarsInScrollMargin_DoNotKeepVisibleLoadingNote()
    {
        var retained = new WaveformBars(300, 7, 3);
        var visible = new WaveformBars(302, 3, 3);
        float[] peaks = [float.NaN, float.NaN, 0, 0.9f, 0, float.NaN, float.NaN];
        Assert.Equal(0, WaveformSampler.LargestPendingRun(peaks, retained, visible).Count);
        Assert.Equal(0, WaveformSampler.LargestPendingRun(null, retained, visible).Count);
    }

    [Fact]
    public void PendingRun_DoesNotObscureReadyBars_AndClearsOnCompletion()
    {
        var bars = new WaveformBars(100, 7, 3);
        float[] peaks = [float.NaN, 0.1f, float.NaN, float.NaN, float.NaN, 0, float.NaN];
        Assert.Equal(new WaveformBars(102, 3, 3), WaveformSampler.LargestPendingRun(peaks, bars, bars));
        Array.Fill(peaks, float.NaN);
        Assert.Equal(bars, WaveformSampler.LargestPendingRun(peaks, bars, bars));
        Array.Clear(peaks);
        Assert.Equal(0, WaveformSampler.LargestPendingRun(peaks, bars, bars).Count);
    }

    [Fact]
    public void DistantVisibleRange_UsesLivePlayheadAndIgnoresOffscreenTiles()
    {
        var clip = new Clip { StartFrame = 200, DurationFrames = 2_000_000, TrimStartFrame = 60, Speed = 2 };
        var bars = new WaveformBars(299990, 1200, 3);
        var span = WaveformSampler.VisibleTiles(clip, 60, 1, bars)!.Value;
        Assert.Equal(1000, span.First);
        Assert.Equal(1003, span.Last);
        Assert.Equal(span.First, span.Nearest(0));
        Assert.Equal(span.Last, span.Nearest(2_000_000));
        Assert.Equal(1002, span.Nearest(902000));
        Assert.Equal(0, span.Distance(1002, 902000));
        Assert.True(span.Distance(1003, 902000) > 0);
    }
}
