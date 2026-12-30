using System.Text.Json.Nodes;
using Temno.Core.Editing;
using Temno.Core.Models;
using Temno.Core.Session;
using Temno.Mcp;
using Xunit;

namespace Temno.Core.Tests;

// suggest_crop ("Auto-reframe") used to set a crop and leave the clip at its fitted size, so a 16:9 clip on a 9:16
// timeline kept its bars. It now sets the placement that goes with the crop.
[Collection("EnvRegistry")]
public sealed class SuggestCropReframeTests : IDisposable
{
    public void Dispose() => ProjectHub.ActiveSession = null;

    private static ProjectSession Session(int canvasW, int canvasH, int sourceW, int sourceH)
    {
        var session = ProjectSession.CreateNew(fps: 30);
        session.ActiveTimeline.Width = canvasW;
        session.ActiveTimeline.Height = canvasH;
        session.Manifest.Entries.Add(new MediaManifestEntry
        {
            Id = "m1", Name = "clip.mp4", Type = ClipType.video,
            Source = MediaSource.External("C:/x/clip.mp4"), Duration = 5,
            SourceWidth = sourceW, SourceHeight = sourceH,
        });
        var clip = new Clip { Id = "c1", MediaRef = "m1", MediaType = ClipType.video, DurationFrames = 30 };
        // As add_clips places it: fitted inside the frame, bars and all.
        clip.Transform = LayoutEngine.FitTransform(session.Manifest.Entries[0], session.ActiveTimeline);
        Assert.True(EditCommands.AddClip(session, 0, clip).Ok);
        ProjectHub.ActiveSession = session;
        return session;
    }

    // The part of the frame the clip's picture covers once its crop is taken off, as left, top, right, bottom.
    private static (double Left, double Top, double Right, double Bottom) Visible(Clip clip)
    {
        var (x, y) = clip.Transform.TopLeft;
        return (
            x + clip.Crop.Left * clip.Transform.Width,
            y + clip.Crop.Top * clip.Transform.Height,
            x + (1 - clip.Crop.Right) * clip.Transform.Width,
            y + (1 - clip.Crop.Bottom) * clip.Transform.Height);
    }

    private static void AssertUndistorted(Clip clip, ProjectSession session, int sourceW, int sourceH)
    {
        var drawn = clip.Transform.Width * session.ActiveTimeline.Width / (clip.Transform.Height * session.ActiveTimeline.Height);
        Assert.Equal(sourceW / (double)sourceH, drawn, 6);
    }

    [Theory]
    [InlineData(1080, 1920, 1920, 1080)]   // 16:9 on 9:16: was pillar-cropped with bars above and below
    [InlineData(1920, 1080, 1080, 1920)]   // 9:16 on 16:9
    [InlineData(1080, 1080, 1920, 1080)]   // 16:9 on a square
    [InlineData(1920, 1080, 1920, 1080)]   // already the frame's shape: nothing to crop
    public void Applied_at_the_timelines_aspect_the_picture_covers_the_frame_with_no_bars(
        int canvasW, int canvasH, int sourceW, int sourceH)
    {
        var session = Session(canvasW, canvasH, sourceW, sourceH);
        var clip = session.ActiveTimeline.Tracks[0].Clips[0];
        var before = Visible(clip);
        if (canvasW * sourceH != canvasH * sourceW)
            Assert.True(before.Bottom - before.Top < 0.999 || before.Right - before.Left < 0.999, "the fitted clip should start with bars");

        var result = ToolExecutor.Execute("suggest_crop", new JsonObject { ["clipId"] = "c1", ["apply"] = true });
        Assert.False(result.IsError, result.Content[0].Text);

        var visible = Visible(clip);
        Assert.Equal(0, visible.Left, 6);
        Assert.Equal(0, visible.Top, 6);
        Assert.Equal(1, visible.Right, 6);
        Assert.Equal(1, visible.Bottom, 6);
        AssertUndistorted(clip, session, sourceW, sourceH);

        Assert.False(ToolExecutor.Execute("undo", new JsonObject()).IsError);
        Assert.Equal(before, Visible(session.ActiveTimeline.Tracks[0].Clips[0]));
    }

    [Fact]
    public void A_square_reframe_on_a_wide_timeline_fills_the_frames_height()
    {
        var session = Session(1920, 1080, 1920, 1080);
        var clip = session.ActiveTimeline.Tracks[0].Clips[0];
        clip.Transform.FlipHorizontal = true;
        clip.ScaleTrack = new KeyframeTrack<AnimPair>();

        var result = ToolExecutor.Execute("suggest_crop", new JsonObject { ["clipId"] = "c1", ["targetAspect"] = 1.0, ["apply"] = true });
        Assert.False(result.IsError, result.Content[0].Text);

        var visible = Visible(clip);
        Assert.Equal(0, visible.Top, 6);
        Assert.Equal(1, visible.Bottom, 6);
        // A square in a 16:9 frame: 1080 of 1920 pixels wide, centered.
        Assert.Equal((1 - 1080 / 1920.0) / 2, visible.Left, 6);
        Assert.Equal(1 - (1 - 1080 / 1920.0) / 2, visible.Right, 6);
        AssertUndistorted(clip, session, 1920, 1080);
        Assert.True(clip.Transform.FlipHorizontal);
        Assert.Null(clip.ScaleTrack);
    }

    // The clip keeps its turn, so the crop and the size are worked out for the turned picture. Sized for an upright
    // one, a 16:9 clip turned 90 degrees on a 9:16 timeline was cropped to a strip with bars above and below.
    [Theory]
    [InlineData(1080, 1920, 1920, 1080, 90, null)]
    [InlineData(1080, 1920, 1920, 1080, -90, null)]
    [InlineData(1920, 1080, 1920, 1080, 12, 1.0)]
    [InlineData(1080, 1920, 1920, 1080, 30, null)]
    public void A_turned_clip_is_reframed_so_the_turned_picture_covers_the_target(
        int canvasW, int canvasH, int sourceW, int sourceH, double rotation, double? targetAspect)
    {
        var session = Session(canvasW, canvasH, sourceW, sourceH);
        var clip = session.ActiveTimeline.Tracks[0].Clips[0];
        clip.Transform.Rotation = rotation;
        var args = new JsonObject { ["clipId"] = "c1", ["apply"] = true };
        if (targetAspect is { } aspect) args["targetAspect"] = aspect;

        var result = ToolExecutor.Execute("suggest_crop", args);
        Assert.False(result.IsError, result.Content[0].Text);

        Assert.Equal(rotation, clip.Transform.Rotation);
        AssertUndistorted(clip, session, sourceW, sourceH);
        // The target rectangle in pixels, centered in the frame.
        var shape = targetAspect ?? canvasW / (double)canvasH;
        var targetW = Math.Min(canvasW, canvasH * shape);
        var targetH = Math.Min(canvasH, canvasW / shape);
        // The part of the picture that shows, before the turn, in pixels about the frame's center.
        var visible = Visible(clip);
        var halfW = (visible.Right - visible.Left) * canvasW / 2;
        var halfH = (visible.Bottom - visible.Top) * canvasH / 2;
        Assert.Equal(0.5, (visible.Left + visible.Right) / 2, 6);
        Assert.Equal(0.5, (visible.Top + visible.Bottom) / 2, 6);
        var radians = rotation * Math.PI / 180;
        var reachX = 0.0;
        var reachY = 0.0;
        foreach (var (x, y) in new[] { (targetW / 2, targetH / 2), (-targetW / 2, targetH / 2) })
        {
            // A corner of the target, seen along the picture's own axes.
            reachX = Math.Max(reachX, Math.Abs(x * Math.Cos(radians) + y * Math.Sin(radians)));
            reachY = Math.Max(reachY, Math.Abs(-x * Math.Sin(radians) + y * Math.Cos(radians)));
        }
        // Every corner is inside the picture, and the picture is no larger than that takes.
        Assert.Equal(reachX, halfW, 3);
        Assert.Equal(reachY, halfH, 3);
        if (Math.Abs(rotation) == 90)
            Assert.Equal((0d, 0d, 0d, 0d), (clip.Crop.Left, clip.Crop.Top, clip.Crop.Right, clip.Crop.Bottom));
    }

    [Fact]
    public void The_preview_reports_the_placement_and_changes_nothing()
    {
        var session = Session(1080, 1920, 1920, 1080);
        var clip = session.ActiveTimeline.Tracks[0].Clips[0];
        var before = Visible(clip);

        var result = ToolExecutor.Execute("suggest_crop", new JsonObject { ["clipId"] = "c1" });
        Assert.False(result.IsError, result.Content[0].Text);
        var body = JsonNode.Parse(result.Content[0].Text!)!;
        Assert.False(body["applied"]!.GetValue<bool>());
        Assert.True(body["crop"]!["left"]!.GetValue<double>() > 0.3);
        Assert.True(body["transform"]!["width"]!.GetValue<double>() > 3);
        Assert.Equal(1.0, body["transform"]!["height"]!.GetValue<double>(), 6);
        Assert.Equal(before, Visible(clip));
    }

    [Fact]
    public void A_locked_track_and_an_audio_clip_are_refused()
    {
        var session = Session(1080, 1920, 1920, 1080);
        session.ActiveTimeline.Tracks[0].Locked = true;
        var locked = ToolExecutor.Execute("suggest_crop", new JsonObject { ["clipId"] = "c1", ["apply"] = true });
        Assert.True(locked.IsError);

        session.ActiveTimeline.Tracks[2].Clips.Add(new Clip { Id = "a1", MediaRef = "m1", MediaType = ClipType.audio, DurationFrames = 30 });
        var audio = ToolExecutor.Execute("suggest_crop", new JsonObject { ["clipId"] = "a1" });
        Assert.True(audio.IsError);
        Assert.Contains("is audio", audio.Content[0].Text);
    }
}
