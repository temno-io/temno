using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Temno.Core.Export;
using Temno.Core.Models;
using Temno.Core.Session;
using Temno.Generation;
using Temno.Media.Compositing;
using Temno.Media.Export;
using Temno.Media.Hardware;

namespace Temno.Mcp;

// Mac parity for generate_video / upscale_media `sourceClipId` and generate_audio
// `videoSourceStartFrame` + `videoSourceEndFrame`: a trimmed clip sends only the range it shows, and a timeline
// span is rendered before it is sent. Both are prepared as temporary files and removed once uploaded. BYOK
// uploads when the generation starts; a hosted upload happens in quote_media, which binds what it sent.
public static partial class ToolExecutor
{
    /// <summary>Test seam for the FFmpeg cut: (source path, range, output path).</summary>
    public static Func<string, TrimmedSource, string, CancellationToken, Task>? SourceRangeExportOverride { get; set; }

    /// <summary>Test seam for the span render: (timeline snapshot, range, output path).</summary>
    public static Func<Timeline, ExportRange, string, CancellationToken, Task>? TimelineSpanRenderOverride { get; set; }

    private sealed record TrimmedClipSource(string ClipId, string MediaRef, TrimmedSource Range);

    private sealed record TimelineSpan(Timeline Snapshot, int StartFrame, int EndFrame, double Seconds, string Fingerprint);

    /// <summary>
    /// Reads <c>sourceClipId</c> as the Mac does: the clip must use <paramref name="sourceMediaRef"/>, the source
    /// must be video, and an untrimmed clip changes nothing (null: the whole file is sent).
    /// </summary>
    private static TrimmedClipSource? ResolveSourceClip(
        ProjectSession session, JsonObject args, string? sourceMediaRef, string sourceKey)
    {
        if (args["sourceClipId"] is not { } node)
            return null;
        var clipId = (node as JsonValue)?.TryGetValue<string>(out var text) == true && !string.IsNullOrWhiteSpace(text)
            ? text
            : throw new InvalidOperationException("sourceClipId must be a clip id from get_timeline.");
        if (string.IsNullOrWhiteSpace(sourceMediaRef))
            throw new InvalidOperationException($"sourceClipId needs {sourceKey}: it names a clip of that source video.");

        return ProjectHub.RunSerialized(() =>
        {
            var clip = session.ProjectFile.Timelines.SelectMany(t => t.Tracks).SelectMany(t => t.Clips)
                    .FirstOrDefault(c => c.Id == clipId)
                ?? throw new InvalidOperationException($"sourceClipId not found: {clipId}");
            if (!string.Equals(clip.MediaRef, sourceMediaRef, StringComparison.Ordinal))
                throw new InvalidOperationException($"sourceClipId {clipId} references a different asset than {sourceKey}.");
            var entry = session.Manifest.Entries.FirstOrDefault(e => e.Id == sourceMediaRef)
                ?? throw new InvalidOperationException($"Media asset not found: {sourceMediaRef}");
            if (entry.Type != ClipType.video)
                throw new InvalidOperationException("sourceClipId only applies to video sources.");
            var owner = session.ProjectFile.Timelines.First(t => t.Tracks.Any(track => track.Clips.Contains(clip)));
            return TrimmedSource.ForClip(clip, owner.Rate, entry.Duration > 0 ? entry.Duration : null) is { } range
                ? new TrimmedClipSource(clipId, sourceMediaRef, range)
                : null;
        });
    }

    /// <summary>
    /// Cuts the clip's range out of its source into a temporary MP4 the caller deletes. The source passes the same
    /// boundary as a whole-file upload first: a file outside the project the user has not allowed is refused by
    /// name, and an allowed one must still lead where it did, before a byte of it is read for sending.
    /// </summary>
    private static async Task<string> ExportTrimmedSourceAsync(
        ProjectSession session, TrimmedClipSource source, CancellationToken cancellationToken)
    {
        var (entry, path) = ProjectHub.RunSerialized(() =>
        {
            var manifestEntry = session.Manifest.Entries.FirstOrDefault(e => e.Id == source.MediaRef)
                ?? throw new InvalidOperationException($"Media asset not found: {source.MediaRef}");
            return (manifestEntry, UsablePath(session, manifestEntry, source.MediaRef));
        });
        if (path is null || !File.Exists(path))
            throw new InvalidOperationException($"Media {source.MediaRef} is offline; cannot upload it.");
        TransferPath(session, entry, source.MediaRef);

        var output = Path.Combine(Path.GetTempPath(), $"temno-trimmed-{Guid.NewGuid():N}.mp4");
        try
        {
            if (SourceRangeExportOverride is { } stub)
                await stub(path, source.Range, output, cancellationToken).ConfigureAwait(false);
            else
                await SourceRangeExporter.ExportAsync(
                    path, source.Range.StartSeconds, source.Range.DurationSeconds, output, cancellationToken).ConfigureAwait(false);
            if (!File.Exists(output) || new FileInfo(output).Length == 0)
                throw new InvalidOperationException($"Could not cut clip {source.ClipId}'s range out of {source.MediaRef}.");
            return output;
        }
        catch
        {
            DeleteTemporaryUpload(output);
            throw;
        }
    }

    /// <summary>
    /// Reads <c>videoSourceStartFrame</c> and <c>videoSourceEndFrame</c>: both or neither, whole numbers, the end
    /// after the start. Null when neither is given.
    /// </summary>
    private static (int Start, int End)? ParseVideoSourceSpan(JsonObject args)
    {
        var startNode = args["videoSourceStartFrame"];
        var endNode = args["videoSourceEndFrame"];
        if (startNode is null && endNode is null)
            return null;
        if (startNode is null || endNode is null)
            throw new InvalidOperationException("Pass videoSourceStartFrame and videoSourceEndFrame together.");
        if (Num(startNode) is not { } start || Num(endNode) is not { } end
            || start != Math.Floor(start) || end != Math.Floor(end)
            || start < 0 || end > int.MaxValue || !(end > start))
            throw new InvalidOperationException("videoSourceEndFrame must be greater than videoSourceStartFrame (>= 0).");
        return ((int)start, (int)end);
    }

    /// <summary>
    /// Copies the active timeline for a span render, so the render reads a picture that later edits cannot change
    /// under it, with its sound left out as on the Mac (the model scores the picture). The fingerprint covers what
    /// the span shows, so a hosted quote can tell whether the span still is what it priced.
    /// </summary>
    private static TimelineSpan SnapshotTimelineSpan(ProjectSession session, int startFrame, int endFrame)
    {
        return ProjectHub.RunSerialized(() =>
        {
            var timeline = session.ActiveTimeline;
            if (startFrame >= timeline.TotalFrames)
                throw new InvalidOperationException(
                    $"videoSourceStartFrame {startFrame} is past the end of the timeline ({timeline.TotalFrames} frames).");
            var end = Math.Min(endFrame, timeline.TotalFrames);
            var snapshot = JsonSerializer.Deserialize<Timeline>(
                    JsonSerializer.Serialize(timeline, JsonOptions.ForProject), JsonOptions.ForProject)
                ?? throw new InvalidOperationException("Could not copy the timeline for the span render.");
            foreach (var track in snapshot.Tracks.Where(t => t.Type == ClipType.audio))
                track.Clips.Clear();
            if (!snapshot.Tracks.SelectMany(t => t.Clips).Any(c => c.StartFrame < end && c.EndFrame > startFrame))
                throw new InvalidOperationException(
                    $"The timeline has no picture between frames {startFrame} and {end}; there is nothing to score.");
            return new TimelineSpan(
                snapshot, startFrame, end, timeline.Rate.SecondsForFrames(end - startFrame),
                SpanFingerprint(snapshot, startFrame, end, session.ProjectFile.Timelines));
        });
    }

    private static string SpanFingerprint(Timeline timeline, int startFrame, int endFrame, IReadOnlyList<Timeline> timelines)
    {
        var shown = timeline.Tracks
            .Select((track, index) => new
            {
                index,
                track.Hidden,
                clips = track.Type == ClipType.audio
                    ? []
                    : track.Clips.Where(c => c.StartFrame < endFrame && c.EndFrame > startFrame).ToList(),
            })
            .Where(t => t.clips.Count > 0)
            .ToList();
        var ids = shown.SelectMany(t => t.clips).Select(c => c.Id).ToHashSet(StringComparer.Ordinal);

        // A nested sequence shows another timeline, so what that timeline holds is part of the picture, to any
        // depth. All of it counts: the part the carrier shows is not worked out here.
        var nested = new SortedDictionary<string, Timeline>(StringComparer.Ordinal);
        void Follow(IEnumerable<Clip> clips)
        {
            foreach (var clip in clips)
            {
                if (clip.MediaType != ClipType.sequence && clip.SourceClipType != ClipType.sequence)
                    continue;
                if (string.IsNullOrEmpty(clip.MediaRef) || nested.ContainsKey(clip.MediaRef))
                    continue;
                if (timelines.FirstOrDefault(t => t.Id == clip.MediaRef) is not { } child)
                    continue;
                nested[child.Id] = child;
                Follow(child.Tracks.Where(t => t.Type != ClipType.audio).SelectMany(t => t.Clips));
            }
        }
        Follow(shown.SelectMany(t => t.clips));

        var payload = JsonSerializer.Serialize(new
        {
            timeline.Width,
            timeline.Height,
            rate = timeline.Rate.Expression,
            startFrame,
            endFrame,
            tracks = shown,
            transitions = timeline.Transitions.Where(t => ids.Contains(t.ClipIdA) || ids.Contains(t.ClipIdB)).ToList(),
            nested = nested.Values.Select(child => new
            {
                child.Id,
                child.Width,
                child.Height,
                rate = child.Rate.Expression,
                tracks = child.Tracks.Where(t => t.Type != ClipType.audio).Select(t => new { t.Hidden, t.Clips }).ToList(),
                child.Transitions,
            }).ToList(),
        }, JsonOptions.ForProject);
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(payload))).ToLowerInvariant();
    }

    /// <summary>
    /// Renders the span to a small temporary MP4 the caller deletes (short side 240, as the Mac sends). The
    /// exporter resolves media through the transfer boundary, so a file the project may not hand on is refused
    /// here exactly as it is for an export an agent asks for.
    /// </summary>
    private static async Task<string> RenderTimelineSpanAsync(
        ProjectSession session, TimelineSpan span, CancellationToken cancellationToken)
    {
        var output = Path.Combine(Path.GetTempPath(), $"temno-span-{Guid.NewGuid():N}.mp4");
        var range = new ExportRange(span.StartFrame, span.EndFrame);
        try
        {
            if (TimelineSpanRenderOverride is { } stub)
            {
                await stub(span.Snapshot, range, output, cancellationToken).ConfigureAwait(false);
            }
            else
            {
                var (width, height) = SpanRenderSize(span.Snapshot.Width, span.Snapshot.Height);
                var preset = new ExportPreset("span", VideoCodec.H264, ExportResolution.MatchTimeline, quality: ExportQuality.Standard)
                {
                    CustomWidth = width,
                    CustomHeight = height,
                };
                using var exporter = new TimelineExporter(
                    CompositorFactory.Create(),
                    new ExportFrameSource(),
                    session.Resolver.ForTransfer(),
                    timelineLookup: SessionTimelineLookup.For(session),
                    acceleration: HardwareAccelerationMode.Software,
                    ownsFrameSource: true);
                await exporter.ExportAsync(span.Snapshot, preset, output, overwrite: true, range, cancellationToken).ConfigureAwait(false);
            }
            if (!File.Exists(output) || new FileInfo(output).Length == 0)
                throw new InvalidOperationException("The timeline span rendered to an empty file.");
            return output;
        }
        catch
        {
            DeleteTemporaryUpload(output);
            throw;
        }
    }

    /// <summary>The render size for a span: short side 240, the timeline's shape, even numbers.</summary>
    public static (int Width, int Height) SpanRenderSize(int timelineWidth, int timelineHeight)
    {
        const int shortSide = 240;
        static int Even(double value) => Math.Max(2, (int)Math.Round(value / 2, MidpointRounding.AwayFromZero) * 2);
        if (timelineWidth <= 0 || timelineHeight <= 0)
            return (Even(shortSide * 16.0 / 9), shortSide);
        return timelineWidth >= timelineHeight
            ? (Even(shortSide * (double)timelineWidth / timelineHeight), shortSide)
            : (shortSide, Even(shortSide * (double)timelineHeight / timelineWidth));
    }

    /// <summary>BYOK: cuts the clip's range out of its source and uploads that instead of the whole file.</summary>
    private static async Task<string> UploadTrimmedSourceAsync(
        ProjectSession session, IGenerationClient client, TrimmedClipSource source, CancellationToken cancellationToken)
    {
        var cut = await ExportTrimmedSourceAsync(session, source, cancellationToken).ConfigureAwait(false);
        try
        {
            return await client.UploadReferenceAsync(cut, "video/mp4", cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            DeleteTemporaryUpload(cut);
        }
    }

    private static Dictionary<string, object> SourceRangeJson(TrimmedClipSource source) => new()
    {
        ["clipId"] = source.ClipId,
        ["startSeconds"] = Math.Round(source.Range.StartSeconds, 4),
        ["durationSeconds"] = Math.Round(source.Range.DurationSeconds, 4),
    };

    private static void DeleteTemporaryUpload(string? path)
    {
        if (string.IsNullOrEmpty(path)) return;
        try { if (File.Exists(path)) File.Delete(path); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }
}
