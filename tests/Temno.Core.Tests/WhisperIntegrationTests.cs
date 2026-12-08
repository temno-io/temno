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
