using Temno.Core.Models;
using Temno.Core.Session;
using Temno.Media.Audio;

namespace Temno.App.Audio;

/// <summary>Detach the edit model on the dispatcher. Resolve actual media access at read time.</summary>
internal static class PreviewAudioSnapshot
{
    public static PreviewAudioBuffer? Create(ProjectSession session, Timeline timeline)
    {
        var nested = new Dictionary<string, Timeline>(StringComparer.Ordinal);
        var pending = new Queue<Timeline>();
        var lookup = SessionTimelineLookup.For(session);
        pending.Enqueue(timeline);
        var hasAudio = false;
        while (pending.TryDequeue(out var source))
        {
            if (nested.ContainsKey(source.Id)) continue;
            var copy = new Timeline { Id = source.Id, Rate = source.Rate };
            nested.Add(source.Id, copy);
            foreach (var t in source.Transitions)
                copy.Transitions.Add(new Transition { Id = t.Id, ClipIdA = t.ClipIdA, ClipIdB = t.ClipIdB,
                    Type = t.Type, DurationFrames = t.DurationFrames });
            foreach (var lane in source.Tracks)
            {
                var track = new Track { Type = lane.Type, Muted = lane.Muted, Hidden = lane.Hidden };
                copy.Tracks.Add(track);
                foreach (var clip in lane.Clips)
                {
                    var sequence = clip.MediaType == ClipType.sequence || clip.SourceClipType == ClipType.sequence;
                    if (sequence && lookup(clip.MediaRef) is { } child) pending.Enqueue(child);
                    if (sequence || lane.Type == ClipType.audio)
                    {
                        track.Clips.Add(ClipSplitPreservation.DeepCopy(clip));
                        hasAudio |= !lane.Muted && !lane.Hidden && clip.Enabled;
                    }
                    else
                    {
                        // Non-audio placements still determine lane occupancy and the exclusive out point.
                        track.Clips.Add(new Clip { Id = clip.Id, MediaType = clip.MediaType, Enabled = clip.Enabled,
                            StartFrame = clip.StartFrame, DurationFrames = clip.DurationFrames });
                    }
                }
            }
        }
        return hasAudio ? new PreviewAudioBuffer(nested[timeline.Id], session.Resolver.ResolvePath,
            id => nested.GetValueOrDefault(id)) : null;
    }
}
