using System.Text.Json;
using System.Text.Json.Nodes;
using Temno.Core.IO;
using Temno.Core.Models;
using Temno.Core.Session;
using Temno.Media;
using Temno.Media.Audio;

namespace Temno.Mcp;

public static partial class ToolExecutor
{
    private static object InspectAudio(JsonObject args)
    {
        var clipId = args["clipId"]?.GetValue<string>();
        var mediaRef = args["mediaRef"]?.GetValue<string>();
        var trackIndex = ReadOptionalInt(args["trackIndex"], "trackIndex");
        var bedIndex = ReadOptionalInt(args["compareTrackIndex"], "compareTrackIndex");
        var start = ReadOptionalInt(args["startFrame"], "startFrame");
        var end = ReadOptionalInt(args["endFrame"], "endFrame");
        if ((clipId != null ? 1 : 0) + (mediaRef != null ? 1 : 0) + (trackIndex.HasValue ? 1 : 0) > 1)
            throw new InvalidOperationException("Select only one clipId, mediaRef or trackIndex.");
        if (bedIndex.HasValue && (trackIndex == null || bedIndex == trackIndex))
            throw new InvalidOperationException("compareTrackIndex requires a distinct dialogue trackIndex.");

        // Own the timeline placements and manifest while FFmpeg runs off the dispatcher. The
        // resolver still checks the session's external-media grants at the actual file read.
        var snapshot = ProjectHub.RunSerialized(() =>
        {
            var session = GetSession();
            return (Project: session.ProjectFile.Encode(),
                Manifest: JsonSerializer.SerializeToUtf8Bytes(session.Manifest, JsonOptions.ForProject),
                Active: session.ActiveTimeline.Id, session.PackagePath, session.ExternalMedia);
        });
        var manifest = MediaManifest.Decode(snapshot.Manifest);
        var resolver = new MediaResolver(() => manifest, () => snapshot.PackagePath, snapshot.ExternalMedia).ForTransfer();
        var timelines = ProjectFile.Decode(snapshot.Project).Timelines.ToDictionary(t => t.Id, StringComparer.Ordinal);
        var timeline = timelines[snapshot.Active];
        var rate = timeline.Rate;
        if (mediaRef != null)
        {
            var entry = resolver.Entry(mediaRef) ?? throw new InvalidOperationException($"Unknown mediaRef: {mediaRef}");
            var path = resolver.ResolvePath(entry) ?? throw new InvalidOperationException(
                resolver.IsBlocked(entry) ? NotAllowedMessage(mediaRef) : $"Media is offline or unavailable: {mediaRef}");
            var info = new FfmpegMediaProbe().ProbeAsync(path).GetAwaiter().GetResult();
            if (!info.HasAudio) throw new InvalidOperationException("Source has no audio stream.");
            var sourceEnd = checked((int)Math.Ceiling(rate.FramesForSeconds(info.DurationSeconds)));
            var (first, last) = AudioRange(start, end, 0, sourceEnd);
            var measured = AudioAnalyzer.AnalyzeSourceAsync(path, info, rate, first, last).GetAwaiter().GetResult();
            return AudioReport("media", first, last, measured, []);
        }

        void RequireAudioTrack(int? index)
        {
            if (index is int i && (i < 0 || i >= timeline.Tracks.Count || timeline.Tracks[i].Type != ClipType.audio))
                throw new InvalidOperationException($"Track {i} must be an audio track on the active timeline.");
        }
        RequireAudioTrack(trackIndex);
        RequireAudioTrack(bedIndex);
        var selected = clipId == null ? null : InspectableAudioClip(timeline, clipId);
        var (from, to) = AudioRange(start, end, selected?.StartFrame ?? 0, selected?.EndFrame ?? timeline.TotalFrames);
        var trackClips = trackIndex == null ? null : timeline.Tracks[trackIndex.Value].Clips.Select(c => c.Id).ToHashSet();
        var bedClips = bedIndex == null ? null : timeline.Tracks[bedIndex.Value].Clips.Select(c => c.Id).ToHashSet();
        bool Include(Clip clip) => (selected == null || selected.Id == clip.Id)
            && (trackClips == null || trackClips.Contains(clip.Id) || bedClips?.Contains(clip.Id) == true);
        var decoded = new TimelineAudioDecoder().DecodeAsync(timeline, resolver.ResolvePath,
            timelineLookup: id => timelines.GetValueOrDefault(id), rangeStartFrame: from, rangeEndFrame: to, includeClip: Include).GetAwaiter().GetResult();
        if (selected != null && decoded.Segments.Count == 0 && decoded.Diagnostics.Count > 0)
            throw new InvalidOperationException(decoded.Diagnostics[0].Reason);

        var primary = trackClips == null ? decoded.Segments : decoded.Segments.Where(s => trackClips.Contains(s.Clip.Id)).ToArray();
        var bed = bedClips == null ? null : decoded.Segments.Where(s => bedClips.Contains(s.Clip.Id)).ToArray();
        float[] Mix(IReadOnlyList<AudioClipSegment> segments, int frame, int count) =>
            AudioMixer.Mix(segments, frame, count, rate, decoded.SampleRate, decoded.ChannelCount, clampOutput: false);
        var analysis = AudioAnalyzer.AnalyzeAsync(rate, from, to, (frame, count) => Mix(primary, frame, count),
            bed == null ? null : (frame, count) => Mix(bed, frame, count)).GetAwaiter().GetResult();
        return AudioReport(selected != null ? "clip" : trackIndex != null ? "track" : "timeline", from, to, analysis, decoded.Diagnostics);
    }

    private static Clip InspectableAudioClip(Timeline timeline, string clipId)
    {
        var clips = timeline.Tracks.SelectMany(t => t.Clips);
        var clip = clips.FirstOrDefault(c => c.Id == clipId) ?? throw new InvalidOperationException($"Unknown clipId: {clipId}");
        if (clip.MediaType == ClipType.audio) return clip;
        if (clip.MediaType is ClipType.video or ClipType.sequence)
        {
            var partners = string.IsNullOrEmpty(clip.LinkGroupId) ? [] : clips.Where(c =>
                c.MediaType == ClipType.audio && c.LinkGroupId == clip.LinkGroupId).Take(2).ToArray();
            if (partners.Length == 1) return partners[0];
            if (partners.Length > 1) throw new InvalidOperationException("Select an audio clipId from the linked group.");
            if (clip.MediaType == ClipType.sequence) return clip;
        }
        throw new InvalidOperationException("This clip has no placed audio to measure. Select a linked audio clip or its source mediaRef.");
    }

    private static (int Start, int End) AudioRange(int? start, int? end, int minimum, int maximum)
    {
        int first = start ?? minimum, last = end ?? maximum;
        if (first < minimum || last > maximum || last <= first)
            throw new InvalidOperationException($"Audio range must be nonempty and within frames [{minimum}, {maximum}).");
        return (first, last);
    }

    private static JsonObject AudioReport(string subject, int start, int end, AudioAnalysisResult measured,
        IReadOnlyList<TimelineAudioDiagnostic> diagnostics)
    {
        var result = JsonSerializer.SerializeToNode(measured)!.AsObject();
        result["subject"] = subject;
        result["startFrame"] = start;
        result["endFrame"] = end;
        result["diagnostics"] = JsonSerializer.SerializeToNode(diagnostics.Take(128).Select(d => new { clipId = d.ClipId, reason = d.Reason }));
        result["diagnosticCount"] = diagnostics.Count;
        return result;
    }
}
