using System.Diagnostics;
using Temno.Core.Models;
using Temno.Media;
using Temno.Media.Analysis;
using Temno.Media.Audio;
using Xunit;

namespace Temno.Core.Tests.Analysis;

public sealed class AudioMomentDetectorTests : IDisposable
{
    private const int SampleRate = 48_000;
    private readonly string _tempRoot;

    public AudioMomentDetectorTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), "temno-audiomoment-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempRoot);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempRoot))
                Directory.Delete(_tempRoot, recursive: true);
        }
        catch
        {
            // Best-effort temp cleanup.
        }
    }

    [Theory]
    [InlineData(48_000)]
    [InlineData(44_100)]
    public void EbuR128LoudnessMeter_MatchesMinus23LufsReferenceTone(int sampleRate)
    {
        // Same ITU-R BS.1770-4 stereo 1 kHz reference vector used AudioAnalyzerTests.
        const int seconds = 5;
        var amp = Math.Pow(10.0, -23.0 / 20.0);
        var samples = SynthesizeStereoTone(sampleRate, seconds, t => amp * Math.Sin(2.0 * Math.PI * 1000.0 * t));

        var series = EbuR128LoudnessMeter.Measure(samples, sampleRate, channelCount: 2);

        // Evaluate after full 3.0 s window fills (hop >= 30).
        Assert.True(series.ShortTermLufs.Length >= 40);
        Assert.InRange(Math.Abs(series.MomentaryLufs[^1] - (-23.0)), 0.0, 0.15);
        Assert.InRange(Math.Abs(series.ShortTermLufs[^1] - (-23.0)), 0.0, 0.15);
    }

    [Fact]
    public async Task EbuR128LoudnessMeter_AgreesWithAudioAnalyzerOnSpeechVector()
    {
        const int seconds = 6;
        const int fps = 30;
        var samples = SynthesizeStereoTone(SampleRate, seconds, t =>
        {
            if (t < 1.0 || t >= 5.0) return 0.0;
            var phase = 2.0 * Math.PI * 180.0 * t;
            var harmonics = Math.Sin(phase) + 0.5 * Math.Sin(2.0 * phase)
                + 0.3 * Math.Sin(4.0 * phase) + 0.2 * Math.Sin(8.0 * phase);
            return 0.10278955785568744 * (0.6 + 0.4 * Math.Sin(2.0 * Math.PI * 4.0 * t)) * harmonics;
        });

        var local = EbuR128LoudnessMeter.Measure(samples, SampleRate, channelCount: 2);
        var localMaxM = local.MomentaryLufs.Skip(3).Max();
        var localMaxS = local.ShortTermLufs.Skip(29).Max();

        var rate = new FrameRate(fps);
        var analyzed = await AudioAnalyzer.AnalyzeAsync(rate, 0, fps * seconds, (frame, count) =>
        {
            var startSample = (int)rate.SampleOffset(frame, SampleRate);
            var endSample = (int)rate.SampleOffset(frame + count, SampleRate);
            var slice = new float[(endSample - startSample) * 2];
            Array.Copy(samples, startSample * 2, slice, 0, slice.Length);
            return slice;
        });

        Assert.NotNull(analyzed.MomentaryMaxLufs);
        Assert.NotNull(analyzed.ShortTermMaxLufs);
        Assert.InRange(Math.Abs(localMaxM - analyzed.MomentaryMaxLufs.Value), 0.0, 0.25);
        Assert.InRange(Math.Abs(localMaxS - analyzed.ShortTermMaxLufs.Value), 0.0, 0.25);
    }

    [Fact]
    public void AnalyzeSamples_ProducesContinuouslyScoredRangesReflectingJumpMagnitude()
    {
        // 30 s clip with -26 dBFS ambient bed:
        //  - Moderate jump (+5 dB) at 8..10 s
        //  - Huge crowd pop (+13 dB) at 20..22 s
        var baseAmp = DbToLinear(-26.0);
        var mediumAmp = DbToLinear(-21.0);
        var loudAmp = DbToLinear(-13.0);

        var samples = SynthesizeStereoTone(SampleRate, 30.0, t =>
        {
            var amp = baseAmp;
            if (t >= 8.0 && t < 10.0) amp = mediumAmp;
            else if (t >= 20.0 && t < 22.0) amp = loudAmp;
            return amp * (0.65 * Math.Sin(2 * Math.PI * 440 * t) + 0.35 * Math.Sin(2 * Math.PI * 1200 * t));
        });

        var moments = AudioMomentDetector.AnalyzeSamples(
            samples,
            SampleRate,
            channelCount: 2,
            trackIndex: 0,
            trackLabel: "Crowd",
            options: new AudioMomentDetectionOptions { MinScore = 0.1 });

        Assert.Equal(2, moments.Count);
        Assert.All(moments, m =>
        {
            Assert.Equal(MomentKind.AudioMoment, m.Kind);
            Assert.Equal(MomentSubKinds.LoudnessJump, m.SubKind);
            Assert.Equal(0, m.TrackIndex);
            Assert.True(m.EndSeconds > m.StartSeconds);
            Assert.InRange(m.PeakSeconds, m.StartSeconds, m.EndSeconds);
            Assert.InRange(m.Score, 0.0, 1.0);
        });

        // Verify accurate localization and continuous scoring (huge pop > moderate jump).
        Assert.InRange(moments[0].PeakSeconds, 7.5, 10.5);
        Assert.InRange(moments[1].PeakSeconds, 19.5, 22.5);
        Assert.True(
            moments[1].Score > moments[0].Score + 0.10,
            $"Expected huge pop ({moments[1].Score:0.000}) to outscore moderate jump ({moments[0].Score:0.000}).");
    }

    [Fact]
    public void AnalyzeTracks_ScoresEachTrackIndependentlySoLoudGameAudioCannotMaskQuietCrowdPop()
    {
        const double duration = 24.0;
        // Track 0 (Game): steady loud -12 dBFS bed throughout.
        var game = SynthesizeStereoTone(SampleRate, duration, t =>
            DbToLinear(-12.0) * Math.Sin(2 * Math.PI * 300 * t));

        // Track 1 (Crowd): quiet -32 dBFS ambient bed with a +11 dB crowd pop at 8..10 s.
        // In a naive combined mix, -21 dBFS crowd is still 9 dB below -12 dBFS game audio and would vanish!
        var crowd = SynthesizeStereoTone(SampleRate, duration, t =>
        {
            var db = (t >= 8.0 && t < 10.0) ? -21.0 : -32.0;
            return DbToLinear(db) * (0.6 * Math.Sin(2 * Math.PI * 700 * t) + 0.4 * Math.Sin(2 * Math.PI * 1600 * t));
        });

        // Track 2 (Commentary): -24 dBFS baseline with a +9 dB shout at 16..18 s.
        var commentary = SynthesizeStereoTone(SampleRate, duration, t =>
        {
            var db = (t >= 16.0 && t < 18.0) ? -15.0 : -24.0;
            return DbToLinear(db) * Math.Sin(2 * Math.PI * 520 * t);
        });

        var tracks = new[]
        {
            new AudioTrackInput(0, game, SampleRate, 2, "Game"),
            new AudioTrackInput(1, crowd, SampleRate, 2, "Crowd"),
            new AudioTrackInput(2, commentary, SampleRate, 2, "Commentary"),
        };

        var perTrack = AudioMomentDetector.AnalyzeTracks(tracks, new AudioMomentDetectionOptions { PerTrack = true });

        Assert.DoesNotContain(perTrack, m => m.TrackIndex == 0);
        var crowdMoment = Assert.Single(perTrack, m => m.TrackIndex == 1);
        var commentaryMoment = Assert.Single(perTrack, m => m.TrackIndex == 2);
        Assert.InRange(crowdMoment.PeakSeconds, 7.5, 10.5);
        Assert.InRange(commentaryMoment.PeakSeconds, 15.5, 18.5);
        Assert.Contains("Crowd", crowdMoment.Label);
        Assert.Contains("Commentary", commentaryMoment.Label);

        // Confirm that mixing everything together masks the quiet crowd pop under the loud game bed.
        var combined = AudioMomentDetector.AnalyzeTracks(tracks, new AudioMomentDetectionOptions { PerTrack = false });
        Assert.DoesNotContain(combined, m => m.PeakSeconds >= 7.0 && m.PeakSeconds <= 11.0);
    }

    [Fact]
    public void AnalyzeSamples_OnsetStrengthActsAsTiebreakBetweenEqualLoudnessJumps()
    {
        // Two moments with matching peak amplitude (+8 dB over -26 dBFS baseline):
        //  - Event 1 (6..9 s): slow, smooth 1.2 s linear fade-in ramp (low onset flux).
        //  - Event 2 (18..21 s): instantaneous explosive attack + sharp percussive hit (high onset flux).
        var baseAmp = DbToLinear(-26.0);
        var peakAmp = DbToLinear(-18.0);

        var samples = SynthesizeStereoTone(SampleRate, 28.0, t =>
        {
            var amp = baseAmp;
            if (t >= 6.0 && t < 9.0)
            {
                var env = t < 7.2 ? (t - 6.0) / 1.2 : t > 7.8 ? (9.0 - t) / 1.2 : 1.0;
                amp = baseAmp + (peakAmp - baseAmp) * Math.Clamp(env, 0.0, 1.0);
            }
            else if (t >= 18.0 && t < 21.0)
            {
                // Sharp step attack with transient bursts inside the crowd pop.
                var burst = ((int)((t - 18.0) * 10) % 2 == 0) ? 1.0 : 0.72;
                amp = peakAmp * burst;
            }

            return amp * Math.Sin(2 * Math.PI * 1000 * t);
        });

        var moments = AudioMomentDetector.AnalyzeSamples(
            samples,
            SampleRate,
            channelCount: 2,
            options: new AudioMomentDetectionOptions { MinScore = 0.1 });

        Assert.Equal(2, moments.Count);
        Assert.InRange(moments[0].PeakSeconds, 5.5, 9.5);
        Assert.InRange(moments[1].PeakSeconds, 17.5, 21.5);
        Assert.True(
            moments[1].Score > moments[0].Score,
            $"Expected sharp-onset burst ({moments[1].Score:0.000}) to outscore slow swell ({moments[0].Score:0.000}).");
    }

    [Fact]
    public void AnalyzeSamples_DetectsIsolatedBurstOverDigitalSilenceAndIgnoresSubFloorHiss()
    {
        // Track A: isolated burst over digital zero silence.
        var sparse = SynthesizeStereoTone(SampleRate, 16.0, t =>
            (t >= 7.0 && t < 9.0) ? DbToLinear(-14.0) * Math.Sin(2 * Math.PI * 800 * t) : 0.0);

        var sparseMoments = AudioMomentDetector.AnalyzeSamples(sparse, SampleRate, 2);
        var hit = Assert.Single(sparseMoments);
        Assert.InRange(hit.PeakSeconds, 6.5, 9.5);
        Assert.True(hit.Score >= 0.70);

        // Track B: faint -58 dBFS hiss rising to -52 dBFS (still below NoiseFloorLufs = -48).
        var hiss = SynthesizeStereoTone(SampleRate, 16.0, t =>
            ((t >= 7.0 && t < 9.0) ? DbToLinear(-52.0) : DbToLinear(-58.0)) * Math.Sin(2 * Math.PI * 800 * t));

        var hissMoments = AudioMomentDetector.AnalyzeSamples(hiss, SampleRate, 2);
        Assert.Empty(hissMoments);
    }

    [Fact]
    public async Task DetectAsync_CachesResultAndSkipsAudioDecodeOnSecondRun()
    {
        var mediaPath = Path.Combine(_tempRoot, "fake-audio.wav");
        File.WriteAllBytes(mediaPath, new byte[2048]);

        var samples = SynthesizeStereoTone(SampleRate, 16.0, t =>
            ((t >= 6.0 && t < 8.0) ? DbToLinear(-14.0) : DbToLinear(-26.0)) * Math.Sin(2 * Math.PI * 600 * t));
        var spyAudio = new CountingAudioSource(new AudioBuffer(samples, SampleRate, 2));
        var cache = new MomentAnalysisCache(Path.Combine(_tempRoot, "cache"));
        var detector = new AudioMomentDetector(cache, spyAudio);

        var first = await detector.DetectAsync(mediaPath, mediaRef: "audio-1");
        Assert.False(first.FromCache);
        Assert.Equal(1, spyAudio.CallCount);
        Assert.Single(first.Moments);

        var second = await detector.DetectAsync(mediaPath, mediaRef: "audio-1");
        Assert.True(second.FromCache);
        Assert.Equal(1, spyAudio.CallCount);
        Assert.Equal(first.Moments[0], second.Moments[0]);

        // ForceRecompute bypasses cache read.
        var forced = await detector.DetectAsync(mediaPath, mediaRef: "audio-1", new AudioMomentDetectionOptions { ForceRecompute = true });
        Assert.False(forced.FromCache);
        Assert.Equal(2, spyAudio.CallCount);
    }

    [Fact]
    public async Task DetectAsync_RealMultiStreamFfmpegFile_ScoresStreamsSeparatelyAndCaches()
    {
        var mkvPath = Path.Combine(_tempRoot, "multi-track-vod.mkv");
        await CreateMultiStreamAudioFixtureAsync(mkvPath);

        var cache = new MomentAnalysisCache(Path.Combine(_tempRoot, "mkv-cache"));
        var detector = new AudioMomentDetector(cache);

        var first = await detector.DetectAsync(mkvPath, mediaRef: "vod-multi");
        Assert.False(first.FromCache);
        Assert.Equal(MomentKind.AudioMoment, first.Kind);

        // Stream 0 is steady game bed (no jump); Stream 1 has a +12 dB pop at 6..8 s.
        Assert.DoesNotContain(first.Moments, m => m.TrackIndex == 0);
        var stream1Hit = Assert.Single(first.Moments, m => m.TrackIndex == 1);
        Assert.InRange(stream1Hit.PeakSeconds, 5.5, 8.5);
        Assert.True(stream1Hit.Score >= 0.55);

        var second = await detector.DetectAsync(mkvPath, mediaRef: "vod-multi");
        Assert.True(second.FromCache);
        Assert.Equal(first.Moments.Count, second.Moments.Count);
    }

    [Fact]
    public async Task DetectTimelineAsync_ScoresEachAudioTrackWithTimelineTrackIndexAndCaches()
    {
        var gamePath = Path.Combine(_tempRoot, "game.wav");
        var crowdPath = Path.Combine(_tempRoot, "crowd.wav");
        File.WriteAllBytes(gamePath, [1, 2, 3, 4]);
        File.WriteAllBytes(crowdPath, [5, 6, 7, 8]);

        var gameSamples = SynthesizeStereoTone(SampleRate, 16.0, t => DbToLinear(-14.0) * Math.Sin(2 * Math.PI * 300 * t));
        var crowdSamples = SynthesizeStereoTone(SampleRate, 16.0, t =>
            ((t >= 6.0 && t < 8.0) ? DbToLinear(-18.0) : DbToLinear(-30.0)) * Math.Sin(2 * Math.PI * 900 * t));

        var sourceMap = new Dictionary<string, AudioBuffer>(StringComparer.OrdinalIgnoreCase)
        {
            [gamePath] = new AudioBuffer(gameSamples, SampleRate, 2),
            [crowdPath] = new AudioBuffer(crowdSamples, SampleRate, 2),
        };
        var fakeAudio = new MapAudioSource(sourceMap);

        var timeline = new Timeline { Id = "tl-audio", Fps = 30 };
        timeline.Tracks.Add(new Track { Type = ClipType.video }); // index 0
        var gameTrack = new Track { Type = ClipType.audio }; // index 1
        gameTrack.Clips.Add(new Clip { Id = "c-game", MediaRef = "game", MediaType = ClipType.audio, StartFrame = 0, DurationFrames = 480, Enabled = true });
        var crowdTrack = new Track { Type = ClipType.audio }; // index 2
        crowdTrack.Clips.Add(new Clip { Id = "c-crowd", MediaRef = "crowd", MediaType = ClipType.audio, StartFrame = 0, DurationFrames = 480, Enabled = true });
        timeline.Tracks.Add(gameTrack);
        timeline.Tracks.Add(crowdTrack);

        var cache = new MomentAnalysisCache(Path.Combine(_tempRoot, "tl-audio-cache"));
        var detector = new AudioMomentDetector(cache, fakeAudio);

        string? Resolve(string mediaRef) => mediaRef switch
        {
            "game" => gamePath,
            "crowd" => crowdPath,
            _ => null,
        };

        var first = await detector.DetectTimelineAsync(timeline, Resolve);
        Assert.False(first.FromCache);
        var moment = Assert.Single(first.Moments);
        Assert.Equal(2, moment.TrackIndex); // Timeline track index 2 (crowd)
        Assert.InRange(moment.PeakSeconds, 5.5, 8.5);

        var readsAfterFirst = fakeAudio.ReadCount;
        var second = await detector.DetectTimelineAsync(timeline, Resolve);
        Assert.True(second.FromCache);
        Assert.Equal(readsAfterFirst, fakeAudio.ReadCount);
        Assert.Equal(moment, second.Moments[0]);
    }

    [Fact]
    public async Task DetectTimelineAsync_InvalidatesCache_WhenClipFadeOrVolumeKeyframeChanges()
    {
        var bedPath = Path.Combine(_tempRoot, "steady-bed.wav");
        File.WriteAllBytes(bedPath, [0x11, 0x22, 0x33, 0x44]);

        // Constant -26 dBFS tone for 14 s -> no loudness jump until clip gain/fade envelope changes.
        var steadySamples = SynthesizeStereoTone(SampleRate, 14.0, t => DbToLinear(-26.0) * Math.Sin(2 * Math.PI * 500 * t));
        var fakeAudio = new MapAudioSource(new Dictionary<string, AudioBuffer>
        {
            [bedPath] = new(steadySamples, SampleRate, 2),
        });

        var clip = new Clip
        {
            Id = "bed-clip",
            MediaRef = "bed",
            MediaType = ClipType.audio,
            StartFrame = 0,
            DurationFrames = 420, // 14 s @ 30 fps
            Volume = 1.0,
            Enabled = true,
        };
        var timeline = new Timeline { Id = "tl-env-cache", Fps = 30 };
        timeline.Tracks.Add(new Track { Id = "a1", Type = ClipType.audio, Clips = [clip] });

        var cache = new MomentAnalysisCache(Path.Combine(_tempRoot, "env-cache"));
        var detector = new AudioMomentDetector(cache, audioSource: fakeAudio);
        string? Resolve(string mediaRef) => mediaRef == "bed" ? bedPath : null;

        // 1) Baseline flat clip: cold miss, no loudness jumps.
        var baseline = await detector.DetectTimelineAsync(timeline, Resolve);
        Assert.False(baseline.FromCache);
        Assert.Empty(baseline.Moments);

        // 2) Identical timeline hits cache.
        var baselineCached = await detector.DetectTimelineAsync(timeline, Resolve);
        Assert.True(baselineCached.FromCache);

        // 3) Adding a +12 dB volume keyframe burst at frames 180..240 (6..8 s) invalidates cache and detects the moment.
        clip.VolumeTrack = new KeyframeTrack<double>
        {
            Keyframes =
            [
                new Keyframe<double> { Frame = 0, Value = 0.0, InterpolationOut = Interpolation.hold },
                new Keyframe<double> { Frame = 180, Value = 12.0, InterpolationOut = Interpolation.hold },
                new Keyframe<double> { Frame = 240, Value = 0.0, InterpolationOut = Interpolation.hold },
            ],
        };
        var boosted = await detector.DetectTimelineAsync(timeline, Resolve);
        Assert.False(boosted.FromCache);
        var peak = Assert.Single(boosted.Moments);
        Assert.InRange(peak.PeakSeconds, 5.5, 8.5);

        // 4) Unchanged keyframed timeline hits cache.
        var boostedCached = await detector.DetectTimelineAsync(timeline, Resolve);
        Assert.True(boostedCached.FromCache);

        // 5) Changing ONLY FadeInFrames invalidates the cache (re-decodes with updated fade).
        clip.FadeInFrames = 90;
        var withFade = await detector.DetectTimelineAsync(timeline, Resolve);
        Assert.False(withFade.FromCache);

        // 6) Changing ONLY FadeInInterpolation invalidates the cache too.
        clip.FadeInInterpolation = Interpolation.smooth;
        var withSmoothFade = await detector.DetectTimelineAsync(timeline, Resolve);
        Assert.False(withSmoothFade.FromCache);
    }

    [Fact]
    public void AnalyzeSamples_MergeGapMaxResultsTrackFilterAndCancellationWork()
    {
        // Two bursts separated by 0.6 s gap (at 6..7 s and 7.6..8.6 s), plus a bigger burst at 18..20 s.
        var samples = SynthesizeStereoTone(SampleRate, 26.0, t =>
        {
            var db = -26.0;
            if ((t >= 6.0 && t < 7.0) || (t >= 7.6 && t < 8.6)) db = -18.0;
            else if (t >= 18.0 && t < 20.0) db = -12.0;
            return DbToLinear(db) * Math.Sin(2 * Math.PI * 750 * t);
        });

        var merged = AudioMomentDetector.AnalyzeSamples(
            samples,
            SampleRate,
            2,
            options: new AudioMomentDetectionOptions { MergeGapSeconds = 1.5, MinScore = 0.1 });
        Assert.Equal(2, merged.Count);

        var topOne = AudioMomentDetector.AnalyzeSamples(
            samples,
            SampleRate,
            2,
            options: new AudioMomentDetectionOptions { MergeGapSeconds = 1.5, MinScore = 0.1, MaxResults = 1 });
        var best = Assert.Single(topOne);
        Assert.InRange(best.PeakSeconds, 17.5, 20.5);

        // TrackIndex filter selects only requested track.
        var filtered = AudioMomentDetector.AnalyzeTracks(
            [new AudioTrackInput(0, samples, SampleRate, 2), new AudioTrackInput(2, samples, SampleRate, 2)],
            new AudioMomentDetectionOptions { TrackIndex = 2, MergeGapSeconds = 1.5, MinScore = 0.1 });
        Assert.NotEmpty(filtered);
        Assert.All(filtered, m => Assert.Equal(2, m.TrackIndex));

        using var cts = new CancellationTokenSource();
        cts.Cancel();
        Assert.Throws<OperationCanceledException>(() =>
            AudioMomentDetector.AnalyzeSamples(samples, SampleRate, 2, cancellationToken: cts.Token));

        Assert.Throws<ArgumentOutOfRangeException>(() => new AudioMomentDetectionOptions { BaselineWindowSeconds = 0.5 }.Validate());
        Assert.Throws<ArgumentOutOfRangeException>(() => new AudioMomentDetectionOptions { MinScore = -0.1 }.Validate());
        Assert.Throws<ArgumentOutOfRangeException>(() => new AudioMomentDetectionOptions { MaxResults = 0 }.Validate());
        Assert.Throws<ArgumentOutOfRangeException>(() => new AudioMomentDetectionOptions { TrackIndex = -1 }.Validate());
    }

    private static async Task CreateMultiStreamAudioFixtureAsync(string outputPath)
    {
        var ffmpeg = FFmpegResolver.GetFFmpegPath();
        // Stream 0: constant -14 dBFS sine for 14 s (steady game bed).
        // Stream 1: -30 dBFS sine with a +12 dB pop from t = 6 s to t = 8 s (crowd mic).
        const string filter =
            "sine=f=300:r=48000:d=14,volume=-14dB,aformat=channel_layouts=stereo[a0];" +
            "sine=f=880:r=48000:d=14,volume='if(between(t,6,8),0.125,0.031)':eval=frame,aformat=channel_layouts=stereo[a1]";

        var startInfo = new ProcessStartInfo(ffmpeg)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardError = true,
        };
        foreach (var arg in new[]
        {
            "-y", "-hide_banner", "-loglevel", "error",
            "-filter_complex", filter,
            "-map", "[a0]", "-map", "[a1]",
            "-metadata:s:a:0", "title=Game",
            "-metadata:s:a:1", "title=Crowd",
            "-c:a", "pcm_s16le",
            outputPath,
        })
            startInfo.ArgumentList.Add(arg);

        using var process = Process.Start(startInfo) ?? throw new InvalidOperationException("Failed to start ffmpeg.");
        var stderr = await process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();
        Assert.True(process.ExitCode == 0, $"FFmpeg multi-stream audio fixture failed ({process.ExitCode}): {stderr}");
    }

    private static float[] SynthesizeStereoTone(int sampleRate, double durationSeconds, Func<double, double> sampleAt)
    {
        var frames = (int)Math.Round(sampleRate * durationSeconds);
        var data = new float[frames * 2];
        for (var i = 0; i < frames; i++)
        {
            var s = (float)sampleAt((double)i / sampleRate);
            data[i * 2] = s;
            data[i * 2 + 1] = s;
        }
        return data;
    }

    private static double DbToLinear(double db) => Math.Pow(10.0, db / 20.0);

    private sealed class CountingAudioSource(AudioBuffer buffer) : IAudioSource
    {
        public int CallCount { get; private set; }

        public Task<AudioBuffer> ReadAudioAsync(
            string path,
            int sampleRate,
            int channelCount,
            double startSeconds = 0,
            double? durationSeconds = null,
            CancellationToken cancellationToken = default)
        {
            CallCount++;
            return Task.FromResult(buffer);
        }
    }

    private sealed class MapAudioSource(Dictionary<string, AudioBuffer> buffers) : IAudioSource
    {
        public int ReadCount { get; private set; }

        public Task<AudioBuffer> ReadAudioAsync(
            string path,
            int sampleRate,
            int channelCount,
            double startSeconds = 0,
            double? durationSeconds = null,
            CancellationToken cancellationToken = default)
        {
            ReadCount++;
            var src = buffers[path];
            var startFrame = Math.Max(0, (int)Math.Round(startSeconds * src.SampleRate));
            var avail = Math.Max(0, src.SampleFrameCount - startFrame);
            var want = durationSeconds.HasValue
                ? Math.Min(avail, (int)Math.Round(durationSeconds.Value * src.SampleRate))
                : avail;
            var slice = new float[want * src.ChannelCount];
            Array.Copy(src.Samples, startFrame * src.ChannelCount, slice, 0, slice.Length);
            return Task.FromResult(new AudioBuffer(slice, src.SampleRate, src.ChannelCount));
        }
    }
}
