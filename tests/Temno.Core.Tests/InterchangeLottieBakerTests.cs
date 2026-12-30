using System.Diagnostics;
using System.Text.Json.Nodes;
using System.Xml.Linq;
using Temno.Core.Models;
using Temno.Core.Session;
using Temno.Mcp;
using Temno.Media;
using Temno.Media.Export;
using Temno.Media.Lottie;
using Xunit;

namespace Temno.Core.Tests;

[Collection("EnvRegistry")]
public sealed class InterchangeLottieBakerTests : IDisposable
{
    private readonly DirectoryInfo _directory = Directory.CreateTempSubdirectory("temno-lottie-mov-");
    private string Source => Path.Combine(_directory.FullName, "moving box.json");
    private string Movie => Path.Combine(_directory.FullName, "moving box.mov");

    public InterchangeLottieBakerTests()
    {
        File.WriteAllText(Source, """
            {
              "v":"5.9.6","fr":30,"ip":0,"op":8,"w":128,"h":64,"assets":[],
              "layers":[{"ind":1,"ty":4,"nm":"Box","sr":1,"ip":0,"op":8,"st":0,
                "ks":{"o":{"a":0,"k":100},"r":{"a":0,"k":0},"a":{"a":0,"k":[0,0,0]},"s":{"a":0,"k":[100,100,100]},
                  "p":{"a":1,"k":[
                    {"t":0,"s":[16,32,0],"o":{"x":[0.33],"y":[0]},"i":{"x":[0.67],"y":[1]}},
                    {"t":7,"s":[112,32,0]}]}},
                "shapes":[{"ty":"gr","it":[
                  {"ty":"rc","d":1,"s":{"a":0,"k":[20,20]},"p":{"a":0,"k":[0,0]},"r":{"a":0,"k":0}},
                  {"ty":"fl","c":{"a":0,"k":[1,0.4,0,1]},"o":{"a":0,"k":50},"r":1},
                  {"ty":"tr","p":{"a":0,"k":[0,0]},"a":{"a":0,"k":[0,0]},"s":{"a":0,"k":[100,100]},
                   "r":{"a":0,"k":0},"o":{"a":0,"k":100}}
                ]}]
              }]
            }
            """);
    }

    public void Dispose()
    {
        ProjectHub.ActiveSession = null;
        _directory.Delete(recursive: true);
    }

    private ProjectSession WithNestedAnimation(bool blocked = false)
    {
        var nested = new Timeline
        {
            Width = 128, Height = 64, Rate = new FrameRate(30000, 1001),
            Tracks = [new Track { Clips =
            [
                new Clip { MediaType = ClipType.lottie, SourceClipType = ClipType.lottie,
                    MediaRef = "animation", TrimStartFrame = 2, DurationFrames = 4, Speed = 1.5 },
            ] }],
        };
        var root = new Timeline { Tracks = [new Track { Clips =
        [
            new Clip { MediaType = ClipType.sequence, SourceClipType = ClipType.sequence,
                MediaRef = nested.Id, DurationFrames = 4 },
        ] }] };
        var file = new ProjectFile { Timelines = [root, nested], ActiveTimelineId = root.Id };
        var manifest = new MediaManifest { Entries =
        [
            new MediaManifestEntry { Id = "animation", Type = ClipType.lottie, Source = MediaSource.External(Source) },
        ] };
        return blocked ? ProjectSession.FromTemplate(file, manifest) : new ProjectSession(file, manifest);
    }

    [Theory]
    [InlineData("fcpxml")]
    [InlineData("xml")]
    public void ExportProject_BakesNestedAnimationWithoutChangingProjectAndReadsFormatTags(string mode)
    {
        using var camera = Process.Start(new ProcessStartInfo(FFmpegResolver.GetFFmpegPath())
        {
            CreateNoWindow = true, UseShellExecute = false,
            ArgumentList =
            {
                "-v", "error", "-f", "lavfi", "-i", "color=s=96x54:r=60000/1001:d=0.2",
                "-metadata", "timecode=01:00:00;00", "-write_tmcd", "0", "-movflags", "+use_metadata_tags",
                "-c:v", "mpeg4", Movie,
            },
        })!;
        Assert.True(camera.WaitForExit(15000));
        Assert.Equal(0, camera.ExitCode);

        var session = WithNestedAnimation();
        session.ProjectFile.Timelines[1].Tracks.Add(new Track { Clips = [new Clip { MediaRef = "cam", DurationFrames = 4 }] });
        session.Manifest.Entries.Add(new MediaManifestEntry
        {
            Id = "cam", Source = MediaSource.External(Movie), Type = ClipType.video, Duration = 0.2,
        });
        var before = session.ProjectFile.Encode();
        var manifest = session.Manifest.Encode();
        ProjectHub.ActiveSession = session;
        var output = Path.Combine(_directory.FullName, "out." + mode);
        var result = ToolExecutor.Execute("export_project", new JsonObject { ["mode"] = mode, ["outputPath"] = output });
        Assert.False(result.IsError, result.Content?[0].Text);
        var receipt = JsonNode.Parse(result.Content![0].Text!)!;
        Assert.Empty(receipt["omissions"]!.AsArray());
        var movie = Assert.Single(receipt["companionFiles"]!.AsArray())!.GetValue<string>();
        Assert.True(File.Exists(movie));
        var xml = XDocument.Load(output);
        Assert.DoesNotContain(".json", xml.ToString());
        if (mode == "fcpxml")
        {
            var baked = Assert.Single(xml.Descendants("asset"), a => new Uri((string)a.Element("media-rep")!.Attribute("src")!).LocalPath == movie);
            Assert.Equal("1001/7500s", (string?)baked.Attribute("duration"));
            Assert.Contains(xml.Descendants("asset"), a => (string?)a.Attribute("start") == "8999991/2500s");
        }
        else
        {
            Assert.Contains(xml.Descendants("pathurl"), e => new Uri(e.Value).LocalPath == movie);
            Assert.Contains(xml.Descendants("timecode"), e => (string?)e.Element("frame") == "215784"
                && (string?)e.Element("string") == "01;00;00;00");
        }
        Assert.Equal(before, session.ProjectFile.Encode());
        Assert.Equal(manifest, session.Manifest.Encode());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task BlockedMedia_RemainsUnprobedAndUnbaked(bool fcpxml)
    {
        var session = WithNestedAnimation(blocked: true);
        session.Manifest.Entries.Add(new MediaManifestEntry { Id = "cam", Source = MediaSource.External(Movie) });
        session.ActiveTimeline.Tracks.Add(new Track { Clips = [new Clip { MediaRef = "cam", DurationFrames = 4 }] });
        var output = Path.Combine(_directory.FullName, "out.xml");
        var (report, companions) = await InterchangeMediaExporter.ExportAsync(
            session, session.ActiveTimeline.Id, output, fcpxml, overwrite: false);
        Assert.Empty(companions);
        Assert.Contains("Lottie", Assert.Single(report.Omissions).Detail);
        Assert.Contains("moving%20box.mov", File.ReadAllText(output));
        Assert.Empty(_directory.GetFiles("*.mov"));
    }

    [Fact]
    public async Task PublishCollision_RollsBackNewCompanionsOnly()
    {
        var session = WithNestedAnimation();
        var output = Path.Combine(_directory.FullName, "out.xml");
        File.WriteAllText(output, "previous XML");
        File.WriteAllText(Movie, "previous movie");
        await Assert.ThrowsAsync<IOException>(() => InterchangeMediaExporter.ExportAsync(
            session, session.ActiveTimeline.Id, output, fcpxml: true, overwrite: false));
        Assert.Equal("previous XML", File.ReadAllText(output));
        Assert.Equal("previous movie", File.ReadAllText(Movie));
        Assert.Equal(3, _directory.GetFiles().Length);
    }

    [Fact]
    public async Task BakedMovie_MatchesTrimmedRetimedAnimationAndHold_WithStraightAlphaAndExactRate()
    {
        var rate = new FrameRate(30000, 1001);
        var timeline = new Timeline { Rate = rate, Width = 128, Height = 64 };
        var clip = new Clip
        {
            MediaType = ClipType.lottie, SourceClipType = ClipType.lottie,
            StartFrame = 50, DurationFrames = 6, TrimStartFrame = 2, Speed = 2, Opacity = 0.25,
            ScaleTrack = new() { Keyframes = [new() { Frame = 0, Value = new(0.5, 0.5) }, new() { Frame = 5, Value = new(2, 2) }] },
        };
        var (width, height) = await InterchangeLottieBaker.BakeAsync(Source, Movie, clip, timeline);
        Assert.Equal((256, 128), (width, height));
        var info = await new FfmpegMediaProbe().ProbeAsync(Movie);
        Assert.Equal("png", info.VideoCodecName);
        Assert.Equal("rgba", info.VideoPixelFormat);
        Assert.False(info.HasAudio);
        Assert.Equal(rate.FramesPerSecond, info.Fps!.Value, 9);
        Assert.Equal(rate.SecondsForFrames(clip.DurationFrames), info.DurationSeconds, 6);

        using var decoder = await FfmpegPlaybackDecoder.StartAsync(Movie, 0, rate.Numerator, width, height,
            width, height, pixelFormat: "rgba", outputFpsDenominator: rate.Denominator);
        byte[]? first = null;
        for (var i = 0; i < clip.DurationFrames; i++)
        {
            using var frame = await decoder.ReadFrameAsync();
            // The animation ends on source frame 7. The last three picture frames must hold it.
            var seconds = Math.Min(rate.SecondsForFrames(2 + 2 * i), 7.0 / 30);
            using var expected = ThorVgLottieEngine.Shared.RenderFrame(Source, seconds, width, height);
            Assert.Equal(expected.Data, frame.Data);
            if (i == 0)
            {
                first = frame.Data;
                Assert.Equal(0, first[3]);
                Assert.Contains(first.Where((_, index) => index % 4 == 3), a => a is >= 125 and <= 130);
            }
            else Assert.NotEqual(first, frame.Data);
        }
        await Assert.ThrowsAsync<EndOfStreamException>(() => decoder.ReadFrameAsync());
    }

    [Fact]
    public async Task CancellationAndCollision_LeaveExistingFileAndNoPartials()
    {
        File.WriteAllText(Movie, "existing");
        var timeline = new Timeline { Width = 128, Height = 64 };
        var clip = new Clip { MediaType = ClipType.lottie, DurationFrames = 2 };
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            InterchangeLottieBaker.BakeAsync(Source, Movie, clip, timeline, new CancellationToken(true)));
        await Assert.ThrowsAsync<IOException>(() => InterchangeLottieBaker.BakeAsync(Source, Movie, clip, timeline));
        Assert.Equal("existing", File.ReadAllText(Movie));
        Assert.Equal(2, _directory.GetFiles().Length);
    }
}
