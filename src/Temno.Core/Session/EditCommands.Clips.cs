using Temno.Core.Models;
using Temno.Core.Editing;

namespace Temno.Core.Session;

public static partial class EditCommands
{
    public static EditResult AddClip(
        ProjectSession session,
        int trackIndex,
        Clip clip,
        bool overwrite = false,
        bool ripple = false)
    {
        return ExecuteWithUndo(session, () =>
        {
            var timeline = session.ActiveTimeline;
            if (trackIndex < 0 || trackIndex >= timeline.Tracks.Count)
                return EditResult.Fail($"trackIndex {trackIndex} out of range");

            var track = timeline.Tracks[trackIndex];
            if (track.Locked)
                return EditResult.Fail(TrackLockedError);
            if (!TrackAccepts(track, clip.MediaType))
                return EditResult.Fail($"clip type {clip.MediaType} does not belong on a {track.Type} track");

            PlaceClip(track, clip, overwrite, ripple);
            session.MarkDirty();
            return EditResult.Success();
        });
    }

    /// <summary>
    /// Drop helper: place video (or image) on a video track and, when <paramref name="linkAudio"/> is true,
    /// a linked audio clip of the same media on an audio track (created if needed). Single undo step.
    /// </summary>
    public static EditResult AddLinkedMediaDrop(
        ProjectSession session,
        int videoTrackIndex,
        Clip videoClip,
        bool linkAudio,
        out int audioTrackIndex,
        bool overwrite = false,
        bool ripple = false)
    {
        var resolvedAudioTrack = -1;
        var result = ExecuteWithUndo(session, () =>
        {
            var timeline = session.ActiveTimeline;
            if (videoTrackIndex < 0 || videoTrackIndex >= timeline.Tracks.Count)
                return EditResult.Fail($"trackIndex {videoTrackIndex} out of range");
            if (timeline.Tracks[videoTrackIndex].Locked)
                return EditResult.Fail(TrackLockedError);
            if (!TrackAccepts(timeline.Tracks[videoTrackIndex], videoClip.MediaType))
                return EditResult.Fail(
                    $"clip type {videoClip.MediaType} does not belong on a {timeline.Tracks[videoTrackIndex].Type} track");

            void Place(int trackIdx, Clip clip)
                => PlaceClip(timeline.Tracks[trackIdx], clip, overwrite, ripple);

            Place(videoTrackIndex, videoClip);

            if (linkAudio && videoClip.MediaType == ClipType.video)
            {
                // Explicit opt-in: this caller is the drag-drop, which has already decided. The
                // manifest HasAudio gate belongs to the tool path, not here — adding it
                // would change what a drop does.
                var partner = CreateLinkedAudioPartner(videoClip);
                resolvedAudioTrack = ResolveLinkedAudioTrackIndex(
                    timeline, videoTrackIndex, (partner.StartFrame, partner.EndFrame));
                Place(resolvedAudioTrack, partner);
            }

            session.MarkDirty();
            return EditResult.Success();
        });
        audioTrackIndex = resolvedAudioTrack;
        return result;
    }

    /// <summary>
    /// The audio track a linked partner lands on: the first audio track below the video track, else
    /// the first audio track anywhere, else a new one. Mirrors Mac <c>add_clips</c> — "an existing one
    /// if available, otherwise a new one" (<c>ToolDefinitions.swift:287</c>).
    /// </summary>
    /// <param name="freeRange">
    /// When set, a track only qualifies if nothing already occupies <c>[Start, End)</c> on it — Mac
    /// <c>availableAudioTrackIndex</c> (<c>EditorViewModel+Linking.swift:211</c>), which returns the
    /// first non-conflicting audio track and otherwise appends one.
    /// <para>
    /// the first implementation was occupancy-blind, and MCP <c>add_clips</c> places with
    /// <c>overwrite: true</c>. On the default V/V/A/A layout both video tracks resolved to Audio 1, so
    /// a partner could silently delete music the user had already put there, or delete the partner of
    /// another clip in the same batch. Found by the spot-check (Grok 4.6 xhigh, 2026-09-04).
    /// Pass null only where the caller makes room itself — <c>InsertClips</c> ripples the track
    /// open before it places anything.
    /// </para>
    /// </param>
    private static int ResolveLinkedAudioTrackIndex(
        Timeline timeline,
        int videoTrackIndex,
        (int Start, int End)? freeRange,
        int? noClipAcross = null,
        IReadOnlySet<string>? splitAtThatFrame = null)
    {
        bool Qualifies(Track track)
        {
            if (track.Type != ClipType.audio || track.Locked) return false;
            // An insert pushes only clips that start at or after the point, so a clip running across it would stay
            // and overlap the new partner, and the decoder would drop the partner's sound. A clip the insert splits
            // there is no obstacle.
            if (noClipAcross is { } at && track.Clips.Any(c =>
                    c.StartFrame < at && c.EndFrame > at && splitAtThatFrame?.Contains(c.Id) != true))
                return false;
            if (freeRange is not { } range) return true;
            return !track.Clips.Any(c => c.EndFrame > range.Start && c.StartFrame < range.End);
        }

        for (var i = videoTrackIndex + 1; i < timeline.Tracks.Count; i++)
        {
            if (Qualifies(timeline.Tracks[i])) return i;
        }

        for (var i = 0; i < timeline.Tracks.Count; i++)
        {
            if (Qualifies(timeline.Tracks[i])) return i;
        }

        timeline.Tracks.Add(new Track { Type = ClipType.audio });
        return timeline.Tracks.Count - 1;
    }

    /// <summary>
    /// Builds the audio half of a linked A/V pair and stamps the shared <see cref="Clip.LinkGroupId"/>
    /// onto <paramref name="videoClip"/>. One construction site so the drag-drop and tool paths cannot
    /// drift apart.
    /// </summary>
    private static Clip CreateLinkedAudioPartner(Clip videoClip)
    {
        var linkId = string.IsNullOrEmpty(videoClip.LinkGroupId)
            ? Timeline.NewId()
            : videoClip.LinkGroupId;
        videoClip.LinkGroupId = linkId;
        return new Clip
        {
            MediaRef = videoClip.MediaRef,
            MediaType = ClipType.audio,
            // Mac placeClip: the partner's source is the placed asset's type, so a nested timeline's audio
            // half decodes that timeline's mix.
            SourceClipType = videoClip.MediaType == ClipType.sequence ? ClipType.sequence : ClipType.video,
            StartFrame = videoClip.StartFrame,
            DurationFrames = videoClip.DurationFrames,
            LinkGroupId = linkId,
            TrimStartFrame = videoClip.TrimStartFrame,
            TrimEndFrame = videoClip.TrimEndFrame,
            Speed = videoClip.Speed,
            Enabled = videoClip.Enabled,
        };
    }

    /// <summary>
    /// Mac contract: a video asset *with audio* spawns the partner. A silent video must not get a
    /// clip that decodes to nothing, so the manifest is the gate, not the clip.
    /// </summary>
    private static bool SourceHasAudio(ProjectSession session, Clip clip)
        => clip.MediaType switch
        {
            ClipType.video => session.Manifest.Entries.FirstOrDefault(e => e.Id == clip.MediaRef)?.HasAudio == true,
            // Mac Timeline.hasAudioClips: a nested timeline has audio when any of its audio tracks has a clip.
            ClipType.sequence => session.ProjectFile.Timelines.FirstOrDefault(t => t.Id == clip.MediaRef) is { } child
                && TimelineHasAudio(child),
            _ => false,
        };

    /// <summary>Source length on the active timeline's frame clock, including handles outside the edit.</summary>
    internal static int SourceLengthFrames(ProjectSession session, Clip clip)
    {
        var rate = session.ActiveTimeline.Rate;
        double frames;
        if ((clip.MediaType == ClipType.sequence || clip.SourceClipType == ClipType.sequence)
            && session.ProjectFile.Timelines.FirstOrDefault(t => t.Id == clip.MediaRef) is { } child)
            frames = Math.Round(rate.FramesForSeconds(child.Rate.SecondsForFrames(child.TotalFrames)));
        else if (session.Manifest.Entries.FirstOrDefault(e => e.Id == clip.MediaRef)?.Duration is { } seconds
            && seconds > 0 && double.IsFinite(seconds))
            frames = Math.Round(rate.FramesForSeconds(seconds));
        else
            frames = clip.TrimStartFrame + Math.Round(clip.DurationFrames * clip.Speed) + clip.TrimEndFrame;
        return double.IsFinite(frames) ? (int)Math.Clamp(frames, 0, int.MaxValue) : 0;
    }

    /// <summary>Mac <c>Timeline.hasAudioClips</c>: any audio track holds a clip.</summary>
    public static bool TimelineHasAudio(Timeline timeline)
    {
        ArgumentNullException.ThrowIfNull(timeline);
        return timeline.Tracks.Any(t => t.Type == ClipType.audio && t.Clips.Count > 0);
    }

    public static EditResult RemoveClips(
        ProjectSession session,
        IReadOnlyList<string> clipIds,
        bool ripple,
        bool expandLinks = true)
    {
        return ExecuteWithUndo(session, () =>
        {
            var idSet = expandLinks
                ? LinkGroup.Expand(session.ActiveTimeline, clipIds)
                : clipIds.Where(id => !string.IsNullOrWhiteSpace(id)).ToHashSet(StringComparer.Ordinal);
            var timeline = session.ActiveTimeline;
            var matchedLocked = false;
            var unlockedIds = new HashSet<string>(StringComparer.Ordinal);
            foreach (var track in timeline.Tracks)
            {
                foreach (var clip in track.Clips)
                {
                    if (!idSet.Contains(clip.Id)) continue;
                    if (track.Locked) matchedLocked = true;
                    else unlockedIds.Add(clip.Id);
                }
            }
            if (unlockedIds.Count == 0 && matchedLocked)
                return EditResult.Fail(TrackLockedError);

            var any = false;
            // Mac rippleDeleteSelectedClips: markers close up with the tracks that shift, one range list per track.
            var closedByTrack = new List<IReadOnlyList<FrameRange>>();
            foreach (var track in timeline.Tracks)
            {
                if (track.Locked) continue;
                if (ripple)
                {
                    var spans = track.Clips
                        .Select(c => (c.Id, c.StartFrame, c.EndFrame))
                        .ToList();
                    var shifts = RippleEngine.ComputeRippleShifts(spans, unlockedIds);
                    var closed = track.Clips
                        .Where(c => unlockedIds.Contains(c.Id))
                        .Select(c => new FrameRange(c.StartFrame, c.EndFrame))
                        .ToList();
                    if (closed.Count > 0)
                        closedByTrack.Add(closed);
                    track.Clips.RemoveAll(c => unlockedIds.Contains(c.Id));
                    foreach (var shift in shifts)
                    {
                        var clip = track.Clips.FirstOrDefault(c => c.Id == shift.ClipId);
                        if (clip is not null)
                            clip.StartFrame = shift.NewStartFrame;
                    }
                }
                else
                {
                    var before = track.Clips.Count;
                    track.Clips.RemoveAll(c => unlockedIds.Contains(c.Id));
                    if (track.Clips.Count != before) any = true;
                }
            }

            if (closedByTrack.Count > 0)
                RippleMarkersClosing(timeline, closedByTrack);

            // A transition names its two clips; one that names a deleted clip can never resolve.
            PruneTransitionsForClips(timeline, unlockedIds);

            // ripple path always dirties if ids might have matched
            session.MarkDirty();
            _ = any;
            return EditResult.Success();
        });
    }

    public static EditResult SplitClip(ProjectSession session, string clipId, int atFrame)
        => SplitClipsAtFrame(session, [clipId], atFrame);

    /// <summary>
    /// Splits every listed clip (and link-group partners) at <paramref name="atFrame"/> in one undo.
    /// Right halves of a former group get a new <see cref="Clip.LinkGroupId"/>.
    /// </summary>
    public static EditResult SplitClipsAtFrame(
        ProjectSession session,
        IReadOnlyList<string> clipIds,
        int atFrame,
        bool expandLinks = true)
    {
        return ExecuteWithUndo(session, () =>
        {
            var timeline = session.ActiveTimeline;
            var seed = clipIds.Where(id => !string.IsNullOrWhiteSpace(id)).ToHashSet(StringComparer.Ordinal);
            if (seed.Count == 0)
                return EditResult.Fail("No clips specified");

            var present = new HashSet<string>(StringComparer.Ordinal);
            foreach (var track in timeline.Tracks)
            {
                foreach (var clip in track.Clips)
                    present.Add(clip.Id);
            }
            if (!seed.Any(present.Contains))
                return EditResult.Fail($"clip not found: {seed.First()}");

            var expanded = expandLinks ? LinkGroup.Expand(timeline, seed) : seed;
            var rightsByGroup = new Dictionary<string, List<Clip>>(StringComparer.Ordinal);
            var any = false;
            var blockedByLock = false;

            foreach (var track in timeline.Tracks)
            {
                if (track.Locked)
                {
                    if (track.Clips.Any(c => expanded.Contains(c.Id) && atFrame > c.StartFrame && atFrame < c.EndFrame))
                        blockedByLock = true;
                    continue;
                }
                for (var i = 0; i < track.Clips.Count; i++)
                {
                    var clip = track.Clips[i];
                    if (!expanded.Contains(clip.Id)) continue;
                    if (atFrame <= clip.StartFrame || atFrame >= clip.EndFrame) continue;

                    var leftDuration = atFrame - clip.StartFrame;
                    var rightDuration = clip.EndFrame - atFrame;
                    var trimDelta = (int)Math.Round(leftDuration * clip.Speed);

                    var right = CloneClipShallow(clip);
                    right.Id = Timeline.NewId();
                    right.StartFrame = atFrame;
                    right.DurationFrames = rightDuration;
                    right.TrimStartFrame = clip.TrimStartFrame + trimDelta;
                    ClipSplitPreservation.ShiftRelativeTimings(right, -leftDuration);

                    clip.DurationFrames = leftDuration;
                    // Mac EditorViewModel+ClipMutations: the fade-in stays on the left
                    // half and the fade-out on the right. Copying both made new fades at the split.
                    clip.FadeOutFrames = 0;
                    right.FadeInFrames = 0;
                    clip.ClampFadesToDuration();
                    right.ClampFadesToDuration();
                    track.Clips.Insert(i + 1, right);
                    i++;
                    any = true;

                    // The transition at this clip's tail now leaves from the right half.
                    foreach (var transition in timeline.Transitions)
                    {
                        if (string.Equals(transition.ClipIdA, clip.Id, StringComparison.Ordinal))
                            transition.ClipIdA = right.Id;
                    }

                    if (!string.IsNullOrEmpty(clip.LinkGroupId))
                    {
                        if (!rightsByGroup.TryGetValue(clip.LinkGroupId, out var list))
                        {
                            list = [];
                            rightsByGroup[clip.LinkGroupId] = list;
                        }
                        list.Add(right);
                    }
                }
            }

            if (!any)
                return EditResult.Fail(blockedByLock ? TrackLockedError : "split frame must be inside clip");

            foreach (var rights in rightsByGroup.Values)
            {
                if (rights.Count == 0) continue;
                var newGroup = rights.Count > 1 ? Timeline.NewId() : null;
                foreach (var right in rights)
                    right.LinkGroupId = newGroup;
            }

            session.MarkDirty();
            return EditResult.Success();
        });
    }

    public static EditResult MoveClip(ProjectSession session, string clipId, int trackIndex, int newStartFrame, bool overwrite = false)
    {
        return ExecuteWithUndo(session, () =>
        {
            var timeline = session.ActiveTimeline;
            Clip? found = null;
            Track? fromTrack = null;
            foreach (var track in timeline.Tracks)
            {
                var c = track.Clips.FirstOrDefault(x => x.Id == clipId);
                if (c is null) continue;
                found = c;
                fromTrack = track;
                break;
            }
            if (found is null || fromTrack is null)
                return EditResult.Fail($"clip not found: {clipId}");
            if (trackIndex < 0 || trackIndex >= timeline.Tracks.Count)
                return EditResult.Fail($"trackIndex {trackIndex} out of range");

            var toTrack = timeline.Tracks[trackIndex];
            if (fromTrack.Locked || toTrack.Locked)
                return EditResult.Fail(TrackLockedError);
            if (!TrackAccepts(toTrack, found.MediaType))
                return EditResult.Fail($"track {toTrack.Id} ({toTrack.Type}) does not accept media type {found.MediaType}");

            fromTrack.Clips.Remove(found);
            found.StartFrame = Math.Max(0, newStartFrame);
            if (overwrite)
            {
                var spans = toTrack.Clips
                    .Select(c => new OverwriteEngine.ClipSpan(
                        c.Id, c.StartFrame, c.EndFrame, c.TrimStartFrame, c.Speed))
                    .ToList();
                var actions = OverwriteEngine.ComputeOverwrite(
                    spans, found.StartFrame, found.EndFrame);
                ApplyOverwriteActions(toTrack, actions);
            }
            toTrack.Clips.Add(found);
            toTrack.Clips.Sort((a, b) => a.StartFrame.CompareTo(b.StartFrame));
            session.MarkDirty();
            return EditResult.Success();
        });
    }

    /// <summary>
    /// Moves several clips as one all-or-nothing, undoable edit. Existing clips in the destination
    /// tracks are overwritten only after every moving clip has been removed, so a grouped move
    /// never trims or removes another member of that same group.
    /// </summary>
    public static EditResult MoveClips(ProjectSession session, IReadOnlyList<ClipMove> moves, bool overwrite = false)
    {
        if (moves is null || moves.Count == 0)
            return EditResult.Fail("at least one clip move is required");
        if (moves.Any(move => string.IsNullOrWhiteSpace(move.ClipId)))
            return EditResult.Fail("clipId is required for every move");
        if (moves.Select(move => move.ClipId).Distinct(StringComparer.Ordinal).Count() != moves.Count)
            return EditResult.Fail("each clip can appear only once in a grouped move");

        return ExecuteWithUndo(session, () =>
        {
            var result = ApplyMovesInPlace(session.ActiveTimeline, moves, overwrite);
            if (!result.Ok) return result;
            session.MarkDirty();
            return EditResult.Success();
        });
    }

    /// <summary>Move linked clips by a common offset. Track destinations apply to the explicitly named clips.</summary>
    public static EditResult MoveLinkedClips(ProjectSession session, IReadOnlyList<LinkedClipMove> moves)
    {
        if (moves is null || moves.Count == 0)
            return EditResult.Fail("at least one clip move is required");
        var timeline = session.ActiveTimeline;
        var requests = new Dictionary<string, LinkedClipMove>(StringComparer.Ordinal);
        var offsets = new Dictionary<string, long>(StringComparer.Ordinal);
        foreach (var move in moves)
        {
            if (string.IsNullOrWhiteSpace(move.ClipId) || !requests.TryAdd(move.ClipId, move))
                return EditResult.Fail("each move must name a distinct clipId");
            if (!TransitionBlocks.TryFindClip(timeline, move.ClipId, out var clip, out _))
                return EditResult.Fail($"clip not found: {move.ClipId}");
            if (move.NewStartFrame is not { } frame || string.IsNullOrEmpty(clip.LinkGroupId))
                continue;
            var delta = (long)Math.Max(0, frame) - clip.StartFrame;
            if (offsets.TryGetValue(clip.LinkGroupId, out var previous) && previous != delta)
                return EditResult.Fail("linked clips must move by the same frame offset");
            offsets[clip.LinkGroupId] = delta;
        }

        var resolved = new List<ClipMove>();
        for (var i = 0; i < timeline.Tracks.Count; i++)
        {
            var track = timeline.Tracks[i];
            foreach (var clip in track.Clips)
            {
                var named = requests.TryGetValue(clip.Id, out var move);
                long delta = 0;
                var movingGroup = clip.LinkGroupId is { } group && offsets.TryGetValue(group, out delta);
                if (!named && !movingGroup) continue;
                var frame = movingGroup ? clip.StartFrame + delta : Math.Max(0, move.NewStartFrame ?? clip.StartFrame);
                if (frame < 0 || frame + clip.DurationFrames > int.MaxValue)
                    return EditResult.Fail($"moving {clip.Id} would place part of the linked group outside the timeline");
                var destination = move.TrackIndex ?? i;
                if (destination < 0 || destination >= timeline.Tracks.Count)
                    return EditResult.Fail($"trackIndex {destination} out of range");
                if (track.Locked || timeline.Tracks[destination].Locked)
                    return EditResult.Fail(TrackLockedError);
                if (!TrackAccepts(timeline.Tracks[destination], clip.MediaType))
                    return EditResult.Fail($"track {destination} does not accept media type {clip.MediaType}");
                if (frame != clip.StartFrame || destination != i)
                    resolved.Add(new ClipMove(clip.Id, destination, (int)frame));
            }
        }
        return resolved.Count == 0 ? EditResult.Success() : MoveClips(session, resolved);
    }

    private static EditResult ApplyMovesInPlace(Timeline timeline, IReadOnlyList<ClipMove> moves, bool overwrite)
    {
        var resolved = new List<(ClipMove Move, Clip Clip, Track SourceTrack)>();
        foreach (var move in moves)
        {
            if (move.TrackIndex < 0 || move.TrackIndex >= timeline.Tracks.Count)
                return EditResult.Fail($"trackIndex {move.TrackIndex} out of range");

            var sourceTrack = timeline.Tracks.FirstOrDefault(track => track.Clips.Any(clip => clip.Id == move.ClipId));
            var clip = sourceTrack?.Clips.FirstOrDefault(candidate => candidate.Id == move.ClipId);
            if (sourceTrack is null || clip is null)
                return EditResult.Fail($"clip not found: {move.ClipId}");

            var destinationTrack = timeline.Tracks[move.TrackIndex];
            if (sourceTrack.Locked || destinationTrack.Locked)
                return EditResult.Fail(TrackLockedError);
            if (!TrackAccepts(destinationTrack, clip.MediaType))
                return EditResult.Fail($"track {destinationTrack.Id} ({destinationTrack.Type}) does not accept media type {clip.MediaType}");

            resolved.Add((move, clip, sourceTrack));
        }

        foreach (var item in resolved)
            item.SourceTrack.Clips.Remove(item.Clip);

        if (overwrite)
        {
            foreach (var group in resolved.GroupBy(item => item.Move.TrackIndex))
            {
                var destinationTrack = timeline.Tracks[group.Key];
                foreach (var item in group.OrderBy(item => item.Move.NewStartFrame))
                {
                    item.Clip.StartFrame = Math.Max(0, item.Move.NewStartFrame);
                    var spans = destinationTrack.Clips
                        .Select(clip => new OverwriteEngine.ClipSpan(
                            clip.Id, clip.StartFrame, clip.EndFrame, clip.TrimStartFrame, clip.Speed))
                        .ToList();
                    ApplyOverwriteActions(destinationTrack, OverwriteEngine.ComputeOverwrite(
                        spans, item.Clip.StartFrame, item.Clip.EndFrame));
                }
            }
        }

        foreach (var item in resolved)
        {
            item.Clip.StartFrame = Math.Max(0, item.Move.NewStartFrame);
            timeline.Tracks[item.Move.TrackIndex].Clips.Add(item.Clip);
        }

        foreach (var track in timeline.Tracks)
            track.Clips.Sort((a, b) => a.StartFrame.CompareTo(b.StartFrame));

        return EditResult.Success();
    }

    /// <summary>
    /// Trim a clip edge to an absolute timeline frame.
    /// Left edge: adjusts start, duration, and source trim-in. Right edge: adjusts duration only.
    /// </summary>
    public static EditResult TrimClipEdge(ProjectSession session, string clipId, bool leftEdge, int edgeFrame)
    {
        var preTimeline = session.ActiveTimeline;
        Track? preTrack = null;
        Clip? preClip = null;
        foreach (var track in preTimeline.Tracks)
        {
            preClip = track.Clips.FirstOrDefault(c => c.Id == clipId);
            if (preClip is not null)
            {
                preTrack = track;
                break;
            }
        }
        if (preClip is null || preTrack is null)
            return EditResult.Fail($"clip not found: {clipId}");
        if (preTrack.Locked)
            return EditResult.Fail(TrackLockedError);

        var (projStart, projEnd) = ProjectTrimSpan(preClip, leftEdge, edgeFrame);
        if (FindProjectedTrimOverlapError(preTrack, new Dictionary<string, (int Start, int End)>(StringComparer.Ordinal)
            {
                [preClip.Id] = (projStart, projEnd),
            }) is { } preOverlap)
        {
            return EditResult.Fail(preOverlap);
        }

        return ExecuteWithUndo(session, () =>
        {
            var timeline = session.ActiveTimeline;
            foreach (var track in timeline.Tracks)
            {
                var clip = track.Clips.FirstOrDefault(c => c.Id == clipId);
                if (clip is null) continue;
                if (track.Locked)
                    return EditResult.Fail(TrackLockedError);

                if (leftEdge)
                {
                    var maxStart = clip.EndFrame - 1;
                    var newStart = Math.Clamp(edgeFrame, 0, maxStart);
                    var delta = newStart - clip.StartFrame;
                    if (delta == 0) return EditResult.Success();
                    clip.StartFrame = newStart;
                    clip.DurationFrames = Math.Max(1, clip.DurationFrames - delta);
                    clip.TrimStartFrame = Math.Max(0, clip.TrimStartFrame + (int)Math.Round(delta * clip.Speed));
                    ClipSplitPreservation.ShiftRelativeTimings(clip, -delta);
                }
                else
                {
                    var minEnd = clip.StartFrame + 1;
                    var newEnd = Math.Max(minEnd, edgeFrame);
                    clip.DurationFrames = Math.Max(1, newEnd - clip.StartFrame);
                }

                clip.ClampFadesToDuration();
                track.Clips.Sort((a, b) => a.StartFrame.CompareTo(b.StartFrame));
                session.MarkDirty();
                return EditResult.Success();
            }

            return EditResult.Fail($"clip not found: {clipId}");
        });
    }

    /// <summary>Trims several clip edges as one atomic, undoable edit.</summary>
    public static EditResult TrimClipEdges(ProjectSession session, IReadOnlyList<ClipEdgeTrim> trims)
    {
        if (trims is null || trims.Count == 0)
            return EditResult.Fail("at least one clip edge trim is required");
        if (trims.Any(trim => string.IsNullOrWhiteSpace(trim.ClipId)))
            return EditResult.Fail("clipId is required for every trim");
        if (trims.Select(trim => trim.ClipId).Distinct(StringComparer.Ordinal).Count() != trims.Count)
            return EditResult.Fail("each clip can appear only once in a grouped trim");

        var preTimeline = session.ActiveTimeline;
        var projectedByTrack = new Dictionary<Track, Dictionary<string, (int Start, int End)>>();
        foreach (var trim in trims)
        {
            var track = preTimeline.Tracks.FirstOrDefault(candidate => candidate.Clips.Any(clip => clip.Id == trim.ClipId));
            var clip = track?.Clips.FirstOrDefault(candidate => candidate.Id == trim.ClipId);
            if (track is null || clip is null)
                return EditResult.Fail($"clip not found: {trim.ClipId}");
            if (track.Locked)
                return EditResult.Fail(TrackLockedError);

            if (!projectedByTrack.TryGetValue(track, out var map))
            {
                map = new Dictionary<string, (int Start, int End)>(StringComparer.Ordinal);
                projectedByTrack[track] = map;
            }
            map[clip.Id] = ProjectTrimSpan(clip, trim.LeftEdge, trim.EdgeFrame);
        }

        foreach (var (track, projected) in projectedByTrack)
        {
            if (FindProjectedTrimOverlapError(track, projected) is { } overlapError)
                return EditResult.Fail(overlapError);
        }

        return ExecuteWithUndo(session, () =>
        {
            var timeline = session.ActiveTimeline;
            var resolved = new List<(ClipEdgeTrim Trim, Clip Clip, Track Track)>();
            foreach (var trim in trims)
            {
                var track = timeline.Tracks.FirstOrDefault(candidate => candidate.Clips.Any(clip => clip.Id == trim.ClipId));
                var clip = track?.Clips.FirstOrDefault(candidate => candidate.Id == trim.ClipId);
                if (track is null || clip is null)
                    return EditResult.Fail($"clip not found: {trim.ClipId}");
                if (track.Locked)
                    return EditResult.Fail(TrackLockedError);

                resolved.Add((trim, clip, track));
            }

            foreach (var item in resolved)
            {
                if (item.Trim.LeftEdge)
                {
                    var newStart = Math.Clamp(item.Trim.EdgeFrame, 0, item.Clip.EndFrame - 1);
                    var delta = newStart - item.Clip.StartFrame;
                    item.Clip.StartFrame = newStart;
                    item.Clip.DurationFrames = Math.Max(1, item.Clip.DurationFrames - delta);
                    item.Clip.TrimStartFrame = Math.Max(0,
                        item.Clip.TrimStartFrame + (int)Math.Round(delta * item.Clip.Speed));
                    ClipSplitPreservation.ShiftRelativeTimings(item.Clip, -delta);
                }
                else
                {
                    var newEnd = Math.Max(item.Clip.StartFrame + 1, item.Trim.EdgeFrame);
                    item.Clip.DurationFrames = Math.Max(1, newEnd - item.Clip.StartFrame);
                }

                item.Clip.ClampFadesToDuration();
            }

            foreach (var track in resolved.Select(item => item.Track).Distinct())
                track.Clips.Sort((a, b) => a.StartFrame.CompareTo(b.StartFrame));

            session.MarkDirty();
            return EditResult.Success();
        });
    }

    /// <summary>Adjust the two sides of a linked A/V edit independently, optionally rolling the abutting clip.</summary>
    public static EditResult SplitAvTrim(ProjectSession session, IReadOnlyList<SplitAvTrimEdit> edits)
    {
        if (edits is null || edits.Count == 0)
            return EditResult.Fail("at least one split trim is required");

        var timeline = session.ActiveTimeline;
        var groups = timeline.Tracks.SelectMany(t => t.Clips.Select(c => (Track: t, Clip: c)))
            .Where(x => !string.IsNullOrEmpty(x.Clip.LinkGroupId)).ToLookup(x => x.Clip.LinkGroupId);
        var edges = new Dictionary<(Track Track, Clip Clip, bool Left), int>();
        foreach (var edit in edits)
        {
            if (edit.VideoEdgeFrame is null && edit.AudioEdgeFrame is null)
                return EditResult.Fail("a split trim needs videoEdgeFrame or audioEdgeFrame");
            if (!TransitionBlocks.TryFindClip(timeline, edit.ClipId, out var seed, out _))
                return EditResult.Fail($"clip not found: {edit.ClipId}");
            var pair = groups[seed.LinkGroupId].ToArray();
            if (pair.Length != 2 || pair.Count(x => x.Clip.MediaType is ClipType.video or ClipType.sequence) != 1
                || pair.Count(x => x.Clip.MediaType == ClipType.audio) != 1)
                return EditResult.Fail($"clip {seed.Id} must belong to one linked video/audio pair");

            foreach (var (track, clip) in pair)
            {
                var target = clip.MediaType == ClipType.audio ? edit.AudioEdgeFrame : edit.VideoEdgeFrame;
                if (target is not { } frame) continue;
                if (!AddEdge(track, clip, edit.LeftEdge, frame))
                    return EditResult.Fail($"conflicting frame positions for an edge of {clip.Id}");
                var originalEdge = edit.LeftEdge ? clip.StartFrame : clip.EndFrame;
                if (!edit.RollNeighbour || originalEdge == frame) continue;
                var neighbours = track.Clips.Where(c => c != clip
                    && (edit.LeftEdge ? c.EndFrame : c.StartFrame) == originalEdge).Take(2).ToArray();
                if (neighbours.Length != 1)
                    return EditResult.Fail($"rolling {clip.Id} requires one adjacent clip at frame {originalEdge}");
                if (!AddEdge(track, neighbours[0], !edit.LeftEdge, frame))
                    return EditResult.Fail($"conflicting frame positions for the rolled edge of {neighbours[0].Id}");
            }
        }

        var changes = new List<(Track Track, Clip Clip, int Start, int End, int TrimIn, int TrimOut)>();
        foreach (var clipEdges in edges.GroupBy(e => (e.Key.Track, e.Key.Clip)))
        {
            var (track, clip) = clipEdges.Key;
            var start = clip.StartFrame;
            var end = clip.EndFrame;
            foreach (var edge in clipEdges)
            {
                if (edge.Key.Left) start = edge.Value;
                else end = edge.Value;
            }
            if (start == clip.StartFrame && end == clip.EndFrame) continue;
            if (track.Locked) return EditResult.Fail(TrackLockedError);
            if (!string.IsNullOrEmpty(clip.MulticamGroupId))
                return EditResult.Fail($"a split trim would move multicam clip {clip.Id} out of sync");
            if (start < 0 || start >= end)
                return EditResult.Fail($"split trim must leave at least one frame on the timeline for {clip.Id}");
            if (!(clip.Speed > 0) || !double.IsFinite(clip.Speed))
                return EditResult.Fail($"clip {clip.Id} has an invalid playback speed");

            // Anchor the source out-point to the original edit, then derive the integer in-point.
            // Rounding each trim delta separately can consume an extra source frame on a retimed clip.
            var sourceEnd = clip.TrimStartFrame + Math.Round(((long)end - clip.StartFrame) * clip.Speed);
            var sourceStart = sourceEnd - Math.Round((end - start) * clip.Speed);
            var sourceLength = SourceLengthFrames(session, clip);
            if (clip.MediaType is ClipType.image or ClipType.text)
            {
                // A rolled still or title has no finite source handles.
                changes.Add((track, clip, start, end, clip.TrimStartFrame, clip.TrimEndFrame));
                continue;
            }
            if (!double.IsFinite(sourceStart) || sourceStart < 0 || sourceEnd > sourceLength)
                return EditResult.Fail($"insufficient source handles for {clip.Id} at frames [{start}, {end})");
            changes.Add((track, clip, start, end, (int)sourceStart, sourceLength - (int)sourceEnd));
        }
        if (changes.Count == 0) return EditResult.Success();
        foreach (var trackChanges in changes.GroupBy(c => c.Track))
        {
            var spans = trackChanges.ToDictionary(c => c.Clip.Id, c => (c.Start, c.End), StringComparer.Ordinal);
            if (FindProjectedTrimOverlapError(trackChanges.Key, spans) is { } overlap)
                return EditResult.Fail(overlap);
        }

        session.RecordBeforeEdit();
        foreach (var change in changes)
        {
            var clip = change.Clip;
            ClipSplitPreservation.ShiftRelativeTimings(clip, clip.StartFrame - change.Start);
            clip.StartFrame = change.Start;
            clip.DurationFrames = change.End - change.Start;
            clip.TrimStartFrame = change.TrimIn;
            clip.TrimEndFrame = change.TrimOut;
            clip.ClampFadesToDuration();
        }
        foreach (var track in changes.Select(c => c.Track).Distinct())
            track.Clips.Sort((a, b) => a.StartFrame.CompareTo(b.StartFrame));
        session.MarkDirty();
        return EditResult.Success();

        bool AddEdge(Track track, Clip clip, bool left, int frame)
        {
            var key = (track, clip, left);
            return edges.TryAdd(key, frame) || edges[key] == frame;
        }
    }

    private static (int Start, int End) ProjectTrimSpan(Clip clip, bool leftEdge, int edgeFrame)
    {
        if (leftEdge)
        {
            var newStart = Math.Clamp(edgeFrame, 0, clip.EndFrame - 1);
            var delta = newStart - clip.StartFrame;
            var newDuration = Math.Max(1, clip.DurationFrames - delta);
            return (newStart, newStart + newDuration);
        }

        var newEnd = Math.Max(clip.StartFrame + 1, edgeFrame);
        return (clip.StartFrame, clip.StartFrame + Math.Max(1, newEnd - clip.StartFrame));
    }

    private static string? FindProjectedTrimOverlapError(Track track, Dictionary<string, (int Start, int End)> projectedByClipId)
    {
        var spans = new List<(string Id, int Start, int End, bool Trimmed)>(track.Clips.Count);
        foreach (var clip in track.Clips)
        {
            if (projectedByClipId.TryGetValue(clip.Id, out var proj))
                spans.Add((clip.Id, proj.Start, proj.End, true));
            else
                spans.Add((clip.Id, clip.StartFrame, clip.EndFrame, false));
        }

        spans.Sort((a, b) =>
        {
            var cmp = a.Start.CompareTo(b.Start);
            return cmp != 0 ? cmp : a.End.CompareTo(b.End);
        });

        for (var i = 0; i < spans.Count; i++)
        {
            var a = spans[i];
            for (var j = i + 1; j < spans.Count && spans[j].Start < a.End; j++)
            {
                var b = spans[j];
                if (a.Trimmed || b.Trimmed)
                    return $"trim would overlap clips {a.Id} [{a.Start}..{a.End}) and {b.Id} [{b.Start}..{b.End}) on the same track";
            }
        }
        return null;
    }

    public static EditResult AddClips(
        ProjectSession session,
        IReadOnlyList<(int TrackIndex, Clip Clip)> clips,
        bool overwrite = false)
        => ExecuteWithUndo(session, () => AddClipsInPlace(session, clips, overwrite));

    /// <summary>
    /// Mac <c>add_clips</c> with <c>trackIndex</c> omitted on every entry: one new video track above the
    /// visual stack for the visual clips and one new audio track at the top of the audio stack for the audio clips,
    /// created in the same undo step as the clips. Linked audio partners still go to a free audio track.
    /// </summary>
    public static EditResult AddClipsOnNewTracks(
        ProjectSession session,
        IReadOnlyList<Clip> clips,
        out int? videoTrackIndex,
        out int? audioTrackIndex)
    {
        int? video = null, audio = null;
        var result = ExecuteWithUndo(session, () =>
        {
            if (clips.Count == 0)
                return EditResult.Fail("No clips to add");
            var timeline = session.ActiveTimeline;
            if (clips.Any(c => c.MediaType != ClipType.audio))
            {
                video = PartitionedInsertionIndex(timeline, ClipType.video, 0);
                timeline.Tracks.Insert(video.Value, new Track { Type = ClipType.video });
            }
            if (clips.Any(c => c.MediaType == ClipType.audio))
            {
                audio = PartitionedInsertionIndex(timeline, ClipType.audio, 0);
                timeline.Tracks.Insert(audio.Value, new Track { Type = ClipType.audio });
            }
            // Audio entries first: a visual entry's linked partner then looks for room around them, and a later
            // audio entry cannot overwrite a partner placed on the new audio track. The sort is stable, so entries
            // in one zone keep their order (a later one overwrites an earlier one it overlaps, as on the Mac).
            var items = clips
                .Select(c => (c.MediaType == ClipType.audio ? audio!.Value : video!.Value, c))
                .OrderBy(item => item.c.MediaType == ClipType.audio ? 0 : 1)
                .ToList();
            return AddClipsInPlace(session, items, overwrite: true);
        });
        videoTrackIndex = result.Ok ? video : null;
        audioTrackIndex = result.Ok ? audio : null;
        return result;
    }

    private static EditResult AddClipsInPlace(
        ProjectSession session,
        IReadOnlyList<(int TrackIndex, Clip Clip)> clips,
        bool overwrite)
    {
        var timeline = session.ActiveTimeline;
        foreach (var item in clips)
        {
            if (item.TrackIndex < 0 || item.TrackIndex >= timeline.Tracks.Count)
                return EditResult.Fail($"trackIndex {item.TrackIndex} out of range");

            var track = timeline.Tracks[item.TrackIndex];
            if (track.Locked)
                return EditResult.Fail(TrackLockedError);
            if (!TrackAccepts(track, item.Clip.MediaType))
                return EditResult.Fail($"clip type {item.Clip.MediaType} does not belong on a {track.Type} track");

            if (overwrite)
            {
                var spans = track.Clips
                    .Select(c => new OverwriteEngine.ClipSpan(
                        c.Id, c.StartFrame, c.EndFrame, c.TrimStartFrame, c.Speed))
                    .ToList();
                var actions = OverwriteEngine.ComputeOverwrite(
                    spans, item.Clip.StartFrame, item.Clip.EndFrame);
                ApplyOverwriteActions(track, actions);
            }

            track.Clips.Add(item.Clip);
            track.Clips.Sort((a, b) => a.StartFrame.CompareTo(b.StartFrame));

            // Mac add_clips: "When a video asset with audio is placed on a video track, a linked
            // audio clip is automatically created on an audio track" (ToolDefinitions.swift:287).
            // Inside this same ExecuteWithUndo, so one undo removes the pair.
            if (!SourceHasAudio(session, item.Clip)) continue;
            var partner = CreateLinkedAudioPartner(item.Clip);
            // The partner goes somewhere it fits, and is placed with overwrite OFF. Carrying the
            // caller's overwrite here is what let a partner delete the user's music: the resolver
            // is occupancy-aware now, so there is nothing to overwrite.
            var audioTrackIndex = ResolveLinkedAudioTrackIndex(
                timeline, item.TrackIndex, (partner.StartFrame, partner.EndFrame));
            PlaceClip(timeline.Tracks[audioTrackIndex], partner, overwrite: false, ripple: false);
        }
        session.MarkDirty();
        return EditResult.Success();
    }

    /// <summary>
    /// Mac <c>rippleInsertClips(specs:)</c>: opens a gap of the clips' total length at <paramref name="atFrame"/>
    /// and lays them into it, in one undo step. The gap opens on the target track, on the audio track the linked
    /// audio lands on, and on every sync-locked track. A clip running across the insert point on the target track
    /// is split so its right part rides the push, and so is any clip linked to a clip that is split or pushed.
    /// Other clips that run across the point stay whole, and the linked audio lands on a track where none does: a
    /// music bed is not cut in two for an insert elsewhere. A track joins the push when one of its clips is linked
    /// to a pushed clip, sync lock or not. Timeline markers at or after the point move with it.
    /// </summary>
    public static EditResult InsertClips(
        ProjectSession session,
        int trackIndex,
        int atFrame,
        IReadOnlyList<Clip> clipsToInsert)
    {
        return ExecuteWithUndo(session, () =>
        {
            var timeline = session.ActiveTimeline;
            if (trackIndex < 0 || trackIndex >= timeline.Tracks.Count)
                return EditResult.Fail($"trackIndex {trackIndex} out of range");

            var track = timeline.Tracks[trackIndex];
            if (track.Locked)
                return EditResult.Fail(TrackLockedError);
            if (clipsToInsert.Any(c => !TrackAccepts(track, c.MediaType)))
                return EditResult.Fail($"clip type does not belong on a {track.Type} track");

            var totalInsertDuration = clipsToInsert.Sum(c => c.DurationFrames);

            var pushTracks = new HashSet<int> { trackIndex };
            for (var t = 0; t < timeline.Tracks.Count; t++)
            {
                if (timeline.Tracks[t].SyncLocked && !timeline.Tracks[t].Locked)
                    pushTracks.Add(t);
            }

            var trackOf = new Dictionary<string, int>(StringComparer.Ordinal);
            var linked = new Dictionary<string, List<Clip>>(StringComparer.Ordinal);
            for (var t = 0; t < timeline.Tracks.Count; t++)
            {
                foreach (var clip in timeline.Tracks[t].Clips)
                {
                    trackOf[clip.Id] = t;
                    if (string.IsNullOrEmpty(clip.LinkGroupId)) continue;
                    if (!linked.TryGetValue(clip.LinkGroupId, out var list))
                        linked[clip.LinkGroupId] = list = [];
                    list.Add(clip);
                }
            }

            bool Across(Clip clip) => clip.StartFrame < atFrame && atFrame < clip.EndFrame;
            var toSplit = new HashSet<string>(StringComparer.Ordinal);
            if (track.Clips.FirstOrDefault(Across) is { } straddler)
                toSplit.Add(straddler.Id);

            // To a fixed point: a link carries its clips together, so a group with a clip that is split or pushed
            // has its other clips split or pushed too, and their tracks join the push.
            void FollowLinks()
            {
                for (var changed = true; changed;)
                {
                    changed = false;
                    foreach (var group in linked.Values)
                    {
                        var moves = group.Any(c => toSplit.Contains(c.Id)
                            || (c.StartFrame >= atFrame && pushTracks.Contains(trackOf[c.Id])));
                        if (!moves) continue;
                        foreach (var clip in group)
                        {
                            if (Across(clip))
                                changed |= toSplit.Add(clip.Id);
                            if (clip.EndFrame > atFrame)
                                changed |= pushTracks.Add(trackOf[clip.Id]);
                        }
                    }
                }
            }
            FollowLinks();

            // Pin the linked audio's track before pushing, so it is pushed too: one where no clip runs across the
            // point once the splits above are made.
            int? audioTrackIndex = null;
            if (clipsToInsert.Any(c => SourceHasAudio(session, c)))
            {
                audioTrackIndex = ResolveLinkedAudioTrackIndex(
                    timeline, trackIndex, freeRange: null, noClipAcross: atFrame, splitAtThatFrame: toSplit);
                if (pushTracks.Add(audioTrackIndex.Value))
                    FollowLinks();
            }
            if (pushTracks.Any(t => timeline.Tracks[t].Locked))
                return EditResult.Fail(TrackLockedError);

            // Mac multicamManualRippleViolation: a multicam group moves whole or not at all, and is never rippled
            // through the middle of one of its clips.
            foreach (var group in timeline.Tracks.SelectMany(t => t.Clips)
                .Where(c => !string.IsNullOrEmpty(c.MulticamGroupId))
                .GroupBy(c => c.MulticamGroupId!, StringComparer.Ordinal))
            {
                var tracks = group.Select(c => trackOf[c.Id]).Distinct().ToList();
                var moving = tracks.Where(pushTracks.Contains).ToList();
                if (moving.Count == 0) continue;
                var name = session.ProjectFile.MulticamGroups?.FirstOrDefault(g => g.Id == group.Key)?.Name;
                name = string.IsNullOrWhiteSpace(name) ? "Multicam" : name;
                if (moving.Count != tracks.Count)
                    return EditResult.Fail($"Can't shift part of multicam group \"{name}\": some of its tracks would stay behind and fall out of sync.");
                if (group.Any(Across))
                    return EditResult.Fail($"Can't insert through multicam group \"{name}\": split its clips at frame {atFrame} first, or insert at one of its cuts.");
            }

            var splitGroups = new HashSet<string>(StringComparer.Ordinal);
            foreach (var pushedTrack in timeline.Tracks)
            {
                for (var i = 0; i < pushedTrack.Clips.Count; i++)
                {
                    var clip = pushedTrack.Clips[i];
                    if (!toSplit.Contains(clip.Id) || !Across(clip)) continue;
                    pushedTrack.Clips.Insert(i + 1, SplitOffRightHalf(timeline, clip, atFrame));
                    if (!string.IsNullOrEmpty(clip.LinkGroupId))
                        splitGroups.Add(clip.LinkGroupId);
                    i++;
                }
            }

            // The clips of a split group that now start at the point leave it together, as after a blade cut.
            foreach (var groupId in splitGroups)
            {
                var members = timeline.Tracks.SelectMany(t => t.Clips)
                    .Where(c => string.Equals(c.LinkGroupId, groupId, StringComparison.Ordinal))
                    .ToList();
                var after = members.Where(c => c.StartFrame >= atFrame).ToList();
                if (after.Count == members.Count) continue;
                var rightGroup = after.Count > 1 ? Timeline.NewId() : null;
                foreach (var clip in after)
                    clip.LinkGroupId = rightGroup;
            }

            // A transition whose cut is the insert point no longer joins two neighbours.
            if (timeline.Transitions.Count > 0)
            {
                var ending = new HashSet<string>(StringComparer.Ordinal);
                var starting = new HashSet<string>(StringComparer.Ordinal);
                foreach (var t in pushTracks)
                {
                    foreach (var clip in timeline.Tracks[t].Clips)
                    {
                        if (clip.EndFrame == atFrame) ending.Add(clip.Id);
                        if (clip.StartFrame == atFrame) starting.Add(clip.Id);
                    }
                }
                timeline.Transitions.RemoveAll(tr => ending.Contains(tr.ClipIdA) && starting.Contains(tr.ClipIdB));
            }

            foreach (var t in pushTracks)
            {
                foreach (var existing in timeline.Tracks[t].Clips)
                {
                    if (existing.StartFrame >= atFrame)
                        existing.StartFrame += totalInsertDuration;
                }
            }
            RippleMarkersOpening(timeline, atFrame, totalInsertDuration);

            var currentStart = atFrame;
            var partners = new List<Clip>();
            foreach (var c in clipsToInsert)
            {
                c.StartFrame = currentStart;
                track.Clips.Add(c);
                currentStart += c.DurationFrames;
                if (SourceHasAudio(session, c))
                    partners.Add(CreateLinkedAudioPartner(c));
            }
            track.Clips.Sort((a, b) => a.StartFrame.CompareTo(b.StartFrame));

            // Mac insert_clips: the push is applied to the target track "AND the audio track any
            // auto-created linked audio lands on -- so a clip and its linked audio stay aligned"
            // (ToolDefinitions.swift:311).
            if (partners.Count > 0 && audioTrackIndex is { } audioIndex)
            {
                var audioTrack = timeline.Tracks[audioIndex];
                audioTrack.Clips.AddRange(partners);
                audioTrack.Clips.Sort((a, b) => a.StartFrame.CompareTo(b.StartFrame));
            }

            session.MarkDirty();
            return EditResult.Success();
        });
    }

    public static EditResult RippleDeleteRanges(
        ProjectSession session,
        int trackIndex,
        IReadOnlyList<(int Start, int End)> ranges)
        => RippleDeleteRanges(session, [trackIndex], ranges);

    /// <summary>
    /// Ripple-deletes the same frame ranges on exactly the listed tracks in one undo step: every clip there loses
    /// the ranges, and no other track moves. Timeline markers follow. The cut tools plan with
    /// <see cref="PlanRippleCut"/> instead, which carries linked clips and sync-locked tracks.
    /// </summary>
    public static EditResult RippleDeleteRanges(
        ProjectSession session,
        IReadOnlyList<int> trackIndices,
        IReadOnlyList<(int Start, int End)> ranges)
    {
        var timeline = session.ActiveTimeline;
        if (trackIndices.Count == 0)
            return EditResult.Fail("No tracks specified.");
        var tracks = trackIndices.Distinct().OrderBy(i => i).ToList();
        foreach (var trackIndex in tracks)
        {
            if (trackIndex < 0 || trackIndex >= timeline.Tracks.Count)
                return EditResult.Fail($"trackIndex {trackIndex} out of range");
            if (timeline.Tracks[trackIndex].Locked)
                return EditResult.Fail(TrackLockedError);
        }

        var merged = RippleEngine.MergeRanges(ranges.Where(r => r.End > r.Start).Select(r => new FrameRange(r.Start, r.End)).ToList());
        if (merged.Count == 0)
            return EditResult.Success();

        return ApplyRippleCut(session, new RippleCutPlan
        {
            Ranges = merged,
            SeedTracks = tracks,
            CutTracks = tracks,
            FamilyClipIds = tracks.SelectMany(t => timeline.Tracks[t].Clips).Select(c => c.Id).ToHashSet(StringComparer.Ordinal),
        });
    }

    /// <summary>
    /// Writes a reframe onto one clip in one undo step: the crop, and the placement that goes with it. The clip's
    /// rotation and flips stay; position, scale and crop keyframes go, because a static reframe replaces them.
    /// </summary>
    public static EditResult ReframeClip(ProjectSession session, string clipId, Transform placement, Crop crop)
    {
        ArgumentNullException.ThrowIfNull(placement);
        ArgumentNullException.ThrowIfNull(crop);
        return ExecuteWithUndo(session, () =>
        {
            foreach (var track in session.ActiveTimeline.Tracks)
            {
                var clip = track.Clips.FirstOrDefault(c => c.Id == clipId);
                if (clip is null) continue;
                if (track.Locked)
                    return EditResult.Fail(TrackLockedError);
                clip.Transform.CenterX = placement.CenterX;
                clip.Transform.CenterY = placement.CenterY;
                clip.Transform.Width = placement.Width;
                clip.Transform.Height = placement.Height;
                clip.Crop = crop.Clone();
                clip.PositionTrack = null;
                clip.ScaleTrack = null;
                clip.CropTrack = null;
                session.MarkDirty();
                return EditResult.Success();
            }
            return EditResult.Fail("No clips found with the specified IDs");
        });
    }

    public static EditResult SetClipProperties(
        ProjectSession session,
        IReadOnlyList<string> clipIds,
        int? durationFrames,
        int? trimStartFrame,
        int? trimEndFrame,
        double? speed,
        double? volume,
        double? opacity,
        Transform? transform,
        string? blendMode,
        Crop? crop = null,
        int? fadeInFrames = null,
        int? fadeOutFrames = null,
        Interpolation? fadeInInterpolation = null,
        Interpolation? fadeOutInterpolation = null,
        bool? enabled = null)
    {
        return ExecuteWithUndo(session, () =>
            ApplyClipPropertiesInPlace(
                session, clipIds, durationFrames, trimStartFrame, trimEndFrame,
                speed, volume, opacity, transform, blendMode, crop, fadeInFrames, fadeOutFrames,
                fadeInInterpolation, fadeOutInterpolation, enabled));
    }

    /// <summary>
    /// Applies property patches without recording undo (caller must own ClipLiveEdit / RecordBeforeEdit).
    /// </summary>
    public static EditResult ApplyClipPropertiesInPlace(
        ProjectSession session,
        IReadOnlyList<string> clipIds,
        int? durationFrames,
        int? trimStartFrame,
        int? trimEndFrame,
        double? speed,
        double? volume,
        double? opacity,
        Transform? transform,
        string? blendMode,
        Crop? crop = null,
        int? fadeInFrames = null,
        int? fadeOutFrames = null,
        Interpolation? fadeInInterpolation = null,
        Interpolation? fadeOutInterpolation = null,
        bool? enabled = null)
    {
        var timeline = session.ActiveTimeline;
        var idSet = clipIds.ToHashSet();
        var foundAny = false;
        var matchedLocked = false;
        TransitionIndex? transitionIndex = null;

        foreach (var track in timeline.Tracks)
        {
            foreach (var clip in track.Clips)
            {
                if (!idSet.Contains(clip.Id)) continue;
                if (track.Locked)
                {
                    matchedLocked = true;
                    continue;
                }
                foundAny = true;
                if (durationFrames != null) clip.DurationFrames = Math.Max(1, durationFrames.Value);
                if (trimStartFrame != null) clip.TrimStartFrame = Math.Max(0, trimStartFrame.Value);
                if (trimEndFrame != null) clip.TrimEndFrame = Math.Max(0, trimEndFrame.Value);
                if (speed != null) clip.Speed = Math.Clamp(speed.Value, 0.05, 8);
                if (volume != null) clip.Volume = Math.Max(0, volume.Value);
                if (opacity != null) clip.Opacity = Math.Clamp(opacity.Value, 0, 1);
                if (transform != null) clip.Transform = transform.Clone();
                if (blendMode != null) clip.BlendMode = blendMode is "normal" or "" ? null : blendMode;
                if (crop != null) clip.Crop = crop.Clone();
                if (fadeInFrames != null || fadeOutFrames != null)
                {
                    var index = durationFrames != null
                        ? new TransitionIndex(timeline)
                        : (transitionIndex ??= new TransitionIndex(timeline));
                    ApplyClipFades(index, clip, fadeInFrames, fadeOutFrames);
                }
                if (fadeInInterpolation != null) clip.FadeInInterpolation = fadeInInterpolation.Value;
                if (fadeOutInterpolation != null) clip.FadeOutInterpolation = fadeOutInterpolation.Value;
                if (enabled != null) clip.Enabled = enabled.Value;
            }
        }

        if (!foundAny)
            return EditResult.Fail(matchedLocked ? TrackLockedError : "No clips found with the specified IDs");

        session.MarkDirty();
        return EditResult.Success();
    }

    /// <summary>
    /// Sets <see cref="Clip.Enabled"/> on the listed clips (and optionally their link-group
    /// partners) in a single undo step. Refuses locked tracks and missing clips cleanly; a no-op
    /// records no undo step.
    /// </summary>
    public static EditResult SetClipsEnabled(
        ProjectSession session,
        IReadOnlyList<string> clipIds,
        bool enabled,
        bool expandLinks = false)
    {
        ArgumentNullException.ThrowIfNull(session);
        var resolved = ResolveEnableTargets(session.ActiveTimeline, clipIds, expandLinks, out var targets);
        if (!resolved.Ok)
            return resolved;

        if (targets.All(c => c.Enabled == enabled))
            return EditResult.Success();

        var ids = targets.Select(c => c.Id).ToHashSet(StringComparer.Ordinal);
        return ExecuteWithUndo(session, () =>
        {
            foreach (var track in session.ActiveTimeline.Tracks)
            {
                foreach (var clip in track.Clips)
                {
                    if (ids.Contains(clip.Id))
                        clip.Enabled = enabled;
                }
            }
            session.MarkDirty();
            return EditResult.Success();
        });
    }

    /// <summary>
    /// Toggles <see cref="Clip.Enabled"/> for UI <c>Shift+E</c> / clip menu in a single undo
    /// step. If any resolved target is currently enabled, disables all of them; if all are disabled,
    /// re-enables all of them. Refuses locked tracks and missing clips cleanly.
    /// </summary>
    public static EditResult ToggleClipsEnabled(
        ProjectSession session,
        IReadOnlyList<string> clipIds,
        out bool resultingEnabled,
        bool expandLinks = true)
    {
        ArgumentNullException.ThrowIfNull(session);
        resultingEnabled = true;
        var resolved = ResolveEnableTargets(session.ActiveTimeline, clipIds, expandLinks, out var targets);
        if (!resolved.Ok)
            return resolved;

        var nextEnabled = targets.All(c => !c.Enabled);
        var ids = targets.Select(c => c.Id).ToHashSet(StringComparer.Ordinal);
        var outcome = ExecuteWithUndo(session, () =>
        {
            foreach (var track in session.ActiveTimeline.Tracks)
            {
                foreach (var clip in track.Clips)
                {
                    if (ids.Contains(clip.Id))
                        clip.Enabled = nextEnabled;
                }
            }
            session.MarkDirty();
            return EditResult.Success();
        });
        if (outcome.Ok)
            resultingEnabled = nextEnabled;
        return outcome;
    }

    /// <inheritdoc cref="ToggleClipsEnabled(ProjectSession, IReadOnlyList{string}, out bool, bool)"/>
    public static EditResult ToggleClipsEnabled(
        ProjectSession session,
        IReadOnlyList<string> clipIds,
        bool expandLinks = true)
        => ToggleClipsEnabled(session, clipIds, out _, expandLinks);

    private static EditResult ResolveEnableTargets(
        Timeline timeline,
        IReadOnlyList<string>? clipIds,
        bool expandLinks,
        out List<Clip> targets)
    {
        targets = [];
        if (clipIds is null || clipIds.Count == 0)
            return EditResult.Fail("Provide a non-empty 'clipIds' array");

        var seed = new HashSet<string>(StringComparer.Ordinal);
        foreach (var id in clipIds)
        {
            if (string.IsNullOrWhiteSpace(id) || !seed.Add(id))
                continue;
            var track = TrackOfClip(timeline, id);
            if (track is null)
                return EditResult.Fail($"Clip not found: {id}");
        }
        if (seed.Count == 0)
            return EditResult.Fail("Provide a non-empty 'clipIds' array");

        var expanded = expandLinks ? LinkGroup.Expand(timeline, seed) : seed;
        foreach (var track in timeline.Tracks)
        {
            foreach (var clip in track.Clips)
            {
                if (!expanded.Contains(clip.Id)) continue;
                if (track.Locked)
                    return EditResult.Fail(TrackLockedError);
                targets.Add(clip);
            }
        }
        return targets.Count > 0 ? EditResult.Success() : EditResult.Fail("No clips found with the specified IDs");
    }

    private static void ApplyClipFades(TransitionIndex index, Clip clip, int? fadeInFrames, int? fadeOutFrames)
    {
        if (fadeInFrames is { } fi && fadeOutFrames is { } fo)
        {
            // Clear both edges before applying so shrinking one side frees room for the other,
            // while TransitionIndex still preserves room against cut transitions on either edge.
            clip.FadeInFrames = 0;
            clip.FadeOutFrames = 0;
            FadeCommands.ApplyEdge(index, clip, FadeEdge.In, fi);
            FadeCommands.ApplyEdge(index, clip, FadeEdge.Out, fo);
            return;
        }
        if (fadeInFrames is { } onlyIn)
            FadeCommands.ApplyEdge(index, clip, FadeEdge.In, onlyIn);
        if (fadeOutFrames is { } onlyOut)
            FadeCommands.ApplyEdge(index, clip, FadeEdge.Out, onlyOut);
    }

    /// <summary>
    /// The agent's <c>set_clip_properties</c>, with the Mac executor's semantics
    /// (<c>ToolExecutor+Clips.swift</c> <c>setClipProperties</c>) plus partial crop, fades/curves,
    /// rotation, and enabled. Transform and crop merge field by field, timing carries to linked partners,
    /// a speed change keeps the same source content, a static volume/opacity/crop/rotation clears that
    /// property's keyframes, and timing never moves a multicam clip. One undo step; nothing changes on refusal.
    /// </summary>
    public static ClipPropertyEditResult SetClipPropertiesForAgent(
        ProjectSession session, IReadOnlyList<string> clipIds, ClipPropertyEdit edit)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(edit);
        if (clipIds is null || clipIds.Count == 0)
            return ClipPropertyEditResult.Fail("Provide a non-empty 'clipIds' array");
        if (!edit.HasAnyProperty)
            return ClipPropertyEditResult.Fail("set_clip_properties needs at least one property to apply");
        if (edit.DurationFrames is { } df && df < 1)
            return ClipPropertyEditResult.Fail($"durationFrames must be >= 1 (got {df})");
        if (edit.Speed is { } s && (!double.IsFinite(s) || s < MinAgentSpeed || s > MaxAgentSpeed))
            return ClipPropertyEditResult.Fail(FormattableString.Invariant(
                $"speed must be between {MinAgentSpeed} and {MaxAgentSpeed} (got {s})"));
        if (edit.Volume is { } v && !(v >= 0 && v <= 1))
            return ClipPropertyEditResult.Fail(FormattableString.Invariant($"volume must be between 0 and 1 (got {v})"));
        if (edit.Opacity is { } o && !(o >= 0 && o <= 1))
            return ClipPropertyEditResult.Fail(FormattableString.Invariant($"opacity must be between 0 and 1 (got {o})"));
        if (edit.TrimStartFrame is { } ts && ts < 0)
            return ClipPropertyEditResult.Fail($"trimStartFrame must be >= 0 (got {ts})");
        if (edit.TrimEndFrame is { } te && te < 0)
            return ClipPropertyEditResult.Fail($"trimEndFrame must be >= 0 (got {te})");
        if (edit.BlendMode is { } blend && !BlendModes.Contains(blend))
            return ClipPropertyEditResult.Fail($"invalid blendMode '{blend}'. Valid: {string.Join(", ", BlendModes)}");
        if (edit.Transform is { } tr)
        {
            if (!tr.HasAny)
                return ClipPropertyEditResult.Fail("transform needs at least one field to set");
            if (tr.CenterX is { } cx && !double.IsFinite(cx))
                return ClipPropertyEditResult.Fail("transform.centerX must be a finite number");
            if (tr.CenterY is { } cy && !double.IsFinite(cy))
                return ClipPropertyEditResult.Fail("transform.centerY must be a finite number");
            if (tr.Width is { } w && !double.IsFinite(w))
                return ClipPropertyEditResult.Fail("transform.width must be a finite number");
            if (tr.Height is { } h && !double.IsFinite(h))
                return ClipPropertyEditResult.Fail("transform.height must be a finite number");
            if (tr.Rotation is { } rot && !double.IsFinite(rot))
                return ClipPropertyEditResult.Fail("transform.rotation must be a finite number");
        }
        if (edit.Crop is { } cr)
        {
            if (!cr.HasAny)
                return ClipPropertyEditResult.Fail("crop needs at least one side (top, right, bottom, left)");
            if (cr.Top is { } ct && !(ct >= 0 && ct <= 1))
                return ClipPropertyEditResult.Fail(FormattableString.Invariant($"crop.top must be between 0 and 1 (got {ct})"));
            if (cr.Right is { } cg && !(cg >= 0 && cg <= 1))
                return ClipPropertyEditResult.Fail(FormattableString.Invariant($"crop.right must be between 0 and 1 (got {cg})"));
            if (cr.Bottom is { } cb && !(cb >= 0 && cb <= 1))
                return ClipPropertyEditResult.Fail(FormattableString.Invariant($"crop.bottom must be between 0 and 1 (got {cb})"));
            if (cr.Left is { } cl && !(cl >= 0 && cl <= 1))
                return ClipPropertyEditResult.Fail(FormattableString.Invariant($"crop.left must be between 0 and 1 (got {cl})"));
        }
        if (edit.FadeInFrames is { } fi && fi < 0)
            return ClipPropertyEditResult.Fail($"fadeInFrames must be >= 0 (got {fi})");
        if (edit.FadeOutFrames is { } fo && fo < 0)
            return ClipPropertyEditResult.Fail($"fadeOutFrames must be >= 0 (got {fo})");
        if (edit.FadeInCurve is { } fic && !Enum.IsDefined(fic))
            return ClipPropertyEditResult.Fail($"invalid fadeInCurve '{fic}'. Valid: linear, smooth, hold");
        if (edit.FadeOutCurve is { } foc && !Enum.IsDefined(foc))
            return ClipPropertyEditResult.Fail($"invalid fadeOutCurve '{foc}'. Valid: linear, smooth, hold");

        var timeline = session.ActiveTimeline;
        var named = new List<(Clip Clip, Track Track)>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var id in clipIds)
        {
            if (string.IsNullOrWhiteSpace(id) || !seen.Add(id))
                continue;
            var track = TrackOfClip(timeline, id);
            var clip = track?.Clips.FirstOrDefault(c => c.Id == id);
            if (track is null || clip is null)
                return ClipPropertyEditResult.Fail($"Clip not found: {id}");
            named.Add((clip, track));
        }
        if (named.Count == 0)
            return ClipPropertyEditResult.Fail("Provide a non-empty 'clipIds' array");

        if (named.Any(n => n.Clip.IsAdjustmentLayer)
            && (edit.Transform is not null || edit.Crop is not null || edit.Speed is not null
                || edit.TrimStartFrame is not null || edit.TrimEndFrame is not null || edit.Volume is not null))
            return ClipPropertyEditResult.Fail("Adjustment layers support duration, opacity, fades, blend mode and enabled state.");

        if (edit.HasTiming && named.Any(n => !string.IsNullOrEmpty(n.Clip.MulticamGroupId)))
            return ClipPropertyEditResult.Fail(
                "Timing fields would slip a multicam clip out of sync — switch angles with change_cam; split/delete and property fields (volume, opacity, transform) stay editable.");

        if (edit.BlendMode is not null)
        {
            var nonVisual = named.Where(n => n.Clip.MediaType is ClipType.text or ClipType.audio)
                .Select(n => n.Clip.Id).Order(StringComparer.Ordinal).ToList();
            if (nonVisual.Count > 0)
                return ClipPropertyEditResult.Fail($"blendMode only applies to video/image clips: {string.Join(", ", nonVisual)}");
        }

        if (edit.Crop is { } cropPatch)
        {
            var audioClips = named.Where(n => n.Clip.MediaType == ClipType.audio)
                .Select(n => n.Clip.Id).Order(StringComparer.Ordinal).ToList();
            if (audioClips.Count > 0)
                return ClipPropertyEditResult.Fail($"crop does not apply to audio clips: {string.Join(", ", audioClips)}");

            foreach (var (clip, _) in named)
            {
                var merged = cropPatch.ApplyTo(clip.Crop);
                if (merged.Left + merged.Right >= 1.0)
                    return ClipPropertyEditResult.Fail(
                        $"crop on {clip.Id}: left + right must be < 1 (got {merged.Left:0.###} + {merged.Right:0.###})");
                if (merged.Top + merged.Bottom >= 1.0)
                    return ClipPropertyEditResult.Fail(
                        $"crop on {clip.Id}: top + bottom must be < 1 (got {merged.Top:0.###} + {merged.Bottom:0.###})");
            }
        }

        var partners = new List<(Clip Clip, Track Track)>();
        if (edit.HasTiming)
        {
            var expanded = LinkGroup.Expand(timeline, seen);
            foreach (var track in timeline.Tracks)
            {
                foreach (var clip in track.Clips)
                {
                    if (!expanded.Contains(clip.Id) || seen.Contains(clip.Id)) continue;
                    // A partner that is itself in a multicam group would slip the same way the named clip would.
                    if (!string.IsNullOrEmpty(clip.MulticamGroupId))
                        return ClipPropertyEditResult.Fail(
                            $"Timing fields would slip multicam clip {clip.Id}, a linked partner, out of sync — switch angles with change_cam instead.");
                    partners.Add((clip, track));
                }
            }
        }

        if (named.Concat(partners).Any(n => n.Track.Locked))
            return ClipPropertyEditResult.Fail(TrackLockedError);

        var notes = new List<string>();
        var cleared = named
            .Where(n => (edit.Volume is not null && n.Clip.VolumeTrack is not null)
                || (edit.Opacity is not null && n.Clip.OpacityTrack is not null)
                || (edit.Crop is not null && n.Clip.CropTrack is not null)
                || (edit.Transform?.Rotation is not null && n.Clip.RotationTrack is not null))
            .Select(n => n.Clip.Id).ToList();
        if (cleared.Count > 0)
            notes.Add($"Setting a scalar cleared existing keyframes on: {string.Join(", ", cleared)}.");

        var result = ExecuteWithUndo(session, () =>
        {
            var activeTimeline = session.ActiveTimeline;
            foreach (var (clip, _) in named)
            {
                foreach (var skipped in ApplyAgentClipEdit(activeTimeline, clip, edit))
                    notes.Add($"{clip.Id}: {skipped}");
            }

            foreach (var (clip, _) in partners)
            {
                var partnerIsText = clip.MediaType == ClipType.text;
                ApplyAgentClipEdit(activeTimeline, clip, new ClipPropertyEdit
                {
                    DurationFrames = edit.DurationFrames,
                    TrimStartFrame = partnerIsText ? null : edit.TrimStartFrame,
                    TrimEndFrame = partnerIsText ? null : edit.TrimEndFrame,
                    Speed = partnerIsText ? null : edit.Speed,
                });
            }

            foreach (var track in named.Concat(partners).Select(n => n.Track).Distinct())
                track.Clips.Sort((a, b) => a.StartFrame.CompareTo(b.StartFrame));
            session.MarkDirty();
            return EditResult.Success();
        });
        if (!result.Ok)
            return ClipPropertyEditResult.Fail(result.Error ?? "Failed to set clip properties");

        return new ClipPropertyEditResult(
            result,
            named.Select(n => n.Clip.Id).Concat(partners.Select(p => p.Clip.Id)).ToList(),
            notes);
    }

    /// <summary>The playback speeds the editor renders (the Inspector clamps to the same range).</summary>
    public const double MinAgentSpeed = 0.05;
    public const double MaxAgentSpeed = 8;

    /// <summary>The blend modes the compositor implements; <c>normal</c> clears the clip's mode.</summary>
    public static readonly IReadOnlyList<string> BlendModes =
    [
        "normal", "multiply", "screen", "overlay", "darken", "lighten",
        "colorDodge", "colorBurn", "hardLight", "softLight", "difference",
        "exclusion", "hue", "saturation", "color", "luminosity",
    ];

    /// <summary>Valid attribute domain names for <see cref="CopyClipAttributes(ProjectSession, string, IReadOnlyList{string}, IReadOnlyList{string})"/>.</summary>
    public static readonly IReadOnlyList<string> ClipAttributeDomains =
    [
        "color", "effects", "transform", "crop", "fades", "audio",
    ];

    public static bool TryParseClipAttributeDomain(string? name, out ClipAttributeDomain domain)
    {
        switch (name?.Trim().ToLowerInvariant())
        {
            case "color": domain = ClipAttributeDomain.Color; return true;
            case "effects": domain = ClipAttributeDomain.Effects; return true;
            case "transform": domain = ClipAttributeDomain.Transform; return true;
            case "crop": domain = ClipAttributeDomain.Crop; return true;
            case "fades": domain = ClipAttributeDomain.Fades; return true;
            case "audio": domain = ClipAttributeDomain.Audio; return true;
            default: domain = default; return false;
        }
    }

    /// <summary>
    /// Copies selected attribute domains (<c>color</c>, <c>effects</c>, <c>transform</c>,
    /// <c>crop</c>, <c>fades</c>, <c>audio</c>) from <paramref name="fromClipId"/> to every clip in
    /// <paramref name="toClipIds"/> atomically in one undo step. Deep-clones all mutable state so
    /// targets never alias the source or each other, and refuses locked target tracks cleanly.
    /// </summary>
    public static ClipAttributeCopyResult CopyClipAttributes(
        ProjectSession session,
        string fromClipId,
        IReadOnlyList<string> toClipIds,
        IReadOnlyList<string> domainNames)
    {
        ArgumentNullException.ThrowIfNull(session);
        if (domainNames is null || domainNames.Count == 0)
            return ClipAttributeCopyResult.Fail(
                $"Provide a non-empty 'domains' array. Valid: {string.Join(", ", ClipAttributeDomains)}");

        var parsed = new List<ClipAttributeDomain>(domainNames.Count);
        foreach (var raw in domainNames)
        {
            if (!TryParseClipAttributeDomain(raw, out var domain))
                return ClipAttributeCopyResult.Fail(
                    $"unknown domain '{raw}'. Valid: {string.Join(", ", ClipAttributeDomains)}");
            if (!parsed.Contains(domain))
                parsed.Add(domain);
        }

        return CopyClipAttributes(session, fromClipId, toClipIds, parsed);
    }

    /// <inheritdoc cref="CopyClipAttributes(ProjectSession, string, IReadOnlyList{string}, IReadOnlyList{string})"/>
    public static ClipAttributeCopyResult CopyClipAttributes(
        ProjectSession session,
        string fromClipId,
        IReadOnlyList<string> toClipIds,
        IReadOnlyList<ClipAttributeDomain> domains)
    {
        ArgumentNullException.ThrowIfNull(session);
        if (string.IsNullOrWhiteSpace(fromClipId))
            return ClipAttributeCopyResult.Fail("fromClipId is required");
        if (toClipIds is null || toClipIds.Count == 0)
            return ClipAttributeCopyResult.Fail("Provide a non-empty 'toClipIds' array");
        if (domains is null || domains.Count == 0)
            return ClipAttributeCopyResult.Fail(
                $"Provide a non-empty 'domains' array. Valid: {string.Join(", ", ClipAttributeDomains)}");

        var distinctDomains = new List<ClipAttributeDomain>(domains.Count);
        foreach (var d in domains)
        {
            if (!Enum.IsDefined(d))
                return ClipAttributeCopyResult.Fail(
                    $"unknown domain '{d}'. Valid: {string.Join(", ", ClipAttributeDomains)}");
            if (!distinctDomains.Contains(d))
                distinctDomains.Add(d);
        }

        var timeline = session.ActiveTimeline;
        var sourceTrack = TrackOfClip(timeline, fromClipId);
        var source = sourceTrack?.Clips.FirstOrDefault(c => string.Equals(c.Id, fromClipId, StringComparison.Ordinal));
        if (sourceTrack is null || source is null)
            return ClipAttributeCopyResult.Fail($"Source clip not found: {fromClipId}");

        var targets = new List<(Clip Clip, Track Track)>();
        var seenTargets = new HashSet<string>(StringComparer.Ordinal);
        var skippedSelf = false;
        foreach (var id in toClipIds)
        {
            if (string.IsNullOrWhiteSpace(id) || !seenTargets.Add(id))
                continue;
            if (string.Equals(id, source.Id, StringComparison.Ordinal))
            {
                skippedSelf = true;
                continue;
            }
            var track = TrackOfClip(timeline, id);
            var clip = track?.Clips.FirstOrDefault(c => string.Equals(c.Id, id, StringComparison.Ordinal));
            if (track is null || clip is null)
                return ClipAttributeCopyResult.Fail($"Clip not found: {id}");
            if (track.Locked)
                return ClipAttributeCopyResult.Fail(TrackLockedError);
            targets.Add((clip, track));
        }

        if (targets.Count == 0)
            return ClipAttributeCopyResult.Fail(skippedSelf
                ? "toClipIds must include at least one clip other than fromClipId"
                : "Provide a non-empty 'toClipIds' array");

        var notes = new List<string>();
        if (skippedSelf)
            notes.Add($"{source.Id}: skipped (source clip)");

        var sourceDomains = new List<ClipAttributeDomain>(distinctDomains.Count);
        foreach (var domain in distinctDomains)
        {
            if (ClipSupportsDomain(source, domain))
                sourceDomains.Add(domain);
            else
                notes.Add($"{DomainName(domain)} skipped (source clip {source.Id} is {source.MediaType})");
        }

        if (sourceDomains.Count == 0)
            return ClipAttributeCopyResult.Fail(
                $"None of the requested domains apply to source clip {source.Id} ({source.MediaType}).");

        var plan = new List<(Clip Target, List<ClipAttributeDomain> Applicable)>(targets.Count);
        foreach (var (target, _) in targets)
        {
            var applicable = new List<ClipAttributeDomain>(sourceDomains.Count);
            var skippedForTarget = new List<string>();
            foreach (var domain in sourceDomains)
            {
                if (ClipSupportsDomain(target, domain))
                    applicable.Add(domain);
                else
                    skippedForTarget.Add(DomainName(domain));
            }
            if (skippedForTarget.Count > 0)
                notes.Add($"{target.Id}: skipped {string.Join(", ", skippedForTarget)} ({target.MediaType} clip)");
            if (applicable.Count > 0)
                plan.Add((target, applicable));
        }

        if (plan.Count == 0)
            return ClipAttributeCopyResult.Fail("None of the requested domains apply to the target clip(s).");

        var result = ExecuteWithUndo(session, () =>
        {
            var transitionIndex = sourceDomains.Contains(ClipAttributeDomain.Fades)
                ? new TransitionIndex(session.ActiveTimeline)
                : null;
            var sourceEffects = source.Effects ?? [];

            foreach (var (target, applicable) in plan)
            {
                var copyColor = applicable.Contains(ClipAttributeDomain.Color);
                var copyEffects = applicable.Contains(ClipAttributeDomain.Effects);
                var copyAudio = applicable.Contains(ClipAttributeDomain.Audio);

                if (copyColor || copyEffects || copyAudio)
                {
                    List<Effect> stack;
                    if (copyColor && copyEffects && copyAudio)
                    {
                        stack = sourceEffects.Select(CloneEffectWithNewId).ToList();
                    }
                    else if (copyColor && copyEffects)
                    {
                        // Preserve source's exact interleaved visual stack order, keeping target's audio effects.
                        var preservedAudio = (target.Effects ?? []).Where(IsAudioEffect).ToList();
                        stack = sourceEffects
                            .Where(e => !IsAudioEffect(e))
                            .Select(CloneEffectWithNewId)
                            .ToList();
                        stack.AddRange(preservedAudio);
                    }
                    else
                    {
                        stack = (target.Effects ?? []).ToList();
                        if (copyColor)
                        {
                            var insertAt = stack.FindIndex(IsColorEffect);
                            if (insertAt < 0) insertAt = 0;
                            stack.RemoveAll(IsColorEffect);
                            stack.InsertRange(
                                Math.Clamp(insertAt, 0, stack.Count),
                                sourceEffects.Where(IsColorEffect).Select(CloneEffectWithNewId));
                        }
                        if (copyEffects)
                        {
                            var insertAt = stack.FindIndex(IsVisualNonColorEffect);
                            if (insertAt < 0)
                            {
                                insertAt = stack.FindIndex(IsAudioEffect);
                                if (insertAt < 0) insertAt = stack.Count;
                            }
                            stack.RemoveAll(IsVisualNonColorEffect);
                            stack.InsertRange(
                                Math.Clamp(insertAt, 0, stack.Count),
                                sourceEffects.Where(IsVisualNonColorEffect).Select(CloneEffectWithNewId));
                        }
                        if (copyAudio)
                        {
                            stack.RemoveAll(IsAudioEffect);
                            stack.AddRange(sourceEffects.Where(IsAudioEffect).Select(CloneEffectWithNewId));
                        }
                    }
                    target.Effects = stack.Count == 0 ? null : stack;
                }

                if (applicable.Contains(ClipAttributeDomain.Transform))
                {
                    target.Transform = source.Transform.Clone();
                    target.PositionTrack = source.PositionTrack?.Clone(p => p.Clone());
                    target.ScaleTrack = source.ScaleTrack?.Clone(p => p.Clone());
                    target.RotationTrack = source.RotationTrack?.Clone();
                }

                if (applicable.Contains(ClipAttributeDomain.Crop))
                {
                    target.Crop = source.Crop.Clone();
                    target.CropTrack = source.CropTrack?.Clone(c => c.Clone());
                }

                if (applicable.Contains(ClipAttributeDomain.Fades))
                {
                    ApplyClipFades(transitionIndex!, target, source.FadeInFrames, source.FadeOutFrames);
                    target.FadeInInterpolation = source.FadeInInterpolation;
                    target.FadeOutInterpolation = source.FadeOutInterpolation;
                }

                if (copyAudio)
                {
                    target.Volume = source.Volume;
                    target.VolumeTrack = source.VolumeTrack?.Clone();
                }
            }

            session.MarkDirty();
            return EditResult.Success();
        });

        if (!result.Ok)
            return ClipAttributeCopyResult.Fail(result.Error ?? "Failed to copy clip attributes");

        return new ClipAttributeCopyResult(
            result,
            plan.Select(p => p.Target.Id).ToList(),
            notes);
    }

    private static bool ClipSupportsDomain(Clip clip, ClipAttributeDomain domain) => domain switch
    {
        ClipAttributeDomain.Color or ClipAttributeDomain.Effects =>
            clip.MediaType is ClipType.video or ClipType.image or ClipType.sequence or ClipType.lottie,
        ClipAttributeDomain.Transform or ClipAttributeDomain.Crop =>
            !clip.IsAdjustmentLayer && clip.MediaType is ClipType.video or ClipType.image or ClipType.sequence or ClipType.lottie or ClipType.text,
        ClipAttributeDomain.Fades => TransitionBlocks.SupportsFade(clip.MediaType),
        ClipAttributeDomain.Audio => clip.MediaType is ClipType.audio or ClipType.video or ClipType.sequence,
        _ => false,
    };

    private static string DomainName(ClipAttributeDomain domain) => domain switch
    {
        ClipAttributeDomain.Color => "color",
        ClipAttributeDomain.Effects => "effects",
        ClipAttributeDomain.Transform => "transform",
        ClipAttributeDomain.Crop => "crop",
        ClipAttributeDomain.Fades => "fades",
        ClipAttributeDomain.Audio => "audio",
        _ => domain.ToString(),
    };

    private static bool IsColorEffect(Effect e) => e.Type.StartsWith("color.", StringComparison.Ordinal);

    private static bool IsAudioEffect(Effect e) => e.Type.StartsWith("audio.", StringComparison.Ordinal);

    private static bool IsVisualNonColorEffect(Effect e) => !IsColorEffect(e) && !IsAudioEffect(e);

    private static Effect CloneEffectWithNewId(Effect effect)
    {
        var copy = effect.Clone();
        copy.Id = Timeline.NewId();
        foreach (var mask in copy.Masks ?? []) mask.Id = Timeline.NewId();   // new effect, new mask ids
        return copy;
    }

    // Mac applyPropertyChanges: returns the "skipped" / clamping notes for this clip.
    private static List<string> ApplyAgentClipEdit(Timeline timeline, Clip clip, ClipPropertyEdit edit)
    {
        var skipped = new List<string>();
        if (edit.DurationFrames is { } duration)
            SetDuration(clip, duration);
        if (edit.TrimStartFrame is { } trimStart)
            clip.TrimStartFrame = trimStart;
        if (edit.TrimEndFrame is { } trimEnd)
            clip.TrimEndFrame = trimEnd;
        if (edit.Speed is { } speed)
        {
            if (!clip.SupportsRetiming)
                skipped.Add("speed skipped (nested timelines don't support retiming)");
            else
            {
                // The same source content at the new speed: 2x speed, half the frames. An explicit duration wins.
                if (edit.DurationFrames is null)
                {
                    var sourceConsumed = clip.DurationFrames * clip.Speed;
                    var rescaled = sourceConsumed / speed;
                    SetDuration(clip, double.IsFinite(rescaled)
                        ? Math.Max(1, (int)Math.Clamp(Math.Round(rescaled, MidpointRounding.AwayFromZero), 1, int.MaxValue))
                        : clip.DurationFrames);
                }
                clip.Speed = speed;
            }
        }
        if (edit.Volume is { } volume)
        {
            clip.Volume = volume;
            clip.VolumeTrack = null;
        }
        if (edit.Opacity is { } opacity)
        {
            clip.Opacity = opacity;
            clip.OpacityTrack = null;
        }
        if (edit.BlendMode is { } blendMode)
            clip.BlendMode = blendMode is "normal" ? null : blendMode;
        if (edit.Transform is { } transform)
        {
            clip.Transform = transform.ApplyTo(clip.Transform);
            if (transform.Rotation is not null)
                clip.RotationTrack = null;
        }
        if (edit.Crop is { } crop)
        {
            clip.Crop = crop.ApplyTo(clip.Crop);
            clip.CropTrack = null;
        }
        if (edit.FadeInFrames is not null || edit.FadeOutFrames is not null)
        {
            var index = new TransitionIndex(timeline);
            ApplyClipFades(index, clip, edit.FadeInFrames, edit.FadeOutFrames);
            if (edit.FadeInFrames is { } reqIn && clip.FadeInFrames != reqIn)
                skipped.Add($"fadeInFrames clamped from {reqIn} to {clip.FadeInFrames}");
            if (edit.FadeOutFrames is { } reqOut && clip.FadeOutFrames != reqOut)
                skipped.Add($"fadeOutFrames clamped from {reqOut} to {clip.FadeOutFrames}");
        }
        if (edit.FadeInCurve is { } fadeInCurve)
            clip.FadeInInterpolation = fadeInCurve;
        if (edit.FadeOutCurve is { } fadeOutCurve)
            clip.FadeOutInterpolation = fadeOutCurve;
        if (edit.Enabled is { } enabled)
            clip.Enabled = enabled;
        return skipped;
    }

    /// <summary>
    /// Mac <c>Clip.setDuration</c>: sets the duration and keeps what depends on it inside the clip — caption word
    /// timings scale with it, keyframes past the new end are dropped, and fades are clamped.
    /// </summary>
    internal static void SetDuration(Clip clip, int newDuration)
    {
        var oldDuration = clip.DurationFrames;
        clip.DurationFrames = Math.Max(1, newDuration);
        RescaleWordTimings(clip, oldDuration);
        clip.OpacityTrack = ClampedTrack(clip.OpacityTrack, clip.DurationFrames);
        clip.PositionTrack = ClampedTrack(clip.PositionTrack, clip.DurationFrames);
        clip.ScaleTrack = ClampedTrack(clip.ScaleTrack, clip.DurationFrames);
        clip.RotationTrack = ClampedTrack(clip.RotationTrack, clip.DurationFrames);
        clip.CropTrack = ClampedTrack(clip.CropTrack, clip.DurationFrames);
        clip.VolumeTrack = ClampedTrack(clip.VolumeTrack, clip.DurationFrames);
        clip.ClampFadesToDuration();
    }

    private static void RescaleWordTimings(Clip clip, int oldDuration)
    {
        if (clip.MediaType != ClipType.text || clip.WordTimings is not { } timings || oldDuration <= 0 || clip.DurationFrames <= 0)
            return;
        var scale = (double)clip.DurationFrames / oldDuration;
        clip.WordTimings = timings.Select(timing =>
        {
            var start = Math.Min(Math.Max(0, (int)Math.Round(timing.StartFrame * scale, MidpointRounding.AwayFromZero)),
                Math.Max(0, clip.DurationFrames - 1));
            var end = Math.Min(Math.Max(start + 1, (int)Math.Round(timing.EndFrame * scale, MidpointRounding.AwayFromZero)),
                clip.DurationFrames);
            return new WordTiming { Text = timing.Text, StartFrame = start, EndFrame = end };
        }).ToList();
    }

    private static KeyframeTrack<T>? ClampedTrack<T>(KeyframeTrack<T>? track, int duration)
    {
        if (track is null)
            return null;
        var kept = new KeyframeTrack<T>();
        foreach (var keyframe in track.Keyframes)
        {
            if (keyframe.Frame >= 0 && keyframe.Frame <= duration)
                kept.Upsert(keyframe);
        }
        track.Keyframes = kept.Keyframes;
        return track.Keyframes.Count == 0 ? null : track;
    }
}

public readonly record struct SplitAvTrimEdit(
    string ClipId, bool LeftEdge, int? VideoEdgeFrame = null, int? AudioEdgeFrame = null, bool RollNeighbour = false);

public readonly record struct LinkedClipMove(string ClipId, int? TrackIndex = null, int? NewStartFrame = null);

/// <summary>
/// One agent <c>set_clip_properties</c> call. A null field is left as it is. Timing is
/// <see cref="DurationFrames"/>, the trims and <see cref="Speed"/>; those carry to linked partners.
/// </summary>
public sealed record ClipPropertyEdit
{
    public int? DurationFrames { get; init; }
    public int? TrimStartFrame { get; init; }
    public int? TrimEndFrame { get; init; }
    public double? Speed { get; init; }
    public double? Volume { get; init; }
    public double? Opacity { get; init; }
    public TransformEdit? Transform { get; init; }

    /// <summary>A blend mode name; <c>normal</c> clears the clip's mode.</summary>
    public string? BlendMode { get; init; }

    public CropEdit? Crop { get; init; }
    public int? FadeInFrames { get; init; }
    public int? FadeOutFrames { get; init; }
    public Interpolation? FadeInCurve { get; init; }
    public Interpolation? FadeOutCurve { get; init; }
    public bool? Enabled { get; init; }

    public bool HasTiming => DurationFrames is not null || TrimStartFrame is not null || TrimEndFrame is not null || Speed is not null;

    public bool HasAnyProperty =>
        HasTiming
        || Volume is not null
        || Opacity is not null
        || Transform is not null
        || BlendMode is not null
        || Crop is not null
        || FadeInFrames is not null
        || FadeOutFrames is not null
        || FadeInCurve is not null
        || FadeOutCurve is not null
        || Enabled is not null;
}

/// <summary>
/// A partial transform. Omitted fields keep the clip's current value (including
/// <see cref="Rotation"/> when omitted).
/// </summary>
public sealed record TransformEdit(
    double? CenterX = null,
    double? CenterY = null,
    double? Width = null,
    double? Height = null,
    bool? FlipHorizontal = null,
    bool? FlipVertical = null,
    double? Rotation = null)
{
    public bool HasAny =>
        CenterX is not null
        || CenterY is not null
        || Width is not null
        || Height is not null
        || FlipHorizontal is not null
        || FlipVertical is not null
        || Rotation is not null;

    public Transform ApplyTo(Transform current)
    {
        ArgumentNullException.ThrowIfNull(current);
        return new Transform
        {
            CenterX = CenterX ?? current.CenterX,
            CenterY = CenterY ?? current.CenterY,
            Width = Width ?? current.Width,
            Height = Height ?? current.Height,
            Rotation = Rotation ?? current.Rotation,
            FlipHorizontal = FlipHorizontal ?? current.FlipHorizontal,
            FlipVertical = FlipVertical ?? current.FlipVertical,
        };
    }
}

/// <summary>
/// A partial crop. Omitted sides keep the clip's current inset; values are normalized
/// fractions of the source frame in <c>[0, 1]</c>.
/// </summary>
public sealed record CropEdit(
    double? Top = null,
    double? Right = null,
    double? Bottom = null,
    double? Left = null)
{
    public bool HasAny => Top is not null || Right is not null || Bottom is not null || Left is not null;

    public Crop ApplyTo(Crop current)
    {
        ArgumentNullException.ThrowIfNull(current);
        return new Crop
        {
            Top = Top ?? current.Top,
            Right = Right ?? current.Right,
            Bottom = Bottom ?? current.Bottom,
            Left = Left ?? current.Left,
        };
    }
}

/// <summary>Attribute domains copyable by <see cref="EditCommands.CopyClipAttributes(ProjectSession, string, IReadOnlyList{string}, IReadOnlyList{ClipAttributeDomain})"/>.</summary>
public enum ClipAttributeDomain
{
    Color,
    Effects,
    Transform,
    Crop,
    Fades,
    Audio,
}

/// <summary>The outcome of <see cref="EditCommands.SetClipPropertiesForAgent"/>: the clips it changed and its notes.</summary>
public sealed record ClipPropertyEditResult(EditResult Outcome, IReadOnlyList<string> TouchedClipIds, IReadOnlyList<string> Notes)
{
    public static ClipPropertyEditResult Fail(string error) => new(EditResult.Fail(error), [], []);
}

/// <summary>The outcome of <see cref="EditCommands.CopyClipAttributes(ProjectSession, string, IReadOnlyList{string}, IReadOnlyList{ClipAttributeDomain})"/>.</summary>
public sealed record ClipAttributeCopyResult(EditResult Outcome, IReadOnlyList<string> TouchedClipIds, IReadOnlyList<string> Notes)
{
    public static ClipAttributeCopyResult Fail(string error) => new(EditResult.Fail(error), [], []);
}
