using System.Text.Json;
using Temno.Core.Editing;
using Temno.Core.IO;
using Temno.Core.Models;
using Temno.Core.Session;
using Temno.Media.Audio;
using Temno.Media.Compositing;
using Temno.Media.Export;
using Xunit;

namespace Temno.Core.Tests;

public sealed partial class ExportAudioTests
{
    [Fact]
    public void AudioCrossfade_CommandUsesRealSourceHandlesAndRoundTripsTheCurve()
    {
        var session = ProjectSession.CreateNew();
        var timeline = session.ActiveTimeline;
        var a = TransitionBlocksTests.Add(timeline, 2, "a", 0, 30, ClipType.audio);
        var b = TransitionBlocksTests.Add(timeline, 2, "b", 30, 30, ClipType.audio);
        a.Speed = 2;
        b.TrimStartFrame = 5;
        Assert.False(EditCommands.AddTransition(session, "a", "b", null, 30).Ok);
        // A failed edit restores a snapshot. Resolve the current timeline before continuing.
        timeline = session.ActiveTimeline;
        a = timeline.Tracks[2].Clips[0];
        session.Manifest.Entries.Add(new MediaManifestEntry { Id = a.MediaRef, Duration = timeline.Rate.SecondsForFrames(68) });
        var corner = TransitionBlocks.Corner(timeline, a.Id, FadeEdge.Out, session)!.Value;
        Assert.True(corner.CreatesCut);
        Assert.True(EditCommands.AddTransition(session, "a", "b", null, 30).Ok);
        var cut = Assert.Single(timeline.ResolvedTransitions);
        Assert.Equal((TransitionType.ConstantPower, 26, 34), (cut.Transition.Type, cut.StartFrame, cut.EndFrame));
        Assert.Empty(timeline.ResolveTransitions(audio: false));
        Assert.True(EditCommands.UpdateTransition(session, cut.Transition.Id, "equalGain", 4).Ok);
        Assert.False(EditCommands.UpdateTransition(session, cut.Transition.Id, "wipe", null).Ok);
        Assert.False(TransitionCommands.SetType(session, TransitionBlockRef.Cut(cut.Transition.Id), TransitionType.Wipe).Ok);
        var json = JsonSerializer.Serialize(session.ActiveTimeline, JsonOptions.ForProject);
        using var document = JsonDocument.Parse(json);
        var encoded = document.RootElement.GetProperty("transitions")[0];
        Assert.Equal("equalGain", encoded.GetProperty("audioCurve").GetString());
        Assert.Equal("crossDissolve", encoded.GetProperty("type").GetString());
        var picture = JsonSerializer.SerializeToElement(new Transition { Type = TransitionType.FadeToBlack }, JsonOptions.ForProject);
        Assert.False(picture.TryGetProperty("audioCurve", out _));
        Assert.Equal("fadeToBlack", picture.GetProperty("type").GetString());
        var reordered = JsonSerializer.Deserialize<Transition>("{\"audioCurve\":\"constantPower\",\"type\":\"crossDissolve\"}");
        Assert.Equal(TransitionType.ConstantPower, reordered!.Type);
        var reopened = Assert.Single(JsonSerializer.Deserialize<Timeline>(json, JsonOptions.ForProject)!.ResolvedTransitions);
        Assert.Equal((TransitionType.EqualGain, 28, 32), (reopened.Transition.Type, reopened.StartFrame, reopened.EndFrame));
        Assert.True(EditCommands.RemoveTransition(session, cut.Transition.Id).Ok);
        Assert.Empty(session.ActiveTimeline.ResolvedTransitions);
        session.Undo();
        Assert.Single(session.ActiveTimeline.ResolvedTransitions);
    }

    [Theory]
    [InlineData(TransitionType.ConstantPower)]
    [InlineData(TransitionType.EqualGain)]
    public async Task AudioCrossfade_CurvesHaveExactEndpointsAndSpanExportChunks(TransitionType type)
    {
        var directory = CreateTempDirectory();
        try
        {
            var timeline = AudioTimeline(0, 20);
            var a = timeline.Tracks[1].Clips.Single();
            a.TrimEndFrame = 5;
            var b = TransitionBlocksTests.Add(timeline, 1, "incoming", 20, 20, ClipType.audio);
            b.TrimStartFrame = 6;
            timeline.Transitions.Add(new() { ClipIdA = a.Id, ClipIdB = b.Id, Type = type, DurationFrames = 10 });
            foreach (var clip in new[] { a, b }) File.WriteAllBytes(Path.Combine(directory, clip.MediaRef), []);
            var source = new StereoSides(a.MediaRef);
            const int rate = 48_002; // Odd sample count in the transition gives an exact midpoint.
            var decoded = await new TimelineAudioDecoder(source).DecodeAsync(timeline,
                id => Path.Combine(directory, id), rate, 2);
            Assert.Empty(decoded.Diagnostics);
            Assert.Equal((0.0, timeline.Rate.SampleOffset(25, rate) / (double)rate), source.Requests[0]);
            var handleSamples = timeline.Rate.SampleOffset(20, rate) - timeline.Rate.SampleOffset(15, rate);
            var requestStart = timeline.Rate.SecondsForFrames(b.TrimStartFrame) - handleSamples / (double)rate;
            Assert.Equal((requestStart, (timeline.Rate.SampleOffset(40, rate) - timeline.Rate.SampleOffset(15, rate)) / (double)rate), source.Requests[1]);
            var preview = decoded.Mix(timeline).Samples;
            var export = Enumerable.Range(0, timeline.TotalFrames)
                .SelectMany(frame => TimelineExporter.MixAudioChunk(decoded.Segments, frame, 1, timeline.Rate, rate, 2)).ToArray();
            Assert.Equal(preview, export);
            var begin = (int)timeline.Rate.SampleOffset(15, rate);
            var end = (int)timeline.Rate.SampleOffset(25, rate);
            var center = (begin + end - 1) / 2;
            Assert.Equal((0.5f, 0f), (preview[2 * begin], preview[2 * begin + 1]));
            Assert.Equal(preview[(begin - 1) * 2], preview[begin * 2]);
            Assert.Equal((0f, 0.5f), (preview[2 * end - 2], preview[2 * end - 1]));
            Assert.Equal(preview[2 * end - 1], preview[2 * end + 1]);
            // Each half of a range export needs the other clip's handle across the authored cut.
            foreach (var first in new[] { 15, 20 })
            {
                var range = await new TimelineAudioDecoder(source).DecodeAsync(timeline,
                    id => Path.Combine(directory, id), rate, 2, rangeStartFrame: first, rangeEndFrame: first + 5);
                var actual = AudioMixer.Mix(range.Segments, first, 5, timeline.Rate, rate, 2);
                var offset = checked((int)(timeline.Rate.SampleOffset(first, rate) * 2));
                Assert.Equal(preview.AsSpan(offset, actual.Length).ToArray(), actual);
            }
            var expectedDb = type == TransitionType.ConstantPower ? -3.0103 : -6.0206;
            Assert.Equal(expectedDb, 20 * Math.Log10(preview[2 * center] / 0.5), 3);
            Assert.Equal(preview[2 * center], preview[2 * center + 1], 6);
        }
        finally { TryDelete(directory); }
    }

    [Fact]
    public async Task AudioCrossfade_PreviewMatchesDecodedPcmAndAacExports()
    {
        if (!IsFfmpegAvailable()) return;
        var directory = CreateTempDirectory();
        try
        {
            var wav = Path.Combine(directory, "a.wav");
            var m4a = Path.Combine(directory, "b.m4a");
            await RunFfmpegAsync($"-y -f lavfi -i sine=f=411:r=48000:d=2 -ac 2 -c:a pcm_f32le \"{wav}\"");
            await RunFfmpegAsync($"-y -f lavfi -i sine=f=913:r=48000:d=2 -ac 2 -c:a aac -b:a 256k \"{m4a}\"");
            var timeline = AudioTimeline(0, 20);
            var a = timeline.Tracks[1].Clips.Single();
            a.TrimEndFrame = 20;
            var b = TransitionBlocksTests.Add(timeline, 1, "incoming", 20, 20, ClipType.audio);
            b.TrimStartFrame = 10;
            var manifest = new MediaManifest { Entries = [
                new() { Id = "black", Type = ClipType.video, Source = MediaSource.External(wav) },
                new() { Id = a.MediaRef, Type = ClipType.audio, Source = MediaSource.External(wav) },
                new() { Id = b.MediaRef, Type = ClipType.audio, Source = MediaSource.External(m4a) },
            ] };
            var resolver = new MediaResolver(() => manifest, () => null);
            timeline.Transitions.Add(new() { ClipIdA = a.Id, ClipIdB = b.Id, Type = TransitionType.ConstantPower, DurationFrames = 10 });
            var decoded = await new TimelineAudioDecoder().DecodeAsync(timeline, resolver.ResolvePath);
            Assert.Empty(decoded.Diagnostics);
            var preview = decoded.Mix(timeline).Samples;
            using var exporter = new TimelineExporter(new CpuCompositor(), new SolidFrameSource(), resolver);
            foreach (var codec in new[] { "pcm_s24le", "aac" })
            {
                var destination = Path.Combine(directory, codec + (codec == "aac" ? ".mp4" : ".mov"));
                await exporter.ExportAsync(timeline, new ExportPreset("crossfade") { Audio = new() { Codec = codec, BitrateKbps = 256 } }, destination);
                var delivery = destination;
                if (codec == "pcm_s24le")
                {
                    delivery = Path.Combine(directory, "crossfade.wav");
                    await RunFfmpegAsync($"-y -i \"{destination}\" -map 0:a:0 -c:a copy \"{delivery}\"");
                }
                var actual = (await new FfmpegAudioSource().ReadAudioAsync(delivery, 48_000, 2)).Samples;
                Assert.True(actual.Length >= preview.Length);
                var errorPeak = 0.0;
                var errorEnergy = 0.0;
                var energy = 0.0;
                // Compare the entire crossfade and the adjacent source on both sides.
                for (var i = 48_000; i < 144_000; i++)
                {
                    var delta = actual[i] - preview[i];
                    errorPeak = Math.Max(errorPeak, Math.Abs(delta));
                    errorEnergy += delta * delta;
                    energy += preview[i] * preview[i];
                }
                Assert.True(energy > 10);
                if (codec == "pcm_s24le") Assert.InRange(errorPeak, 0, 0.000001);
                else Assert.InRange(errorEnergy / energy, 0, 0.0025);
                output.WriteLine($"{codec}: maximum difference {errorPeak:G5}, relative error power {errorEnergy / energy:G5}");
            }
        }
        finally { TryDelete(directory); }
    }

    [Theory]
    [InlineData(1.0)]
    [InlineData(1.25)]
    public async Task AudioCrossfade_SourceOutsideWindowKeepsItsPhase(double speed)
    {
        var file = Path.GetTempFileName();
        try
        {
            var timeline = AudioTimeline(0, 23);
            timeline.Rate = new FrameRate(30000, 1001);
            var a = timeline.Tracks[1].Clips.Single();
            var b = TransitionBlocksTests.Add(timeline, 1, "b", 23, 17, ClipType.audio);
            a.TrimEndFrame = b.TrimStartFrame = 11;
            a.Speed = b.Speed = speed;
            var decoder = new TimelineAudioDecoder(new ClockTone());
            async Task<float[]> Mix() => (await decoder.DecodeAsync(timeline, _ => file, 44100, 1)).Mix(timeline).Samples;
            var cut = await Mix();
            timeline.Transitions.Add(new() { ClipIdA = a.Id, ClipIdB = b.Id, Type = TransitionType.ConstantPower, DurationFrames = 6 });
            var crossfade = await Mix();
            var begin = (int)timeline.Rate.SampleOffset(20, 44100);
            var end = (int)timeline.Rate.SampleOffset(26, 44100);
            Assert.True(cut.AsSpan(0, begin).SequenceEqual(crossfade.AsSpan(0, begin)), "Outgoing source changed before the crossfade.");
            Assert.True(cut.AsSpan(end).SequenceEqual(crossfade.AsSpan(end)), "Incoming source changed after the crossfade.");
        }
        finally { File.Delete(file); }
    }

    private sealed class ClockTone : IAudioSource
    {
        public Task<AudioBuffer> ReadAudioAsync(string path, int sampleRate, int channelCount,
            double startSeconds = 0, double? durationSeconds = null, CancellationToken cancellationToken = default)
        {
            var first = (int)Math.Round(startSeconds * sampleRate, MidpointRounding.AwayFromZero);
            var count = (int)Math.Round(durationSeconds!.Value * sampleRate, MidpointRounding.AwayFromZero);
            var pcm = Enumerable.Range(first, count).Select(i => (float)(0.2 * Math.Sin(0.15 * i))).ToArray();
            return Task.FromResult(new AudioBuffer(pcm, sampleRate, channelCount));
        }
    }

    private sealed class StereoSides(string leftMediaRef) : IAudioSource
    {
        public List<(double Start, double Duration)> Requests { get; } = [];

        public Task<AudioBuffer> ReadAudioAsync(string path, int sampleRate, int channelCount,
            double startSeconds = 0, double? durationSeconds = null, CancellationToken cancellationToken = default)
        {
            Requests.Add((startSeconds, durationSeconds!.Value));
            var count = (int)Math.Round(durationSeconds.Value * sampleRate);
            var samples = new float[count * channelCount];
            var side = Path.GetFileName(path) == leftMediaRef ? 0 : 1;
            for (var i = 0; i < count; i++) samples[i * channelCount + side] = 0.5f;
            return Task.FromResult(new AudioBuffer(samples, sampleRate, channelCount));
        }
    }
}
