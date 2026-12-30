using Temno.Core.Transcription;
using Temno.Media.Audio;
using Temno.Media.Transcription;
using Xunit;

namespace Temno.Core.Tests;

public sealed class WhisperTranscriptMapperTests
{
    [Fact]
    public void Dtw_AlignsSubwordsAcrossPauses_WithoutTimingTrailingPunctuation()
    {
        var segment = new WhisperMappedSegment
        {
            Text = "playing. it's over",
            Start = 1, End = 5,
            Tokens =
            [
                new(" play", 1, 1.1) { DtwTime = 1.2 },
                new("ing", 1.1, 1.2) { DtwTime = 1.4 },
                new(".", 1.2, 3.1) { DtwTime = 3.1 },
                new(" it", 2, 2.5) { DtwTime = 2.8 },
                new("'s", 2.5, 2.8) { DtwTime = 3.6 },
                new(" over", 2.8, 5) { DtwTime = 4.0 },
            ],
        };
        var result = new TranscriptionResult();
        WhisperTranscriptMapper.AppendWindow(result, [segment], [new SilenceRange(1.8, 3.5)], 0, 0, 5);

        Assert.Equal(["playing.", "it's", "over"], result.Words.Select(w => w.Text));
        Assert.Equal([(1.2, 1.8), (3.5, 4.0), (4.0, 5.0)], result.Words.Select(w => (w.Start!.Value, w.End!.Value)));
    }

    [Fact]
    public void Dtw_UsesAvailableLexicalAnchors_AndFallsBackToDecoderIntervals()
    {
        var segment = new WhisperMappedSegment
        {
            Text = "first second. third",
            Start = 1, End = 4,
            Tokens =
            [
                new(" first", 1.1, 1.5) { DtwTime = -1 },
                new(" sec", 1.6, 1.9),
                new("ond", 1.9, 2.1) { DtwTime = 2 },
                new(".", 2.1, 3.0) { DtwTime = 3.7 },
                new(" third", 3.1, 3.5) { DtwTime = double.NaN },
            ],
        };
        var words = WhisperTranscriptMapper.FromSegments([segment], "en").Words;
        // A valid decoder end is a ceiling even when the next attention peak comes later.
        Assert.Equal([(1.1, 1.5), (2.0, 3.0), (3.1, 3.5)], words.Select(w => (w.Start!.Value, w.End!.Value)));
    }

    [Fact]
    public void Dtw_RejectsAnEarlyContractionPeak_AndCapsWordEndsEvenWithoutEnergyPauses()
    {
        var segment = new WhisperMappedSegment
        {
            Text = "else I'm here", Start = 3, End = 18,
            Tokens =
            [
                new(" else", 3.7, 4.2) { DtwTime = 3.8 },
                new(" I", 5.08, 5.58) { DtwTime = 5.58 },
                new("'m", 5.58, 11.16) { DtwTime = 11.04 },
                new(" here", 11.16, 18) { DtwTime = 11.16 },
            ],
        };
        var words = WhisperTranscriptMapper.FromSegments([segment], "en").Words;
        Assert.Equal(4.2, words[0].End);
        Assert.Equal("I'm", words[1].Text);
        Assert.Equal(11.04, words[1].Start);
        Assert.Equal(11.16, words[1].End);
        Assert.Equal(12.36, words[2].End!.Value, 6);

        var mapped = new TranscriptionResult();
        WhisperTranscriptMapper.AppendWindow(mapped, [segment], [new(4, 10.9), new(11.6, 18)], 50, 0, 18);
        Assert.Equal(54, mapped.Words[0].End);
        Assert.Equal(61.04, mapped.Words[1].Start!.Value, 6);
        Assert.Equal(61.6, mapped.Words[^1].End);
    }

    [Fact]
    public void Pauses_ExcludeDecoderNoiseAndBoundUntimedFallbackWords()
    {
        var mapped = new TranscriptionResult();
        WhisperTranscriptMapper.AppendWindow(mapped,
            [new() { Text = "speech noise tail", Start = 0, End = 12 }],
            [new(0.8, 8.2)], 0, 0, 12);
        Assert.Equal(["speech", "tail"], mapped.Words.Select(w => w.Text));
        Assert.Equal(0.8, mapped.Words[0].End);
        Assert.Equal(8.2, mapped.Words[1].Start);
        Assert.Equal(9.4, mapped.Words[1].End!.Value, 6);
    }

    [Fact]
    public void Dtw_SharedPeakDividesAvailableTimeBetweenConsecutiveWords()
    {
        var segment = new WhisperMappedSegment
        {
            Text = "not a computer", End = 1,
            Tokens =
            [
                new(" not", 0.1, 0.2) { DtwTime = 0.2 },
                new(" a", 0.2, 0.2) { DtwTime = 0.2 },
                new(" computer", 0.2, 0.9) { DtwTime = 0.6 },
            ],
        };
        var words = WhisperTranscriptMapper.FromSegments([segment], "en").Words;
        Assert.Equal(0.4, words[0].End!.Value, 6);
        Assert.Equal(0.4, words[1].Start!.Value, 6);
        Assert.Equal(0.6, words[1].End);
    }

    [Fact]
    public void Dtw_ClampsOutOfOrderAndTiedAnchorsToPositiveSegmentIntervals()
    {
        var segment = new WhisperMappedSegment
        {
            Text = "a b c d", Start = 2, End = 3,
            Tokens =
            [
                new(" a", 0, 0) { DtwTime = 0 },
                new(" b", 0, 0) { DtwTime = 4 },
                new(" c", 0, 0) { DtwTime = 2 },
                new(" d", 0, 0) { DtwTime = 2 },
            ],
        };
        var words = WhisperTranscriptMapper.FromSegments([segment], null).Words;
        Assert.Equal(4, words.Count);
        var previous = segment.Start;
        foreach (var word in words)
        {
            Assert.InRange(word.Start!.Value, previous, segment.End);
            Assert.True(word.End > word.Start);
            previous = word.End!.Value;
        }
        Assert.Equal(segment.End, previous);
    }

    [Fact]
    public void Overlap_KeepsCompleteWordsAtTheirAlignedMidpoints_AndOffsetsOnce()
    {
        static WhisperMappedSegment Window(double origin) => new()
        {
            Text = "playing. more", Start = 479 - origin, End = 480 - origin,
            Tokens =
            [
                new(" play", 479.0 - origin, 479.1 - origin) { DtwTime = 479.1 - origin },
                new("ing", 479.1 - origin, 479.2 - origin) { DtwTime = 479.2 - origin },
                new(".", 479.2 - origin, 479.6 - origin),
                new(" more", 479.3 - origin, 479.4 - origin) { DtwTime = 479.7 - origin },
            ],
        };
        var result = new TranscriptionResult();
        WhisperTranscriptMapper.AppendWindow(result, [Window(0)], [], 0, 0, 479.5);
        WhisperTranscriptMapper.AppendWindow(result, [Window(479)], [], 479, 0.5, 0.92);
        Assert.Equal(["playing.", "more"], result.Words.Select(w => w.Text));
        Assert.Equal(["playing.", "more"], result.Segments.Select(s => s.Text));
        Assert.Equal(479.5, result.Words[0].End);
        Assert.Equal(479.7, result.Words[1].Start);
        Assert.Equal(479.92, result.Words[1].End);
    }

    [Fact]
    public void FromSegments_MergesTokensIntoWords_AndSkipsSpecials()
    {
        var segment = new WhisperMappedSegment
        {
            Text = "Hello world",
            Start = 1.0,
            End = 2.2,
            Tokens =
            [
                new WhisperMappedToken("<|0.00|>", 0, 0),
                new WhisperMappedToken(" Hello", 1.0, 1.4),
                new WhisperMappedToken(" world", 1.4, 2.2),
                new WhisperMappedToken("[BLANK_AUDIO]", 2.2, 2.2),
            ],
        };

        var result = WhisperTranscriptMapper.FromSegments([segment], "en");

        Assert.Equal("Hello world", result.Text);
        Assert.Equal("en", result.Language);
        Assert.Equal(2, result.Words.Count);
        Assert.Equal("Hello", result.Words[0].Text);
        Assert.Equal(1.0, result.Words[0].Start);
        Assert.Equal(1.4, result.Words[0].End);
        Assert.Equal("world", result.Words[1].Text);
        Assert.Equal(1.4, result.Words[1].Start);
        Assert.Equal(2.2, result.Words[1].End);
        Assert.Single(result.Segments);
        Assert.Equal("Hello world", result.Segments[0].Text);
    }

    [Fact]
    public void FromSegments_JoinsSubwordTokensWithoutLeadingSpace()
    {
        var segment = new WhisperMappedSegment
        {
            Text = "playing",
            Start = 0,
            End = 0.6,
            Tokens =
            [
                new WhisperMappedToken(" play", 0.0, 0.3),
                new WhisperMappedToken("ing", 0.3, 0.6),
            ],
        };

        var result = WhisperTranscriptMapper.FromSegments([segment], "en");
        Assert.Single(result.Words);
        Assert.Equal("playing", result.Words[0].Text);
        Assert.Equal(0.0, result.Words[0].Start);
        Assert.Equal(0.6, result.Words[0].End);
    }

    [Fact]
    public void FromSegments_TreatsGPrefixAsNewWord()
    {
        var segment = new WhisperMappedSegment
        {
            Text = "Hello world",
            Start = 0,
            End = 1,
            Tokens =
            [
                new WhisperMappedToken("Hello", 0.0, 0.4),
                new WhisperMappedToken("Ġworld", 0.4, 1.0),
            ],
        };

        var result = WhisperTranscriptMapper.FromSegments([segment], "en");
        Assert.Equal(2, result.Words.Count);
        Assert.Equal("Hello", result.Words[0].Text);
        Assert.Equal("world", result.Words[1].Text);
    }

    [Fact]
    public void FromSegments_FallsBackToInterpolatedWordsWhenTokensEmpty()
    {
        var segment = new WhisperMappedSegment
        {
            Text = "one two three",
            Start = 0,
            End = 3,
        };

        var result = WhisperTranscriptMapper.FromSegments([segment], null);
        Assert.Equal(3, result.Words.Count);
        Assert.Equal("one", result.Words[0].Text);
        Assert.Equal(0, result.Words[0].Start);
        Assert.Equal(1, result.Words[0].End);
        Assert.Equal("three", result.Words[2].Text);
        Assert.Equal(2, result.Words[2].Start);
        Assert.Equal(3, result.Words[2].End);
    }

    [Fact]
    public void CentisecondsToSeconds_DividesBy100()
    {
        Assert.Equal(1.25, WhisperTranscriptMapper.CentisecondsToSeconds(125));
        Assert.Equal(0, WhisperTranscriptMapper.CentisecondsToSeconds(0));
    }

    [Fact]
    public void IsSpecialToken_RecognizesWhisperMarkers()
    {
        Assert.True(WhisperTranscriptMapper.IsSpecialToken("<|startoftranscript|>"));
        Assert.True(WhisperTranscriptMapper.IsSpecialToken("[_BEG_]"));
        Assert.True(WhisperTranscriptMapper.IsSpecialToken("[BLANK_AUDIO]"));
        Assert.True(WhisperTranscriptMapper.IsSpecialToken(""));
        Assert.False(WhisperTranscriptMapper.IsSpecialToken("hello"));
    }

    [Fact]
    public void FromSegments_SkipsBlankAudioOnlySegment()
    {
        var segment = new WhisperMappedSegment
        {
            Text = "[BLANK_AUDIO]",
            Start = 0,
            End = 1.2,
        };

        var result = WhisperTranscriptMapper.FromSegments([segment], "en");
        Assert.Empty(result.Words);
        Assert.Empty(result.Segments);
        Assert.Equal("", result.Text);
    }

    [Fact]
    public void FromSegments_StripsEmbeddedBlankAudioFromSegmentText()
    {
        var segment = new WhisperMappedSegment
        {
            Text = "[BLANK_AUDIO] hello there",
            Start = 0,
            End = 2,
        };

        var result = WhisperTranscriptMapper.FromSegments([segment], "en");
        Assert.Equal("hello there", result.Text);
        Assert.Equal(2, result.Words.Count);
        Assert.Equal("hello", result.Words[0].Text);
        Assert.DoesNotContain(result.Words, w => w.Text.Contains("BLANK", StringComparison.OrdinalIgnoreCase));
    }
}
