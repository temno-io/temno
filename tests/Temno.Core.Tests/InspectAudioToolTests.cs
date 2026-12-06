using System.Text.Json.Nodes;
using Temno.Core.Agent;
using Temno.Core.Models;
using Temno.Core.Session;
using Temno.Mcp;
using Xunit;

namespace Temno.Core.Tests;

[Collection("EnvRegistry")]
public sealed class InspectAudioToolTests : IDisposable
{
    private readonly string _dir = FfmpegFixture.CreateTempDirectory();
    private readonly ProjectSession _session = ProjectSession.CreateNew(fps: 30);
    private string ToneFile => Path.Combine(_dir, "tone.wav");

    public InspectAudioToolTests()
    {
        _session.Manifest.Entries.Add(new MediaManifestEntry
        {
            Id = "tone", Name = "tone", Type = ClipType.audio, Duration = 4, HasAudio = true,
            Source = MediaSource.External(ToneFile),
        });
        ProjectHub.ActiveSession = _session;
    }

    public void Dispose()
    {
        ProjectHub.ActiveSession = null;
        FfmpegFixture.DeleteTempDirectory(_dir);
    }

    private Task CreateToneAsync() => FfmpegFixture.RunAsync("-hide_banner", "-loglevel", "error", "-f", "lavfi",
        "-i", "sine=frequency=1000:sample_rate=48000:duration=4", "-af", "volume=0:enable='lt(t,1)'",
        "-ac", "2", "-c:a", "pcm_f32le", ToneFile);

    private static Clip Placement(string id, double gain = 1) => new()
    {
        Id = id, MediaRef = "tone", MediaType = ClipType.audio, SourceClipType = ClipType.audio,
        StartFrame = 45, DurationFrames = 60, TrimStartFrame = 45, Volume = gain,
    };

    private static JsonObject Inspect(string json)
    {
        var result = ToolExecutor.Execute("inspect_audio", JsonNode.Parse(json)!.AsObject());
        Assert.False(result.IsError, result.Content[0].Text);
        return JsonNode.Parse(result.Content[0].Text!)!.AsObject();
    }

    private static void Fails(string json)
    {
        var result = ToolExecutor.Execute("inspect_audio", JsonNode.Parse(json)!.AsObject());
        Assert.True(result.IsError, result.Content[0].Text);
    }

    [Fact]
    public async Task ScopesPreserveSourceAndPlacementClocksAndMeasureActualTrackGains()
    {
        await CreateToneAsync();
        var timeline = _session.ActiveTimeline;
        var voice = Placement("voice", gain: 2);
        voice.LinkGroupId = "pair";
        timeline.Tracks[2].Clips.Add(voice);
        timeline.Tracks[3].Clips.Add(Placement("bed", gain: .5));
        _session.Manifest.Entries.Add(new MediaManifestEntry
        {
            Id = "camera", Type = ClipType.video, Duration = 4, HasAudio = false,
            Source = MediaSource.External(Path.Combine(_dir, "camera.mp4")),
        });
        timeline.Tracks[0].Clips.Add(new Clip
        {
            Id = "picture", MediaRef = "camera", StartFrame = 50, DurationFrames = 55,
            SourceClipType = ClipType.video, MediaType = ClipType.video, LinkGroupId = "pair",
        });
        int revision = _session.Revision;
        var silence = Inspect("""{"mediaRef":"tone","startFrame":0,"endFrame":15}""");
        Assert.Null(silence["rmsDbfs"]);
        var source = Inspect("""{"mediaRef":"tone","startFrame":45,"endFrame":75}""");
        double reference = source["rmsDbfs"]!.GetValue<double>();

        var clip = Inspect("""{"clipId":"voice"}""");
        Assert.Equal(45, (int)clip["startFrame"]!);
        Assert.Equal(105, (int)clip["endFrame"]!);
        Assert.InRange((double)clip["rmsDbfs"]! - reference, 6.019, 6.022);
        var picture = Inspect("""{"clipId":"picture","startFrame":60,"endFrame":90}""");
        Assert.InRange((double)picture["rmsDbfs"]! - reference, 6.019, 6.022);
        var tracks = Inspect("""{"trackIndex":2,"compareTrackIndex":3,"startFrame":60,"endFrame":90}""");
        Assert.InRange((double)tracks["rmsDbfs"]! - reference, 6.019, 6.022);
        Assert.InRange((double)tracks["dialogueToBedDb"]!, 12.040, 12.043);
        var mix = Inspect("""{"startFrame":60,"endFrame":90}""");
        Assert.InRange((double)mix["rmsDbfs"]! - reference, 7.957, 7.961);
        Assert.Equal(revision, _session.Revision);
        Assert.False(_session.CanUndo());
        Assert.True(McpExternalAccessPolicy.IsReadOnlyTool("inspect_audio"));
        Assert.True(HostedTurnReport.IsReadOnly("inspect_audio"));
    }

    [Fact]
    public async Task PictureWithTwoLinkedSoundRecordingsRequiresAnExplicitAudioClip()
    {
        await CreateToneAsync();
        var timeline = _session.ActiveTimeline;
        var boom = Placement("boom");
        var lav = Placement("lav");
        boom.LinkGroupId = lav.LinkGroupId = "both-mics";
        timeline.Tracks[2].Clips.Add(boom);
        timeline.Tracks[3].Clips.Add(lav);
        timeline.Tracks[0].Clips.Add(new Clip
        {
            Id = "picture", MediaRef = "camera", StartFrame = 50, DurationFrames = 55,
            SourceClipType = ClipType.video, MediaType = ClipType.video, LinkGroupId = "both-mics",
        });
        var result = ToolExecutor.Execute("inspect_audio", new JsonObject { ["clipId"] = "picture" });
        Assert.True(result.IsError);
        Assert.Contains("audio clipId", result.Content[0].Text, StringComparison.OrdinalIgnoreCase);
        Assert.NotNull(Inspect("""{"clipId":"lav"}""")["rmsDbfs"]);
    }

    [Fact]
    public async Task NestedCarrierContributesOnceWithItsPlacementGain()
    {
        await CreateToneAsync();
        var child = new Timeline { Fps = 30, Tracks = [new Track { Type = ClipType.audio }] };
        var inner = Placement("inner");
        inner.StartFrame = 0;
        child.Tracks[0].Clips.Add(inner);
        _session.ProjectFile.Timelines.Add(child);
        _session.ActiveTimeline.Tracks[1].Clips.Add(new Clip
        {
            Id = "carrier", MediaRef = child.Id, MediaType = ClipType.sequence, SourceClipType = ClipType.sequence,
            StartFrame = 15, DurationFrames = 60, Volume = .5,
        });
        var source = Inspect("""{"mediaRef":"tone","startFrame":45,"endFrame":75}""");
        var mix = Inspect("""{"startFrame":20,"endFrame":50}""");
        Assert.InRange((double)source["rmsDbfs"]! - (double)mix["rmsDbfs"]!, 6.019, 6.022);
    }

    [Theory]
    [InlineData("""{"mediaRef":"tone","trackIndex":2}""")]
    [InlineData("""{"mediaRef":"tone","endFrame":121}""")]
    [InlineData("""{"clipId":"voice","startFrame":0}""")]
    [InlineData("""{"trackIndex":2,"endFrame":106}""")]
    [InlineData("""{"startFrame":50,"endFrame":49}""")]
    [InlineData("""{"trackIndex":2,"compareTrackIndex":2}""")]
    [InlineData("""{"trackIndex":99}""")]
    public async Task InvalidSelectorOrRangeIsAnError(string arguments)
    {
        await CreateToneAsync();
        _session.ActiveTimeline.Tracks[2].Clips.Add(Placement("voice"));
        Fails(arguments);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task UnavailableMediaCannotBeReportedAsAMeasuredSilentFile(bool restricted)
    {
        _session.ActiveTimeline.Tracks[2].Clips.Add(Placement("voice"));
        if (restricted)
        {
            await CreateToneAsync();
            ProjectHub.ActiveSession = ProjectSession.FromTemplate(_session.ProjectFile, _session.Manifest);
        }
        Fails("""{"mediaRef":"tone"}""");
        Fails("""{"clipId":"voice"}""");
    }
}
