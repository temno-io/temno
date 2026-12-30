using Temno.Core.Models;
using Temno.Media;
using Xunit;

namespace Temno.Core.Tests;

public sealed class Nv12PreviewTests
{
    private static MediaProbeResult Native => new(3, 1920, 1080, 60, false, true, "h264")
    {
        VideoPixelFormat = "yuv420p",
        VideoFieldOrder = "progressive",
        VideoColorRange = "tv",
    };

    [Theory]
    [InlineData(true, false, "1")]
    [InlineData(true, true, "1")]
    [InlineData(false, false, "6")]
    [InlineData(false, true, "12")]
    public void PreviewCapsDecoderAndRawWriterOnOppositeSidesOfInput(bool hardware, bool largeDownscale, string decodeThreads)
    {
        var args = new List<string>();
        FfmpegPlaybackDecoder.AppendVideoArguments(args, "clip.mp4", "format=bgra", "bgra", hardware, preview: true, largeDownscale);
        var input = args.IndexOf("-i");
        Assert.True(input > 0);
        Assert.Equal(["-threads:v", decodeThreads, "-filter_threads", "2"], args.GetRange(input - 4, 4));
        Assert.Equal(hardware, args.Contains("-hwaccel"));
        Assert.Equal(["-i", "clip.mp4", "-map", "0:v:0", "-an", "-vf", "format=bgra",
            "-pix_fmt", "bgra", "-threads:v", "1"], args.Skip(input));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ExportAndAnalysisKeepAutomaticThreadSelection(bool hardware)
    {
        var args = new List<string>();
        FfmpegPlaybackDecoder.AppendVideoArguments(args, "clip.mp4", "format=rgba", "rgba", hardware, preview: false, largeDownscale: true);
        Assert.DoesNotContain("-threads:v", args);
        Assert.DoesNotContain("-filter_threads", args);
        Assert.Equal(hardware, args.Contains("-hwaccel"));
        Assert.Equal(["-i", "clip.mp4", "-map", "0:v:0", "-an", "-vf", "format=rgba",
            "-pix_fmt", "rgba"], args.Skip(args.IndexOf("-i")));
    }

    [Theory]
    [InlineData("tv")]
    [InlineData("unknown")]
    [InlineData(null)]
    public void NativeProgressiveEightBitSourcesCanUseThePreviewPath(string? range)
        => Assert.True(FfmpegPlaybackDecoder.CanPreviewViaNv12(Native with { VideoColorRange = range }, 1920, 1080));

    [Theory]
    [InlineData(2560, 592, 60, 4, true)]
    [InlineData(2560, 1440, 60, 16, true)]
    [InlineData(2560, 1440, 60, 8, false)]
    [InlineData(2560, 1440, 120, 32, false)]
    [InlineData(3840, 2160, 30, 32, false)]
    public void LargerDecodesRespectPixelRateAndProcessorBudget(int width, int height, int fps, int processors, bool expected)
    {
        var info = Native with { Width = width, Height = height, Fps = fps };
        Assert.Equal(expected, FfmpegPlaybackDecoder.CanPreviewViaNv12(info, width, height, processors));
    }

    [Fact]
    public void NoConversionForUnknownOrIncompatibleSources()
    {
        MediaProbeResult?[] inputs =
        [
            null, Native with { HasVideo = false }, Native with { VideoCodecName = "hevc" },
            Native with { VideoPixelFormat = null }, Native with { VideoFieldOrder = null },
            Native with { VideoPixelFormat = "yuv420p10le" }, Native with { VideoPixelFormat = "yuv422p" },
            Native with { VideoPixelFormat = "yuv444p" }, Native with { VideoPixelFormat = "yuva420p" },
            Native with { VideoPixelFormat = "yuvj420p" }, Native with { VideoColorRange = "pc" },
            Native with { VideoFieldOrder = "tt" }, Native with { VideoFieldOrder = "unknown" },
            Native with { SampleAspect = 1.25 }, Native with { Rotation = 180 },
            Native with { DecodedWidth = 1440 }, Native with { DecodedHeight = 720 },
        ];
        foreach (var info in inputs)
            Assert.False(FfmpegPlaybackDecoder.CanPreviewViaNv12(info, 1920, 1080));
    }

    [Theory]
    [InlineData(3840, 2160, 3840, 2160)]
    [InlineData(1920, 1080, 1280, 720)]
    [InlineData(320, 180, 640, 360)]
    [InlineData(1919, 1080, 1919, 1080)]
    [InlineData(1280, 719, 1280, 719)]
    [InlineData(0, 0, 0, 0)]
    public void ScalingOrOutOfBudgetRasterKeepsTheNormalPath(int sw, int sh, int width, int height)
        => Assert.False(FfmpegPlaybackDecoder.CanPreviewViaNv12(Native with { Width = sw, Height = sh }, width, height));

    [Fact]
    public async Task PreferredPreviewMatchesEightContiguousReferenceFramesAfterASeek()
    {
        if (!OperatingSystem.IsWindows() || !FfmpegFixture.IsAvailable) return;
        var directory = FfmpegFixture.CreateTempDirectory();
        try
        {
            const int width = 320, height = 180, first = 66;
            var path = Path.Combine(directory, "chroma.mp4");
            var raw = Path.Combine(directory, "reference.bgra");
            await FfmpegFixture.RunAsync("-v", "error", "-f", "lavfi", "-i", "testsrc2=s=320x180:r=60:d=2",
                "-c:v", "libx264", "-g", "30", "-pix_fmt", "yuv420p", "-color_range", "tv", path);
            var info = await new FfmpegMediaProbe().ProbeAsync(path);
            Assert.True(FfmpegPlaybackDecoder.CanPreviewViaNv12(info, width, height));
            // Full decode from zero gives an independent reference for both frame index and
            // the conversion from the 8-bit layout supplied by the hardware decoder.
            await FfmpegFixture.RunAsync("-v", "error", "-i", path, "-map", "0:v:0", "-an",
                "-vf", $"trim=start_frame={first},setpts=PTS-STARTPTS,format=nv12,format=bgra",
                "-frames:v", "8", "-f", "rawvideo", raw);
            var reference = await File.ReadAllBytesAsync(raw);
            Assert.Equal(width * height * 4 * 8, reference.Length);
            var pool = new FrameBufferPool();
            using var preview = await FfmpegPlaybackDecoder.StartPreviewAsync(path, first / 60d, new FrameRate(60),
                width, height, width, height, default, true, false, pool, info);
            Assert.True(preview.UsedCpuNv12);
            for (var i = 0; i < 8; i++)
            {
                using var frame = await preview.ReadFrameAsync();
                Assert.Equal("bgra", frame.PixelFormat);
                Assert.True(reference.AsSpan(i * preview.FrameSize, preview.FrameSize).SequenceEqual(frame.Data),
                    $"Preview picture {first + i} differs from the full reference decode.");
            }

            using var software = await FfmpegPlaybackDecoder.StartPreviewAsync(path, 0, new FrameRate(60),
                width, height, width, height, default, false, false, pool, info);
            Assert.False(software.UsedCpuNv12);
            using var normal = await FfmpegPlaybackDecoder.StartAsync(path, 0, 60,
                width, height, width, height, preferHardware: true, sourceInfo: info);
            Assert.False(normal.UsedCpuNv12);
        }
        finally { FfmpegFixture.DeleteTempDirectory(directory); }
    }
}
