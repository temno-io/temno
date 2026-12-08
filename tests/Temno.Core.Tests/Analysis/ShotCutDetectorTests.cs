using System.Diagnostics;
using Temno.Core.Models;
using Temno.Media;
using Temno.Media.Analysis;
using Xunit;

namespace Temno.Core.Tests.Analysis;

public sealed class ShotCutDetectorTests : IDisposable
{
    private readonly string _tempRoot;

    public ShotCutDetectorTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), "temno-shotcut-tests-" + Guid.NewGuid().ToString("N"));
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

    [Fact]
    public void AnalyzeFrames_DetectsCleanHardCutsWithHighScore()
    {
        const double fps = 10.0;
        var frames = new List<TimestampedFrame>();
        var shotA = CreatePatternFrame(96, 64, (x, y) => (byte)(210 - (x % 32)), 30, 40);
        var shotB = CreatePatternFrame(96, 64, (x, y) => 20, (x, y) => (byte)(180 + (y % 40)), 220);
        var shotC = CreatePatternFrame(96, 64, (x, y) => (byte)(((x / 8 + y / 8) % 2 == 0) ? 230 : 25), 200, 40);

        for (var i = 0; i < 60; i++)
        {
            var frame = i < 20 ? shotA : i < 40 ? shotB : shotC;
            frames.Add(new TimestampedFrame(i / fps, frame));
        }

        var moments = ShotCutDetector.AnalyzeFrames(frames, new ShotCutDetectionOptions { IncludeFades = true });

        Assert.Equal(2, moments.Count);
        Assert.All(moments, m =>
        {
            Assert.Equal(MomentKind.ShotCut, m.Kind);
            Assert.Equal(MomentSubKinds.HardCut, m.SubKind);
            Assert.InRange(m.Score, 0.55, 1.0);
        });
        Assert.InRange(Math.Abs(moments[0].PeakSeconds - 2.0), 0.0, 0.15);
        Assert.InRange(Math.Abs(moments[1].PeakSeconds - 4.0), 0.0, 0.15);
    }

    [Fact]
    public void AnalyzeFrames_DetectsStructuralEdgeCutEvenWhenColorHistogramMatches()
    {
        // Both shots have the exact same 50% white / 50% black pixel histogram and mean color,
        // differing strictly in edge orientation (vertical bars vs horizontal bars).
        const double fps = 10.0;
        var verticalBars = CreateGrayFrame(96, 64, (x, _) => (x % 8) < 4 ? (byte)230 : (byte)25);
        var horizontalBars = CreateGrayFrame(96, 64, (_, y) => (y % 8) < 4 ? (byte)230 : (byte)25);

        var frames = new List<TimestampedFrame>();
        for (var i = 0; i < 40; i++)
            frames.Add(new TimestampedFrame(i / fps, i < 20 ? verticalBars : horizontalBars));

        var moments = ShotCutDetector.AnalyzeFrames(frames, new ShotCutDetectionOptions { IncludeFades = false });

        var cut = Assert.Single(moments);
        Assert.Equal(MomentSubKinds.HardCut, cut.SubKind);
        Assert.InRange(Math.Abs(cut.PeakSeconds - 2.0), 0.0, 0.15);
    }

    [Fact]
    public void AnalyzeFrames_RejectsSingleFrameFlashInsideSteadyScene()
    {
        const double fps = 12.0;
        var scene = CreatePatternFrame(96, 64, (x, y) => (byte)((x * 2) % 200), (x, y) => (byte)((y * 3) % 180), 90);
        var whiteFlash = CreateSolidFrame(96, 64, 255, 255, 255);

        var frames = new List<TimestampedFrame>();
        for (var i = 0; i < 48; i++)
            frames.Add(new TimestampedFrame(i / fps, i == 24 ? whiteFlash : scene));

        var moments = ShotCutDetector.AnalyzeFrames(frames, new ShotCutDetectionOptions { IncludeFades = false });

        Assert.Empty(moments);
    }

    [Fact]
    public void AnalyzeFrames_DetectsFadeOutAndFadeInAroundBlack()
    {
        const double fps = 10.0;
        var sceneA = CreatePatternFrame(96, 64, (x, y) => (byte)(((x / 6 + y / 6) % 2 == 0) ? 235 : 40), 170, 50);
        var sceneB = CreatePatternFrame(96, 64, (x, y) => 35, (x, y) => (byte)(((x / 8) % 2 == 0) ? 210 : 60), 235);
        var black = CreateSolidFrame(96, 64, 0, 0, 0);

        var frames = new List<TimestampedFrame>();
        var idx = 0;
        // 0.0 .. 1.4 s: steady scene A
        for (var i = 0; i < 15; i++) frames.Add(new TimestampedFrame(idx++ / fps, sceneA));
        // 1.5 .. 2.4 s: 1.0 s fade-out to black
        for (var i = 1; i <= 10; i++) frames.Add(new TimestampedFrame(idx++ / fps, BlendFrames(sceneA, black, i / 10.0)));
        // 2.5 .. 2.9 s: black hold
        for (var i = 0; i < 5; i++) frames.Add(new TimestampedFrame(idx++ / fps, black));
        // 3.0 .. 3.9 s: 1.0 s fade-in to scene B
        for (var i = 1; i <= 10; i++) frames.Add(new TimestampedFrame(idx++ / fps, BlendFrames(black, sceneB, i / 10.0)));
        // 4.0 .. 5.4 s: steady scene B
        for (var i = 0; i < 15; i++) frames.Add(new TimestampedFrame(idx++ / fps, sceneB));

        var withFades = ShotCutDetector.AnalyzeFrames(frames, new ShotCutDetectionOptions { IncludeFades = true });
        Assert.Contains(withFades, m => m.SubKind == MomentSubKinds.FadeOut && m.EndSeconds >= 2.0 && m.EndSeconds <= 2.7);
        Assert.Contains(withFades, m => m.SubKind == MomentSubKinds.FadeIn && m.StartSeconds >= 2.7 && m.StartSeconds <= 3.3);

        var withoutFades = ShotCutDetector.AnalyzeFrames(frames, new ShotCutDetectionOptions { IncludeFades = false });
        Assert.DoesNotContain(withoutFades, m => MomentSubKinds.IsFade(m.SubKind));
    }

    [Fact]
    public void AnalyzeFrames_DetectsCrossDissolveBetweenDistinctScenes()
    {
        const double fps = 10.0;
        var sceneA = CreatePatternFrame(96, 64, (x, _) => (byte)(x < 48 ? 235 : 30), 40, 20);
        var sceneB = CreatePatternFrame(96, 64, (_, y) => 20, (_, y) => (byte)(y < 32 ? 230 : 40), 235);

        var frames = new List<TimestampedFrame>();
        var idx = 0;
        for (var i = 0; i < 15; i++) frames.Add(new TimestampedFrame(idx++ / fps, sceneA));
        for (var i = 1; i <= 10; i++) frames.Add(new TimestampedFrame(idx++ / fps, BlendFrames(sceneA, sceneB, i / 10.0)));
        for (var i = 0; i < 15; i++) frames.Add(new TimestampedFrame(idx++ / fps, sceneB));

        var moments = ShotCutDetector.AnalyzeFrames(frames, new ShotCutDetectionOptions { IncludeFades = true });

        var dissolve = Assert.Single(moments, m => m.SubKind == MomentSubKinds.Dissolve);
        Assert.Equal(MomentKind.ShotCut, dissolve.Kind);
        Assert.True(dissolve.EndSeconds > dissolve.StartSeconds);
        Assert.InRange(dissolve.StartSeconds, 1.2, 1.8);
        Assert.InRange(dissolve.EndSeconds, 2.2, 2.8);
        Assert.InRange(dissolve.Score, 0.45, 1.0);
    }

    [Fact]
    public void FfmpegScdetCrossCheck_ParsesOutputAndComputesPrecisionRecall()
    {
        const string sampleStderr = """
            [Parsed_scdet_0 @ 000001] lavfi.scd.score: 28.450, lavfi.scd.time: 2.000
            [Parsed_scdet_0 @ 000001] lavfi.scd.score: 41.120, lavfi.scd.time: 5.040
            [Parsed_scdet_0 @ 000001] lavfi.scd.score: 19.800, lavfi.scd.time: 8.000
            """;

        var parsed = FfmpegScdetCrossCheck.ParseOutput(sampleStderr);
        Assert.Equal(3, parsed.Count);
        Assert.Equal(2.0, parsed[0].TimeSeconds, 3);
        Assert.Equal(28.45, parsed[0].Score, 3);

        var detected = new[]
        {
            new DetectedMoment(2.05, 2.05, 2.05, 0.91, MomentKind.ShotCut, MomentSubKinds.HardCut),
            new DetectedMoment(5.00, 5.00, 5.00, 0.88, MomentKind.ShotCut, MomentSubKinds.HardCut),
            new DetectedMoment(6.50, 7.20, 7.20, 0.72, MomentKind.ShotCut, MomentSubKinds.FadeOut),
            new DetectedMoment(9.50, 9.50, 9.50, 0.65, MomentKind.ShotCut, MomentSubKinds.HardCut),
        };

        var report = FfmpegScdetCrossCheck.Compare(detected, parsed, toleranceSeconds: 0.5, hardCutsOnly: true);
        Assert.Equal(3, report.ReferenceCount);
        Assert.Equal(3, report.DetectedCount); // fade excluded when hardCutsOnly=true
        Assert.Equal(2, report.MatchedCount);
        Assert.Equal(2.0 / 3.0, report.Precision, 4);
        Assert.Equal(2.0 / 3.0, report.Recall, 4);
        Assert.Single(report.MissedReferenceTimes, 8.0);
        Assert.Single(report.ExtraDetectedTimes, 9.5);
    }

    [Fact]
    public async Task DetectAsync_RealFfmpegFixture_CrossChecksWithScdetAndCachesSecondRun()
    {
        var videoPath = Path.Combine(_tempRoot, "edited-cuts.mp4");
        await CreateSyntheticEditedVideoAsync(videoPath);

        var cache = new MomentAnalysisCache(Path.Combine(_tempRoot, "cache"));
        var spyProbe = new CountingMediaProbe(new FfmpegMediaProbe());
        var detector = new ShotCutDetector(cache, spyProbe);

        var progressReports = new List<double>();
        var progress = new SynchronousProgress<double>(v => progressReports.Add(v));

        var first = await detector.DetectAsync(
            videoPath,
            mediaRef: "fixture-cuts",
            options: new ShotCutDetectionOptions { SampleFps = 12.0, IncludeFades = true },
            progress: progress);

        Assert.False(first.FromCache);
        Assert.Equal("fixture-cuts", first.MediaRef);
        Assert.Equal(MomentKind.ShotCut, first.Kind);
        Assert.Equal(ShotCutDetector.DetectorVersion, first.DetectorVersion);
        Assert.Equal(1, spyProbe.CallCount);
        Assert.NotEmpty(progressReports);
        Assert.Equal(1.0, progressReports[^1]);

        // Cross-check against FFmpeg's own scdet filter.
        var scdetCuts = await FfmpegScdetCrossCheck.DetectAsync(videoPath, scdetThreshold: 10.0);
        Assert.True(scdetCuts.Count >= 3, $"Expected >= 3 scdet cuts, found {scdetCuts.Count}.");

        var comparison = FfmpegScdetCrossCheck.Compare(first.Moments, scdetCuts, toleranceSeconds: 0.5, hardCutsOnly: true);
        Assert.True(comparison.Recall >= 0.90, $"Recall {comparison.Recall:P1} < 90% (missed: {string.Join(", ", comparison.MissedReferenceTimes)}).");
        Assert.True(comparison.Precision >= 0.90, $"Precision {comparison.Precision:P1} < 90% (extra: {string.Join(", ", comparison.ExtraDetectedTimes)}).");

        // Second run must serve straight from disk cache with zero probe/decode work.
        var second = await detector.DetectAsync(
            videoPath,
            mediaRef: "fixture-cuts",
            options: new ShotCutDetectionOptions { SampleFps = 12.0, IncludeFades = true });

        Assert.True(second.FromCache);
        Assert.Equal(1, spyProbe.CallCount);
        Assert.Equal(first.Moments.Count, second.Moments.Count);
        for (var i = 0; i < first.Moments.Count; i++)
            Assert.Equal(first.Moments[i], second.Moments[i]);
    }

    [Fact]
    public async Task DetectTimelineAsync_MapsClipTrimAndOffsetToTimelineClockAndCaches()
    {
        var videoPath = Path.Combine(_tempRoot, "timeline-cuts.mp4");
        await CreateSyntheticEditedVideoAsync(videoPath);

        var timeline = new Timeline { Id = "tl-cuts", Fps = 30 };
        var videoTrack = new Track { Type = ClipType.video };
        // Place clip starting at 3.0 s (frame 90), trimmed 1.0 s into source (frame 30), lasting 5.0 s (150 frames).
        // Source hard cuts at 2.0 s and 4.0 s map to timeline 4.0 s and 6.0 s.
        videoTrack.Clips.Add(new Clip
        {
            Id = "clip-1",
            MediaRef = "media-cuts",
            MediaType = ClipType.video,
            StartFrame = 90,
            DurationFrames = 150,
            TrimStartFrame = 30,
            Speed = 1.0,
            Enabled = true,
        });
        timeline.Tracks.Add(videoTrack);

        var cache = new MomentAnalysisCache(Path.Combine(_tempRoot, "tl-cache"));
        var detector = new ShotCutDetector(cache);

        var first = await detector.DetectTimelineAsync(
            timeline,
            mediaRef => mediaRef == "media-cuts" ? videoPath : null,
            new ShotCutDetectionOptions { SampleFps = 12.0, IncludeFades = false });

        Assert.False(first.FromCache);
        Assert.Equal("tl-cuts", first.MediaRef);
        Assert.Contains(first.Moments, m => m.SubKind == MomentSubKinds.HardCut && m.TrackIndex == 0 && Math.Abs(m.PeakSeconds - 4.0) <= 0.4);
        Assert.Contains(first.Moments, m => m.SubKind == MomentSubKinds.HardCut && m.TrackIndex == 0 && Math.Abs(m.PeakSeconds - 6.0) <= 0.4);

        var second = await detector.DetectTimelineAsync(
            timeline,
            mediaRef => mediaRef == "media-cuts" ? videoPath : null,
            new ShotCutDetectionOptions { SampleFps = 12.0, IncludeFades = false });

        Assert.True(second.FromCache);
        Assert.Equal(first.Moments.Count, second.Moments.Count);
    }

    [Fact]
    public void AnalyzeFrames_AdaptiveThresholdIgnoresSteadyMotionWhileCatchingRealCut()
    {
        const double fps = 12.0;
        var frames = new List<TimestampedFrame>();
        // 0..3.0 s: slowly panning vertical gradient (steady motion, no shot cut).
        for (var i = 0; i < 36; i++)
        {
            var shift = i * 2;
            var frame = CreatePatternFrame(
                96,
                64,
                (x, _) => (byte)(((x + shift) * 3) % 240),
                (_, y) => (byte)(60 + (y * 2) % 120),
                110);
            frames.Add(new TimestampedFrame(i / fps, frame));
        }

        // 3.0..6.0 s: hard cut to completely different scene (warm diagonal checkerboard).
        for (var i = 36; i < 72; i++)
        {
            var shift = (i - 36) * 2;
            var frame = CreatePatternFrame(
                96,
                64,
                (x, y) => (byte)((((x + shift) / 10 + y / 10) % 2 == 0) ? 240 : 40),
                (_, _) => 185,
                25);
            frames.Add(new TimestampedFrame(i / fps, frame));
        }

        var moments = ShotCutDetector.AnalyzeFrames(frames, new ShotCutDetectionOptions { IncludeFades = false });

        var cut = Assert.Single(moments);
        Assert.Equal(MomentSubKinds.HardCut, cut.SubKind);
        Assert.InRange(Math.Abs(cut.PeakSeconds - 3.0), 0.0, 0.2);
    }

    [Fact]
    public async Task DetectAsync_RealFfmpegFadeFixture_DetectsFadeInAndFadeOut()
    {
        var fadePath = Path.Combine(_tempRoot, "fades.mp4");
        var ffmpeg = FFmpegResolver.GetFFmpegPath();
        const string filter =
            "testsrc2=s=320x180:d=5:r=24,fade=t=in:st=0:d=1.0,fade=t=out:st=3.8:d=1.0,format=yuv420p[v]";

        var startInfo = new ProcessStartInfo(ffmpeg)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardError = true,
        };
        foreach (var arg in new[] { "-y", "-hide_banner", "-loglevel", "error", "-filter_complex", filter, "-map", "[v]", "-c:v", "libx264", "-preset", "ultrafast", fadePath })
            startInfo.ArgumentList.Add(arg);

        using var process = Process.Start(startInfo) ?? throw new InvalidOperationException("Failed to start ffmpeg.");
        var stderr = await process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();
        Assert.True(process.ExitCode == 0, $"FFmpeg fade fixture failed ({process.ExitCode}): {stderr}");

        var cache = new MomentAnalysisCache(Path.Combine(_tempRoot, "fade-cache"));
        var detector = new ShotCutDetector(cache);
        var result = await detector.DetectAsync(fadePath, "fade-fixture", new ShotCutDetectionOptions { IncludeFades = true });

        Assert.Contains(result.Moments, m => m.SubKind == MomentSubKinds.FadeIn && m.StartSeconds <= 0.5);
        Assert.Contains(result.Moments, m => m.SubKind == MomentSubKinds.FadeOut && m.EndSeconds >= 4.2);
    }

    [Fact]
    public void AnalyzeFrames_HonorsCancellationMaxResultsAndOptionValidation()
    {
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        var frameA = CreateSolidFrame(32, 32, 220, 20, 20);
        var frameB = CreateSolidFrame(32, 32, 20, 20, 220);
        var frames = new[]
        {
            new TimestampedFrame(0.0, frameA),
            new TimestampedFrame(0.5, frameB),
        };

        Assert.Throws<OperationCanceledException>(() =>
            ShotCutDetector.AnalyzeFrames(frames, cancellationToken: cts.Token));

        Assert.Throws<ArgumentOutOfRangeException>(() => new ShotCutDetectionOptions { Sensitivity = 1.5 }.Validate());
        Assert.Throws<ArgumentOutOfRangeException>(() => new ShotCutDetectionOptions { Threshold = 0.01 }.Validate());
        Assert.Throws<ArgumentOutOfRangeException>(() => new ShotCutDetectionOptions { MaxResults = 0 }.Validate());
        Assert.Throws<ArgumentOutOfRangeException>(() => new ShotCutDetectionOptions { SampleFps = 0.2 }.Validate());
    }

    private static async Task CreateSyntheticEditedVideoAsync(string outputPath)
    {
        var ffmpeg = FFmpegResolver.GetFFmpegPath();
        // 4 distinct visual patterns, 2 seconds each -> 3 hard cuts at t = 2.0 s, 4.0 s, 6.0 s.
        const string filter =
            "color=c=0xCC2222:s=320x180:d=2:r=24[v0];" +
            "testsrc2=s=320x180:d=2:r=24[v1];" +
            "smptebars=s=320x180:d=2:r=24[v2];" +
            "mandelbrot=s=320x180:r=24:end_pts=48,trim=duration=2,setpts=PTS-STARTPTS[v3];" +
            "[v0][v1][v2][v3]concat=n=4:v=1:a=0,format=yuv420p[v]";

        var startInfo = new ProcessStartInfo(ffmpeg)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardError = true,
        };
        foreach (var arg in new[] { "-y", "-hide_banner", "-loglevel", "error", "-filter_complex", filter, "-map", "[v]", "-c:v", "libx264", "-preset", "ultrafast", "-g", "12", outputPath })
            startInfo.ArgumentList.Add(arg);

        using var process = Process.Start(startInfo) ?? throw new InvalidOperationException("Failed to start ffmpeg.");
        var stderr = await process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();
        Assert.True(process.ExitCode == 0, $"FFmpeg fixture generation failed ({process.ExitCode}): {stderr}");
    }

    private static VideoFrame CreateSolidFrame(int width, int height, byte r, byte g, byte b)
        => CreatePatternFrame(width, height, (_, _) => r, (_, _) => g, b);

    private static VideoFrame CreateGrayFrame(int width, int height, Func<int, int, byte> gray)
        => CreatePatternFrame(width, height, gray, gray, gray);

    private static VideoFrame CreatePatternFrame(int width, int height, Func<int, int, byte> red, byte green, byte blue)
        => CreatePatternFrame(width, height, red, (_, _) => green, (_, _) => blue);

    private static VideoFrame CreatePatternFrame(int width, int height, Func<int, int, byte> red, Func<int, int, byte> green, byte blue)
        => CreatePatternFrame(width, height, red, green, (_, _) => blue);

    private static VideoFrame CreatePatternFrame(
        int width,
        int height,
        Func<int, int, byte> red,
        Func<int, int, byte> green,
        Func<int, int, byte> blue)
    {
        var data = new byte[width * height * 4];
        for (var y = 0; y < height; y++)
        {
            for (var x = 0; x < width; x++)
            {
                var p = (y * width + x) * 4;
                data[p] = red(x, y);
                data[p + 1] = green(x, y);
                data[p + 2] = blue(x, y);
                data[p + 3] = 255;
            }
        }

        return new VideoFrame(width, height, data, "rgba");
    }

    private static VideoFrame BlendFrames(VideoFrame a, VideoFrame b, double alpha)
    {
        var data = new byte[a.Data.Length];
        for (var i = 0; i < data.Length; i += 4)
        {
            data[i] = (byte)Math.Clamp(Math.Round(a.Data[i] * (1.0 - alpha) + b.Data[i] * alpha), 0, 255);
            data[i + 1] = (byte)Math.Clamp(Math.Round(a.Data[i + 1] * (1.0 - alpha) + b.Data[i + 1] * alpha), 0, 255);
            data[i + 2] = (byte)Math.Clamp(Math.Round(a.Data[i + 2] * (1.0 - alpha) + b.Data[i + 2] * alpha), 0, 255);
            data[i + 3] = 255;
        }

        return new VideoFrame(a.Width, a.Height, data, a.PixelFormat);
    }

    private sealed class CountingMediaProbe(IMediaProbe inner) : IMediaProbe
    {
        public int CallCount { get; private set; }

        public Task<MediaProbeResult> ProbeAsync(string path, CancellationToken cancellationToken = default)
        {
            CallCount++;
            return inner.ProbeAsync(path, cancellationToken);
        }
    }

    private sealed class SynchronousProgress<T>(Action<T> callback) : IProgress<T>
    {
        public void Report(T value) => callback(value);
    }
}
