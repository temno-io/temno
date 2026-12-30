using Temno.Media.Audio;
using Xunit;
using Vad = Temno.Media.Audio.SileroVoiceActivityDetector;

namespace Temno.Core.Tests;

public sealed class SileroVadTests
{
    [Fact]
    public void MissingWeightsAllowFallbackButWrongWeightsAreNeverLoaded()
    {
        var path = Path.Combine(Path.GetTempPath(), Path.GetRandomFileName());
        Assert.Null(SileroVadModelStore.ReadPinned(path));
        try
        {
            File.WriteAllBytes(path, [1, 2]);
            Assert.Throws<InvalidDataException>(() => SileroVadModelStore.ReadPinned(path));
            File.WriteAllBytes(path, new byte[SileroVadModelStore.PinnedModelBytes]);
            Assert.Throws<InvalidDataException>(() => SileroVadModelStore.ReadPinned(path));
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void CellsBridgeBriefClosuresRejectSpikesAndClipThePartialLastCell()
    {
        var scores = new float[60];
        scores[0] = 0.9f;
        scores[14] = scores[16] = scores[19] = 0.8f;
        scores[20] = 0.38f;
        scores[57] = scores[58] = scores[59] = 0.9f;
        var count = scores.Length * 512 - 150;
        var islands = Vad.Islands(scores, count);
        Assert.Equal([new Vad.Speech(14 * 512, 21 * 512), new Vad.Speech(57 * 512, count)], islands);
        var gaps = Vad.Pauses(islands, count);
        Assert.Equal([new SilenceRange(0, 0.384), new SilenceRange(0.704, 1.760)], gaps);
        Assert.Empty(Vad.Chunks(Vad.Islands(new float[60], count), count));
    }

    [Fact]
    public void DecodeChunksShareContextButOwnEachSampleOnceAcrossHardSplits()
    {
        const int rate = 16000;
        var chunks = Vad.Chunks([new(0, rate), new(2 * rate, 4 * rate),
            new(9 * rate, 70 * rate)], 70 * rate).ToList();
        Assert.Equal(4, chunks.Count);
        Assert.Equal(0, chunks[0].From);
        Assert.InRange(chunks[0].To, 4 * rate, 5 * rate);
        Assert.InRange(chunks[1].From, 8 * rate, 9 * rate);
        Assert.Equal(70 * rate, chunks[^1].To);
        Assert.All(chunks, c => Assert.InRange(c.To - c.From, 1, 30 * rate));
        for (var i = 2; i < chunks.Count; i++)
        {
            Assert.True(chunks[i - 1].To > chunks[i].From);
            Assert.Equal(chunks[i - 1].KeepTo, chunks[i].KeepFrom);
        }
    }

    [Fact]
    public void ShortReplyAfterDistinctPauseGetsItsOwnDecodeContext()
    {
        var chunks = Vad.Chunks([new(0, 16000), new(36000, 40000)], 48000).ToList();
        Assert.Equal(2, chunks.Count);
        Assert.True(chunks[0].To < chunks[1].From);
    }
}
