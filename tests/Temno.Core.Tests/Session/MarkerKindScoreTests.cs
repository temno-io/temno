using System.Text.Json;
using System.Text.Json.Nodes;
using Temno.Core.Models;
using Temno.Core.Session;
using Xunit;

namespace Temno.Core.Tests.Session;

/// <summary>
/// Marker kind, score, and endFrame model serialization, Mac interchange safety,
/// and atomic per-kind EditCommands.
/// </summary>
public sealed class MarkerKindScoreTests
{
    [Fact]
    public void ManualMarker_OmitsKindScoreAndEndFrame_InJson()
    {
        var marker = new Marker
        {
            Id = "M-MANUAL",
            Frame = 120,
            Name = "Intro",
            Color = "green",
            Note = "Start here",
        };

        var json = JsonSerializer.Serialize(marker, JsonOptions.ForProject);
        var node = JsonNode.Parse(json)!.AsObject();

        Assert.Equal("M-MANUAL", node["id"]!.GetValue<string>());
        Assert.Equal(120, node["frame"]!.GetValue<int>());
        Assert.False(node.ContainsKey("kind"), "Manual markers must omit 'kind' for Mac decodeIfPresent compatibility.");
        Assert.False(node.ContainsKey("score"), "Manual markers must omit 'score' when null.");
        Assert.False(node.ContainsKey("endFrame"), "Point markers must omit 'endFrame' when null.");
    }

    [Fact]
    public void LegacyMarkerJson_DeserializesWithNullKindScoreEndFrame()
    {
        const string legacyJson = """{"id":"M-1","frame":42,"name":"Chapter 1","color":"blue","note":"legacy"}""";
        var marker = JsonSerializer.Deserialize<Marker>(legacyJson, JsonOptions.ForProject)!;

        Assert.Equal("M-1", marker.Id);
        Assert.Equal(42, marker.Frame);
        Assert.Equal("Chapter 1", marker.Name);
        Assert.Null(marker.Kind);
        Assert.Null(marker.Score);
        Assert.Null(marker.EndFrame);
    }

    [Fact]
    public void DetectorMarkers_RoundTripThroughSaveAndReopen()
    {
        var dir = Path.Combine(Path.GetTempPath(), "temno-marker-kind-" + Guid.NewGuid().ToString("N") + ".temno");
        try
        {
            var session = ProjectSession.CreateNew();
            Assert.True(EditCommands.AddMarker(session, 10, "Manual").Ok);
            Assert.True(EditCommands.AddMarker(
                session, 60, "Hard cut", color: null, comment: "hard_cut",
                kind: MarkerKinds.ShotCut, score: 0.94).Ok);
            Assert.True(EditCommands.AddMarker(
                session, 180, "Crowd pop", color: "orange", comment: "loudness_jump",
                kind: MarkerKinds.AudioMoment, score: 0.875, endFrame: 245).Ok);
            Assert.True(EditCommands.AddMarker(
                session, 300, "K.O.", color: "purple", comment: "visual_match",
                kind: MarkerKinds.VisualMatch, score: 0.98, endFrame: 340).Ok);

            session.Save(dir);
            var reopened = ProjectSession.Open(dir);
            var byFrame = reopened.ActiveTimeline.Markers.OrderBy(m => m.Frame).ToList();

            Assert.Equal(4, byFrame.Count);

            Assert.Null(byFrame[0].Kind);
            Assert.Null(byFrame[0].Score);
            Assert.Null(byFrame[0].EndFrame);

            Assert.Equal(MarkerKinds.ShotCut, byFrame[1].Kind);
            Assert.Equal(0.94, byFrame[1].Score);
            Assert.Null(byFrame[1].EndFrame);

            Assert.Equal(MarkerKinds.AudioMoment, byFrame[2].Kind);
            Assert.Equal(0.875, byFrame[2].Score);
            Assert.Equal(245, byFrame[2].EndFrame);

            Assert.Equal(MarkerKinds.VisualMatch, byFrame[3].Kind);
            Assert.Equal(0.98, byFrame[3].Score);
            Assert.Equal(340, byFrame[3].EndFrame);
        }
        finally
        {
            if (Directory.Exists(dir))
                Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void AddAndUpdateMarker_ValidateKindScoreAndEndFrame()
    {
        var session = ProjectSession.CreateNew();

        Assert.False(EditCommands.AddMarker(session, 10, kind: "unknown_kind").Ok);
        Assert.False(EditCommands.AddMarker(session, 10, score: -0.01).Ok);
        Assert.False(EditCommands.AddMarker(session, 10, score: 1.01).Ok);
        Assert.False(EditCommands.AddMarker(session, 10, score: double.NaN).Ok);
        Assert.False(EditCommands.AddMarker(session, 10, endFrame: 10).Ok);
        Assert.False(EditCommands.AddMarker(session, 10, endFrame: 5).Ok);
        Assert.Empty(session.ActiveTimeline.Markers);
        Assert.False(session.CanUndo());

        Assert.True(EditCommands.AddMarker(
            session, 100, "Peak", kind: MarkerKinds.AudioMoment, score: 0.8, endFrame: 140).Ok);
        var id = session.ActiveTimeline.Markers.Single().Id;

        // Moving frame past endFrame without updating/clearing endFrame is rejected.
        Assert.False(EditCommands.UpdateMarker(session, id, frame: 150, name: null, color: null, comment: null).Ok);
        Assert.Equal(100, session.ActiveTimeline.Markers.Single().Frame);

        // Updating and clearing optional metadata works in one undo step.
        Assert.True(EditCommands.UpdateMarker(
            session, id, frame: 110, name: "Manual now", color: null, comment: null,
            score: 0.92, endFrame: 160, clearKind: true).Ok);
        var updated = session.ActiveTimeline.Markers.Single();
        Assert.Null(updated.Kind);
        Assert.Equal(0.92, updated.Score);
        Assert.Equal(160, updated.EndFrame);

        session.Undo();
        var restored = session.ActiveTimeline.Markers.Single();
        Assert.Equal(MarkerKinds.AudioMoment, restored.Kind);
        Assert.Equal(0.8, restored.Score);
        Assert.Equal(140, restored.EndFrame);
    }

    [Fact]
    public void ReplaceMomentMarkers_ReplacesOnlyTargetKind_InOneUndoStep_PreservingManualAndOtherKinds()
    {
        var session = ProjectSession.CreateNew();
        Assert.True(EditCommands.AddMarker(session, 10, "User Note", "green").Ok);
        Assert.True(EditCommands.AddMarker(session, 50, "Old Cut 1", kind: MarkerKinds.ShotCut, score: 0.7).Ok);
        Assert.True(EditCommands.AddMarker(session, 90, "Old Cut 2", kind: MarkerKinds.ShotCut, score: 0.8).Ok);
        Assert.True(EditCommands.AddMarker(session, 120, "Crowd Pop", kind: MarkerKinds.AudioMoment, score: 0.9, endFrame: 150).Ok);
        Assert.True(EditCommands.AddMarker(session, 200, "K.O.", kind: MarkerKinds.VisualMatch, score: 0.95, endFrame: 220).Ok);

        var replacement = new List<MomentMarkerInput>
        {
            new(Frame: 75, Name: "New Cut A", Score: 0.91),
            new(Frame: 160, Name: "New Fade B", Score: 0.84, EndFrame: 175),
        };
        Assert.True(EditCommands.ReplaceMomentMarkers(session, MarkerKinds.ShotCut, replacement).Ok);

        var markers = session.ActiveTimeline.Markers;
        Assert.Equal(5, markers.Count);
        Assert.Single(markers, m => m.Kind is null && m.Frame == 10 && m.Name == "User Note");
        Assert.Single(markers, m => m.Kind == MarkerKinds.AudioMoment && m.Frame == 120 && m.EndFrame == 150);
        Assert.Single(markers, m => m.Kind == MarkerKinds.VisualMatch && m.Frame == 200 && m.EndFrame == 220);

        var cuts = markers.Where(m => m.Kind == MarkerKinds.ShotCut).OrderBy(m => m.Frame).ToList();
        Assert.Equal(2, cuts.Count);
        Assert.Equal(75, cuts[0].Frame);
        Assert.Equal(0.91, cuts[0].Score);
        Assert.Null(cuts[0].EndFrame);
        Assert.Equal(160, cuts[1].Frame);
        Assert.Equal(175, cuts[1].EndFrame);

        // One single undo restores both old shot cuts and leaves everything else intact.
        session.Undo();
        var afterUndoCuts = session.ActiveTimeline.Markers
            .Where(m => m.Kind == MarkerKinds.ShotCut)
            .OrderBy(m => m.Frame)
            .ToList();
        Assert.Equal([50, 90], afterUndoCuts.Select(m => m.Frame).ToArray());
        Assert.Single(session.ActiveTimeline.Markers, m => m.Kind is null);
        Assert.Single(session.ActiveTimeline.Markers, m => m.Kind == MarkerKinds.AudioMoment);
        Assert.Single(session.ActiveTimeline.Markers, m => m.Kind == MarkerKinds.VisualMatch);
    }

    [Fact]
    public void ReplaceMomentMarkers_AppendMode_AndValidationRejectBeforeMutating()
    {
        var session = ProjectSession.CreateNew();
        Assert.True(EditCommands.AddMarker(session, 50, "Cut 1", kind: MarkerKinds.ShotCut, score: 0.7).Ok);

        // Invalid entry fails atomically without removing existing shot_cut markers.
        var bad = EditCommands.ReplaceMomentMarkers(session, MarkerKinds.ShotCut, [
            new MomentMarkerInput(Frame: 80, Score: 0.9),
            new MomentMarkerInput(Frame: 100, Score: 1.5),
        ]);
        Assert.False(bad.Ok);
        Assert.Single(session.ActiveTimeline.Markers);
        Assert.Equal(50, session.ActiveTimeline.Markers[0].Frame);

        // Append mode keeps existing markers of the same kind.
        Assert.True(EditCommands.ReplaceMomentMarkers(
            session,
            MarkerKinds.ShotCut,
            [new MomentMarkerInput(Frame: 120, Score: 0.88)],
            replaceExisting: false).Ok);
        Assert.Equal([50, 120], session.ActiveTimeline.Markers.OrderBy(m => m.Frame).Select(m => m.Frame).ToArray());

        // Empty replace on an absent kind does not pollute undo.
        var emptySession = ProjectSession.CreateNew();
        Assert.True(EditCommands.ReplaceMomentMarkers(emptySession, MarkerKinds.VisualMatch, []).Ok);
        Assert.False(emptySession.CanUndo());
    }

    [Fact]
    public void ClearMarkersByKind_ClearsOnlyRequestedKind_AndSupportsManual()
    {
        var session = ProjectSession.CreateNew();
        Assert.True(EditCommands.AddMarker(session, 10, "Manual 1").Ok);
        Assert.True(EditCommands.AddMarker(session, 20, "Manual 2").Ok);
        Assert.True(EditCommands.AddMarker(session, 30, "Cut", kind: MarkerKinds.ShotCut, score: 0.9).Ok);
        Assert.True(EditCommands.AddMarker(session, 40, "Crowd", kind: MarkerKinds.AudioMoment, score: 0.8, endFrame: 70).Ok);

        Assert.True(EditCommands.ClearMarkersByKind(session, MarkerKinds.AudioMoment, out var removedAudio).Ok);
        Assert.Equal(1, removedAudio);
        Assert.DoesNotContain(session.ActiveTimeline.Markers, m => m.Kind == MarkerKinds.AudioMoment);
        Assert.Equal(3, session.ActiveTimeline.Markers.Count);

        session.Undo();
        Assert.Equal(4, session.ActiveTimeline.Markers.Count);

        Assert.True(EditCommands.ClearMarkersByKind(session, MarkerKinds.ManualFilter, out var removedManual).Ok);
        Assert.Equal(2, removedManual);
        Assert.DoesNotContain(session.ActiveTimeline.Markers, m => m.Kind is null);
        Assert.Equal(2, session.ActiveTimeline.Markers.Count);

        Assert.False(EditCommands.ClearMarkersByKind(session, "bogus", out _).Ok);
    }

    [Fact]
    public void ReplaceMomentMarkers_TargetsCapturedTimelineId_WhenActiveTimelineSwitchesMidRun()
    {
        var session = ProjectSession.CreateNew();
        var timelineA = session.ActiveTimeline;
        var timelineB = new Timeline { Name = "Timeline B", Fps = 30 };
        session.ProjectFile.Timelines.Add(timelineB);
        timelineA.Markers.Add(new Marker { Frame = 10, Name = "Old A Cut", Kind = MarkerKinds.ShotCut, Score = 0.5 });
        timelineB.Markers.Add(new Marker { Frame = 20, Name = "Existing B Cut", Kind = MarkerKinds.ShotCut, Score = 0.9 });

        // Simulate user switching to Timeline B while detection for Timeline A was running.
        session.ProjectFile.ActiveTimelineId = timelineB.Id;
        Assert.Same(timelineB, session.ActiveTimeline);

        var res = EditCommands.ReplaceMomentMarkers(
            session,
            MarkerKinds.ShotCut,
            [new MomentMarkerInput(Frame: 45, Name: "New A Cut", Score: 0.92)],
            replaceExisting: true,
            timelineId: timelineA.Id);
        Assert.True(res.Ok);

        // Timeline A got the new marker; Timeline B was never overwritten.
        var aMarker = Assert.Single(timelineA.Markers);
        Assert.Equal(45, aMarker.Frame);
        Assert.Equal("New A Cut", aMarker.Name);

        var bMarker = Assert.Single(timelineB.Markers);
        Assert.Equal(20, bMarker.Frame);
        Assert.Equal("Existing B Cut", bMarker.Name);

        // If the original timeline was removed before completion, write fails cleanly without touching Timeline B.
        session.ProjectFile.Timelines.Remove(timelineA);
        var removed = EditCommands.ReplaceMomentMarkers(
            session,
            MarkerKinds.ShotCut,
            [new MomentMarkerInput(Frame: 99, Name: "Orphan", Score: 0.8)],
            replaceExisting: true,
            timelineId: timelineA.Id);
        Assert.False(removed.Ok);
        Assert.Single(timelineB.Markers);
        Assert.Equal(20, timelineB.Markers[0].Frame);
    }
}
