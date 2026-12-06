using System.Text.Json.Nodes;
using Temno.Core.Models;
using Temno.Core.Session;
using Temno.Mcp;
using Xunit;

namespace Temno.Core.Tests;

[Collection("EnvRegistry")]
public sealed class SplitAvTrimTests
{
    private static ProjectSession Cuts()
    {
        var session = ProjectSession.CreateNew();
        session.ActiveTimeline.Fps = 30;
        foreach (var (name, start) in new[] { ("first", 0), ("second", 60) })
        {
            session.Manifest.Entries.Add(new MediaManifestEntry
            {
                Id = name, Type = ClipType.video, Duration = 6, HasAudio = true,
            });
            foreach (var (type, track) in new[] { (ClipType.video, 0), (ClipType.audio, 2) })
            {
                session.ActiveTimeline.Tracks[track].Clips.Add(new Clip
                {
                    Id = $"{name}-{type}", MediaRef = name, MediaType = type, LinkGroupId = name,
                    StartFrame = start, DurationFrames = 60, TrimStartFrame = 30,
                });
            }
        }
        return session;
    }

    private static Clip Get(ProjectSession session, string id)
        => session.ActiveTimeline.Tracks.SelectMany(t => t.Clips).Single(c => c.Id == id);

    [Fact]
    public void Tools_RolledJCutSurvivesMoveOfVideoAlone_AndEachCommandUndoesInOneStep()
    {
        var session = Cuts();
        var old = ProjectHub.ActiveSession;
        ProjectHub.ActiveSession = session;
        try
        {
            Run("split_av_trim", """
                {"edits":[{"clipId":"second-video","side":"in","audioEdgeFrame":45,"rollNeighbour":true}]}
                """);
            Assert.Equal(45, Get(session, "first-audio").EndFrame);
            Assert.Equal(60, Get(session, "first-video").EndFrame);
            var picture = Get(session, "second-video");
            var sound = Get(session, "second-audio");
            Assert.Equal(15, picture.StartFrame - sound.StartFrame);
            Assert.Equal(30, picture.TrimStartFrame);
            Assert.Equal(15, sound.TrimStartFrame);
            Assert.Equal(picture.LinkGroupId, sound.LinkGroupId);
            Assert.Equal("second", sound.LinkGroupId);

            Run("move_clips", """{"moves":[{"clipId":"second-video","toFrame":150}]}""");
            Assert.Equal(150, picture.StartFrame);
            Assert.Equal(135, sound.StartFrame);
            Assert.Equal(15, sound.TrimStartFrame);

            session.Undo();
            Assert.Equal(45, Get(session, "second-audio").StartFrame);
            Assert.Equal(60, Get(session, "second-video").StartFrame);
            session.Undo();
            Assert.Equal(60, Get(session, "first-audio").EndFrame);
            Assert.Equal(60, Get(session, "second-audio").StartFrame);
            Assert.False(session.CanUndo());
        }
        finally
        {
            ProjectHub.ActiveSession = old;
        }

        static void Run(string tool, string args)
        {
            var result = ToolExecutor.Execute(tool, JsonNode.Parse(args)!.AsObject());
            Assert.False(result.IsError, result.Content[0].Text);
        }
    }

    [Fact]
    public void RolledLCut_UsesManifestForUnrecordedTailAndOffsetsRetimedNeighbour()
    {
        var session = Cuts();
        var outgoing = Get(session, "first-audio");
        var incoming = Get(session, "second-audio");
        incoming.Speed = 2;
        incoming.VolumeTrack = new KeyframeTrack<double>();
        incoming.VolumeTrack.Upsert(new Keyframe<double> { Frame = 24, Value = -6 });
        Assert.Equal(0, outgoing.TrimEndFrame);

        var result = EditCommands.SplitAvTrim(session,
            [new("first-audio", LeftEdge: false, AudioEdgeFrame: 75, RollNeighbour: true)]);

        Assert.True(result.Ok, result.Error);
        Assert.Equal(60, Get(session, "first-video").EndFrame);
        Assert.Equal(75, outgoing.EndFrame);
        Assert.Equal(75, outgoing.TrimEndFrame);
        Assert.Equal(75, incoming.StartFrame);
        Assert.Equal(120, incoming.EndFrame);
        Assert.Equal(60, incoming.TrimStartFrame);
        Assert.Equal(9, incoming.VolumeTrack.Keyframes.Single().Frame);
        Assert.Equal(180, incoming.SourceDurationFrames);
    }

    [Fact]
    public void Batch_CombinesBothEdgesAndRemembersOfflineSourceHandles()
    {
        var session = Cuts();
        session.Manifest.Entries.Clear();
        var clip = Get(session, "second-audio");
        clip.TrimEndFrame = 12;
        var result = EditCommands.SplitAvTrim(session, [
            new("second-video", LeftEdge: false, AudioEdgeFrame: 132),
            new("second-audio", LeftEdge: true, AudioEdgeFrame: 70, VideoEdgeFrame: 65),
        ]);

        Assert.True(result.Ok, result.Error);
        Assert.Equal((70, 132, 40, 0), (clip.StartFrame, clip.EndFrame, clip.TrimStartFrame, clip.TrimEndFrame));
        Assert.Equal(65, Get(session, "second-video").StartFrame);
    }

    [Fact]
    public void NestedSequenceUsesItsOwnClockForTheSourceBoundary()
    {
        var session = Cuts();
        var child = new Timeline { Fps = 24, Id = "child" };
        child.Tracks.Add(new Track { Clips = [new Clip { DurationFrames = 96 }] });
        session.ProjectFile.Timelines.Add(child);
        var picture = Get(session, "second-video");
        var sound = Get(session, "second-audio");
        picture.MediaType = ClipType.sequence;
        picture.MediaRef = sound.MediaRef = child.Id;
        picture.SourceClipType = sound.SourceClipType = ClipType.sequence;

        // Four seconds are 120 source frames on the parent's 30 fps clock, 30 of them trimmed in.
        Assert.True(EditCommands.SplitAvTrim(session, [new(sound.Id, false, AudioEdgeFrame: 150)]).Ok);
        Assert.Equal(0, sound.TrimEndFrame);
        Assert.False(EditCommands.SplitAvTrim(session, [new(sound.Id, false, AudioEdgeFrame: 151)]).Ok);
        Assert.Equal(150, sound.EndFrame);
        Assert.Equal(120, picture.EndFrame);
    }

    [Theory]
    [InlineData(-1, true, true)]   // before timeline / source
    [InlineData(20, true, true)]   // insufficient incoming head with 30 source frames available
    [InlineData(45, true, false)]  // overlaps outgoing without a roll
    [InlineData(120, true, true)]  // removes the entire clip
    [InlineData(250, false, false)] // beyond the source tail
    [InlineData(135, false, true)]  // no adjacent clip at timeline end
    public void InvalidSecondEditLeavesDocumentRevisionAndUndoUntouched(int frame, bool left, bool roll)
    {
        var session = Cuts();
        var original = session.ProjectFile.Encode();
        var revision = session.Revision;
        var result = EditCommands.SplitAvTrim(session, [
            new("first-video", LeftEdge: true, VideoEdgeFrame: 5),
            new("second-audio", LeftEdge: left, AudioEdgeFrame: frame, RollNeighbour: roll),
        ]);
        Assert.False(result.Ok);
        Assert.Equal(original, session.ProjectFile.Encode());
        Assert.Equal(revision, session.Revision);
        Assert.False(session.CanUndo());
    }

    [Fact]
    public void AffectedLockedTrack_OrAmbiguousLinkGroup_RejectsWholeTrim()
    {
        var session = Cuts();
        var audioTrack = session.ActiveTimeline.Tracks[2];
        audioTrack.Locked = true;
        var edits = new[] { new SplitAvTrimEdit("second-video", true, 65, 70) };
        Assert.False(EditCommands.SplitAvTrim(session, edits).Ok);
        audioTrack.Locked = false;
        Get(session, "first-audio").LinkGroupId = "second";
        Assert.False(EditCommands.SplitAvTrim(session, edits).Ok);
        Assert.Equal(60, Get(session, "second-video").StartFrame);
        Assert.False(session.CanUndo());
    }

    [Fact]
    public void MovingLinkedPair_RespectsAudioTrackOnlyRequestAndCommonOffset()
    {
        var session = Cuts();
        Get(session, "second-audio").StartFrame = 45;
        var result = EditCommands.MoveLinkedClips(session, [
            new("second-audio", TrackIndex: 3), new("second-video", NewStartFrame: 180),
        ]);
        Assert.True(result.Ok, result.Error);
        Assert.Equal(165, session.ActiveTimeline.Tracks[3].Clips.Single().StartFrame);
        Assert.Equal(180, Get(session, "second-video").StartFrame);
        var before = session.Revision;
        Assert.False(EditCommands.MoveLinkedClips(session, [new("second-video", NewStartFrame: 10)]).Ok);
        Assert.False(EditCommands.MoveLinkedClips(session, [
            new("second-audio", NewStartFrame: 150), new("second-video", NewStartFrame: 200),
        ]).Ok);
        Assert.Equal(before, session.Revision);
    }
}
