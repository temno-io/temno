using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using Temno.Core.IO;
using Temno.Core.Models;
using Temno.Media;
using Temno.Media.Audio;
using Temno.Media.Compositing;
using Temno.Media.Export;
using Xunit;

namespace Temno.Core.Tests;

public sealed partial class ExportAudioTests
{
    [Theory]
    [InlineData("sine", -14, 48000, 2)]
    [InlineData("pink", -23, 44100, 1)]
    [InlineData("speech-music", -16, 48000, 2)]
    public async Task Master_MeterAndEncodedFileMeetDeliveryTarget(string fixture, int target, int rate, int channels)
    {
        if (!IsFfmpegAvailable()) return;
        var dir = CreateTempDirectory();
        try
        {
            var wav = Path.Combine(dir, "mix.wav");
            var speech = Path.Combine(AppContext.BaseDirectory, "Fixtures", "Audio", "spoken-line.flac");
            var source = fixture switch
            {
                "pink" => "-f lavfi -i anoisesrc=color=pink:seed=717:amplitude=0.3:r=48000",
                "speech-music" => $"-i \"{speech}\" -f lavfi -i \"aevalsrc=0.07*(sin(2*PI*220*t)+sin(2*PI*277*t)+sin(2*PI*330*t)):s=48000\" -filter_complex amix=inputs=2:normalize=0",
                _ => "-f lavfi -i sine=frequency=997:sample_rate=48000",
            };
            await RunFfmpegAsync($"-y {source} -t 2 -ar {rate} -ac {channels} -c:a pcm_f32le \"{wav}\"");
            var settings = new ExportAudioSettings { TargetLufs = target, SampleRate = rate, Channels = channels, BitrateKbps = 192 };
            var ffmpeg = FFmpegResolver.GetFFmpegPath();
            var measured = await ExportAudioMaster.MeasureAsync(ffmpeg, settings, wav, null, default);
            var reference = await Oracle(wav);
            Assert.InRange(Math.Abs(measured.IntegratedLufs!.Value - reference.I), 0, 0.1 + 1e-10);
            Assert.InRange(Math.Abs(measured.TruePeakDbtp!.Value - reference.Peak), 0, 0.1 + 1e-10);

            var independentLog = await Capture(ffmpeg,
                $"-hide_banner -nostats -i \"{wav}\" -map 0:a:0 -af loudnorm=print_format=json -f null -");
            var independentI = double.Parse(Regex.Match(independentLog, "\"input_i\"\\s*:\\s*\"([-\\d.]+)\"").Groups[1].Value, CultureInfo.InvariantCulture);
            Assert.InRange(Math.Abs(measured.IntegratedLufs.Value - independentI), 0, 0.1 + 1e-10);
            output.WriteLine($"Independent integrated reading (loudnorm): {independentI} LUFS.");
            var file = Path.Combine(dir, "delivery.mp4");
            var timeline = AudioTimeline(0, 40);
            using var exporter = ExporterFor(wav);
            await exporter.ExportAsync(timeline, new ExportPreset("delivery") { Audio = settings }, file);
            var actual = await Oracle(file);
            var probe = await ProbeAudio(file);
            Assert.Equal("aac", probe.GetProperty("codec_name").GetString());
            Assert.Equal(rate.ToString(), probe.GetProperty("sample_rate").GetString());
            Assert.Equal(channels, probe.GetProperty("channels").GetInt32());
            var bitrate = int.Parse(probe.GetProperty("bit_rate").GetString()!);
            if (fixture == "pink") Assert.InRange(bitrate, 170000, 205000);
            Assert.InRange(actual.I, target - 0.5, target + 0.5);
            Assert.True(actual.Peak <= -1);
            Assert.InRange(Math.Abs(exporter.LastAudioMeasurement!.TruePeakDbtp!.Value - actual.Peak), 0, 0.1 + 1e-10);
            output.WriteLine($"{fixture}: input {measured.IntegratedLufs:F1}/{measured.TruePeakDbtp:F3}; ebur128 {reference.I}/{reference.Peak}; output {actual.I} LUFS, {actual.Peak} dBTP; AAC {bitrate} bps, {rate} Hz, {channels} ch.");
        }
        finally { TryDelete(dir); }
    }

    [Theory]
    [InlineData(128)]
    [InlineData(192)]
    [InlineData(256)]
    [InlineData(320)]
    public async Task Master_AacStereoBitrateReachesTheFile(int kbps)
    {
        if (!IsFfmpegAvailable()) return;
        var dir = CreateTempDirectory();
        try
        {
            var wav = Path.Combine(dir, "noise.wav");
            await RunFfmpegAsync($"-y -f lavfi -i anoisesrc=r=48000:d=2:a=0.18:seed=31 -f lavfi -i anoisesrc=r=48000:d=2:a=0.18:seed=19 -filter_complex amerge -c:a pcm_f32le \"{wav}\"");
            var file = Path.Combine(dir, "delivery.mp4");
            using var exporter = ExporterFor(wav);
            await exporter.ExportAsync(AudioTimeline(0, 40), new ExportPreset("delivery") { Audio = new() { BitrateKbps = kbps } }, file);
            var probe = await ProbeAudio(file);
            var bitrate = int.Parse(probe.GetProperty("bit_rate").GetString()!);
            Assert.InRange(bitrate, kbps * 950, kbps * 1050);
            output.WriteLine($"AAC stereo requested {kbps} kbps, ffprobe {bitrate} bps.");
        }
        finally { TryDelete(dir); }
    }

    [Fact]
    public async Task Master_QuietPcmPassesAtUnityWithDefaultLimiter()
    {
        if (!IsFfmpegAvailable()) return;
        var dir = CreateTempDirectory();
        try
        {
            var wav = Path.Combine(dir, "tone.wav");
            await RunFfmpegAsync($"-y -f lavfi -i sine=frequency=997:sample_rate=48000:duration=2 -ac 2 -c:a pcm_f32le \"{wav}\"");
            var file = Path.Combine(dir, "unity.mov");
            using var exporter = ExporterFor(wav);
            await exporter.ExportAsync(AudioTimeline(0, 40), new ExportPreset("unity") { Audio = new() { Codec = "pcm_s24le" } }, file);
            var source = new FfmpegAudioSource();
            var original = (await source.ReadAudioAsync(wav, 48000, 2)).Samples;
            var delivered = (await source.ReadAudioAsync(file, 48000, 2)).Samples;
            Assert.Equal(original.Length, delivered.Length);
            var error = original.Zip(delivered, (a, b) => Math.Abs(a - b)).Max();
            Assert.InRange(error, 0, 1.0 / 8388608);
            output.WriteLine($"Quiet PCM unity: max sample error {error:G4} (one 24-bit LSB or less).");
        }
        finally { TryDelete(dir); }
    }

    [Fact]
    public async Task Master_HotThreeTrackPcmHasNoClipsOrChunkSeam()
    {
        if (!IsFfmpegAvailable()) return;
        var dir = CreateTempDirectory();
        try
        {
            var wav = Path.Combine(dir, "hot.wav");
            await RunFfmpegAsync($"-y -f lavfi -i \"aevalsrc=0.55*sin(2*PI*400*t)|0.55*sin(2*PI*400*t):s=48000:d=2\" -c:a pcm_f32le \"{wav}\"");
            var timeline = AudioTimeline(0, 40);
            foreach (var name in new[] { "commentary", "music" })
            {
                var lane = AudioTimeline(0, 40).Tracks[1];
                lane.Id = name;
                lane.Clips[0].Id = name;
                timeline.Tracks.Add(lane);
            }
            var source = new FfmpegAudioSource();
            var samples = (await source.ReadAudioAsync(wav, 48000, 2)).Samples;
            var segments = timeline.Tracks.Skip(1).Select(track => new AudioClipSegment(track.Clips[0], samples)).ToList();
            var hot = TimelineExporter.MixAudioChunk(segments, 0, 40, timeline.Rate);
            var before = hot.Count(s => Math.Abs(s) >= 1);
            Assert.True(before > 0);
            var file = Path.Combine(dir, "master.mov");
            using var exporter = ExporterFor(wav);
            await exporter.ExportAsync(timeline, new ExportPreset("master", VideoCodec.ProRes) { Audio = new() { Codec = "pcm_s24le" } }, file);
            var probe = await ProbeAudio(file);
            Assert.Equal("pcm_s24le", probe.GetProperty("codec_name").GetString());
            Assert.Equal("24", probe.GetProperty("bits_per_raw_sample").GetString());
            var decoded = (await source.ReadAudioAsync(file, 48000, 2)).Samples;
            Assert.Equal(hot.Length, decoded.Length);
            var after = decoded.Count(s => Math.Abs(s) >= 1);
            Assert.Equal(0, after);
            // At 400 Hz / 48 kHz one period is 120 samples per channel. Compare the entire join
            // with the preceding cycle, so both a level step and a repeated/dropped sample fail.
            var seamError = Enumerable.Range(96000 - 120, 240).Max(i => Math.Abs(decoded[i] - decoded[i - 240]));
            Assert.InRange(seamError, 0, 0.00005);
            var measured = await Oracle(file);
            Assert.InRange(measured.Peak, -1.3, -1);
            output.WriteLine($"Hot three-track master: {before} clipped samples before, {after} after; max join error {seamError:G4}; {measured.Peak} dBTP; {decoded.Length / 2} frames, 24-bit PCM.");
        }
        finally { TryDelete(dir); }
    }

    [Fact]
    public async Task Master_AbsoluteGateCanReportMinusSeventyAsAMeasurement()
    {
        if (!IsFfmpegAvailable()) return;
        var dir = CreateTempDirectory();
        try
        {
            var file = Path.Combine(dir, "near-gate.wav");
            await RunFfmpegAsync($"-y -f lavfi -i sine=frequency=997:sample_rate=48000:duration=2 -af volume=-48.9dB -c:a pcm_f32le \"{file}\"");
            var measurement = await ExportAudioMaster.MeasureAsync(FFmpegResolver.GetFFmpegPath(),
                new ExportAudioSettings { Channels = 1 }, file, null, default);
            Assert.Equal(-70d, measurement.IntegratedLufs);
        }
        finally { TryDelete(dir); }
    }

    [Theory]
    [InlineData(0)]
    [InlineData(0.05)]
    public async Task Master_SubGateProgramRetainsFinitePeakOrSilence(double amplitude)
    {
        if (!IsFfmpegAvailable()) return;
        var dir = CreateTempDirectory();
        try
        {
            var wav = Path.Combine(dir, "short.wav");
            var source = FormattableString.Invariant($"aevalsrc={amplitude}*sin(2*PI*440*t):s=48000:d=0.1");
            await RunFfmpegAsync($"-y -f lavfi -i \"{source}\" -c:a pcm_f32le \"{wav}\"");
            var measured = await ExportAudioMaster.MeasureAsync(FFmpegResolver.GetFFmpegPath(),
                new ExportAudioSettings { Channels = 1 }, wav, null, default);
            Assert.Null(measured.IntegratedLufs);
            if (amplitude == 0) Assert.Null(measured.TruePeakDbtp);
            else Assert.InRange(measured.TruePeakDbtp!.Value, -26.1, -25.9);
        }
        finally { TryDelete(dir); }
    }

    [Fact]
    public async Task InfeasibleTarget_StopsAfterFourEncodesBeforePictureAndPreservesDestination()
    {
        if (!IsFfmpegAvailable()) return;
        var dir = CreateTempDirectory();
        try
        {
            var wav = Path.Combine(dir, "impulses.wav");
            await RunFfmpegAsync($"-f lavfi -i \"aevalsrc=0.7*lt(mod(n\\,4800)\\,5):s=48000:d=2\" -ac 2 \"{wav}\"");
            var file = Path.Combine(dir, "old.mp4");
            File.WriteAllText(file, "prior file");
            var settings = new ExportAudioSettings { TargetLufs = -5, BitrateKbps = 320 };
            var attempts = new List<ExportAudioMeasurement>();
            var raw = Path.Combine(dir, "impulses.f32");
            await RunFfmpegAsync($"-i \"{wav}\" -f f32le \"{raw}\"");
            var mix = File.ReadAllBytes(raw);
            await Assert.ThrowsAsync<InvalidOperationException>(() => ExportAudioMaster.EncodeAsync(
                FFmpegResolver.GetFFmpegPath(), settings, Path.Combine(dir, "master.mov"),
                (stream, token) => stream.WriteAsync(mix, token).AsTask(), default, attempts.Add));
            Assert.Equal(4, attempts.Count);
            Assert.All(attempts, m => Assert.True(m.IntegratedLufs < -5.5));

            using var exporter = ExporterFor(wav);
            var frames = 0;
            exporter.Progress += (_, _) => frames++;
            var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
                exporter.ExportAsync(AudioTimeline(0, 40), new ExportPreset("impulses") { Audio = settings }, file));
            Assert.Contains("LUFS", error.Message);
            Assert.Contains("dBTP", error.Message);
            Assert.NotNull(exporter.LastAudioMeasurement);
            Assert.Equal(0, frames);
            Assert.Equal("prior file", File.ReadAllText(file));
        }
        finally { TryDelete(dir); }
    }

    [Fact]
    public async Task SilentMaster_HasNoInventedLoudnessOrPeaks()
    {
        if (!IsFfmpegAvailable()) return;
        var dir = CreateTempDirectory();
        try
        {
            var zero = new byte[48000 * 2 * sizeof(float)];
            var measured = await ExportAudioMaster.EncodeAsync(FFmpegResolver.GetFFmpegPath(),
                new() { TargetLufs = -14, BitrateKbps = 320 }, Path.Combine(dir, "silence.mov"),
                (stream, token) => stream.WriteAsync(zero, token).AsTask(), default);
            Assert.Null(measured.IntegratedLufs);
            Assert.Null(measured.TruePeakDbtp);
        }
        finally { TryDelete(dir); }
    }

    [Fact]
    public async Task Master_CancelledPipeReportsCancellation()
    {
        if (!IsFfmpegAvailable()) return;
        using var cts = new CancellationTokenSource();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => ExportAudioMaster.MeasureAsync(
            FFmpegResolver.GetFFmpegPath(), new(), null, (_, _) =>
            {
                cts.Cancel();
                throw new IOException("Pipe closed during cancellation.");
            }, cts.Token));
    }

    [Fact]
    public void Master_PresetDefaultsValidationAndStoreRoundTrip()
    {
        var dir = CreateTempDirectory();
        try
        {
            var old = JsonSerializer.Deserialize<ExportPreset>("""{"name":"Legacy"}""")!;
            Assert.Equal(new ExportAudioSettings(), old.Audio);
            var settings = new ExportAudioSettings { Codec = "pcm_s24le", BitrateKbps = 128, Channels = 1, SampleRate = 44100, Limiter = false, TargetLufs = -20.5 };
            var store = new PresetStore(dir);
            var original = store.SaveExportPreset("Test", VideoCodec.ProRes, ExportResolution.MatchTimeline, null, false);
            var saved = store.SaveExportPreset("Test", VideoCodec.ProRes, ExportResolution.MatchTimeline, null, false, audio: settings);
            Assert.Equal(original.Id, saved.Id);
            Assert.Equal(settings, new PresetStore(dir).GetExportPreset(saved.Id)!.Audio);
            Assert.Throws<ArgumentException>(() => settings.Validate("bad.mp4"));
            Assert.Throws<ArgumentException>(() => (settings with { TargetLufs = double.NaN }).Validate());
            Assert.Throws<ArgumentException>(() => (settings with { Channels = 6 }).Validate());
            Assert.Throws<ArgumentException>(() => (settings with { Codec = "aac", BitrateKbps = 320 }).Validate());
            Assert.Throws<ArgumentException>(() => (settings with { BitrateKbps = 130 }).Validate());
        }
        finally { TryDelete(dir); }
    }

    private static TimelineExporter ExporterFor(string wav)
    {
        var manifest = new MediaManifest
        {
            Entries = [
                new MediaManifestEntry { Id = "tone", Type = ClipType.audio, Source = MediaSource.External(wav) },
                new MediaManifestEntry { Id = "black", Type = ClipType.video, Source = MediaSource.External(wav) },
            ],
        };
        return new TimelineExporter(new CpuCompositor(), new SolidFrameSource(), new MediaResolver(() => manifest, () => null));
    }

    private static async Task<(double I, double Peak)> Oracle(string path)
    {
        var log = await Capture(FFmpegResolver.GetFFmpegPath(), $"-hide_banner -nostats -i \"{path}\" -map 0:a:0 -af ebur128=peak=true:framelog=verbose -f null -");
        double Read(string pattern) => double.Parse(Regex.Matches(log, pattern)[^1].Groups[1].Value, CultureInfo.InvariantCulture);
        return (Read(@"I:\s*([-\d.]+) LUFS"), Read(@"Peak:\s*([-\d.]+) dBFS"));
    }

    private static async Task<JsonElement> ProbeAudio(string path)
    {
        var json = await Capture(FFmpegResolver.GetFFprobePath(), $"-v error -select_streams a:0 -show_streams -of json \"{path}\"");
        using var doc = JsonDocument.Parse(json);
        return doc.RootElement.GetProperty("streams")[0].Clone();
    }

    private static async Task<string> Capture(string tool, string args)
    {
        using var proc = Process.Start(new ProcessStartInfo(tool, args)
        {
            UseShellExecute = false, RedirectStandardError = true, RedirectStandardOutput = true, CreateNoWindow = true,
        })!;
        var stdout = proc.StandardOutput.ReadToEndAsync();
        var stderr = proc.StandardError.ReadToEndAsync();
        await proc.WaitForExitAsync();
        var result = await stdout + await stderr;
        Assert.True(proc.ExitCode == 0, result);
        return result;
    }
}
