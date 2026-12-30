using Temno.Core.Captions;
using Temno.Core.Models;
using Temno.Core.Session;
using Temno.Core.Transcription;
using Temno.Media.Audio;
using Temno.Media.Transcription;
using Xunit;

namespace Temno.Core.Tests;

/// <summary>
/// Opt-in Windows smoke. Set TEMNO_WHISPER_IT=true and TEMNO_WHISPER_IT_MEDIA to a
/// short spoken English file (ffmpeg + ggml-base.en.bin required). Default runs are a no-op.
/// </summary>
[Collection("EnvRegistry")]
public sealed class WhisperIntegrationTests
{
    [Fact]
    public async Task WhisperProvider_TranscribesSpokenEnglish_WhenMediaProvided()
    {
        if (!string.Equals(
                Environment.GetEnvironmentVariable("TEMNO_WHISPER_IT"),
                "true",
                StringComparison.OrdinalIgnoreCase))
            return;
        var media = Environment.GetEnvironmentVariable("TEMNO_WHISPER_IT_MEDIA");
        if (string.IsNullOrWhiteSpace(media) || !File.Exists(media))
            return;

        var provider = new WhisperNetTranscriptionProvider();
        var result = await provider.TranscribeAsync(media, "en");
        Assert.False(string.IsNullOrWhiteSpace(result.Text), "expected spoken text from Whisper");
        Assert.NotEmpty(result.Words);
        Assert.Contains(result.Words, w => w.Start is >= 0);
        var blob = result.Text.ToLowerInvariant();
        Assert.True(
            blob.Contains("hello") || blob.Contains("palmier") || blob.Contains("transcription") || blob.Contains("test"),
            "unexpected transcript: " + result.Text);
    }

    private sealed class GameFixtureFactAttribute : FactAttribute
    {
        public GameFixtureFactAttribute()
        {
            if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("TEMNO_WHISPER_GAME_FIXTURE")))
                Skip = "Set TEMNO_WHISPER_GAME_FIXTURE to the 35-second gameplay recording and TEMNO_SILERO_VAD_MODEL to the pinned model.";
        }
    }

    [GameFixtureFact]
    public async Task ContinuousBackgroundAudio_PreservesGapsAndSpeechAtTheEnd()
    {
        var path = Path.GetFullPath(Environment.GetEnvironmentVariable("TEMNO_WHISPER_GAME_FIXTURE")!);
        using var detector = SileroVoiceActivityDetector.Open();
        Assert.NotNull(detector);
        var buffer = await new FfmpegAudioSource().ReadAudioAsync(path, 16000, 1);
        Assert.Empty(SilenceDetector.AnalyzeSamples(buffer.Samples));
        var scores = detector.Probabilities(buffer.Samples, CancellationToken.None);
        Assert.Equal((buffer.Samples.Length + 511) / 512, scores.Length);
        var islands = SileroVoiceActivityDetector.Islands(scores, buffer.Samples.Length);
        Assert.Contains(islands, s => s.Start > 29 * 16000 && s.End > 30 * 16000);
        Assert.DoesNotContain(islands, s => s.Start < 10 * 16000 && s.End > 5 * 16000);

        var provider = new WhisperNetTranscriptionProvider();
        var source = await provider.TranscribeAsync(path, "en");
        Assert.Contains(source.Words, w => w.Start is > 10.6 and < 11.4);
        Assert.Contains(source.Words, w => w.Start is > 24.5 and < 25.1);
        Assert.Contains(source.Words, w => w.Start > 34);
        Assert.All(source.Words, w =>
            Assert.InRange(w.End!.Value - w.Start!.Value, double.Epsilon, WhisperTranscriptMapper.MaxWordSeconds + 1e-9));
        var session = ProjectSession.CreateNew(fps: 60, width: 1920, height: 1080);
        session.Manifest.Entries.Add(new MediaManifestEntry
        {
            Id = "game", Name = "game", HasAudio = true, Type = ClipType.video,
            Source = MediaSource.External(path), Duration = 35.05,
        });
        session.ActiveTimeline.Tracks[0].Clips.Add(new Clip
        {
            Id = "source", MediaRef = "game", MediaType = ClipType.video, DurationFrames = 2103,
        });
        TranscriptDiskCache.Store(path, source);
        var generated = await CaptionGenerator.GenerateAsync(session, provider,
            new CaptionRequest { MaxWords = 4, MaximumGapSeconds = 0.1 });
        Assert.NotEmpty(generated.CreatedClipIds);
        var clips = session.ActiveTimeline.Tracks[0].Clips;
        Assert.Contains(clips, c => c.StartFrame > 3 * 60 && c.EndFrame <= 4.4 * 60);
        Assert.DoesNotContain(clips, c => c.StartFrame < 10.6 * 60 && c.EndFrame > 4.4 * 60);
        Assert.Contains(clips, c => c.StartFrame > 33 * 60 && c.EndFrame > 34.5 * 60);
        Assert.Equal(source.Words.Select(w => w.Text), clips.SelectMany(c => c.WordTimings!).Select(w => w.Text));
        foreach (var clip in clips)
        {
            var words = clip.WordTimings!;
            Assert.InRange(words.Count, 1, 4);
            for (var i = 1; i < words.Count; i++)
                Assert.True(words[i].StartFrame - words[i - 1].EndFrame <= 36);
        }
    }

    // The pause fixture is opt-in so the recording can stay with its owner.
    private sealed class PauseFixtureFactAttribute : FactAttribute
    {
        public PauseFixtureFactAttribute()
        {
            if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("TEMNO_WHISPER_PAUSE_FIXTURE")))
                Skip = "Set TEMNO_WHISPER_PAUSE_FIXTURE to the speech-with-pauses recording.";
        }
    }

    [PauseFixtureFact]
    public async Task SilenceCuts_RetainAlignedWordsInCaptionsAndIndex()
    {
        var path = Path.GetFullPath(Environment.GetEnvironmentVariable("TEMNO_WHISPER_PAUSE_FIXTURE")!);
        var provider = new WhisperNetTranscriptionProvider();
        var source = await provider.TranscribeAsync(path, "en");
        var cuts = await new SilenceDetector().DetectAsync(path);
        Assert.Equal(4, cuts.Count);
        var session = ProjectSession.CreateNew(fps: 60, width: 1920, height: 1080);
        session.Manifest.Entries.Add(new MediaManifestEntry
        {
            Id = "speech", Name = "speech", HasAudio = true, Type = ClipType.video,
            Source = MediaSource.External(path), Duration = 26.1,
        });

        var sourceStart = 0;
        var timelineStart = 0;
        var sourceTrack = session.ActiveTimeline.Tracks[0];
        foreach (var (end, next) in cuts.Select(c => ((int)Math.Round(c.Start * 60), (int)Math.Round(c.End * 60)))
                     .Append((1566, 1566)))
        {
            var frames = end - sourceStart;
            sourceTrack.Clips.Add(new Clip
            {
                Id = Timeline.NewId(), MediaRef = "speech", MediaType = ClipType.video,
                StartFrame = timelineStart, TrimStartFrame = sourceStart, DurationFrames = frames,
            });
            timelineStart += frames;
            sourceStart = next;
        }

        // Caption and Index both consume the actual provider result, exactly as on a cache hit in the editor.
        TranscriptDiskCache.Store(path, source);
        var captions = await CaptionGenerator.GenerateAsync(session, provider,
            new CaptionRequest { MaxWords = 4, MaximumGapSeconds = 0.5 });
        Assert.NotEmpty(captions.CreatedClipIds);
        var words = session.ActiveTimeline.Tracks[0].Clips.SelectMany(c => c.WordTimings!).Select(w => w.Text).ToArray();
        var index = await TranscriptIndexViewModel.LoadCachedAsync(session);
        var expected = source.Words.Select(w => w.Text).ToArray();
        Assert.Equal(expected, words);
        Assert.Equal(expected, index.Words.Select(w => w.Text));
        Assert.Equal("wouldn't", index.ActiveWordAtFrame(859)?.Text);
        Assert.Equal("call", index.ActiveWordAtFrame(870)?.Text);

        var firstPhrase = Assert.Single(source.Words, w => w.Text == "infinite.");
        Assert.InRange(firstPhrase.Start!.Value, 2.1, 2.55);
        Assert.InRange(firstPhrase.End!.Value, firstPhrase.Start.Value, 2.75);
        var phraseStart = source.Words.FindIndex(w => w.Text == "it's");
        Assert.True(phraseStart >= 0);
        var phrase = source.Words.Skip(phraseStart).Take(12).ToArray();
        Assert.Equal("it's not, I wouldn't call it a computer, it's not a computer,", string.Join(" ", phrase.Select(w => w.Text)));
        Assert.InRange(phrase[0].Start!.Value, 15.80, 16.10);
        Assert.InRange(phrase[2].Start!.Value, 16.15, 16.55);
        Assert.InRange(phrase[^1].End!.Value, 17.75, 18.35);
    }

}
