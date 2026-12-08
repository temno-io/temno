using Temno.Core.Ui;
using Xunit;

namespace Temno.Core.Tests;

/// <summary>
/// A marker card in Index → Markers says each thing once. The notes below are the ones the
/// Writers produce: the MCP writer (<c>ToolExecutor.BuildMomentNote</c>) and the media panel
/// (<c>MomentDetectionUi.FormatMarkerNote</c>).
/// </summary>
public sealed class MarkerCardTextTests
{
    [Theory]
    [InlineData("A1", "Audio moment (A1)")]
    [InlineData("A2", "Audio moment (A2)")]
    [InlineData(null, "Audio moment")]
    public void AudioMomentName_UsesTimelineTrackWhenPresent(string? trackLabel, string expected)
        => Assert.Equal(expected, MarkerCardText.AudioMomentName(trackLabel));

    [Theory]
    [InlineData("Dissolve", "Shot cut", "Shot cut")]
    [InlineData("Hard cut", "Shot cut", "Shot cut")]
    [InlineData("Fade / Dissolve", "Shot cut", "Shot cut")]
    [InlineData("Shot cut", "Shot cut", null)]
    [InlineData("shot cut 3", "Shot cut", null)]
    [InlineData("Audio moment (A1)", "Audio moment", null)]
    [InlineData("Visual match", "Visual match", null)]
    [InlineData("Intro", null, null)]
    [InlineData("Intro", "", null)]
    [InlineData(null, "Visual match", "Visual match")]
    public void KindLabel_IsHiddenWhenTheNameAlreadySaysIt(string? name, string? kind, string? expected)
        => Assert.Equal(expected, MarkerCardText.KindLabel(name, kind));

    [Theory]
    // MCP writer: subkind label · score · media name.
    [InlineData("Dissolve · 96% · tekken-ko-set", "Dissolve", "tekken-ko-set")]
    [InlineData("Hard cut · 64% · tekken-ko-set", "Hard cut", "tekken-ko-set")]
    [InlineData("Visual match · 80% · tekken-ko-set", "Visual match", "tekken-ko-set")]
    [InlineData("Audio moment · 63% · Track A1 · tekken-ko-set", "Audio moment (A1)", "Track A1 · tekken-ko-set")]
    // Media panel writer: nothing repeats, so the note stays.
    [InlineData("Transition · 0.8 s", "Fade / Dissolve", "Transition · 0.8 s")]
    [InlineData("Audio track 1 · 2.4 s", "Audio moment (A1)", "Audio track 1 · 2.4 s")]
    // A user's own comment is kept, unless it is only the name again.
    [InlineData("Check the color here", "Intro", "Check the color here")]
    [InlineData("intro", "Intro", null)]
    public void DistinctNote_DropsWhatTheCardAlreadyShows(string note, string name, string? expected)
        => Assert.Equal(expected, MarkerCardText.DistinctNote(note, name, KindFor(name), ShortKindFor(name), Score(note)));

    [Fact]
    public void DistinctNote_IsNullWhenEveryPartRepeats()
        => Assert.Null(MarkerCardText.DistinctNote("Shot cut · 96%", "Shot cut", "Shot cut", "Shot cut", "96%"));

    [Fact]
    public void DistinctNote_CollapsesARepeatedPartAndKeepsOrder()
        => Assert.Equal("Track 2 · clip", MarkerCardText.DistinctNote("Track 2 · clip · Track 2", "Name"));

    [Fact]
    public void DistinctNote_JoinsLinesIntoOne()
        => Assert.Equal("first second", MarkerCardText.DistinctNote("first\r\nsecond", "Name"));

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void DistinctNote_EmptyIsNull(string? note) => Assert.Null(MarkerCardText.DistinctNote(note, "Name"));

    [Theory]
    [InlineData("00:00:06:20", "00:00:07:03", "00:00:06:20 – 07:03")]
    [InlineData("00:00:06:20", "00:00:06:28", "00:00:06:20 – 06:28")]
    [InlineData("00:00:59:20", "00:01:00:03", "00:00:59:20 – 01:00:03")]
    [InlineData("00:59:59:20", "01:00:00:03", "00:59:59:20 – 01:00:00:03")]
    [InlineData("00:00:59;28", "00:01:00;02", "00:00:59;28 – 01:00;02")]
    [InlineData("01:12", "01:20", "01:12 – 01:20")]
    [InlineData("00:00:06:20", null, "00:00:06:20")]
    [InlineData("00:00:06:20", "00:00:06:20", "00:00:06:20")]
    public void FormatRange_ShortensTheEndToTheFieldsThatChange(string start, string? end, string expected)
        => Assert.Equal(expected, MarkerCardText.FormatRange(start, end));

    [Fact]
    public void CompactEnd_KeepsTheEndWholeWhenTheShapesDiffer()
        => Assert.Equal("1:00:00:03", MarkerCardText.CompactEnd("59:59:20", "1:00:00:03"));

    private static string? KindFor(string name) => name switch
    {
        "Dissolve" or "Hard cut" or "Fade / Dissolve" => "Shot cut",
        "Visual match" => "Visual match",
        "Audio moment (A1)" => "Audio moment",
        _ => null,
    };

    private static string? ShortKindFor(string name) => name switch
    {
        "Visual match" => "Visual",
        "Audio moment (A1)" => "Audio",
        _ => KindFor(name),
    };

    private static string? Score(string note)
    {
        foreach (var part in note.Split('·'))
        {
            var t = part.Trim();
            if (t.EndsWith('%'))
                return t;
        }
        return null;
    }
}
