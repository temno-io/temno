using System.Text.Json;
using Temno.Core.Editing;
using Temno.Core.Models;
using Temno.Core.Session;
using Xunit;

namespace Temno.Core.Tests;

/// <summary>
/// One discriminating check per Core lead the September 2026 release audit left open (C-2 transitions,
/// C-5, C-6, C-7). Each failed before its fix.
/// </summary>
public sealed class ReleaseAuditLeadTests
{
    private static int UndoSteps(ProjectSession session)
    {
        var steps = 0;
        while (session.CanUndo())
        {
            session.Undo();
            steps++;
        }
        for (var i = 0; i < steps; i++)
            session.Redo();
        return steps;
    }

    private static ProjectSession SessionWithClips(params Clip[] clips)
    {
        var session = ProjectSession.CreateNew(fps: 30, width: 1920, height: 1080);
        session.ActiveTimeline.Tracks[0].Clips.AddRange(clips);
        return session;
    }

    private static Clip Video(string id, int start, int duration) => new()
    {
        Id = id, MediaRef = "m", MediaType = ClipType.video, SourceClipType = ClipType.video,
        StartFrame = start, DurationFrames = duration,
    };

    // ---- C-2: a deleted clip's transitions go with it ------------------------------------------

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void C2_DeletingAClipRemovesTheTransitionsThatNamedIt(bool ripple)
    {
        var session = SessionWithClips(Video("a", 0, 30), Video("b", 30, 30), Video("c", 60, 30));
        var timeline = session.ActiveTimeline;
        timeline.Transitions.Add(new Transition { ClipIdA = "a", ClipIdB = "b", DurationFrames = 10 });
        timeline.Transitions.Add(new Transition { ClipIdA = "b", ClipIdB = "c", DurationFrames = 10 });

        Assert.True(EditCommands.RemoveClips(session, ["c"], ripple).Ok);

        var left = Assert.Single(timeline.Transitions);
        Assert.Equal(("a", "b"), (left.ClipIdA, left.ClipIdB));
        // Undo brings the clip and its transition back together.
        session.Undo();
        Assert.Equal(2, session.ActiveTimeline.Transitions.Count);
    }

    // ---- C-5: one unreadable stored value does not cost the rest of the style ------------------

    [Fact]
    public void C5_EditingOneFieldKeepsAStyleThatHoldsAnUnreadableValue()
    {
        var session = SessionWithClips(new Clip
        {
            Id = "t", MediaRef = "", MediaType = ClipType.text, SourceClipType = ClipType.text,
            StartFrame = 0, DurationFrames = 30, TextContent = "Title",
            // fontSize is a string here: the typed read of the whole object throws.
            TextStyle = JsonSerializer.Deserialize<JsonElement>("""
                {
                  "fontName": "Arial", "fontSize": "huge", "isBold": false,
                  "color": { "r": 1, "g": 0, "b": 0, "a": 1 }, "alignment": "left",
                  "shadow": { "enabled": false, "color": { "r": 0, "g": 0, "b": 0, "a": 0.6 }, "offsetX": 3, "offsetY": -2, "blur": 6 },
                  "tracking": 2.5
                }
                """),
        });
        var patch = new TextPatch();
        patch.Style.IsItalic = true;

        var result = TextClipCommands.UpdateText(session, ["t"], null, patch, out _, out _);
        Assert.True(result.Ok, result.Error);

        var stored = session.ActiveTimeline.Tracks[0].Clips[0].TextStyle!.Value;
        Assert.True(stored.GetProperty("isItalic").GetBoolean());
        Assert.Equal("Arial", stored.GetProperty("fontName").GetString());
        Assert.False(stored.GetProperty("isBold").GetBoolean());
        Assert.Equal(0, stored.GetProperty("color").GetProperty("g").GetDouble());
        Assert.Equal("left", stored.GetProperty("alignment").GetString());
        Assert.False(stored.GetProperty("shadow").GetProperty("enabled").GetBoolean());
        Assert.Equal(3, stored.GetProperty("shadow").GetProperty("offsetX").GetDouble());
        Assert.Equal(2.5, stored.GetProperty("tracking").GetDouble());
        // The one value that could not be read takes its default, as the Mac's per-key decode does.
        Assert.Equal(96, stored.GetProperty("fontSize").GetDouble());
    }

    [Fact]
    public void C5_AnAnimationThatHoldsAnUnreadableValueKeepsItsOtherFields()
    {
        var element = JsonSerializer.Deserialize<JsonElement>("""
            { "preset": "highlightBlock", "perWordFrames": "fast", "highlight": { "r": 0, "g": 1, "b": 0, "a": 1 }, "highlightMotion": "slide" }
            """);

        var animation = ProjectJson.ReadTolerant<TextAnimation>(element);

        Assert.Equal("highlightBlock", animation.Preset);
        Assert.Equal(1, animation.Highlight!.G);
        Assert.Equal("slide", animation.HighlightMotion);
        Assert.Equal(6, animation.PerWordFrames);
    }

    // ---- C-6: a command that changes nothing leaves nothing behind -----------------------------

    [Fact]
    public void C6_AnInPlaceEffectEditThatFailsLeavesNoEffectOnTheClip()
    {
        var session = SessionWithClips(Video("v", 0, 30));
        var type = EffectRegistry.Descriptors.First(d => d.Value.Params.Count > 0).Key;

        var result = EffectStackCommands.ApplyNumericEffectInPlace(
            session, "v", type, new Dictionary<string, double> { ["no-such-parameter"] = 1 }, out var changed);

        Assert.False(result.Ok);
        Assert.False(changed);
        Assert.Null(session.ActiveTimeline.Tracks[0].Clips[0].Effects);
    }

    [Fact]
    public void C6_RemovingAKeyframeWhereThereIsNoneRecordsNoUndoStep()
    {
        var session = SessionWithClips(Video("v", 0, 30));
        Assert.True(KeyframeCommands.Stamp(session, "v", "opacity", 10).Ok);
        var steps = UndoSteps(session);

        // A keyframe sits on frame 10; frame 20 has none.
        Assert.True(KeyframeCommands.RemoveAt(session, "v", "opacity", 20).Ok);
        Assert.Equal(steps, UndoSteps(session));

        // Removing the real one is still one step.
        Assert.True(KeyframeCommands.RemoveAt(session, "v", "opacity", 10).Ok);
        Assert.Equal(steps + 1, UndoSteps(session));
    }

    [Fact]
    public void C6_SwitchingAnglesWhereTheGroupHasNoClipRecordsNothing()
    {
        var session = ProjectSession.CreateNew();
        foreach (var id in new[] { "camA", "camB" })
        {
            session.Manifest.Entries.Add(new MediaManifestEntry
            {
                Id = id, Type = ClipType.video, Duration = 5, Source = MediaSource.External($"/{id}.mp4"),
            });
        }
        var maps = new Dictionary<string, MulticamSyncMap>
        {
            ["camA"] = new() { OffsetSeconds = 0, Confidence = 1 },
            ["camB"] = new() { OffsetSeconds = 0, Confidence = 1 },
        };
        var durations = session.Manifest.Entries.ToDictionary(e => e.Id, e => e.Duration);
        var types = session.Manifest.Entries.ToDictionary(e => e.Id, e => e.Type);
        Assert.True(MulticamCommands.CreateGroup(
            session,
            [
                new MulticamCommands.MemberSpec { MediaRef = "camA", Kind = MulticamMemberKind.angle, AngleLabel = "a" },
                new MulticamCommands.MemberSpec { MediaRef = "camB", Kind = MulticamMemberKind.angle, AngleLabel = "b" },
            ],
            maps, "camA", durations, types, "MC", 0, out var created).Ok);
        var end = session.ActiveTimeline.Tracks.SelectMany(t => t.Clips).Max(c => c.EndFrame);
        var steps = UndoSteps(session);

        // A range past the end of the program: there is no multicam clip to switch.
        var result = MulticamCommands.ChangeCam(
            session, created.GroupId, end + 100, end + 200, "b", durations, out var outcome);

        Assert.True(result.Ok, result.Error);
        Assert.Equal(0, outcome.Switched);
        Assert.Single(outcome.Skipped);
        Assert.Equal(steps, UndoSteps(session));
    }

    // ---- C-7: effect fields Windows does not know survive a resave -----------------------------

    [Fact]
    public void C7_UnknownEffectAndParameterKeysSurviveARoundTripAndAClone()
    {
        const string json = """
            {
              "id": "e1", "type": "color.exposure", "enabled": true, "blendAmount": 0.4,
              "params": { "exposure": { "value": 0.5, "curve": "ease", "unit": { "name": "stops" } } }
            }
            """;

        var effect = JsonSerializer.Deserialize<Effect>(json, JsonOptions.ForProject)!;
        foreach (var copy in new[] { effect, effect.Clone() })
        {
            var encoded = JsonSerializer.SerializeToElement(copy, JsonOptions.ForProject);
            Assert.Equal(0.4, encoded.GetProperty("blendAmount").GetDouble());
            var exposure = encoded.GetProperty("params").GetProperty("exposure");
            Assert.Equal(0.5, exposure.GetProperty("value").GetDouble());
            Assert.Equal("ease", exposure.GetProperty("curve").GetString());
            Assert.Equal("stops", exposure.GetProperty("unit").GetProperty("name").GetString());
        }
    }

    // A project file may carry trailing commas and comments. The key-by-key read parses the stored text again,
    // and must read it as leniently as the file was read.
    [Fact]
    public void C5_AStyleStoredWithATrailingCommaStillKeepsItsReadableKeys()
    {
        using var stored = JsonDocument.Parse(
            """{"fontSize":"bad","shadow":{"enabled":false,},"alignment":"left",}""",
            new JsonDocumentOptions { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip });

        var style = ProjectJson.ReadTolerant<TextStyle>(stored.RootElement);

        Assert.False(style.Shadow.Enabled);
        Assert.Equal(TextAlignment.Left, style.Alignment);
        Assert.Equal(new TextStyle().FontSize, style.FontSize);
    }
}
