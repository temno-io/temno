using System.Text.Json.Nodes;
using Temno.Core.Account;
using Temno.Core.Agent;
using Temno.Core.IO;
using Temno.Core.Models;
using Temno.Core.Session;
using Temno.Mcp;
using Xunit;

namespace Temno.Core.Tests;

/// <summary>apply_mask and the editor's MaskCommands: one undo step, validated, atomic.</summary>
[Collection("EnvRegistry")]
public sealed class MaskMcpTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "temno-mask-mcp-" + Guid.NewGuid().ToString("N"));

    public MaskMcpTests()
    {
        Directory.CreateDirectory(_root);
        UserPreferences.SetPathForTests(Path.Combine(_root, "prefs.json"));
        HostedRuntime.Session = null;
        McpActivity.Reset();
        ProjectHub.ActiveSession = null;
    }

    public void Dispose()
    {
        HostedRuntime.Session = null;
        ProjectHub.ActiveSession = null;
        McpActivity.Reset();
        UserPreferences.SetPathForTests(null);
        try { Directory.Delete(_root, recursive: true); } catch { /* temp */ }
    }

    private static (ProjectSession Session, Clip Clip) NewSessionWithClip(ClipType type = ClipType.video)
    {
        var session = ProjectSession.CreateNew();
        ProjectHub.ActiveSession = session;
        var media = new MediaManifestEntry
        {
            Id = Timeline.NewId(), Name = "game.mp4", Type = ClipType.video,
            Source = MediaSource.Project("media/game.mp4"), Duration = 10, SourceWidth = 1920, SourceHeight = 1080,
        };
        session.Manifest.Entries.Add(media);
        var clip = new Clip
        {
            MediaRef = type == ClipType.text ? "" : media.Id, MediaType = type, SourceClipType = type,
            StartFrame = 0, DurationFrames = 60, TextContent = type == ClipType.text ? "hello" : null,
        };
        session.ActiveTimeline.Tracks[0].Clips.Add(clip);
        return (session, clip);
    }

    private static JsonObject Ok(string tool, JsonObject args)
    {
        var result = ToolExecutor.Execute(tool, args);
        Assert.False(result.IsError, $"{tool} failed: {result.Content[0].Text}");
        return JsonNode.Parse(result.Content[0].Text!)!.AsObject();
    }

    private static string Fail(string tool, JsonObject args)
    {
        var result = ToolExecutor.Execute(tool, args);
        Assert.True(result.IsError, $"{tool} unexpectedly succeeded: {result.Content[0].Text}");
        return result.Content[0].Text ?? "";
    }

    private static JsonObject ClipJson(string clipId)
    {
        var timeline = Ok("get_timeline", new());
        foreach (var track in timeline["tracks"]!.AsArray())
        foreach (var clip in track!["clips"]!.AsArray())
        {
            if (clipId.StartsWith(clip!["id"]!.GetValue<string>(), StringComparison.OrdinalIgnoreCase))
                return clip.AsObject();
        }
        throw new InvalidOperationException("clip not in get_timeline");
    }

    [Fact]
    public void ApplyMask_AddsUpdatesAndRemoves_InOneUndoStepEach()
    {
        var (session, clip) = NewSessionWithClip();
        var before = session.ProjectFile.Encode();

        var added = Ok("apply_mask", new()
        {
            ["clipIds"] = new JsonArray(clip.Id),
            ["add"] = new JsonArray(new JsonObject
            {
                ["shape"] = "ellipse", ["centerX"] = 0.3, ["centerY"] = 0.4, ["width"] = 0.2, ["height"] = 0.3,
                ["feather"] = 0.02, ["name"] = "Face",
            }),
        });
        var maskId = added["addedMasks"]![0]!["maskId"]!.GetValue<string>();
        var mask = Assert.Single(clip.Masks!);
        Assert.StartsWith(maskId, mask.Id, StringComparison.OrdinalIgnoreCase);
        Assert.Equal((0.3, 0.4, 0.2, 0.3, 0.02), (mask.Geometry.CenterX, mask.Geometry.CenterY, mask.Geometry.Width, mask.Geometry.Height, mask.Feather));

        var listed = ClipJson(clip.Id)["masks"]![0]!;
        Assert.Equal("ellipse", listed["shape"]!.GetValue<string>());
        Assert.Equal(maskId, listed["id"]!.GetValue<string>());

        Ok("apply_mask", new()
        {
            ["clipIds"] = new JsonArray(clip.Id),
            ["update"] = new JsonArray(new JsonObject
            {
                ["id"] = maskId, ["inverted"] = true, ["mode"] = "subtract",
                ["keyframes"] = new JsonArray(
                    new JsonObject { ["frame"] = 0, ["centerX"] = 0.2 },
                    new JsonObject { ["frame"] = 30, ["centerX"] = 0.6, ["interpolation"] = "hold" }),
            }),
        });
        Assert.True(clip.Masks![0].Inverted);
        Assert.Equal(Mask.ModeSubtract, clip.Masks[0].Mode);
        Assert.Equal(0.4, clip.Masks[0].GeometryAt(15).CenterX, 9);
        Assert.Equal([0, 30], ClipJson(clip.Id)["masks"]![0]!["keyframeFrames"]!.AsArray().Select(n => n!.GetValue<int>()).ToArray());

        Ok("apply_mask", new() { ["clipIds"] = new JsonArray(clip.Id), ["remove"] = new JsonArray(maskId) });
        Assert.Null(clip.Masks);
        Assert.Null(ClipJson(clip.Id)["masks"]);

        session.Undo();
        session.Undo();
        session.Undo();
        Assert.Equal(before, session.ProjectFile.Encode());
    }

    [Fact]
    public void ApplyMask_OnAnEffect_LimitsThatEffect()
    {
        var (session, clip) = NewSessionWithClip();
        Ok("apply_effect", new()
        {
            ["clipIds"] = new JsonArray(clip.Id),
            ["effects"] = new JsonArray(new JsonObject { ["type"] = "blur.mosaic", ["params"] = new JsonObject { ["size"] = 6.0 } }),
        });
        Ok("apply_mask", new()
        {
            ["clipIds"] = new JsonArray(clip.Id),
            ["effect"] = "blur.mosaic",
            ["add"] = new JsonArray(new JsonObject
            {
                ["shape"] = "path",
                ["points"] = new JsonArray(new JsonArray(0.1, 0.1), new JsonArray(0.4, 0.1), new JsonArray(0.4, 0.2, 0, 0, 0, 0.05), new JsonArray(0.1, 0.2)),
            }),
        });
        var effect = Assert.Single(session.ActiveTimeline.Tracks[0].Clips[0].Effects!);
        var mask = Assert.Single(effect.Masks!);
        Assert.Equal(4, mask.Geometry.Points!.Count);
        Assert.Equal(0.05, mask.Geometry.Points[2].OutY);
        Assert.Null(clip.Masks);
        var listed = ClipJson(clip.Id)["effects"]![0]!["masks"]![0]!;
        Assert.Equal("path", listed["shape"]!.GetValue<string>());
        Assert.Contains(Ok("list_effects", new())["effects"]!.AsArray(), e => e!["id"]!.GetValue<string>() == "blur.mosaic");
    }

    [Fact]
    public void ApplyMask_RefusesInvalidInput_AndChangesNothing()
    {
        var (session, clip) = NewSessionWithClip();
        var other = new Clip { MediaRef = clip.MediaRef, StartFrame = 100, DurationFrames = 20 };
        session.ActiveTimeline.Tracks[0].Clips.Add(other);
        var before = session.ProjectFile.Encode();

        Assert.Contains("feather", Fail("apply_mask", new()
        {
            ["clipIds"] = new JsonArray(clip.Id, other.Id),
            ["add"] = new JsonArray(new JsonObject { ["shape"] = "rectangle", ["feather"] = 2.0 }),
        }));
        Assert.Contains("star", Fail("apply_mask", new()
        {
            ["clipIds"] = new JsonArray(clip.Id),
            ["add"] = new JsonArray(new JsonObject { ["shape"] = "star" }),
        }));
        Assert.Contains("at least 3", Fail("apply_mask", new()
        {
            ["clipIds"] = new JsonArray(clip.Id),
            ["add"] = new JsonArray(new JsonObject { ["shape"] = "path", ["points"] = new JsonArray(new JsonArray(0.1, 0.1), new JsonArray(0.2, 0.2)) }),
        }));
        Assert.Contains("radius", Fail("apply_mask", new()
        {
            ["clipIds"] = new JsonArray(clip.Id),
            ["add"] = new JsonArray(new JsonObject { ["shape"] = "ellipse", ["radius"] = 0.2 }),
        }));
        Assert.Contains("no effect", Fail("apply_mask", new()
        {
            ["clipIds"] = new JsonArray(clip.Id),
            ["effect"] = "blur.gaussian",
            ["add"] = new JsonArray(new JsonObject { ["shape"] = "ellipse" }),
        }));
        Assert.Equal(before, session.ProjectFile.Encode());

        session.ActiveTimeline.Tracks[0].Locked = true;
        Fail("apply_mask", new() { ["clipIds"] = new JsonArray(clip.Id), ["add"] = new JsonArray(new JsonObject()) });
    }

    [Fact]
    public void ApplyMask_RefusesTextClips()
    {
        var (_, clip) = NewSessionWithClip(ClipType.text);
        Assert.Contains("text clip", Fail("apply_mask", new()
        {
            ["clipIds"] = new JsonArray(clip.Id),
            ["add"] = new JsonArray(new JsonObject { ["shape"] = "ellipse" }),
        }));
    }

    [Fact]
    public void EditorCommands_AddUpdateRemove_AndRollBackAnInvalidChange()
    {
        var (session, clip) = NewSessionWithClip();
        Assert.True(MaskCommands.AddMask(session, clip.Id, null, Mask.ShapeEllipse, 16.0 / 9.0, out var id).Ok);
        clip = session.ActiveTimeline.Tracks[0].Clips[0];
        var mask = Assert.Single(clip.Masks!);
        // Square in picture pixels on a 16:9 picture.
        Assert.Equal(mask.Geometry.Width * 16, mask.Geometry.Height * 9, 9);

        var refused = MaskCommands.UpdateMask(session, clip.Id, null, id!, m => m.Opacity = 3);
        Assert.False(refused.Ok);
        clip = session.ActiveTimeline.Tracks[0].Clips[0];
        Assert.Equal(1, clip.Masks![0].Opacity);

        Assert.True(MaskCommands.UpdateMask(session, clip.Id, null, id!, m => m.Feather = 0.1).Ok);
        Assert.Equal(0.1, session.ActiveTimeline.Tracks[0].Clips[0].Masks![0].Feather);
        Assert.True(MaskCommands.RemoveMask(session, clip.Id, null, id!).Ok);
        Assert.Null(session.ActiveTimeline.Tracks[0].Clips[0].Masks);
    }

    private static Effect Exposure(ProjectSession session)
        => session.ActiveTimeline.Tracks[0].Clips[0].Effects!.Single(e => e.Type == "color.exposure");

    [Fact]
    public void AMaskedGrade_StaysMasked_ThroughApplyColorAndAnIdentityScrub()
    {
        // Regression: apply_color rebuilt the colour stack without masks; an identity scrub removed the effect.
        var (session, clip) = NewSessionWithClip();
        Ok("apply_color", new() { ["clipIds"] = new JsonArray(clip.Id), ["exposure"] = 1.0 });
        Ok("apply_mask", new()
        {
            ["clipIds"] = new JsonArray(clip.Id),
            ["effect"] = "color.exposure",
            ["add"] = new JsonArray(new JsonObject { ["shape"] = "ellipse", ["centerX"] = 0.3 }),
        });
        var effectId = Exposure(session).Id;
        var maskId = Assert.Single(Exposure(session).Masks!).Id;

        Ok("apply_color", new() { ["clipIds"] = new JsonArray(clip.Id), ["exposure"] = 1.4, ["saturation"] = 1.1 });
        Assert.Equal(effectId, Exposure(session).Id);
        Assert.Equal(maskId, Assert.Single(Exposure(session).Masks!).Id);
        Assert.Equal(1.4, Exposure(session).Params["ev"].Value);
        var listed = Assert.Single(ClipJson(clip.Id)["colorMasks"]!.AsArray())!;
        Assert.Equal("color.exposure", listed["effect"]!.GetValue<string>());
        Assert.Equal(0.3, listed["masks"]![0]!["centerX"]!.GetValue<double>());

        var clipId = session.ActiveTimeline.Tracks[0].Clips[0].Id;
        Assert.True(EffectStackCommands.ApplyNumericEffectInPlace(session, clipId, "color.exposure", new Dictionary<string, double> { ["ev"] = 0 }, out _).Ok);
        Assert.Equal(0, Exposure(session).Params["ev"].Value);
        Assert.Equal(maskId, Assert.Single(Exposure(session).Masks!).Id);
        Assert.True(EffectStackCommands.ApplyNumericEffectInPlace(session, clipId, "color.exposure", new Dictionary<string, double> { ["ev"] = 0.5 }, out _).Ok);
        Assert.Equal(maskId, Assert.Single(Exposure(session).Masks!).Id);

        session.ActiveTimeline.Tracks[0].Clips[0].Effects!.Add(new Effect { Type = "color.exposure", Params = new() { ["ev"] = new EffectParam { Value = 0.2 } } });
        var before = session.ProjectFile.Encode();
        Assert.Contains("more than one color.exposure", Fail("apply_color", new() { ["clipIds"] = new JsonArray(clipId), ["exposure"] = 0.1 }));
        Assert.Equal(before, session.ProjectFile.Encode());
    }

    [Fact]
    public void AMaskedCurve_AtIdentity_StaysMasked_AndResetOrPasteReplacesTheGrade()
    {
        // Regression: identity curves were dropped with their masks; reset and paste carried old masks over.
        var (session, clip) = NewSessionWithClip();
        var curve = new JsonArray(new JsonArray(0.0, 0.0), new JsonArray(0.5, 0.7), new JsonArray(1.0, 1.0));
        Ok("apply_color", new() { ["clipIds"] = new JsonArray(clip.Id), ["masterCurve"] = curve.DeepClone() });
        Ok("apply_mask", new()
        {
            ["clipIds"] = new JsonArray(clip.Id),
            ["effect"] = "color.curves",
            ["add"] = new JsonArray(new JsonObject { ["shape"] = "ellipse" }),
        });
        Effect Curves() => session.ActiveTimeline.Tracks[0].Clips[0].Effects!.Single(e => e.Type == "color.curves");
        var maskId = Assert.Single(Curves().Masks!).Id;

        Ok("apply_color", new() { ["clipIds"] = new JsonArray(clip.Id), ["masterCurve"] = new JsonArray(new JsonArray(0.0, 0.0), new JsonArray(1.0, 1.0)) });
        Assert.Equal(maskId, Assert.Single(Curves().Masks!).Id);
        Assert.False(Curves().Params.ContainsKey("curve"));
        Ok("apply_color", new() { ["clipIds"] = new JsonArray(clip.Id), ["masterCurve"] = curve.DeepClone() });
        Assert.Equal(maskId, Assert.Single(Curves().Masks!).Id);
        Assert.True(Curves().Params.ContainsKey("curve"));

        // The Inspector's curve editor at identity clears the curve but keeps the effect and its masks.
        var clipId = session.ActiveTimeline.Tracks[0].Clips[0].Id;
        Assert.True(EffectStackCommands.ClearEffectInPlace(session, clipId, Curves().Id, out var cleared).Ok);
        Assert.True(cleared);
        Assert.Equal(maskId, Assert.Single(Curves().Masks!).Id);
        Assert.True(EffectStackCommands.ClearEffectInPlace(session, clipId, Curves().Id, out cleared).Ok);
        Assert.False(cleared);

        Ok("apply_color", new() { ["clipIds"] = new JsonArray(clipId), ["reset"] = true, ["exposure"] = -0.5 });
        var effects = session.ActiveTimeline.Tracks[0].Clips[0].Effects!;
        Assert.DoesNotContain(effects, e => e.Masks is not null);
        Assert.Single(effects, e => e.Type == "color.exposure");
    }

    [Fact]
    public void ApplyEffect_RefusesToMergeAMaskedDuplicate()
    {
        var (session, clip) = NewSessionWithClip();
        var first = new Effect { Type = "blur.mosaic", Params = new() { ["size"] = new EffectParam { Value = 4 } } };
        var second = new Effect { Type = "blur.mosaic", Params = new() { ["size"] = new EffectParam { Value = 9 } }, Masks = [new Mask { Shape = Mask.ShapeRectangle }] };
        clip.Effects = [first, second];
        var before = session.ProjectFile.Encode();
        Assert.Contains("more than one blur.mosaic", Fail("apply_effect", new()
        {
            ["clipIds"] = new JsonArray(clip.Id),
            ["effects"] = new JsonArray(new JsonObject { ["type"] = "blur.mosaic", ["params"] = new JsonObject { ["size"] = 8.0 } }),
        }));
        Assert.Equal(before, session.ProjectFile.Encode());
    }

    [Fact]
    public void ApplyMask_KeepsPathAndBoxFieldsApart_AndExpandsAShortEffectId()
    {
        var (session, clip) = NewSessionWithClip();
        Ok("apply_effect", new()
        {
            ["clipIds"] = new JsonArray(clip.Id),
            ["effects"] = new JsonArray(new JsonObject { ["type"] = "blur.mosaic" }),
        });
        var effectId = session.ActiveTimeline.Tracks[0].Clips[0].Effects![0].Id;
        var added = Ok("apply_mask", new()
        {
            ["clipIds"] = new JsonArray(clip.Id),
            ["effect"] = effectId[..8],
            ["add"] = new JsonArray(new JsonObject
            {
                ["shape"] = "path",
                ["points"] = new JsonArray(new JsonArray(0.1, 0.1), new JsonArray(0.4, 0.1), new JsonArray(0.4, 0.2)),
            }),
        });
        var pathId = added["addedMasks"]![0]!["maskId"]!.GetValue<string>();
        var before = session.ProjectFile.Encode();

        JsonObject Update(JsonObject fields)
        {
            fields["id"] = pathId;
            return new() { ["clipIds"] = new JsonArray(clip.Id), ["effect"] = "blur.mosaic", ["update"] = new JsonArray(fields) };
        }
        Assert.Contains("path mask takes points", Fail("apply_mask", Update(new() { ["centerX"] = 0.8, ["width"] = 0.2 })));
        Assert.Contains("path mask takes points", Fail("apply_mask", Update(new() { ["rotation"] = 45 })));
        Assert.Contains("keyframe 10", Fail("apply_mask", Update(new()
        {
            ["keyframes"] = new JsonArray(new JsonObject { ["frame"] = 10, ["centerX"] = 0.8 }),
        })));
        Assert.Contains("not points", Fail("apply_mask", new()
        {
            ["clipIds"] = new JsonArray(clip.Id),
            ["add"] = new JsonArray(new JsonObject
            {
                ["shape"] = "rectangle",
                ["points"] = new JsonArray(new JsonArray(0.1, 0.1), new JsonArray(0.4, 0.1), new JsonArray(0.4, 0.2)),
            }),
        }));
        Assert.Equal(before, session.ProjectFile.Encode());
    }

    [Fact]
    public void GetTimeline_ListsAnAnimatedMaskWhereItStarts()
    {
        var (_, clip) = NewSessionWithClip();
        Ok("apply_mask", new()
        {
            ["clipIds"] = new JsonArray(clip.Id),
            ["add"] = new JsonArray(new JsonObject
            {
                ["shape"] = "rectangle", ["centerX"] = 0.5,
                ["keyframes"] = new JsonArray(
                    new JsonObject { ["frame"] = 0, ["centerX"] = 0.2 },
                    new JsonObject { ["frame"] = 30, ["centerX"] = 0.6 }),
            }),
        });
        Assert.Equal(0.2, ClipJson(clip.Id)["masks"]![0]!["centerX"]!.GetValue<double>());
    }

    [Fact]
    public void CopyClipAttributes_GivesCopiedMasksTheirOwnIds()
    {
        var (session, clip) = NewSessionWithClip();
        var target = new Clip { MediaRef = clip.MediaRef, MediaType = ClipType.video, SourceClipType = ClipType.video, StartFrame = 100, DurationFrames = 20 };
        session.ActiveTimeline.Tracks[0].Clips.Add(target);
        Ok("apply_effect", new()
        {
            ["clipIds"] = new JsonArray(clip.Id),
            ["effects"] = new JsonArray(new JsonObject { ["type"] = "blur.mosaic" }),
        });
        Ok("apply_mask", new()
        {
            ["clipIds"] = new JsonArray(clip.Id),
            ["effect"] = "blur.mosaic",
            ["add"] = new JsonArray(new JsonObject { ["shape"] = "rectangle" }),
        });
        Ok("copy_clip_attributes", new()
        {
            ["fromClipId"] = clip.Id,
            ["toClipIds"] = new JsonArray(target.Id),
            ["domains"] = new JsonArray("effects"),
        });
        var clips = session.ActiveTimeline.Tracks[0].Clips;
        var sourceMask = Assert.Single(clips.Single(c => c.Id == clip.Id).Effects![0].Masks!);
        var copiedMask = Assert.Single(clips.Single(c => c.Id == target.Id).Effects![0].Masks!);
        Assert.NotEqual(sourceMask.Id, copiedMask.Id);
        Assert.Equal(sourceMask.Geometry.Width, copiedMask.Geometry.Width);
    }

    [Fact]
    public void ApplyMask_IsInTheHostedLookGroup()
        => Assert.Equal("look", HostedToolGroups.GroupOf("apply_mask"));
}

/// <summary>The Program monitor's mask mapping agrees with where the compositors draw the picture.</summary>
public sealed class MaskViewMappingTests
{
    [Theory]
    [InlineData(false, false, 0)]
    [InlineData(true, false, 30)]
    [InlineData(false, true, -75)]
    [InlineData(true, true, 140)]
    public void PictureAndView_RoundTrip_AndMatchTheCropRegion(bool flipH, bool flipV, double rotation)
    {
        var timeline = new Timeline { Width = 1920, Height = 1080 };
        var clip = new Clip
        {
            MediaRef = "m", StartFrame = 0, DurationFrames = 10,
            Transform = new Transform { CenterX = 0.4, CenterY = 0.55, Width = 0.5, Height = 0.6, Rotation = rotation, FlipHorizontal = flipH, FlipVertical = flipV },
        };
        var mapping = Temno.Core.Preview.MaskViewMapping.TryCreate(timeline, clip, 0, 1000, 700, (1280, 720))!;
        Assert.Equal((1280.0, 720.0), (mapping.PictureWidth, mapping.PictureHeight));

        foreach (var (u, v) in new[] { (0.1, 0.2), (0.5, 0.5), (0.9, 0.75), (1.2, -0.1) })
        {
            var (x, y) = mapping.PictureToView(u, v);
            var back = mapping.ViewToPicture(x, y);
            Assert.Equal(u, back.U, 9);
            Assert.Equal(v, back.V, 9);
        }

        // A crop's kept region lands where the compositor draws it; its centre is where the mapping puts it.
        var placed = Temno.Core.Editing.ClipPlacement.FitInBox(clip.Transform, 1280, 720, 1920, 1080);
        var region = Temno.Core.Editing.ClipPlacement.VisibleRegion(placed, 1280, 720, new Crop { Left = 0.1, Top = 0.2, Right = 0.3, Bottom = 0.05 }, 1920, 1080)!;
        var centreU = (region.X + region.Width / 2.0) / 1280;
        var centreV = (region.Y + region.Height / 2.0) / 720;
        var (vx, vy) = mapping.PictureToView(centreU, centreV);
        var lb = Temno.Core.Preview.PreviewHitTester.LetterboxRect(1000, 700, 1920, 1080);
        Assert.Equal(lb.X + region.Placement.CenterX * lb.Width, vx, 6);
        Assert.Equal(lb.Y + region.Placement.CenterY * lb.Height, vy, 6);
    }

    [Fact]
    public void BoxLocal_RoundTrips_InPicturePixels()
    {
        var timeline = new Timeline { Width = 1920, Height = 1080 };
        var clip = new Clip { MediaRef = "m", StartFrame = 0, DurationFrames = 10 };
        var mapping = Temno.Core.Preview.MaskViewMapping.TryCreate(timeline, clip, 0, 800, 450, (1920, 1080))!;
        var g = new MaskGeometry { CenterX = 0.3, CenterY = 0.6, Width = 0.2, Height = 0.1, Rotation = 33 };
        var (u, v) = mapping.BoxLocalToPicture(g, 50, -20);
        var (lx, ly) = mapping.PictureToBoxLocal(g, u, v);
        Assert.Equal(50, lx, 9);
        Assert.Equal(-20, ly, 9);
        Assert.Equal(4, mapping.Outline(Mask.ShapeRectangle, g).Count);
        Assert.Equal(96, mapping.Outline(Mask.ShapeEllipse, g).Count);
    }
}
