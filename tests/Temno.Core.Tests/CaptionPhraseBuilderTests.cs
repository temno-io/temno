using Temno.Core.Captions;
using Temno.Core.Transcription;
using Xunit;

namespace Temno.Core.Tests;

public sealed class CaptionPhraseBuilderTests
{
    [Fact]
    public void PausesBreakBeforeWordAndCharacterLimits()
    {
        var words = FakeTranscriptionProvider.MakeTranscript(["no", "one", "else"], wordDurationSeconds: 0.2).Words;
        words.AddRange(FakeTranscriptionProvider.MakeTranscript(["I'm", "here", "now", "with", "you"], start: 7).Words);
        var phrases = CaptionPhraseBuilder.PhrasesFromTimedWords(words, _ => true, 4, 0, maxCharacters: 12);
        Assert.Equal("no one else", phrases[0].Text);
        Assert.Equal(0.8, phrases[0].End, 6);
        Assert.Equal(7, phrases[1].Start);
        Assert.All(phrases, p => Assert.True(p.Text.Length <= 12 && p.Words.Count <= 4));
        Assert.Equal(words.Select(w => w.Text), phrases.SelectMany(p => p.Words).Select(w => w.Text));
    }

    [Theory]
    [InlineData(0.6, 1)]
    [InlineData(0.601, 2)]
    public void OnlyPausesAboveThresholdSplitWithoutLineLimits(double gap, int expected)
    {
        var words = FakeTranscriptionProvider.MakeTranscript(["before", "after"], start: 14, gapSeconds: gap).Words;
        Assert.Equal(expected, CaptionPhraseBuilder.PhrasesFromTimedWords(words, _ => true, null, 0).Count);
    }
}
