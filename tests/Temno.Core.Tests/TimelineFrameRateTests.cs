using System.Text.Json;
using System.Text.Json.Nodes;
using System.Xml.Linq;
using Temno.Core.Editing;
using Temno.Core.Export;
using Temno.Core.IO;
using Temno.Core.Models;
using Temno.Core.Session;
using Temno.Media.Audio;
using Temno.Media.Export;
using Temno.Media.Playback;
using Xunit;

namespace Temno.Core.Tests;

public sealed class TimelineFrameRateTests
{
    [Fact]
    public void WholeRateTimelineRetainsLegacyBytes()
    {
        const string legacy = """
            {"id":"T","name":"Main","fps":30,"width":1920,"height":1080,"settingsConfigured":false,"tracks":[],"markers":[],"transitions":[]}
            """;
        var options = new JsonSerializerOptions(JsonOptions.ForProject) { WriteIndented = false };
        var timeline = JsonSerializer.Deserialize<Timeline>(legacy, options)!;
        Assert.Equal(new FrameRate(30), timeline.Rate);
        Assert.False(timeline.UsesDropFrame);
        Assert.Equal(legacy, JsonSerializer.Serialize(timeline, options));
    }

    [Theory]
    [InlineData(24000, 24, false, 86314)]
    [InlineData(30000, 30, true, 107892)]
    [InlineData(60000, 60, true, 215784)]
    public void FractionalClockSurvivesProjectRoundTrip(int n, int nominal, bool drop, int nearestHour)
    {
        var rate = new FrameRate(n, 1001);
        var timeline = new Timeline { Rate = rate };
        var json = JsonSerializer.SerializeToNode(timeline, JsonOptions.ForProject)!;
        Assert.Equal(nominal, json["fps"]!.GetValue<int>());
        Assert.Equal(n, json["fpsNumerator"]!.GetValue<int>());
        Assert.Equal(1001, json["fpsDenominator"]!.GetValue<int>());
        Assert.Equal(rate, json.Deserialize<Timeline>(JsonOptions.ForProject)!.Rate);
        Assert.Equal(drop, timeline.UsesDropFrame);
        Assert.Equal(nearestHour, (int)Math.Round(rate.FramesForSeconds(3600)));
        Assert.InRange(Math.Abs(rate.SecondsForFrames(nearestHour) - 3600), 0, rate.SecondsForFrames(0.5));
    }

    [Fact]
    public void LegacyIntegerAssignmentSwitchesFractionalProjectToWholeRate()
    {
        var timeline = new Timeline { Rate = new FrameRate(30000, 1001), DropFrame = false };
        timeline.Fps = 30;
        Assert.Equal(new FrameRate(30), timeline.Rate);
        Assert.Null(timeline.FpsNumerator);
        Assert.Null(timeline.DropFrame);
    }

    [Fact]
    public void MissingOrConflictingPairFallsBackToLegacyFpsRegardlessOfJsonOrder()
    {
        foreach (var data in new[] { """{"fpsNumerator":30000,"fps":24,"fpsDenominator":1001}""",
            """{"fps":24,"fpsDenominator":0}""", """{"fps":24,"fpsNumerator":24000}""" })
            Assert.Equal(new FrameRate(24), JsonSerializer.Deserialize<Timeline>(data)!.Rate);
    }

    [Fact]
    public void AbsoluteSampleBoundariesAndSourceSeekAgreeAtOneHour()
    {
        var rate = new FrameRate(30000, 1001);
        Assert.Equal(172799827L, AudioMixer.SampleOffsetForFrame(107892, rate, 48000));
        Assert.Equal(-172799827L, AudioMixer.SampleOffsetForFrame(-107892, rate, 48000));
        Assert.Equal(158759841L, AudioMixer.SampleOffsetForFrame(107892, rate, 44100));
        var clip = new Clip { StartFrame = 0, DurationFrames = 107893, Speed = 1 };
        var seconds = TimelineFrameResolver.SourceSecondsAt(clip, 107892, rate);
        Assert.Equal(3599.9964, seconds, 9);
        Assert.Equal(107892, TimelineFrameResolver.TimelineFrameAt(clip, seconds, rate));
        var block = AudioMixer.Mix([], 107891, 1, rate, 48000, 1);
        Assert.Equal(172799827L - rate.SampleOffset(107891, 48000), block.LongLength);
    }

    [Theory]
    [InlineData(30, 1800, "00:01:00;02")]
    [InlineData(30, 17982, "00:10:00;00")]
    [InlineData(30, 107892, "01:00:00;00")]
    [InlineData(60, 3600, "00:01:00;04")]
    [InlineData(60, 215784, "01:00:00;00")]
    public void DropFrameLabelsAtMinuteTenMinutesAndHour(int nominal, int frame, string expected)
        => Assert.Equal(expected, TimelineGeometry.FormatTimecodeFull(frame, nominal, true));

    [Fact]
    public void PlaybackAndSmartCopyUseTheActualRate()
    {
        var rate = new FrameRate(30000, 1001);
        var time = new TestTime();
        var clock = new PlaybackClock(time, rate, 200000);
        clock.Play();
        time.ElapsedSeconds = 3600;
        Assert.Equal(107892, clock.Tick());

        var source = new VideoStreamInfo("h264", null, 320, 180, "yuv420p", 29.97, null, null, null, null, [])
        {
            ProbedRate = new FrameRate(60000, 2002),
        };
        Assert.True(source.Matches(rate));
        Assert.False(source.Matches(new FrameRate(30)));
        Assert.False((source with { ProbedRate = new FrameRate(2997, 100) }).Matches(rate));
    }

    private sealed class TestTime : ITimeSource
    {
        public double ElapsedSeconds { get; set; }
    }

    [Fact]
    public void ACanvasChangePreservesEachTimelinesRateAndDisplayMode()
    {
        var session = ProjectSession.CreateNew(frameRate: new FrameRate(30000, 1001), dropFrame: false);
        session.ProjectFile.Timelines.Add(new Timeline { Rate = new FrameRate(24000, 1001) });
        Assert.True(EditCommands.SetProjectSettings(session, null, 640, 360, null, null).Ok);
        Assert.Equal(new FrameRate(30000, 1001), session.ActiveTimeline.Rate);
        Assert.False(session.ActiveTimeline.UsesDropFrame);
        Assert.Equal(new FrameRate(24000, 1001), session.ProjectFile.Timelines[1].Rate);
        Assert.True(EditCommands.SetProjectSettings(session, 30, null, null, null, null).Ok);
        Assert.All(session.ProjectFile.Timelines, t =>
        {
            Assert.Null(t.FpsNumerator);
            Assert.Null(t.FpsDenominator);
            Assert.Null(t.DropFrame);
        });
    }

    [Theory]
    [InlineData(true, "DF")]
    [InlineData(false, "NDF")]
    public void InterchangeCarriesExactRateAndSelectedDisplayMode(bool drop, string mode)
    {
        var timeline = new Timeline { Rate = new FrameRate(30000, 1001), DropFrame = drop,
            Tracks = [new Track { Clips = [new Clip { DurationFrames = 30 }] }] };
        var resolver = new MediaResolver(() => new MediaManifest(), () => null);
        var xmeml = XDocument.Parse(XmemlExporter.Render(timeline, resolver)).Descendants("sequence").First();
        Assert.Equal("30", xmeml.Element("rate")!.Element("timebase")!.Value);
        Assert.Equal("TRUE", xmeml.Element("rate")!.Element("ntsc")!.Value);
        Assert.Equal(mode, xmeml.Element("timecode")!.Element("displayformat")!.Value);
        var fcpxml = XDocument.Parse(FcpXmlExporter.Render(timeline, resolver));
        var sequence = fcpxml.Descendants("project").Single().Element("sequence")!;
        Assert.Equal(mode, (string?)sequence.Attribute("tcFormat"));
        Assert.Equal("1001/1000s", (string?)sequence.Attribute("duration"));
        Assert.Contains(fcpxml.Descendants("format"), format => (string?)format.Attribute("frameDuration") == "1001/30000s");
    }
}
