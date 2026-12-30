using System.Security.Cryptography;
using Temno.Core.Export;
using Temno.Core.IO;
using Temno.Core.Models;
using Temno.Core.Preview;
using Temno.Core.Session;
using Temno.Core.Ui;
using Temno.Media;
using Temno.Media.Compositing;
using Temno.Media.Effects;
using Temno.Media.Hardware;
using Temno.Media.Playback;
using Xunit;
using Xunit.Abstractions;

namespace Temno.Core.Tests;

public sealed class AdjustmentLayerTests(ITestOutputHelper output)
{
    [Theory]
    [InlineData(5, null, 8, 5, 20)]
    [InlineData(null, 15, 8, 0, 15)]
    [InlineData(5, 15, 8, 5, 15)]
    [InlineData(null, null, 8, 8, 20)]
    [InlineData(null, null, 20, 20, 170)]
    public void LibraryPlacement_HandlesEitherMarkOrPlayhead(int? markIn, int? markOut, int playhead, int start, int end)
    {
        var session = ProjectSession.CreateNew();
        var timeline = session.ActiveTimeline;
        timeline.Tracks[0] = Picture("base");
        timeline.InFrame = markIn;
        timeline.OutFrame = markOut;
        var result = MediaLibraryCommands.AddAdjustmentLayerAtPlayhead(session, playhead, out var clip);
        Assert.True(result.Ok, result.Error);
        Assert.Same(clip, Assert.Single(timeline.Tracks[0].Clips));
        Assert.Equal((start, end), (clip!.StartFrame, clip.EndFrame));
    }

    private static Clip Adjustment() => new()
    {
        MediaRef = Clip.AdjustmentMediaRef, MediaType = ClipType.image, SourceClipType = ClipType.image,
        StartFrame = 10, DurationFrames = 5,
        Effects = [new Effect { Type = "color.exposure", Params = new() { ["ev"] = new() { Value = 1 } } }],
    };

    [Fact]
    public async Task ReusableLibraryLayer_RoundTripsAndGradesWithoutDecodingItsStill()
    {
        var root = FfmpegFixture.CreateTempDirectory();
        try
        {
            var session = ProjectSession.CreateNew();
            var package = Path.Combine(root, "Adjustment.temno");
            session.Save(package);
            Assert.True(MediaLibraryCommands.CreateFolder(session, "Looks", null, out var folder).Ok);
            Assert.True(MediaLibraryCommands.CreateAdjustmentAsset(session, folder, out var first).Ok);
            Assert.Equal(folder, first!.FolderId);
            Assert.Empty(session.ActiveTimeline.Tracks.SelectMany(t => t.Clips));
            Assert.False(MediaLibraryQuery.IsEntryOffline(session, first, out var still, out _));
            Assert.True(File.Exists(still));
            Assert.True(MediaLibraryCommands.CreateAdjustmentAsset(session, folder, out var second).Ok);
            Assert.NotEqual(first.Name, second!.Name);
            Assert.NotEqual(first.Id, second.Id);
            session.Undo();
            Assert.Single(session.Manifest.Entries);
            session.Redo();
            Assert.True(EditCommands.RenameMediaEntry(session, first.Id, "Night grade").Ok);
            session.ActiveTimeline.Tracks[1] = Picture("base");
            Assert.True(MediaLibraryCommands.PlaceAdjustmentAsset(session, first.Id, 0, 0, out var one).Ok);
            one!.Effects = Adjustment().Effects;
            Assert.True(MediaLibraryCommands.PlaceAdjustmentAsset(session, first.Id, 10, null, out var two).Ok);
            Assert.NotEqual(one.Id, two!.Id);
            Assert.Null(two.Effects);
            session.Save();
            var saved = ProjectSession.Open(package);
            Assert.Equal(2, MediaLibraryQuery.BuildTimelineUsageMap(saved)[first.Id].Count);
            var layer = Assert.Single(saved.ActiveTimeline.Tracks[1].Clips);
            Assert.True(layer.IsAdjustmentLayer);
            Assert.Equal("Night grade", ClipPresentation.Title(layer, saved.Manifest));
            Assert.Equal("base", Assert.Single(ExportMediaPreflight.Collect(saved.ActiveTimeline, saved.Manifest).Candidates).Reference);
            using var renderer = new TimelineFrameRenderer(new Frames(), Resolver, new CpuCompositor());
            using var rendered = await renderer.RenderAsync(saved.ActiveTimeline, 10, 2, 1);
            Assert.True(rendered!.Data[0] > 32);
            Assert.False(EditCommands.RemoveMediaEntry(saved, first.Id).Ok);
        }
        finally { FfmpegFixture.DeleteTempDirectory(root); }
    }

    [Fact]
    public void AdjustmentDrop_PreservesOccupiedTrackAndIsOneUndoStep()
    {
        var session = ProjectSession.CreateNew();
        var timeline = session.ActiveTimeline;
        timeline.Tracks[0] = Picture("base");
        var asset = new MediaManifestEntry { Id = "temno-adjustment-" + Timeline.NewId(), Type = ClipType.image };
        session.Manifest.Entries.Add(asset);
        var before = session.ProjectFile.Encode();
        var target = MediaLibraryCommands.PlanAdjustmentDrop(timeline, 8, 0);
        Assert.Equal(new MediaLibraryCommands.AdjustmentDrop(0, true, 8, 20), target);
        Assert.True(MediaLibraryCommands.PlaceAdjustmentAsset(session, asset.Id, 8, 0, out var placed).Ok);
        Assert.Same(placed, Assert.Single(timeline.Tracks[0].Clips));
        Assert.Equal("base", Assert.Single(timeline.Tracks[1].Clips).Id);
        Assert.Equal(5, timeline.Tracks.Count);
        session.Undo();
        Assert.Equal(before, session.ProjectFile.Encode());
        session.Redo();
        Assert.True(Assert.Single(session.ActiveTimeline.Tracks[0].Clips).IsAdjustmentLayer);
    }

    [Fact]
    public void AdjustmentDrop_RejectsMissingAssetsAndInvalidTracks()
    {
        var session = ProjectSession.CreateNew();
        var timeline = session.ActiveTimeline;
        timeline.Tracks[0].Locked = true;
        timeline.Tracks[1].Hidden = true;
        foreach (var index in new[] { -1, 0, 1, 2, 100 })
            Assert.Null(MediaLibraryCommands.PlanAdjustmentDrop(timeline, 0, index));
        Assert.False(MediaLibraryCommands.PlaceAdjustmentAsset(session, "missing", 0, null, out _).Ok);
        Assert.False(Clip.IsAdjustmentReference("temno-adjustment-photo"));
        Assert.False(session.CanUndo());
    }

    [Fact]
    public void ContextPlacement_HonorsClickOrPictureSelectionWithoutChangingMarks()
    {
        var session = ProjectSession.CreateNew();
        var timeline = session.ActiveTimeline;
        timeline.InFrame = 2;
        timeline.OutFrame = 5;
        timeline.Tracks[0] = Picture("unselected title");
        timeline.Tracks[1].Clips = [
            new Clip { Id = "a", StartFrame = 12, DurationFrames = 8 },
            new Clip { Id = "b", StartFrame = 28, DurationFrames = 20 },
        ];
        timeline.Tracks[2].Clips.Add(new Clip { Id = "audio", MediaType = ClipType.audio, DurationFrames = 90 });
        Assert.False(MediaLibraryCommands.AddAdjustmentOverSelection(session, new HashSet<string> { "audio" }, out _).Ok);
        Assert.True(MediaLibraryCommands.AddAdjustmentOverSelection(session, new HashSet<string> { "a", "b", "audio" }, out var over).Ok);
        Assert.Same(over, Assert.Single(timeline.Tracks[1].Clips));
        Assert.Equal((12, 48), (over!.StartFrame, over.EndFrame));
        Assert.True(MediaLibraryCommands.AddAdjustmentLayerHere(session, 35, out var here).Ok);
        Assert.Equal((35, 90), (here!.StartFrame, here.EndFrame));
        Assert.Equal((2, 5), (timeline.InFrame!.Value, timeline.OutFrame!.Value));
    }

    private static Track Picture(string id, double opacity = 1) => new()
    {
        Clips = [new Clip { Id = id, MediaRef = id, Opacity = opacity, DurationFrames = 20 }],
    };

    private static readonly MediaManifest Manifest = new()
    {
        Entries = new[] { "base", "overlay", "above" }.Select(id => new MediaManifestEntry
        {
            Id = id, Source = MediaSource.External($"/media/{id}.mp4"),
        }).ToList(),
    };

    private static readonly MediaResolver Resolver = new(() => Manifest, () => null);

    private sealed class Frames : IFrameSource
    {
        public Task<VideoFrame> GetFrameAsync(string path, double seconds, CancellationToken cancellationToken = default)
            => Task.FromResult(new VideoFrame(2, 1, Path.GetFileNameWithoutExtension(path) switch
            {
                "base" => [32, 180, 64, 255, 80, 12, 40, 255],
                "overlay" => [196, 4, 32, 255, 40, 156, 24, 255],
                "above" => [12, 37, 55, 255, 0, 0, 0, 0],
                _ => throw new InvalidOperationException("Unexpected file decode"),
            }, "rgba"));
    }

    [Theory]
    [InlineData(1.0, null)]
    [InlineData(0.5, null)]
    [InlineData(0.5, "multiply")]
    public async Task Exposure_GradesFlattenedLowerTracks_AtExactBoundaries(double opacity, string? blend)
    {
        var adjustment = Adjustment();
        adjustment.Opacity = opacity;
        adjustment.BlendMode = blend;
        var timeline = new Timeline { Width = 2, Height = 1, Tracks = [Picture("overlay", 0.5), Picture("base")] };
        var cpu = new CpuCompositor();
        using var reference = new TimelineFrameRenderer(new Frames(), Resolver, cpu);
        using var flat = (await reference.RenderAsync(timeline, 10, 2, 1))!;
        using var exposed = new CpuEffectsRenderer().Apply(flat, adjustment.Effects, 0);
        using var expected = cpu.Render([new(flat), new(exposed, opacity: opacity, blendMode: blend)], 2, 1);
        Assert.NotEqual(flat.Data, expected.Data);
        if (opacity == 1) Assert.Equal(exposed.Data, expected.Data);
        if (opacity == 0.5 && blend is null)
            for (int i = 0; i < 8; i++)
                Assert.InRange(Math.Abs(expected.Data[i] - (flat.Data[i] + exposed.Data[i]) / 2.0), 0, 1);

        timeline.Tracks.Insert(0, new Track { Clips = [adjustment] });
        var caps = HardwareCapabilities.Probe();
        var gpu = new GpuCompositor(caps: caps);
        var fx = new GpuEffectsRenderer(caps: caps);
        using var accelerated = new TimelineFrameRenderer(new Frames(), Resolver, gpu, fx);
        using var preview = new PreviewFrameProvider(new Frames(), Resolver);
        var maxDelta = 0;
        foreach (var frame in new[] { 9, 10, 14, 15 })
        {
            var oracle = frame is 10 or 14 ? expected.Data : flat.Data;
            using var actual = await reference.RenderAsync(timeline, frame, 2, 1);
            Assert.Equal(oracle, actual!.Data);
            using var hardware = await accelerated.RenderAsync(timeline, frame, 2, 1);
            using var visible = await preview.GetCompositedFrameAsync(timeline, frame);
            output.WriteLine($"frame={frame} expected={Convert.ToHexString(oracle)} gpu={Convert.ToHexString(hardware!.Data)} preview={Convert.ToHexString(visible!.Data)}");
            foreach (var rendered in new[] { hardware!, visible! })
                for (var i = 0; i < oracle.Length; i++)
                {
                    var delta = Math.Abs(oracle[i] - rendered.Data[i]);
                    Assert.InRange(delta, 0, i % 4 == 3 ? 0 : 1);
                    maxDelta = Math.Max(maxDelta, delta);
                }
        }
        output.WriteLine($"adapter={gpu.AdapterDescription} compositor={gpu.IsGpuReady} effects={fx.IsGpuReady} maxDelta={maxDelta}");
        if (caps.CanGpuComposite)
        {
            Assert.True(gpu.IsGpuReady, gpu.LastGpuError);
            Assert.True(fx.IsGpuReady, fx.LastGpuError);
        }
    }

    [Fact]
    public async Task StacksRespectTrackOrder_ClipRelativeAnimationAndGaps()
    {
        var lower = Adjustment();
        var upper = Adjustment();
        upper.Effects![0].Params["ev"].Track = new()
        {
            Keyframes = [new() { Frame = 0, Value = 0 }, new() { Frame = 4, Value = 1 }],
        };
        var timeline = new Timeline { Tracks = [new() { Clips = [upper] }, new() { Clips = [lower] }] };
        using var renderer = new TimelineFrameRenderer(new Frames(), Resolver, new CpuCompositor());
        var skipped = new List<TimelineFrameRenderer.SkippedLayer>();
        renderer.LayerSkipped += skipped.Add;
        Assert.Null(await renderer.RenderAsync(timeline, 10, 2, 1));
        timeline.Tracks.Add(Picture("base"));
        timeline.Tracks.Insert(0, Picture("above"));
        using var first = await renderer.RenderAsync(timeline, 10, 2, 1);
        using var last = await renderer.RenderAsync(timeline, 14, 2, 1);
        Assert.Equal(new byte[] { 12, 37, 55, 255 }, last!.Data[..4]);
        Assert.True(last.Data[4] > first!.Data[4]);
        Assert.True(first.Data[4] > 80);
        timeline.Tracks[1].Hidden = true;
        lower.Enabled = false;
        using var bypass = await renderer.RenderAsync(timeline, 14, 2, 1);
        Assert.Equal(80, bypass!.Data[4]);
        Assert.Empty(skipped);
    }

    [Fact]
    public void AdjustmentHasNoMediaDependencyOrTransformHandles()
    {
        var layer = Adjustment();
        var timeline = new Timeline { Tracks = [new() { Clips = [layer] }, Picture("base")] };
        Assert.Equal("base", Assert.Single(ExportMediaPreflight.Collect(timeline, Manifest).Candidates).Reference);
        Assert.Equal("base", PreviewHitTester.HitTest(timeline, 10, 100, 50, 200, 100));
        Assert.Null(PreviewHitTester.TryGetOverlayBox(timeline, layer.Id, 10, 200, 100));
        Assert.Equal("Adjustment layer", ClipPresentation.Title(layer, null));
    }

    [Fact]
    public void OrdinaryStill_RetainsOriginalProjectBytes()
    {
        var still = new Clip { Id = "still", MediaType = ClipType.image, SourceClipType = ClipType.image, MediaRef = "photo", DurationFrames = 42 };
        var project = new ProjectFile { Timelines = [new Timeline { Id = "sequence", Tracks = [new Track { Id = "v", Clips = [still] }] }] };
        var bytes = project.Encode();
        // Captured from the previous writer, which uses the host newline in indented JSON.
        var expected = Environment.NewLine == "\r\n"
            ? "819C4497407F09971477AF12544318E1B069D0C62723C2EAC5BB5F645BC35675"
            : "F36BE88F48F4F781C6BEAC9EF747DE47E3C1EF34C6C0A413E59B529590CA23CB";
        Assert.Equal(expected, Convert.ToHexString(SHA256.HashData(bytes)));
        Assert.False(still.IsAdjustmentLayer);
        Assert.Equal(bytes, ProjectFile.Decode(bytes).Encode());
    }
}
