using Temno.Core.Captions;
using Temno.Core.Models;
using Temno.Core.Transcription;
using Xunit;

namespace Temno.Core.Tests;

[Collection("EnvRegistry")]
public sealed class CaptionFillerFilterTests
{
    [Fact]
    public async Task OnlyWholeHesitationsAreRemoved()
    {
        Assert.False(new CaptionRequest().RemoveFillerWords);
        var words = new[] { "“UM,”", "uh!", "(Uh-huh)", "er…", "Erm;", "ah,", "Hmm?", "MM.", "I'm", "like", "you", "know", "umbrella", "summer", "mm-hmm" };
        var clips = await GenerateAsync(FakeTranscriptionProvider.MakeTranscript(words));
        Assert.Equal(words.Skip(8), clips.SelectMany(c => c.WordTimings!).Select(w => w.Text));
    }

    [Fact]
    public async Task AllFillerRunCannotReturnThroughSegmentFallback()
    {
        var source = FakeTranscriptionProvider.MakeTranscript(["Um", "uh."]);
        Assert.Empty(await GenerateAsync(source));
        source.Words.Clear();
        source.Segments[0].Text = "Uh, yes, erm, please.";
        var caption = Assert.Single(await GenerateAsync(source));
        Assert.Equal("yes, please.", caption.TextContent);
        Assert.Null(caption.WordTimings);
    }

    private static async Task<List<Clip>> GenerateAsync(TranscriptionResult source)
    {
        var path = Path.GetTempFileName();
        try
        {
            var session = Temno.Core.Session.ProjectSession.CreateNew(fps: 30, width: 1920, height: 1080);
            session.Manifest.Entries.Add(new MediaManifestEntry
            {
                Id = "speech", Name = "speech", HasAudio = true, Type = ClipType.video,
                Source = MediaSource.External(path), Duration = 10,
            });
            session.ActiveTimeline.Tracks[0].Clips.Add(new Clip
            {
                Id = "src", MediaRef = "speech", MediaType = ClipType.video, DurationFrames = 300,
            });
            var result = await CaptionGenerator.GenerateAsync(session, new FakeTranscriptionProvider(source),
                new CaptionRequest { TrackIndex = 0, RemoveFillerWords = true });
            Assert.Empty(result.Skipped);
            return session.ActiveTimeline.Tracks[0].Clips.Where(c => result.CreatedClipIds.Contains(c.Id)).ToList();
        }
        finally { TranscriptDiskCache.Remove(path); File.Delete(path); }
    }
}
