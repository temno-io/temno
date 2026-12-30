using Temno.Core.Export;
using Temno.Core.Models;
using Temno.Media.Export;
using Xunit;

namespace Temno.Core.Tests;

public sealed class ExportStreamVerifierTests
{
    private static readonly ExportRange Range = new(17, 47);
    private static readonly Timeline Timeline = new() { Fps = 30, Width = 160, Height = 90 };

    private static Task<ExportVideoProof> Verify(string file, ExportPreset preset, ExportAudioSettings? audio = null)
        => ExportStreamVerifier.VerifyAsync(file, Timeline, preset, Range, audio, CancellationToken.None);

    private static Task Encode(string path, string rate, string encoder, string pattern = "testsrc2")
        => FfmpegFixture.RunAsync("-v", "error", "-f", "lavfi", "-i", $"{pattern}=size=160x90:rate={rate}:duration=1",
            "-vf", "setparams=color_primaries=bt709:color_trc=bt709:colorspace=bt709:range=tv",
            "-c:v", encoder, "-pix_fmt", encoder == "libx264" ? "yuv420p" : "yuv422p10le",
            "-color_primaries", "bt709", "-color_trc", "bt709", "-colorspace", "bt709", "-color_range", "tv", path);

    [Theory]
    [InlineData("libx264", "30", 30, 44100, "aac", ".mp4")]
    [InlineData("libx264", "24000/1001", 24, 48000, "aac", ".mp4")]
    [InlineData("prores_ks", "30", 30, 44100, "pcm_s24le", ".mov")]
    public async Task StreamCopy_PreservesAllPicturePacketsAndTimesThroughMux(
        string encoder, string rate, int frames, int hz, string codec, string extension)
    {
        if (!FfmpegFixture.IsAvailable) return;
        var directory = FfmpegFixture.CreateTempDirectory();
        try
        {
            var preset = new ExportPreset
            {
                Codec = encoder == "libx264" ? VideoCodec.H264 : VideoCodec.ProRes,
                CustomFps = rate == "30" ? null : 23.976,
            };
            var audio = new ExportAudioSettings { SampleRate = hz, Channels = 1, Codec = codec };
            var picture = Path.Combine(directory, "render only" + extension);
            var result = Path.Combine(directory, "final output" + extension);
            await Encode(picture, rate, encoder);
            var original = await Verify(picture, preset);
            Assert.Equal(frames, original.Frames);
            Assert.Equal(64, original.PacketSha256.Length);
            await FfmpegFixture.RunAsync("-v", "error", "-i", picture, "-f", "lavfi", "-i",
                $"sine=frequency=440:sample_rate={hz}:duration=1", "-c:v", "copy", "-c:a", codec, result);
            Assert.Equal(original, await Verify(result, preset, audio));
            await Assert.ThrowsAsync<InvalidOperationException>(() => Verify(result, preset, audio with { Channels = 2 }));
            await Assert.ThrowsAsync<InvalidOperationException>(() => Verify(result, preset));
            await Assert.ThrowsAsync<InvalidOperationException>(() => Verify(picture, preset, audio));
        }
        finally { FfmpegFixture.DeleteTempDirectory(directory); }
    }

    [Fact]
    public async Task Proof_DistinguishesSameLengthReplacementAndRejectsDamagedOrMistimedMovies()
    {
        if (!FfmpegFixture.IsAvailable) return;
        var directory = FfmpegFixture.CreateTempDirectory();
        try
        {
            var preset = new ExportPreset();
            var source = Path.Combine(directory, "source.mp4");
            var other = Path.Combine(directory, "other.mp4");
            await Encode(source, "30", "libx264");
            await Encode(other, "30", "libx264", "color");
            Assert.NotEqual((await Verify(source, preset)).PacketSha256, (await Verify(other, preset)).PacketSha256);
            await Assert.ThrowsAsync<InvalidOperationException>(() => Verify(source, new() { CustomFps = 25 }));
            await Assert.ThrowsAsync<InvalidOperationException>(() => Verify(source, new() { Codec = VideoCodec.H265 }));
            await Assert.ThrowsAsync<InvalidOperationException>(() => Verify(source, new() { CustomWidth = 80, CustomHeight = 80 }));
            await Assert.ThrowsAsync<InvalidOperationException>(() => ExportStreamVerifier.VerifyAsync(
                source, Timeline, preset, new(17, 48), null, CancellationToken.None));
            using (var file = File.OpenWrite(source)) file.SetLength(file.Length / 2);
            await Assert.ThrowsAsync<InvalidOperationException>(() => Verify(source, preset));
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => ExportStreamVerifier.VerifyAsync(
                other, Timeline, preset, Range, null, new CancellationToken(canceled: true)));
        }
        finally { FfmpegFixture.DeleteTempDirectory(directory); }
    }

    [Theory]
    [InlineData("0.5", false)]
    [InlineData("1", true)]
    public async Task Delivery_RefusesShortOrDuplicatedAudio(string duration, bool duplicate)
    {
        if (!FfmpegFixture.IsAvailable) return;
        var directory = FfmpegFixture.CreateTempDirectory();
        try
        {
            var picture = Path.Combine(directory, "picture.mp4");
            var result = Path.Combine(directory, "delivery.mp4");
            await Encode(picture, "30", "libx264");
            var maps = duplicate ? "-map 0:v -map 1:a -map 1:a" : "-map 0:v -map 1:a";
            await FfmpegFixture.RunAsync($"-v error -i \"{picture}\" -f lavfi -i sine=sample_rate=48000:duration={duration} " +
                $"{maps} -c:v copy -c:a aac -ac 2 \"{result}\"");
            await Assert.ThrowsAsync<InvalidOperationException>(() => Verify(result, new(), new()));
        }
        finally { FfmpegFixture.DeleteTempDirectory(directory); }
    }
}
