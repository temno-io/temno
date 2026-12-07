using System.Text.Json;
using System.Text.Json.Nodes;
using System.Xml.Linq;
using Temno.Core.Agent;
using Temno.Core.Editing;
using Temno.Core.Export;
using Temno.Core.IO;
using Temno.Core.Models;
using Temno.Core.Preview;
using Temno.Core.Session;
using Xunit;

namespace Temno.Core.Tests;

/// <summary>
/// Core unit tests covering <see cref="Clip.Enabled"/> serialization/cloning/hit-testing/preflight,
/// extended <see cref="EditCommands.SetClipPropertiesForAgent"/>, <see cref="EditCommands.SetClipsEnabled"/>,
/// <see cref="EditCommands.ToggleClipsEnabled"/>, <see cref="EditCommands.CopyClipAttributes(ProjectSession, string, IReadOnlyList{string}, IReadOnlyList{string})"/>,
/// <see cref="EditCommands.UpdateTransition"/>, atomic batch <see cref="TextClipCommands.UpdateTextEntries"/>,
/// <see cref="PresetStore.SaveExportPreset"/> custom dimensions, and <see cref="AgentToolGate"/> <c>relink_media</c> consent.
/// </summary>
public sealed class ClipEnableAndEditingCoreTests
{
    private static Clip MakeVideoClip(string id, int start = 0, int duration = 120, string mediaRef = "VID-1") => new()
    {
        Id = id,
        MediaRef = mediaRef,
        MediaType = ClipType.video,
        SourceClipType = ClipType.video,
        StartFrame = start,
        DurationFrames = duration,
    };

    private static Clip MakeAudioClip(string id, int start = 0, int duration = 120, string mediaRef = "AUD-1") => new()
    {
        Id = id,
        MediaRef = mediaRef,
        MediaType = ClipType.audio,
        SourceClipType = ClipType.audio,
        StartFrame = start,
        DurationFrames = duration,
    };

    private static Clip ClipById(ProjectSession session, string id)
        => session.ActiveTimeline.Tracks.SelectMany(t => t.Clips).Single(c => c.Id == id);

    // --- 1. Clip.Enabled JSON round-trip & Mac compatibility ---

    [Fact]
    public void ClipEnabled_OmitsJsonWhenTrue_SerializesFalseWhenDisabled_AndDefaultsTrueWhenOmitted()
    {
        var enabledClip = MakeVideoClip("c-on");
        Assert.True(enabledClip.Enabled);

        var projectJson = JsonSerializer.Serialize(enabledClip, JsonOptions.ForProject);
        using (var doc = JsonDocument.Parse(projectJson))
            Assert.False(doc.RootElement.TryGetProperty("enabled", out _), "enabled=true must be omitted in project.json");

        var defaultOptsJson = JsonSerializer.Serialize(enabledClip);
        using (var doc = JsonDocument.Parse(defaultOptsJson))
            Assert.False(doc.RootElement.TryGetProperty("enabled", out _), "enabled=true must also be omitted with default options");

        // Omitted on deserialize -> defaults true (Mac defensive decodeIfPresent compatibility).
        var fromOmitted = JsonSerializer.Deserialize<Clip>(projectJson, JsonOptions.ForProject)!;
        Assert.True(fromOmitted.Enabled);

        // Explicit "enabled": true on deserialize -> true, and re-serializing omits it.
        var explicitTrueNode = JsonNode.Parse(projectJson)!.AsObject();
        explicitTrueNode["enabled"] = true;
        var fromExplicitTrue = JsonSerializer.Deserialize<Clip>(explicitTrueNode.ToJsonString(), JsonOptions.ForProject)!;
        Assert.True(fromExplicitTrue.Enabled);
        using (var doc = JsonDocument.Parse(JsonSerializer.Serialize(fromExplicitTrue, JsonOptions.ForProject)))
            Assert.False(doc.RootElement.TryGetProperty("enabled", out _));

        // Explicit "enabled": null -> defaults true.
        var explicitNullNode = JsonNode.Parse(projectJson)!.AsObject();
        explicitNullNode["enabled"] = null;
        var fromNull = JsonSerializer.Deserialize<Clip>(explicitNullNode.ToJsonString(), JsonOptions.ForProject)!;
        Assert.True(fromNull.Enabled);

        // Disabled -> writes "enabled": false and round-trips as false.
        enabledClip.Enabled = false;
        var disabledJson = JsonSerializer.Serialize(enabledClip, JsonOptions.ForProject);
        using (var doc = JsonDocument.Parse(disabledJson))
        {
            Assert.True(doc.RootElement.TryGetProperty("enabled", out var prop));
            Assert.Equal(JsonValueKind.False, prop.ValueKind);
        }

        var roundTrippedDisabled = JsonSerializer.Deserialize<Clip>(disabledJson, JsonOptions.ForProject)!;
        Assert.False(roundTrippedDisabled.Enabled);
    }

    [Fact]
    public void ClipEnabled_IsPreservedAcrossSplits_DeepCopy_OverwriteSplit_AndLinkedDrop()
    {
        var session = ProjectSession.CreateNew();
        var clip = MakeVideoClip("c1", start: 0, duration: 120);
        clip.Enabled = false;
        Assert.True(EditCommands.AddLinkedMediaDrop(session, 0, clip, linkAudio: true, out var audioTrack).Ok);
        var linkedAudio = Assert.Single(session.ActiveTimeline.Tracks[audioTrack].Clips);
        Assert.False(linkedAudio.Enabled);

        // SplitClipsAtFrame (uses EditCommands.CloneClip)
        Assert.True(EditCommands.SplitClipsAtFrame(session, ["c1"], atFrame: 60).Ok);
        Assert.Equal(2, session.ActiveTimeline.Tracks[0].Clips.Count);
        Assert.All(session.ActiveTimeline.Tracks[0].Clips, c => Assert.False(c.Enabled));
        Assert.Equal(2, session.ActiveTimeline.Tracks[audioTrack].Clips.Count);
        Assert.All(session.ActiveTimeline.Tracks[audioTrack].Clips, c => Assert.False(c.Enabled));

        // ClipSplitPreservation.DeepCopy + SplitOffRight
        var source = MakeVideoClip("orig", start: 0, duration: 100);
        source.Enabled = false;
        var deep = ClipSplitPreservation.DeepCopy(source);
        Assert.False(deep.Enabled);
        var right = ClipSplitPreservation.SplitOffRight(source, 40);
        Assert.False(source.Enabled);
        Assert.False(right.Enabled);

        // Overwrite split preserves Enabled = false on the right fragment
        var session2 = ProjectSession.CreateNew();
        var baseClip = MakeVideoClip("base", start: 0, duration: 120);
        baseClip.Enabled = false;
        Assert.True(EditCommands.AddClip(session2, 0, baseClip).Ok);
        Assert.True(EditCommands.AddClip(session2, 0, MakeVideoClip("mid", start: 30, duration: 30), overwrite: true).Ok);
        var clips = session2.ActiveTimeline.Tracks[0].Clips;
        Assert.Equal(3, clips.Count);
        Assert.False(clips[0].Enabled);
        Assert.True(clips[1].Enabled);
        Assert.False(clips[2].Enabled);
    }

    [Fact]
    public void PreviewHitTester_AndExportMediaPreflight_SkipDisabledClips()
    {
        var session = ProjectSession.CreateNew();
        var timeline = session.ActiveTimeline;
        var topDisabled = MakeVideoClip("top", start: 0, duration: 60, mediaRef: "MISSING-DISABLED");
        topDisabled.Enabled = false;
        var bottomEnabled = MakeVideoClip("bottom", start: 0, duration: 60, mediaRef: "PRESENT");
        var textDisabled = new Clip
        {
            Id = "txt",
            MediaType = ClipType.text,
            SourceClipType = ClipType.text,
            StartFrame = 0,
            DurationFrames = 60,
            TextContent = "Hidden Caption",
            Enabled = false,
        };
        timeline.Tracks[0].Clips.Add(textDisabled);
        timeline.Tracks[0].Clips.Add(topDisabled);
        timeline.Tracks[1].Clips.Add(bottomEnabled);

        // HitTest must ignore disabled text & top video clip and hit the enabled bottom clip.
        Assert.Equal("bottom", PreviewHitTester.HitTest(timeline, 10, 500, 300, 1000, 600));
        Assert.Null(PreviewHitTester.TryGetOverlayBox(timeline, "top", 10, 1000, 600));
        Assert.Null(PreviewHitTester.TryGetOverlayBox(timeline, "txt", 10, 1000, 600));
        Assert.NotNull(PreviewHitTester.TryGetOverlayBox(timeline, "bottom", 10, 1000, 600));

        // Same-track disabled clip must not occlude an enabled clip behind it.
        var trackOnly = new Timeline { Width = 1920, Height = 1080, Tracks = [new Track { Type = ClipType.video }] };
        var d = MakeVideoClip("d", start: 0, duration: 60);
        d.Enabled = false;
        var e = MakeVideoClip("e", start: 10, duration: 50);
        trackOnly.Tracks[0].Clips.Add(d);
        trackOnly.Tracks[0].Clips.Add(e);
        Assert.Equal("e", PreviewHitTester.HitTest(trackOnly, 20, 500, 300, 1000, 600));

        // ExportMediaPreflight skips disabled clips so offline media on a disabled clip is not collected.
        var plan = ExportMediaPreflight.Collect(session.ActiveTimeline, session.Manifest);
        Assert.DoesNotContain(plan.Candidates, c => c.Reference == "MISSING-DISABLED");
        Assert.Contains(plan.Candidates, c => c.Reference == "PRESENT");
    }

    // --- 2. SetClipsEnabled & ToggleClipsEnabled ---

    [Fact]
    public void SetAndToggleClipsEnabled_SingleUndo_RespectsLocksAndLinks()
    {
        var session = ProjectSession.CreateNew();
        var v = MakeVideoClip("v1", start: 0, duration: 90);
        Assert.True(EditCommands.AddLinkedMediaDrop(session, 0, v, linkAudio: true, out var audioTrack).Ok);
        var a = session.ActiveTimeline.Tracks[audioTrack].Clips[0];
        var v2 = MakeVideoClip("v2", start: 90, duration: 90);
        Assert.True(EditCommands.AddClip(session, 0, v2).Ok);

        // SetClipsEnabled with expandLinks=false touches only v1.
        Assert.True(EditCommands.SetClipsEnabled(session, ["v1"], enabled: false, expandLinks: false).Ok);
        Assert.False(ClipById(session, "v1").Enabled);
        Assert.True(ClipById(session, a.Id).Enabled);

        // No-op does not push a duplicate undo record.
        var revBeforeNoop = session.Revision;
        Assert.True(EditCommands.SetClipsEnabled(session, ["v1"], enabled: false, expandLinks: false).Ok);
        Assert.Equal(revBeforeNoop, session.Revision);

        // ToggleClipsEnabled on mixed [v1 (false), v2 (true)] with expandLinks=true disables all including linked audio in ONE undo.
        Assert.True(EditCommands.ToggleClipsEnabled(session, ["v1", "v2"], out var res1, expandLinks: true).Ok);
        Assert.False(res1);
        Assert.False(ClipById(session, "v1").Enabled);
        Assert.False(ClipById(session, "v2").Enabled);
        Assert.False(ClipById(session, a.Id).Enabled);

        // Toggling again re-enables all in one undo.
        Assert.True(EditCommands.ToggleClipsEnabled(session, ["v1", "v2"], out var res2, expandLinks: true).Ok);
        Assert.True(res2);
        Assert.True(ClipById(session, "v1").Enabled);
        Assert.True(ClipById(session, "v2").Enabled);
        Assert.True(ClipById(session, a.Id).Enabled);

        session.Undo();
        Assert.False(ClipById(session, "v1").Enabled);
        Assert.False(ClipById(session, "v2").Enabled);
        Assert.False(ClipById(session, a.Id).Enabled);

        // Refuses locked track without mutating anything.
        session.ActiveTimeline.Tracks[0].Locked = true;
        var lockedRes = EditCommands.SetClipsEnabled(session, ["v1"], enabled: true);
        Assert.False(lockedRes.Ok);
        Assert.False(ClipById(session, "v1").Enabled);

        // Refuses unknown clip ID cleanly.
        session.ActiveTimeline.Tracks[0].Locked = false;
        Assert.False(EditCommands.SetClipsEnabled(session, ["missing"], enabled: false).Ok);
    }

    // --- 3. SetClipPropertiesForAgent & SetClipProperties (crop, fades, curves, rotation, enabled) ---

    [Fact]
    public void SetClipPropertiesForAgent_MergesPartialCrop_Rotation_Fades_Curves_AndEnabled()
    {
        var session = ProjectSession.CreateNew();
        var v = MakeVideoClip("v1", start: 0, duration: 60);
        v.Crop = new Crop { Top = 0.1, Right = 0.2, Bottom = 0.15, Left = 0.05 };
        v.Transform = new Transform { CenterX = 0.4, CenterY = 0.6, Width = 0.8, Height = 0.7, Rotation = 10, FlipHorizontal = true };
        v.Opacity = 0.85;
        v.Volume = 0.65;
        v.FadeOutFrames = 40;
        v.CropTrack = new KeyframeTrack<Crop> { Keyframes = [new() { Frame = 0, Value = new Crop { Left = 0.1 } }] };
        v.RotationTrack = new KeyframeTrack<double> { Keyframes = [new() { Frame = 0, Value = 5 }] };
        Assert.True(EditCommands.AddLinkedMediaDrop(session, 0, v, linkAudio: true, out var audioTrack).Ok);
        var audioId = session.ActiveTimeline.Tracks[audioTrack].Clips[0].Id;

        var applied = EditCommands.SetClipPropertiesForAgent(session, ["v1"], new ClipPropertyEdit
        {
            Crop = new CropEdit(Left: 0.25),
            Transform = new TransformEdit(Rotation: 45),
            FadeInFrames = 30,
            FadeOutFrames = 30,
            FadeInCurve = Interpolation.smooth,
            FadeOutCurve = Interpolation.hold,
            Enabled = false,
        });

        Assert.True(applied.Outcome.Ok, applied.Outcome.Error);
        var updated = ClipById(session, "v1");
        // Partial crop merge preserves omitted sides.
        Assert.Equal(0.25, updated.Crop.Left);
        Assert.Equal(0.1, updated.Crop.Top);
        Assert.Equal(0.2, updated.Crop.Right);
        Assert.Equal(0.15, updated.Crop.Bottom);
        Assert.Null(updated.CropTrack);

        // Partial transform merge updates rotation while keeping position/size/flip and clearing RotationTrack.
        Assert.Equal(45, updated.Transform.Rotation);
        Assert.Equal(0.4, updated.Transform.CenterX);
        Assert.Equal(0.6, updated.Transform.CenterY);
        Assert.Equal(0.8, updated.Transform.Width);
        Assert.Equal(0.7, updated.Transform.Height);
        Assert.True(updated.Transform.FlipHorizontal);
        Assert.Null(updated.RotationTrack);
        Assert.Contains(applied.Notes, n => n.Contains("cleared existing keyframes", StringComparison.Ordinal));

        // Simultaneous fade swap (0, 40) -> (30, 30) on 60f clip succeeds without premature clamping.
        Assert.Equal(30, updated.FadeInFrames);
        Assert.Equal(30, updated.FadeOutFrames);
        Assert.Equal(Interpolation.smooth, updated.FadeInInterpolation);
        Assert.Equal(Interpolation.hold, updated.FadeOutInterpolation);

        // Enabled false does not clobber authored opacity/volume, and does not propagate to linked audio partner.
        Assert.False(updated.Enabled);
        Assert.Equal(0.85, updated.Opacity);
        Assert.Equal(0.65, updated.Volume);
        var partner = ClipById(session, audioId);
        Assert.True(partner.Enabled);
        Assert.Equal(0, partner.FadeInFrames);
        Assert.Equal(0, partner.FadeOutFrames);

        // Single undo restores everything.
        session.Undo();
        var reverted = ClipById(session, "v1");
        Assert.True(reverted.Enabled);
        Assert.Equal(0.05, reverted.Crop.Left);
        Assert.Equal(10, reverted.Transform.Rotation);
        Assert.Equal(0, reverted.FadeInFrames);
        Assert.Equal(40, reverted.FadeOutFrames);
        Assert.NotNull(reverted.CropTrack);
        Assert.NotNull(reverted.RotationTrack);
    }

    [Fact]
    public void SetClipPropertiesForAgent_ClampsFadesAgainstCutTransitions_AndValidatesCropAndAudio()
    {
        var session = ProjectSession.CreateNew();
        Assert.True(EditCommands.AddClip(session, 0, MakeVideoClip("a", start: 0, duration: 60)).Ok);
        Assert.True(EditCommands.AddClip(session, 0, MakeVideoClip("b", start: 60, duration: 60)).Ok);
        Assert.True(EditCommands.AddClip(session, 2, MakeAudioClip("aud", start: 0, duration: 60)).Ok);
        Assert.True(EditCommands.AddTransition(session, "a", "b", "crossDissolve", 20).Ok);

        // Cut transition uses 10f of a's tail, so max fadeIn on a is 50f.
        var clamped = EditCommands.SetClipPropertiesForAgent(session, ["a"], new ClipPropertyEdit { FadeInFrames = 99 });
        Assert.True(clamped.Outcome.Ok);
        Assert.Equal(50, ClipById(session, "a").FadeInFrames);
        Assert.Contains(clamped.Notes, n => n.Contains("clamped from 99 to 50", StringComparison.Ordinal));

        // Rejects crop on audio clip.
        var audioCrop = EditCommands.SetClipPropertiesForAgent(session, ["aud"], new ClipPropertyEdit { Crop = new CropEdit(Left: 0.1) });
        Assert.False(audioCrop.Outcome.Ok);
        Assert.Contains("audio", audioCrop.Outcome.Error, StringComparison.OrdinalIgnoreCase);

        // Rejects merged crop left + right >= 1 without mutating clip.
        ClipById(session, "a").Crop = new Crop { Left = 0.6 };
        var overCrop = EditCommands.SetClipPropertiesForAgent(session, ["a"], new ClipPropertyEdit { Crop = new CropEdit(Right: 0.4) });
        Assert.False(overCrop.Outcome.Ok);
        Assert.Equal(0.0, ClipById(session, "a").Crop.Right);

        // Rejects negative fades, out-of-range crop, non-finite rotation.
        Assert.False(EditCommands.SetClipPropertiesForAgent(session, ["a"], new ClipPropertyEdit { FadeInFrames = -1 }).Outcome.Ok);
        Assert.False(EditCommands.SetClipPropertiesForAgent(session, ["a"], new ClipPropertyEdit { Crop = new CropEdit(Top: 1.2) }).Outcome.Ok);
        Assert.False(EditCommands.SetClipPropertiesForAgent(session, ["a"], new ClipPropertyEdit { Transform = new TransformEdit(Rotation: double.NaN) }).Outcome.Ok);

        // Inspector SetClipProperties optional fade curves + enabled.
        Assert.True(EditCommands.SetClipProperties(
            session, ["a"], null, null, null, null, null, null, null, null,
            fadeInInterpolation: Interpolation.smooth, fadeOutInterpolation: Interpolation.hold, enabled: false).Ok);
        var aClip = ClipById(session, "a");
        Assert.Equal(Interpolation.smooth, aClip.FadeInInterpolation);
        Assert.Equal(Interpolation.hold, aClip.FadeOutInterpolation);
        Assert.False(aClip.Enabled);
    }

    // --- 4. CopyClipAttributes ---

    [Fact]
    public void CopyClipAttributes_DeepClonesAllDomains_AtomicallyInOneUndo_WithoutAliasing()
    {
        var session = ProjectSession.CreateNew();
        var src = MakeVideoClip("src", start: 0, duration: 100);
        src.Transform = new Transform { CenterX = 0.3, CenterY = 0.7, Width = 0.5, Height = 0.5, Rotation = 12, FlipVertical = true };
        src.PositionTrack = new KeyframeTrack<AnimPair> { Keyframes = [new() { Frame = 0, Value = new AnimPair(0.1, 0.2) }] };
        src.ScaleTrack = new KeyframeTrack<AnimPair> { Keyframes = [new() { Frame = 0, Value = new AnimPair(0.5, 0.5) }] };
        src.RotationTrack = new KeyframeTrack<double> { Keyframes = [new() { Frame = 0, Value = 15 }] };
        src.Crop = new Crop { Left = 0.1, Top = 0.05, Right = 0.1, Bottom = 0.05 };
        src.CropTrack = new KeyframeTrack<Crop> { Keyframes = [new() { Frame = 0, Value = new Crop { Left = 0.2 } }] };
        src.FadeInFrames = 30;
        src.FadeOutFrames = 30;
        src.FadeInInterpolation = Interpolation.smooth;
        src.FadeOutInterpolation = Interpolation.hold;
        src.Volume = 0.4;
        src.VolumeTrack = new KeyframeTrack<double> { Keyframes = [new() { Frame = 0, Value = -6 }] };
        src.Effects =
        [
            new Effect { Id = "src-col", Type = "color.exposure", Params = new() { ["ev"] = new EffectParam { Value = 0.8 } } },
            new Effect { Id = "src-fx", Type = "blur.gaussian", Params = new() { ["radius"] = new EffectParam { Value = 12 } } },
            new Effect { Id = "src-aud", Type = Clip.DenoiseEffectType, Params = new() { ["amount"] = new EffectParam { Value = 0.7 } } },
        ];

        var t1 = MakeVideoClip("t1", start: 100, duration: 100);
        var t2 = MakeVideoClip("t2", start: 200, duration: 40); // shorter than src fades (30 + 30 > 40)
        Assert.True(EditCommands.AddClip(session, 0, src).Ok);
        Assert.True(EditCommands.AddClip(session, 0, t1).Ok);
        Assert.True(EditCommands.AddClip(session, 0, t2).Ok);

        // Source on locked track is allowed (read-only).
        var res = EditCommands.CopyClipAttributes(
            session, "src", ["t1", "t2"], ["color", "effects", "transform", "crop", "fades", "audio"]);
        Assert.True(res.Outcome.Ok, res.Outcome.Error);
        Assert.Equal(["t1", "t2"], res.TouchedClipIds);

        var c1 = ClipById(session, "t1");
        var c2 = ClipById(session, "t2");

        // Verify copied values & clamped fades on shorter target t2.
        Assert.Equal(30, c1.FadeInFrames);
        Assert.Equal(30, c1.FadeOutFrames);
        Assert.Equal(30, c2.FadeInFrames);
        Assert.Equal(10, c2.FadeOutFrames);
        Assert.Equal(Interpolation.smooth, c2.FadeInInterpolation);
        Assert.Equal(Interpolation.hold, c2.FadeOutInterpolation);
        Assert.Equal(0.4, c1.Volume);
        Assert.Equal(3, c1.Effects!.Count);
        Assert.Equal(3, c2.Effects!.Count);

        // Fresh Effect IDs & deep-clone anti-aliasing across source, t1, and t2.
        Assert.NotEqual("src-col", c1.Effects[0].Id);
        Assert.NotEqual(c1.Effects[0].Id, c2.Effects[0].Id);
        Assert.NotSame(src.Transform, c1.Transform);
        Assert.NotSame(c1.Transform, c2.Transform);
        Assert.NotSame(src.Crop, c1.Crop);
        Assert.NotSame(c1.Crop, c2.Crop);

        src.Transform.Rotation = 99;
        src.Crop.Left = 0.45;
        src.Effects[0].Params["ev"].Value = -2.0;
        src.PositionTrack.Keyframes[0].Value.A = 0.99;
        src.CropTrack.Keyframes[0].Value.Left = 0.49;
        src.VolumeTrack.Keyframes[0].Value = -20;

        c1.Transform.Rotation = -10;
        c1.Effects[1].Params["radius"].Value = 50;
        c1.ScaleTrack!.Keyframes[0].Value.A = 0.9;

        Assert.Equal(12, c2.Transform.Rotation);
        Assert.Equal(0.1, c2.Crop.Left);
        Assert.Equal(0.8, c2.Effects.Single(e => e.Type == "color.exposure").Params["ev"].Value);
        Assert.Equal(12, c2.Effects.Single(e => e.Type == "blur.gaussian").Params["radius"].Value);
        Assert.Equal(0.1, c2.PositionTrack!.Keyframes[0].Value.A);
        Assert.Equal(0.5, c2.ScaleTrack!.Keyframes[0].Value.A);
        Assert.Equal(0.2, c2.CropTrack!.Keyframes[0].Value.Left);
        Assert.Equal(-6, c2.VolumeTrack!.Keyframes[0].Value);

        // Single undo reverts BOTH t1 and t2 cleanly.
        session.Undo();
        Assert.Null(ClipById(session, "t1").Effects);
        Assert.Null(ClipById(session, "t2").Effects);
        Assert.Equal(1.0, ClipById(session, "t1").Volume);
        Assert.Equal(0, ClipById(session, "t2").FadeInFrames);
    }

    [Fact]
    public void CopyClipAttributes_PreservesUntouchedDomains_AndRefusesLockedTargetsOrInvalidDomains()
    {
        var session = ProjectSession.CreateNew();
        var src = MakeVideoClip("src", start: 0, duration: 60);
        src.Effects =
        [
            new Effect { Type = "color.exposure", Params = new() { ["ev"] = new EffectParam { Value = 1.1 } } },
        ];
        var dst = MakeVideoClip("dst", start: 60, duration: 60);
        dst.Effects =
        [
            new Effect { Type = "color.saturation", Params = new() { ["amount"] = new EffectParam { Value = 1.5 } } },
            new Effect { Type = "blur.gaussian", Params = new() { ["radius"] = new EffectParam { Value = 6 } } },
            new Effect { Type = Clip.DenoiseEffectType, Params = new() { ["amount"] = new EffectParam { Value = 0.5 } } },
        ];
        var aud = MakeAudioClip("aud", start: 0, duration: 60);

        Assert.True(EditCommands.AddClip(session, 0, src).Ok);
        Assert.True(EditCommands.AddClip(session, 1, dst).Ok);
        Assert.True(EditCommands.AddClip(session, 2, aud).Ok);

        // Copying ONLY "color" replaces color.* on dst while preserving blur.gaussian and audio.denoise!
        // Source on locked track is still readable.
        session.ActiveTimeline.Tracks[0].Locked = true;
        var colorOnly = EditCommands.CopyClipAttributes(session, "src", ["dst"], ["color"]);
        Assert.True(colorOnly.Outcome.Ok, colorOnly.Outcome.Error);
        var dstEffects = ClipById(session, "dst").Effects!;
        Assert.Single(dstEffects, e => e.Type == "color.exposure");
        Assert.DoesNotContain(dstEffects, e => e.Type == "color.saturation");
        Assert.Single(dstEffects, e => e.Type == "blur.gaussian");
        Assert.Single(dstEffects, e => e.Type == Clip.DenoiseEffectType);

        // Locked target track fails cleanly without mutating or pushing undo.
        session.ActiveTimeline.Tracks[1].Locked = true;
        var revBefore = session.Revision;
        var lockedTarget = EditCommands.CopyClipAttributes(session, "src", ["dst"], ["transform"]);
        Assert.False(lockedTarget.Outcome.Ok);
        Assert.Equal(revBefore, session.Revision);

        // Incompatible domain on audio target fails cleanly without undo.
        var incompatible = EditCommands.CopyClipAttributes(session, "src", ["aud"], ["color"]);
        Assert.False(incompatible.Outcome.Ok);
        Assert.Equal(revBefore, session.Revision);

        // Unknown domain and self-only copy fail cleanly.
        Assert.False(EditCommands.CopyClipAttributes(session, "src", ["aud"], ["bogus"]).Outcome.Ok);
        Assert.False(EditCommands.CopyClipAttributes(session, "src", ["src"], ["fades"]).Outcome.Ok);
    }

    // --- 5. Batch TextClipCommands.UpdateTextEntries ---

    [Fact]
    public void UpdateTextEntries_Updates150CaptionsInOneUndoStep_AndPreservesPartialFields()
    {
        var session = ProjectSession.CreateNew();
        const int count = 150;
        var specs = new List<TextClipSpec>(count);
        for (var i = 0; i < count; i++)
        {
            var style = new TextStyle
            {
                FontName = "Inter",
                FontSize = 72,
                IsBold = true,
                Color = new TextStyle.RGBA { R = 1, G = 1, B = 1, A = 1 },
                ExtensionData = new Dictionary<string, JsonElement>
                {
                    ["customKey"] = JsonSerializer.SerializeToElement("keep-me"),
                },
            };
            specs.Add(new TextClipSpec(
                TrackIndex: 0,
                StartFrame: i * 30,
                EndFrame: (i + 1) * 30,
                Content: $"Line {i}",
                Style: style,
                Transform: new Transform { CenterX = 0.5, CenterY = 0.85, Width = 0.6, Height = 0.1, Rotation = 7.5 },
                Animation: null));
        }

        Assert.True(TextClipCommands.AddTexts(session, specs, out var createdIds).Ok);
        Assert.Equal(count, createdIds.Count);
        // Stamp WordTimings on first two captions to verify single summary note.
        ClipById(session, createdIds[0]).WordTimings = [new WordTiming { Text = "Line", StartFrame = 0, EndFrame = 15 }];
        ClipById(session, createdIds[1]).WordTimings = [new WordTiming { Text = "Line", StartFrame = 0, EndFrame = 15 }];

        var entries = new List<TextUpdateEntry>(count);
        for (var i = 0; i < count; i++)
        {
            var patch = new TextPatch
            {
                HasContent = true,
                Content = $"Línea {i}",
            };
            if (i == 0)
            {
                patch.Style.Color = new TextStyle.RGBA { R = 1, G = 0.9, B = 0, A = 1 };
                patch.CenterY = 0.80; // partial transform: keeps CenterX, Width, Height, Rotation!
                patch.HighlightOnly = new TextStyle.RGBA { R = 0.2, G = 0.8, B = 1, A = 1 };
            }
            entries.Add(new TextUpdateEntry(createdIds[i], patch));
        }

        var result = TextClipCommands.UpdateTextEntries(session, entries, out var touched, out var notes);
        Assert.True(result.Ok, result.Error);
        Assert.Equal(count, touched.Count);
        Assert.Single(notes);
        Assert.Contains("2 clips", notes[0], StringComparison.Ordinal);

        for (var i = 0; i < count; i++)
            Assert.Equal($"Línea {i}", ClipById(session, createdIds[i]).TextContent);

        // Clip 0 preserved unspecified style fields, ExtensionData, and unspecified transform fields.
        var c0 = ClipById(session, createdIds[0]);
        Assert.Null(c0.WordTimings);
        Assert.Equal(0.5, c0.Transform.CenterX);
        Assert.Equal(0.80, c0.Transform.CenterY);
        Assert.Equal(0.6, c0.Transform.Width);
        Assert.Equal(0.1, c0.Transform.Height);
        Assert.Equal(7.5, c0.Transform.Rotation);
        var style0 = c0.TextStyle!.Value.Deserialize<TextStyle>(JsonOptions.ForProject)!;
        Assert.Equal("Inter", style0.FontName);
        Assert.Equal(72, style0.FontSize);
        Assert.True(style0.IsBold);
        Assert.Equal(0.9, style0.Color.G);
        Assert.Equal("keep-me", style0.ExtensionData!["customKey"].GetString());
        var anim0 = c0.TextAnimation!.Value.Deserialize<TextAnimation>(JsonOptions.ForProject)!;
        Assert.Equal(0.2, anim0.Highlight!.R);

        // ONE undo reverts ALL 150 clips cleanly!
        session.Undo();
        for (var i = 0; i < count; i++)
            Assert.Equal($"Line {i}", ClipById(session, createdIds[i]).TextContent);
        Assert.NotNull(ClipById(session, createdIds[0]).WordTimings);

        // Redo restores all 150 clips.
        session.Redo();
        Assert.Equal("Línea 0", ClipById(session, createdIds[0]).TextContent);
        Assert.Equal("Línea 149", ClipById(session, createdIds[149]).TextContent);
    }

    [Fact]
    public void UpdateTextEntries_ValidatesUpfront_ZeroPartialCorruptionOnFailure()
    {
        var session = ProjectSession.CreateNew();
        Assert.True(TextClipCommands.AddTexts(session,
        [
            new TextClipSpec(0, 0, 30, "One", new TextStyle(), null, null),
            new TextClipSpec(0, 30, 60, "Two", new TextStyle(), null, null),
        ], out var ids).Ok);
        Assert.True(EditCommands.AddClip(session, 1, MakeVideoClip("vid", start: 0, duration: 60)).Ok);
        var revBefore = session.Revision;

        // Missing second clip -> first clip untouched, no undo.
        var missing = TextClipCommands.UpdateTextEntries(session,
        [
            new TextUpdateEntry(ids[0], new TextPatch { HasContent = true, Content = "Changed" }),
            new TextUpdateEntry("NOPE", new TextPatch { HasContent = true, Content = "Fail" }),
        ], out var t1, out _);
        Assert.False(missing.Ok);
        Assert.Empty(t1);
        Assert.Equal("One", ClipById(session, ids[0]).TextContent);
        Assert.Equal(revBefore, session.Revision);

        // Non-text clip rejected cleanly.
        var nonText = TextClipCommands.UpdateTextEntries(session,
        [
            new TextUpdateEntry(ids[0], new TextPatch { HasContent = true, Content = "Changed" }),
            new TextUpdateEntry("vid", new TextPatch { HasContent = true, Content = "Fail" }),
        ], out _, out _);
        Assert.False(nonText.Ok);
        Assert.Equal("One", ClipById(session, ids[0]).TextContent);

        // Duplicate clipId rejected cleanly.
        var dup = TextClipCommands.UpdateTextEntries(session,
        [
            new TextUpdateEntry(ids[0], new TextPatch { HasContent = true, Content = "A" }),
            new TextUpdateEntry(ids[0], new TextPatch { HasContent = true, Content = "B" }),
        ], out _, out _);
        Assert.False(dup.Ok);
        Assert.Contains("duplicate", dup.Error, StringComparison.OrdinalIgnoreCase);

        // Locked track rejected cleanly.
        session.ActiveTimeline.Tracks[0].Locked = true;
        var locked = TextClipCommands.UpdateTextEntries(session,
        [
            new TextUpdateEntry(ids[0], new TextPatch { HasContent = true, Content = "Changed" }),
        ], out _, out _);
        Assert.False(locked.Ok);
        Assert.Equal("One", ClipById(session, ids[0]).TextContent);
        Assert.Equal(revBefore, session.Revision);
    }

    // --- 6. EditCommands.UpdateTransition ---

    [Fact]
    public void UpdateTransition_UpdatesTypeAndDurationInOneUndo_ClampsToMaxCut_AndRespectsLocks()
    {
        var session = ProjectSession.CreateNew();
        Assert.True(EditCommands.AddClip(session, 0, MakeVideoClip("a", start: 0, duration: 60)).Ok);
        Assert.True(EditCommands.AddClip(session, 0, MakeVideoClip("b", start: 60, duration: 60)).Ok);
        ClipById(session, "a").FadeInFrames = 50; // leaves 10f before cut -> maxCut = 21
        Assert.True(EditCommands.AddTransition(session, "a", "b", "crossDissolve", 10).Ok);
        var trId = session.ActiveTimeline.Transitions[0].Id;

        // Atomic update of both type and duration (clamped to MaxCut = 21) in ONE undo step.
        var res = EditCommands.UpdateTransition(session, trId, "fadeToBlack", 40);
        Assert.True(res.Ok, res.Error);
        var updated = session.ActiveTimeline.Transitions[0];
        Assert.Equal(TransitionType.FadeToBlack, updated.Type);
        Assert.Equal(21, updated.DurationFrames);

        // No-op does not record an undo step.
        var revBefore = session.Revision;
        Assert.True(EditCommands.UpdateTransition(session, trId, "fadeToBlack", 21).Ok);
        Assert.Equal(revBefore, session.Revision);

        // Single undo reverts BOTH type and duration.
        session.Undo();
        var reverted = session.ActiveTimeline.Transitions[0];
        Assert.Equal(TransitionType.CrossDissolve, reverted.Type);
        Assert.Equal(10, reverted.DurationFrames);

        // Validation & lock checks.
        Assert.False(EditCommands.UpdateTransition(session, trId, null, null).Ok);
        Assert.False(EditCommands.UpdateTransition(session, trId, "bogusType", null).Ok);
        Assert.False(EditCommands.UpdateTransition(session, trId, "999", null).Ok);
        Assert.False(EditCommands.UpdateTransition(session, trId, "0", null).Ok);
        Assert.False(EditCommands.UpdateTransition(session, trId, "  ", null).Ok);
        Assert.False(EditCommands.UpdateTransition(session, trId, null, 0).Ok);
        Assert.False(EditCommands.UpdateTransition(session, "missing", "wipe", 12).Ok);

        session.ActiveTimeline.Tracks[0].Locked = true;
        Assert.False(EditCommands.UpdateTransition(session, trId, "wipe", 12).Ok);
    }

    // --- 7. PresetStore.SaveExportPreset custom dimensions ---

    [Fact]
    public void PresetStore_SaveExportPreset_PersistsCustomWidthAndHeight_OnCreateAndUpdate()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), "temno-clip-presets-" + Guid.NewGuid().ToString("N"));
        try
        {
            var store = new PresetStore(baseDirectory: tempRoot);
            var created = store.SaveExportPreset(
                "Square Social", VideoCodec.H264, ExportResolution.MatchTimeline, 12.0,
                maxRenderQuality: true, maxBitDepth: false, customWidth: 1080, customHeight: 1080);
            Assert.Equal(1080, created.CustomWidth);
            Assert.Equal(1080, created.CustomHeight);

            var reloaded = new PresetStore(baseDirectory: tempRoot);
            var found = reloaded.GetExportPreset("Square Social");
            Assert.NotNull(found);
            Assert.Equal(1080, found!.CustomWidth);
            Assert.Equal(1080, found.CustomHeight);

            var updated = reloaded.SaveExportPreset(
                "Square Social", VideoCodec.H265, ExportResolution.MatchTimeline, 18.0,
                maxRenderQuality: true, maxBitDepth: true, customWidth: 1440, customHeight: 1920);
            Assert.Equal(created.Id, updated.Id);
            Assert.Equal(1440, updated.CustomWidth);
            Assert.Equal(1920, updated.CustomHeight);

            var reloaded2 = new PresetStore(baseDirectory: tempRoot);
            var found2 = reloaded2.GetExportPreset(created.Id);
            Assert.Equal(1440, found2!.CustomWidth);
            Assert.Equal(1920, found2.CustomHeight);
        }
        finally
        {
            if (Directory.Exists(tempRoot))
                Directory.Delete(tempRoot, recursive: true);
        }
    }

    // --- 8. AgentToolGate relink_media OutsideFile consent ---

    [Fact]
    public async Task AgentToolGate_RelinkMedia_RequiresOutsideFileConsent_ForFileFolderAndFallback()
    {
        var fileReq = AgentToolGate.ConsentFor("relink_media", "{\"mediaRef\":\"m1\",\"path\":\"D:/footage/take1.mp4\"}");
        Assert.NotNull(fileReq);
        Assert.Equal(AgentToolConsentKind.OutsideFile, fileReq!.Kind);
        Assert.Equal("relink_media", fileReq.ToolName);
        Assert.Contains(fileReq.Details, d => d.Key == "Media" && d.Value == "m1");
        Assert.Contains(fileReq.Details, d => d.Key == "File" && d.Value == "take1.mp4");
        Assert.Contains("take1.mp4", fileReq.Summary, StringComparison.Ordinal);

        var folderReq = AgentToolGate.ConsentFor("relink_media", "{\"folderPath\":\"D:/footage/day2\"}");
        Assert.NotNull(folderReq);
        Assert.Equal(AgentToolConsentKind.OutsideFile, folderReq!.Kind);
        Assert.Contains(folderReq.Details, d => d.Key == "Folder" && d.Value == "D:/footage/day2");
        Assert.Contains("day2", folderReq.Summary, StringComparison.Ordinal);

        // Fail-closed: empty or malformed arguments still demand OutsideFile consent.
        var fallbackReq = AgentToolGate.ConsentFor("relink_media", "{}");
        Assert.NotNull(fallbackReq);
        Assert.Equal(AgentToolConsentKind.OutsideFile, fallbackReq!.Kind);
        Assert.NotNull(AgentToolGate.ConsentFor("relink_media", "not-json"));

        // Admission refuses without consent and when declined; allows exact normalized JSON when approved.
        var noConsent = await new AgentToolGate(["relink_media"]).AdmitAsync(
            "relink_media", "{\"mediaRef\":\"m1\",\"path\":\"D:/a.mp4\"}", ["relink_media"], default);
        Assert.False(noConsent.Allowed);

        var declined = await new AgentToolGate(["relink_media"], new AgentToolGateTests.Consent(_ => false)).AdmitAsync(
            "relink_media", "{\"mediaRef\":\"m1\",\"path\":\"D:/a.mp4\"}", ["relink_media"], default);
        Assert.False(declined.Allowed);

        var consent = new AgentToolGateTests.Consent(_ => true);
        var approved = await new AgentToolGate(["relink_media"], consent).AdmitAsync(
            "relink_media", "{\"mediaRef\":\"m1\",\"path\":\"D:/a.mp4\"}", ["relink_media"], default);
        Assert.True(approved.Allowed);
        Assert.Single(consent.Asked);
        Assert.Equal(consent.Asked[0].InputJson, approved.InputJson);
    }

    // --- 9. AgentInstructions batch caption guidance ---

    [Fact]
    public void AgentInstructions_DirectsBatchUpdateTextEntriesForCaptions()
    {
        foreach (var text in new[] { AgentInstructions.InApp, AgentInstructions.McpServer, AgentInstructions.Hosted(AgentInstructions.QuoteTools) })
        {
            Assert.Contains("captionDetail=true", text, StringComparison.Ordinal);
            Assert.Contains("entries: [{clipId, content, ...}]", text, StringComparison.Ordinal);
            Assert.DoesNotContain('\r', text);
        }
    }

    // --- 10. T1 regression tests (XML interchange disabled clips, LinkClips merge, TrimClipEdges overlap, CopyClipAttributes order) ---

    [Fact]
    public void XmlInterchangeExporters_EmitDisabledState_ForVideoAudioTitleAndNestedClips()
    {
        var manifest = new MediaManifest
        {
            Entries =
            [
                new MediaManifestEntry
                {
                    Id = "VID-1", Name = "clip1.mp4", Type = ClipType.video, Duration = 10,
                    SourceWidth = 1920, SourceHeight = 1080, SourceFps = 30, HasAudio = true,
                    Source = MediaSource.External(@"C:\media\clip1.mp4"),
                },
                new MediaManifestEntry
                {
                    Id = "AUD-1", Name = "bed.wav", Type = ClipType.audio, Duration = 10,
                    SourceFps = 30, HasAudio = true,
                    Source = MediaSource.External(@"C:\media\bed.wav"),
                },
            ],
        };
        var childTimeline = new Timeline
        {
            Id = "NEST-1",
            Name = "NestedSeq",
            Fps = 30,
            Width = 1920,
            Height = 1080,
            Tracks =
            [
                new Track
                {
                    Type = ClipType.video,
                    Clips = [MakeVideoClip("child-v", start: 0, duration: 60, mediaRef: "VID-1")],
                },
            ],
        };

        var disabledVideo = MakeVideoClip("v-off", start: 0, duration: 30, mediaRef: "VID-1");
        disabledVideo.Enabled = false;
        var enabledVideo = MakeVideoClip("v-on", start: 30, duration: 30, mediaRef: "VID-1");
        var linkedVideoOff = MakeVideoClip("v-link-off", start: 60, duration: 30, mediaRef: "VID-1");
        linkedVideoOff.Enabled = false;
        linkedVideoOff.LinkGroupId = "G-MIX";
        var linkedAudioOn = MakeAudioClip("a-link-on", start: 60, duration: 30, mediaRef: "VID-1");
        linkedAudioOn.SourceClipType = ClipType.video;
        linkedAudioOn.LinkGroupId = "G-MIX";
        var disabledNest = new Clip
        {
            Id = "nest-off", MediaRef = "NEST-1", MediaType = ClipType.sequence, SourceClipType = ClipType.sequence,
            StartFrame = 90, DurationFrames = 30, Enabled = false,
        };
        var disabledTitle = new Clip
        {
            Id = "title-off", MediaType = ClipType.text, SourceClipType = ClipType.text,
            StartFrame = 0, DurationFrames = 30, TextContent = "Disabled Title", Enabled = false,
        };
        var disabledAudio = MakeAudioClip("a-off", start: 0, duration: 30, mediaRef: "AUD-1");
        disabledAudio.Enabled = false;

        var timeline = new Timeline
        {
            Id = "MAIN",
            Name = "Main",
            Fps = 30,
            Width = 1920,
            Height = 1080,
            Tracks =
            [
                new Track { Type = ClipType.video, Clips = [disabledTitle] },
                new Track { Type = ClipType.video, Clips = [disabledVideo, enabledVideo, linkedVideoOff, disabledNest] },
                new Track { Type = ClipType.audio, Clips = [disabledAudio, linkedAudioOn] },
            ],
        };

        var resolver = new MediaResolver(() => manifest, () => null);
        Timeline? ResolveTimeline(string id) => id == "NEST-1" ? childTimeline : null;

        // FCPXML: visible tracks must still emit enabled="0" for disabled video, audio, title, nested sequence,
        // and split linked A/V whose enabled states differ.
        var fcpXml = FcpXmlExporter.Render(timeline, resolver, resolveTimeline: ResolveTimeline);
        var fcpDoc = XDocument.Parse(fcpXml);
        var spine = fcpDoc.Descendants("project").Single().Descendants("spine").Single();

        var titleEl = spine.Descendants("title").Single(e => e.Attribute("name")?.Value == "Disabled Title");
        Assert.Equal("0", titleEl.Attribute("enabled")?.Value);

        var nestEl = spine.Descendants("ref-clip").Single(e => e.Attribute("name")?.Value == "NestedSeq");
        Assert.Equal("0", nestEl.Attribute("enabled")?.Value);

        var audioOffEl = spine.Descendants("asset-clip").Single(e => e.Attribute("name")?.Value == "bed.wav");
        Assert.Equal("0", audioOffEl.Attribute("enabled")?.Value);

        // Video at offset 0s is disabled; video at 30/30s (1s) is enabled; linked pair at 60/30s (2s) stays split (video 0, audio 1).
        var clip1Els = spine.Descendants().Where(e => e.Attribute("name")?.Value == "clip1.mp4").ToList();
        Assert.Contains(clip1Els, e => e.Attribute("offset")?.Value == "0s" && e.Attribute("enabled")?.Value == "0");
        Assert.Contains(clip1Els, e => e.Attribute("offset")?.Value == "1s" && e.Attribute("enabled")?.Value == "1");
        Assert.Contains(clip1Els, e => e.Attribute("offset")?.Value == "2s" && e.Attribute("srcEnable")?.Value == "video" && e.Attribute("enabled")?.Value == "0");
        Assert.Contains(clip1Els, e => e.Attribute("offset")?.Value == "2s" && e.Attribute("srcEnable")?.Value == "audio" && e.Attribute("enabled")?.Value == "1");

        // XMEML: <enabled>FALSE</enabled> for disabled video, audio, and nested clipitems; TRUE for enabled ones.
        var xmeml = XmemlExporter.Render(timeline, resolver, resolveTimeline: ResolveTimeline);
        var xDoc = XDocument.Parse(xmeml);
        string XmemlEnabled(string clipId)
            => xDoc.Descendants("clipitem").Single(e => e.Attribute("id")?.Value == $"clipitem-{clipId}").Element("enabled")!.Value;

        Assert.Equal("FALSE", XmemlEnabled("v-off"));
        Assert.Equal("TRUE", XmemlEnabled("v-on"));
        Assert.Equal("FALSE", XmemlEnabled("v-link-off"));
        Assert.Equal("TRUE", XmemlEnabled("a-link-on"));
        Assert.Equal("FALSE", XmemlEnabled("a-off"));
        Assert.Equal("FALSE", XmemlEnabled("nest-off"));
    }

    [Fact]
    public void LinkClips_MergesExistingLinkGroups_AndRefusesLockedMember()
    {
        var session = ProjectSession.CreateNew();
        Assert.True(EditCommands.AddClips(session,
        [
            (0, MakeVideoClip("V1", start: 0, duration: 30)),
            (2, MakeAudioClip("A1", start: 0, duration: 30)),
            (0, MakeVideoClip("V2", start: 40, duration: 30)),
            (2, MakeAudioClip("A2", start: 40, duration: 30)),
        ]).Ok);

        Assert.True(EditCommands.LinkClips(session, ["V1", "A1"]).Ok);
        Assert.True(EditCommands.LinkClips(session, ["V2", "A2"]).Ok);
        var g1 = ClipById(session, "V1").LinkGroupId;
        var g2 = ClipById(session, "V2").LinkGroupId;
        Assert.NotEqual(g1, g2);

        // Linking [V1, V2] merges both existing groups so A1 and A2 are never orphaned.
        Assert.True(EditCommands.LinkClips(session, ["V1", "V2"]).Ok);
        var merged = ClipById(session, "V1").LinkGroupId;
        Assert.False(string.IsNullOrEmpty(merged));
        Assert.Equal(merged, ClipById(session, "A1").LinkGroupId);
        Assert.Equal(merged, ClipById(session, "V2").LinkGroupId);
        Assert.Equal(merged, ClipById(session, "A2").LinkGroupId);

        // Single undo restores both original groups cleanly.
        session.Undo();
        Assert.Equal(g1, ClipById(session, "V1").LinkGroupId);
        Assert.Equal(g1, ClipById(session, "A1").LinkGroupId);
        Assert.Equal(g2, ClipById(session, "V2").LinkGroupId);
        Assert.Equal(g2, ClipById(session, "A2").LinkGroupId);

        // Locking track 2 (where A1/A2 live) refuses merging [V1, V2] cleanly without mutation or undo.
        session.ActiveTimeline.Tracks[2].Locked = true;
        var revBefore = session.Revision;
        var lockedRes = EditCommands.LinkClips(session, ["V1", "V2"]);
        Assert.False(lockedRes.Ok);
        Assert.Equal(g1, ClipById(session, "V1").LinkGroupId);
        Assert.Equal(g2, ClipById(session, "V2").LinkGroupId);
        Assert.Equal(revBefore, session.Revision);
    }

    [Fact]
    public void TrimClipEdges_RefusesNeighborOverlap_AllowsRollingEdit_AndRollsBackAtomically()
    {
        var session = ProjectSession.CreateNew();
        Assert.True(EditCommands.AddClips(session,
        [
            (0, MakeVideoClip("A", start: 0, duration: 10)),
            (0, MakeVideoClip("B", start: 10, duration: 10)),
            (1, MakeVideoClip("C", start: 0, duration: 15)),
        ]).Ok);
        var revBefore = session.Revision;

        // Extending A's end into B [10, 20) is refused (both TrimClipEdges and TrimClipEdge).
        var rightOverlap = EditCommands.TrimClipEdges(session, [new ClipEdgeTrim("A", LeftEdge: false, EdgeFrame: 12)]);
        Assert.False(rightOverlap.Ok);
        Assert.Contains("overlap", rightOverlap.Error, StringComparison.OrdinalIgnoreCase);
        Assert.Equal((0, 10), (ClipById(session, "A").StartFrame, ClipById(session, "A").DurationFrames));
        Assert.Equal(revBefore, session.Revision);

        var singleOverlap = EditCommands.TrimClipEdge(session, "A", leftEdge: false, edgeFrame: 12);
        Assert.False(singleOverlap.Ok);
        Assert.Equal((0, 10), (ClipById(session, "A").StartFrame, ClipById(session, "A").DurationFrames));
        Assert.Equal(revBefore, session.Revision);

        // Extending B's start left into A [0, 10) is refused.
        var leftOverlap = EditCommands.TrimClipEdges(session, [new ClipEdgeTrim("B", LeftEdge: true, EdgeFrame: 8)]);
        Assert.False(leftOverlap.Ok);
        Assert.Equal((10, 10), (ClipById(session, "B").StartFrame, ClipById(session, "B").DurationFrames));
        Assert.Equal(revBefore, session.Revision);

        // Grouped trim where C is valid and A overlaps B rolls back C too (atomic).
        var partialOverlap = EditCommands.TrimClipEdges(session,
        [
            new ClipEdgeTrim("C", LeftEdge: false, EdgeFrame: 25),
            new ClipEdgeTrim("A", LeftEdge: false, EdgeFrame: 12),
        ]);
        Assert.False(partialOverlap.Ok);
        Assert.Equal(15, ClipById(session, "C").DurationFrames);
        Assert.Equal(10, ClipById(session, "A").DurationFrames);
        Assert.Equal(revBefore, session.Revision);

        // Simultaneous rolling edit (A end -> 12 AND B start -> 12) has no overlap and succeeds in ONE undo.
        var rolling = EditCommands.TrimClipEdges(session,
        [
            new ClipEdgeTrim("A", LeftEdge: false, EdgeFrame: 12),
            new ClipEdgeTrim("B", LeftEdge: true, EdgeFrame: 12),
        ]);
        Assert.True(rolling.Ok, rolling.Error);
        Assert.Equal((0, 12), (ClipById(session, "A").StartFrame, ClipById(session, "A").DurationFrames));
        Assert.Equal((12, 8), (ClipById(session, "B").StartFrame, ClipById(session, "B").DurationFrames));

        session.Undo();
        Assert.Equal((0, 10), (ClipById(session, "A").StartFrame, ClipById(session, "A").DurationFrames));
        Assert.Equal((10, 10), (ClipById(session, "B").StartFrame, ClipById(session, "B").DurationFrames));
    }

    [Fact]
    public void CopyClipAttributes_PreservesExactSourceEffectStackOrder()
    {
        var session = ProjectSession.CreateNew();
        var src = MakeVideoClip("src", start: 0, duration: 60);
        // Intentionally non-canonical & interleaved order: contrast precedes exposure; blur sits between them.
        src.Effects =
        [
            new Effect { Type = "color.contrast", Params = new() { ["amount"] = new EffectParam { Value = 1.2 } } },
            new Effect { Type = "blur.gaussian", Params = new() { ["radius"] = new EffectParam { Value = 8 } } },
            new Effect { Type = "color.exposure", Params = new() { ["ev"] = new EffectParam { Value = 0.5 } } },
            new Effect { Type = "stylize.vignette", Params = new() { ["amount"] = new EffectParam { Value = 0.4 } } },
            new Effect { Type = Clip.DenoiseEffectType, Params = new() { ["amount"] = new EffectParam { Value = 0.6 } } },
        ];
        var dstColorOnly = MakeVideoClip("dst-color", start: 60, duration: 60);
        dstColorOnly.Effects =
        [
            new Effect { Type = "blur.sharpen", Params = new() { ["amount"] = new EffectParam { Value = 0.3 } } },
            new Effect { Type = "color.saturation", Params = new() { ["amount"] = new EffectParam { Value = 1.1 } } },
            new Effect { Type = Clip.DenoiseEffectType, Params = new() { ["amount"] = new EffectParam { Value = 0.2 } } },
        ];
        var dstEffectsOnly = MakeVideoClip("dst-fx", start: 120, duration: 60);
        dstEffectsOnly.Effects =
        [
            new Effect { Type = "color.saturation", Params = new() { ["amount"] = new EffectParam { Value = 1.3 } } },
            new Effect { Type = Clip.DenoiseEffectType, Params = new() { ["amount"] = new EffectParam { Value = 0.2 } } },
        ];
        var dstVisualBoth = MakeVideoClip("dst-both", start: 180, duration: 60);
        dstVisualBoth.Effects =
        [
            new Effect { Type = Clip.DenoiseEffectType, Params = new() { ["amount"] = new EffectParam { Value = 0.3 } } },
        ];
        var dstAll = MakeVideoClip("dst-all", start: 240, duration: 60);

        Assert.True(EditCommands.AddClips(session,
        [
            (0, src), (0, dstColorOnly), (0, dstEffectsOnly), (0, dstVisualBoth), (0, dstAll),
        ]).Ok);

        // Color only: preserves contrast-before-exposure order in target's color slot, keeping sharpen + audio intact.
        Assert.True(EditCommands.CopyClipAttributes(session, "src", ["dst-color"], ["color"]).Outcome.Ok);
        Assert.Equal(
            ["blur.sharpen", "color.contrast", "color.exposure", Clip.DenoiseEffectType],
            ClipById(session, "dst-color").Effects!.Select(e => e.Type).ToArray());

        // Effects only: preserves blur.gaussian-before-stylize.vignette without disturbing target's color or audio.
        Assert.True(EditCommands.CopyClipAttributes(session, "src", ["dst-fx"], ["effects"]).Outcome.Ok);
        Assert.Equal(
            ["color.saturation", "blur.gaussian", "stylize.vignette", Clip.DenoiseEffectType],
            ClipById(session, "dst-fx").Effects!.Select(e => e.Type).ToArray());

        // Both color + effects: preserves exact interleaved visual stack order while preserving target's audio.denoise.
        Assert.True(EditCommands.CopyClipAttributes(session, "src", ["dst-both"], ["color", "effects"]).Outcome.Ok);
        var bothTypes = ClipById(session, "dst-both").Effects!.Select(e => e.Type).ToArray();
        Assert.Equal(["color.contrast", "blur.gaussian", "color.exposure", "stylize.vignette", Clip.DenoiseEffectType], bothTypes);
        Assert.Equal(0.3, ClipById(session, "dst-both").Effects!.Last().Params["amount"].Value);

        // All three effect domains: exact source stack order verbatim.
        Assert.True(EditCommands.CopyClipAttributes(session, "src", ["dst-all"], ["color", "effects", "audio"]).Outcome.Ok);
        Assert.Equal(
            ["color.contrast", "blur.gaussian", "color.exposure", "stylize.vignette", Clip.DenoiseEffectType],
            ClipById(session, "dst-all").Effects!.Select(e => e.Type).ToArray());
    }
}
