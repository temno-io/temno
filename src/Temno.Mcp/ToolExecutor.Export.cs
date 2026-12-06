using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Nodes;
using Temno.Core.Editing;
using Temno.Core.Export;
using Temno.Core.IO;
using Temno.Core.Models;
using Temno.Core.Session;
using Temno.Media.Compositing;
using Temno.Media.Export;
using Temno.Media.Hardware;
using Temno.Media.Playback;

namespace Temno.Mcp;

// WP-170: export_project's allowOfflineMedia. WP-154 made the exporter refuse a video export that
// would be missing picture, and gave only the editor a way through: its warning names what is offline
// and "Export anyway" sets TimelineExporter.AllowPartialPicture. An agent cannot be shown that list
// before it decides, so it opts in with the call and the result names what was offline and where.

public static partial class ToolExecutor
{
    /// <summary>Opt-in exports by job id, so manage_exports can say what each one left out.</summary>
    private static readonly ConcurrentDictionary<string, OfflineExportReceipt> _offlineExports =
        new(StringComparer.Ordinal);

    private static bool _offlineExportHooked;

    /// <summary>
    /// The editor's preflight, run the way <c>EditorPage.ConfirmOfflineMediaAsync</c> runs it: collect
    /// under the session gate, classify outside it. export_project is off the dispatcher, so the disk
    /// half runs on this thread.
    /// </summary>
    private static ExportMediaPreflightReport RunExportPreflight(
        ProjectSession session, Timeline timeline, ExportRange? range = null)
    {
        var plan = ProjectHub.RunSerialized(() => ExportMediaPreflight.Collect(
            timeline,
            session.Manifest,
            SessionTimelineLookup.For(session),
            session.PackagePath,
            range));
        return ExportMediaPreflight.Classify(plan, session.Resolver, !string.IsNullOrEmpty(session.PackagePath));
    }

    /// <summary>
    /// One row per reference the preflight will not find, with the frames of the exported timeline that
    /// use it. The ranges read the session's timelines, so they are computed under the gate.
    /// </summary>
    private static List<object> OfflineMediaJson(
        ProjectSession session, Timeline timeline, ExportMediaPreflightReport report, ExportRange? range = null)
    {
        var problems = report.Problems;
        if (problems.Count == 0) return [];
        var lookup = SessionTimelineLookup.For(session);
        return ProjectHub.RunSerialized(() => problems
            .Select(p =>
            {
                var spans = ExportMediaRanges.Where(timeline, p.Reference, lookup);
                IEnumerable<ExportFrameRange> scoped = spans;
                if (range is { } r)
                {
                    scoped = spans
                        .Select(s => new ExportFrameRange(
                            Math.Max(r.StartFrame, s.StartFrame),
                            Math.Min(r.EndFrame, s.EndFrame)))
                        .Where(s => s.EndFrame > s.StartFrame);
                }
                return (object)new
                {
                    mediaRef = p.Reference,
                    name = p.Name,
                    state = char.ToLowerInvariant(p.State.ToString()[0]) + p.State.ToString()[1..],
                    reason = p.Explanation,
                    ranges = scoped
                        .Select(s => new { startFrame = s.StartFrame, endFrame = s.EndFrame })
                        .ToList(),
                };
            })
            .ToList());
    }

    /// <summary>
    /// WP-282: sets or clears per-timeline In and Out range marks in one undoable action.
    /// </summary>
    private static object SetTimelineMarks(JsonObject args)
    {
        var session = GetSession();
        var timelineId = args["timelineId"]?.GetValue<string>();
        var inFrame = args["inFrame"]?.GetValue<int>();
        var outFrame = args["outFrame"]?.GetValue<int>();
        var clipId = args["clipId"]?.GetValue<string>();
        var clear = args["clear"]?.GetValue<string>()?.Trim().ToLowerInvariant();

        if (clear is not null && clear is not ("in" or "out" or "both"))
            throw new InvalidOperationException($"set_timeline_marks: unknown clear value '{clear}'. Use 'in', 'out', or 'both'.");

        EditResult editResult;
        if (!string.IsNullOrWhiteSpace(clipId))
        {
            if (inFrame is not null || outFrame is not null || clear is not null)
                throw new InvalidOperationException("set_timeline_marks: clipId cannot be combined with inFrame, outFrame, or clear.");
            editResult = EditCommands.MarkClips(session, [clipId], timelineId);
        }
        else if (clear is not null)
        {
            if (clear == "both")
            {
                if (inFrame is not null || outFrame is not null)
                    throw new InvalidOperationException("set_timeline_marks: clear='both' cannot be combined with inFrame or outFrame.");
                editResult = EditCommands.ClearMarks(session, timelineId);
            }
            else if (clear == "in")
            {
                if (inFrame is not null)
                    throw new InvalidOperationException("set_timeline_marks: clear='in' cannot be combined with inFrame.");
                editResult = outFrame is int nextOut
                    ? EditCommands.SetMarks(session, null, nextOut, timelineId)
                    : EditCommands.ClearInMark(session, timelineId);
            }
            else
            {
                if (outFrame is not null)
                    throw new InvalidOperationException("set_timeline_marks: clear='out' cannot be combined with outFrame.");
                editResult = inFrame is int nextIn
                    ? EditCommands.SetMarks(session, nextIn, null, timelineId)
                    : EditCommands.ClearOutMark(session, timelineId);
            }
        }
        else
        {
            if (inFrame is null && outFrame is null)
                throw new InvalidOperationException("set_timeline_marks: specify at least one of inFrame, outFrame, clipId, or clear.");
            editResult = (inFrame, outFrame) switch
            {
                (int i, int o) => EditCommands.SetMarks(session, i, o, timelineId),
                (int i, null) => EditCommands.SetInMark(session, i, timelineId),
                (null, int o) => EditCommands.SetOutMark(session, o, timelineId),
                _ => EditResult.Fail("Invalid mark arguments."),
            };
        }

        if (!editResult.Ok)
            throw new InvalidOperationException(editResult.Error ?? "Failed to update timeline marks.");

        var timeline = !string.IsNullOrWhiteSpace(timelineId)
            ? session.ProjectFile.Timelines.First(t => string.Equals(t.Id, timelineId, StringComparison.Ordinal))
            : session.ActiveTimeline;

        var response = new Dictionary<string, object>
        {
            ["status"] = "success",
            ["timelineId"] = timeline.Id,
            ["hasMarks"] = timeline.HasMarks,
        };
        if (timeline.InFrame is int resIn) response["inFrame"] = resIn;
        if (timeline.OutFrame is int resOut) response["outFrame"] = resOut;
        if (ExportRange.TryFromMarks(timeline, out var effective, out _))
            response["effectiveRange"] = new { startFrame = effective.StartFrame, endFrame = effective.EndFrame };
        return response;
    }

    /// <summary>
    /// WP-282: renders one composited timeline frame through the full-resolution export pipeline as PNG or JPEG.
    /// Runs off the UI dispatcher (registered in <c>OffDispatcherTools</c>) and serializes only its short session read.
    /// </summary>
    private static object ExportFrame(JsonObject args)
    {
        var timelineId = args["timelineId"]?.GetValue<string>();
        var requestedFrame = args["frame"]?.GetValue<int>();
        if (requestedFrame is int rf && rf < 0)
            throw new ArgumentOutOfRangeException("frame", "frame cannot be negative.");

        var formatArg = args["format"]?.GetValue<string>();
        var customWidth = args["width"]?.GetValue<int>();
        var customHeight = args["height"]?.GetValue<int>();
        var allowOfflineMedia = args["allowOfflineMedia"]?.GetValue<bool>() ?? false;
        var requestedOutputPath = args["outputPath"]?.GetValue<string>();
        var omittedPath = string.IsNullOrWhiteSpace(requestedOutputPath);
        var overwrite = !omittedPath && (args["overwrite"]?.GetValue<bool>() ?? true);

        StillImageFormat format;
        if (!string.IsNullOrWhiteSpace(formatArg))
        {
            format = StillFrameExport.ParseFormat(formatArg);
        }
        else if (!omittedPath && StillFrameExport.FormatFromPath(requestedOutputPath) is { } inferred)
        {
            format = inferred;
        }
        else
        {
            format = StillImageFormat.Png;
        }

        if (!omittedPath)
        {
            var ext = Path.GetExtension(requestedOutputPath!);
            if (!string.IsNullOrEmpty(ext))
            {
                var extFormat = StillFrameExport.FormatFromPath(requestedOutputPath);
                if (extFormat is null)
                    throw new InvalidOperationException(
                        $"export_frame: unsupported file extension '{ext}'. Use .png, .jpg, or .jpeg.");
                if (!string.IsNullOrWhiteSpace(formatArg) && extFormat.Value != format)
                    throw new InvalidOperationException(
                        $"export_frame: outputPath extension '{ext}' does not match format '{StillFrameExport.WireFormat(format)}'.");
            }
        }

        var (session, timeline, frame, projectName, packagePath) = ProjectHub.RunSerialized(() =>
        {
            var s = GetSession();
            var t = !string.IsNullOrWhiteSpace(timelineId)
                ? s.ProjectFile.Timelines.FirstOrDefault(tl => tl.Id == timelineId)
                    ?? throw new InvalidOperationException($"Timeline not found: {timelineId}")
                : s.ActiveTimeline;
            var defaultFrame = TimelineGeometry.MonitorPictureFrame(PlayheadFrame(s, t), t.TotalFrames);
            var resolved = requestedFrame ?? defaultFrame;
            var pkg = s.PackagePath ?? "";
            var name = string.IsNullOrEmpty(pkg)
                ? "Untitled Project"
                : Path.GetFileNameWithoutExtension(pkg.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
            return (s, t, resolved, name, s.PackagePath);
        });

        if (timeline.TotalFrames <= 0)
            throw new InvalidOperationException("Timeline has no content to export.");
        if (frame >= timeline.TotalFrames)
            throw new ArgumentOutOfRangeException("frame", $"Frame {frame} is past the end of the timeline ({timeline.TotalFrames} frames).");

        // Validate output dimensions before settling or reserving any destination path.
        _ = StillFrameExport.ResolveSize(timeline, customWidth, customHeight);

        var outputPath = requestedOutputPath;
        if (omittedPath)
        {
            var downloads = EnvCompat.Get("TEMNO_DOWNLOADS_DIR");
            if (string.IsNullOrWhiteSpace(downloads))
                downloads = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");
            Directory.CreateDirectory(downloads);
            var fileName = StillFrameExport.DefaultFileName(
                projectName, frame, timeline.Fps, timeline.UsesDropFrame, format);
            outputPath = Path.Combine(downloads, fileName);
        }

        lock (InFlightDestinations)
        {
            if (omittedPath)
                outputPath = UniqueExportPath(outputPath!);
            outputPath = SettleExportDestination("frame", ProjectHub.ResolvePath(outputPath!), overwrite, packagePath);
            if (HeldByPendingExport(outputPath))
            {
                throw new InvalidOperationException(
                    $"outputPath is the destination of a video export that is waiting or in progress: {outputPath}. "
                    + "Choose another path, or wait for it or cancel it with manage_exports.");
            }
            if (!InFlightDestinations.Add(outputPath))
                throw new InvalidOperationException($"An export to \"{Path.GetFileName(outputPath)}\" is already in progress.");
        }

        try
        {
            var frameRange = new ExportRange(frame, frame + 1);
            var preflight = allowOfflineMedia ? RunExportPreflight(session, timeline, frameRange) : null;
            var offlineMedia = preflight is null ? null : OfflineMediaJson(session, timeline, preflight, frameRange);

            var preferHardware = UserPreferences.Load().ResolvePreferHardwareEncode();
            var acceleration = preferHardware
                ? HardwareAccelerationMode.PreferHardware
                : HardwareAccelerationMode.Software;

            using var exporter = new TimelineExporter(
                CompositorFactory.Create(),
                new ExportFrameSource(),
                session.Resolver.ForTransfer(),
                timelineLookup: SessionTimelineLookup.For(session),
                acceleration: acceleration,
                ownsFrameSource: true);
            exporter.AllowPartialPicture = allowOfflineMedia;

            var exported = exporter.ExportFrameAsync(
                timeline,
                frame,
                outputPath,
                format,
                customWidth,
                customHeight,
                overwrite).GetAwaiter().GetResult();

            var result = new Dictionary<string, object?>
            {
                ["status"] = "success",
                ["frame"] = exported.Frame,
                ["timecode"] = TimelineGeometry.FormatTimecodeFull(exported.Frame, timeline.Fps, timeline.UsesDropFrame),
                ["outputPath"] = exported.OutputPath,
                ["format"] = StillFrameExport.WireFormat(exported.Format),
                ["width"] = exported.Width,
                ["height"] = exported.Height,
                ["byteSize"] = exported.ByteSize,
            };

            if (preflight is null)
                return result;

            var dropped = exporter.LastVideoDiagnostics;
            var names = PreflightNames(preflight);
            var warnings = OfflineWarnings(preflight, MissingPictureSentence(dropped, names)).ToList();
            return WithOfflineReceipt(result, offlineMedia!, warnings, MissingPictureJson(dropped, names));
        }
        finally
        {
            lock (InFlightDestinations)
                InFlightDestinations.Remove(outputPath);
        }
    }

    /// <summary>
    /// Display names for every reference the export reaches, taken from the preflight so that naming
    /// what the render dropped needs no second read of the session, and still works after it closes.
    /// </summary>
    private static Dictionary<string, string> PreflightNames(ExportMediaPreflightReport report)
    {
        var names = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var item in report.Items) names.TryAdd(item.Reference, item.Name);
        return names;
    }

    /// <summary>What the render left out of the picture: the exporter's own record, one row per clip.</summary>
    private static List<object> MissingPictureJson(
        IReadOnlyList<TimelineFrameRenderer.SkippedLayer> dropped, IReadOnlyDictionary<string, string> names)
        => dropped
            .Select(d => (object)new { clipId = d.ClipId, mediaRef = d.MediaRef, name = names.GetValueOrDefault(d.MediaRef, d.MediaRef), reason = d.Reason })
            .ToList();

    /// <summary>The editor's completion line (<c>EditorPage.DroppedPictureSuffix</c>), as a sentence.</summary>
    private static string? MissingPictureSentence(
        IReadOnlyList<TimelineFrameRenderer.SkippedLayer> dropped, IReadOnlyDictionary<string, string> names)
    {
        if (dropped.Count == 0) return null;
        var named = string.Join(", ", dropped.Take(3).Select(d => $"“{names.GetValueOrDefault(d.MediaRef, d.MediaRef)}”"));
        var more = dropped.Count > 3 ? $" and {dropped.Count - 3} more" : "";
        var noun = dropped.Count == 1 ? "clip is" : "clips are";
        return $"{dropped.Count} {noun} missing from the picture: {named}{more}.";
    }

    /// <summary>The editor's warning, then its completion line once the render has run.</summary>
    private static IEnumerable<string> OfflineWarnings(ExportMediaPreflightReport preflight, string? missingPicture)
    {
        if (preflight.Sentence is { } before) yield return before;
        if (missingPicture is not null) yield return missingPicture;
    }

    /// <summary>
    /// The result an opted-in call returns: the ordinary one, plus what was offline. Built on the
    /// ordinary result so the default call's shape cannot drift from it.
    /// </summary>
    private static JsonObject WithOfflineReceipt(
        object result, List<object> offlineMedia, List<string> warnings, List<object>? missingPicture)
    {
        var node = JsonSerializer.SerializeToNode(result)!.AsObject();
        node["offlineMedia"] = JsonSerializer.SerializeToNode(offlineMedia);
        if (missingPicture is not null) node["missingPicture"] = JsonSerializer.SerializeToNode(missingPicture);
        if (warnings.Count > 0) node["warnings"] = JsonSerializer.SerializeToNode(warnings);
        return node;
    }

    /// <summary>
    /// Keeps a queued opt-in export's receipt for manage_exports. The receipt holds the exporter only
    /// until the job settles and takes its names from the preflight, so a row never reads the session.
    /// </summary>
    private static void TrackOfflineExport(
        ExportJob job, TimelineExporter exporter, ExportMediaPreflightReport report)
    {
        // Subscribed before the flag is published: a second export must not see the flag, skip the
        // subscription, and finish before the first caller has attached the handler.
        lock (_offlineExports)
        {
            if (!_offlineExportHooked)
            {
                _exportQueue.JobChanged += changed =>
                {
                    if (changed.State.IsFinished() && _offlineExports.TryGetValue(changed.Id, out var receipt))
                        receipt.Settle();
                };
                _offlineExportHooked = true;
            }
        }

        var tracked = _offlineExports.GetOrAdd(
            job.Id, _ => new OfflineExportReceipt(exporter, report.Sentence, PreflightNames(report)));
        // The job can finish before it is in the map, and then its JobChanged has already gone by.
        if (job.State.IsFinished()) tracked.Settle();
    }

    /// <summary>manage_exports list: what an opt-in export left out, once the render has said.</summary>
    private static void AddOfflineExportFields(ExportJob job, Dictionary<string, object> row)
    {
        if (!_offlineExports.TryGetValue(job.Id, out var receipt)) return;
        if (job.State.IsFinished()) receipt.Settle();
        var dropped = job.State == ExportJobState.Completed ? receipt.Dropped : null;

        var warnings = new List<string>();
        if (receipt.PreflightSentence is { } before) warnings.Add(before);
        if (dropped is not null && MissingPictureSentence(dropped, receipt.Names) is { } after) warnings.Add(after);
        // The Mac's manage_exports row carries its warnings under the same name.
        if (warnings.Count > 0) row["warnings"] = warnings;
        if (dropped is not null) row["missingPicture"] = MissingPictureJson(dropped, receipt.Names);
    }

    private sealed class OfflineExportReceipt(
        TimelineExporter exporter, string? preflightSentence, IReadOnlyDictionary<string, string> names)
    {
        private readonly object _gate = new();
        private TimelineExporter? _exporter = exporter;
        private IReadOnlyList<TimelineFrameRenderer.SkippedLayer>? _dropped;

        public string? PreflightSentence => preflightSentence;
        public IReadOnlyDictionary<string, string> Names => names;

        /// <summary>Null until the job has settled.</summary>
        public IReadOnlyList<TimelineFrameRenderer.SkippedLayer>? Dropped { get { lock (_gate) return _dropped; } }

        /// <summary>Called once the job is finished, when the exporter's record is final.</summary>
        public void Settle()
        {
            lock (_gate)
            {
                if (_exporter is null) return;
                _dropped = _exporter.LastVideoDiagnostics;
                _exporter = null;
            }
        }
    }
}

/// <summary>A span of timeline frames, end exclusive.</summary>
public readonly record struct ExportFrameRange(int StartFrame, int EndFrame);

/// <summary>
/// WP-170. Where an export's timeline uses one media reference, in that timeline's frames, so an agent
/// that exported over offline media is told which parts of the file are blank or silent.
/// <para>
/// Reach mirrors <see cref="ExportMediaPreflight.Collect"/>, which decided that the reference is
/// offline: hidden tracks are skipped, a video track reaches picture, an unmuted track reaches sound,
/// and nested sequences are followed to <see cref="ExportMediaPreflight.MaxSequenceNestingDepth"/>.
/// Like the renderer, the walk is bounded by that depth and not by revisiting a timeline, so a cycle is
/// followed as far as the render follows it (WP-170 T1 finding 1). A nested sequence's frames are mapped back through its carrier clip with the renderer's own
/// formula (<see cref="TimelineFrameResolver.SourceSecondsAt"/>, then the nested frame rate), so trim,
/// speed and a different frame rate land where the render puts them. Active transitions extend the
/// frames that need each source, including the decoded handles on either side of an audio cut.
/// </para>
/// <para>
/// This is where the timeline places the reference. It does not model a clip hidden behind another on
/// the same track or faded to zero opacity; the picture there is not missing for this reason.
/// </para>
/// </summary>
public static class ExportMediaRanges
{
    public static IReadOnlyList<ExportFrameRange> Where(
        Timeline timeline, string reference, Func<string, Timeline?>? timelineLookup = null)
    {
        ArgumentNullException.ThrowIfNull(timeline);
        ArgumentException.ThrowIfNullOrEmpty(reference);
        // One entry per timeline and depth: the depth cap then bounds the work, cycles included.
        var memo = new Dictionary<(string, int, bool), List<ExportFrameRange>>();
        return Merge(Walk(timeline, reference, timelineLookup, 0, false, memo), 0, Math.Max(0, timeline.TotalFrames));
    }

    private static List<ExportFrameRange> Walk(
        Timeline timeline,
        string reference,
        Func<string, Timeline?>? lookup,
        int depth,
        bool audioOnly,
        Dictionary<(string, int, bool), List<ExportFrameRange>> memo)
    {
        var ranges = new List<ExportFrameRange>();
        var starts = new Dictionary<string, int>(StringComparer.Ordinal);
        var ends = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var cut in timeline.ResolvedTransitions)
        {
            if (!cut.ClipA.Enabled || !cut.ClipB.Enabled) continue;
            starts.TryAdd(cut.ClipB.Id, cut.StartFrame);
            ends.TryAdd(cut.ClipA.Id, cut.EndFrame);
        }
        foreach (var track in timeline.Tracks)
        {
            if (track.Hidden) continue;

            foreach (var clip in track.Clips)
            {
                if (!clip.Enabled || clip.DurationFrames <= 0 || string.IsNullOrEmpty(clip.MediaRef)) continue;
                var isCarrier = clip.MediaType == ClipType.sequence || clip.SourceClipType == ClipType.sequence;
                var reachedByVideo = !audioOnly && track.Type != ClipType.audio
                    && clip.MediaType is not (ClipType.text or ClipType.audio);
                var reachedByAudio = track.Type is ClipType.audio or ClipType.video
                    && !track.Muted && (!audioOnly || track.Type == ClipType.audio || isCarrier);
                if (!reachedByVideo && !reachedByAudio) continue;
                var extent = new ExportFrameRange(
                    starts.GetValueOrDefault(clip.Id, clip.StartFrame), ends.GetValueOrDefault(clip.Id, clip.EndFrame));

                // Also how a nested sequence that does not resolve is reported: by its timeline id.
                if (string.Equals(clip.MediaRef, reference, StringComparison.Ordinal))
                {
                    ranges.Add(extent);
                    continue;
                }

                // Both fields, as the preflight tests them: they are set independently.
                if (!isCarrier) continue;
                var nested = lookup?.Invoke(clip.MediaRef);
                if (nested is null || depth + 1 > ExportMediaPreflight.MaxSequenceNestingDepth)
                    continue;
                var key = (nested.Id, Depth: depth + 1, AudioOnly: audioOnly || track.Type == ClipType.audio);
                if (!memo.TryGetValue(key, out var inner))
                {
                    inner = Merge(Walk(nested, reference, lookup, key.Depth, key.AudioOnly, memo), 0, int.MaxValue);
                    memo[key] = inner;
                }
                if (inner.Count > 0)
                    ranges.AddRange(ThroughCarrier(clip, extent, timeline.Rate, nested.Rate, inner));
            }
        }

        return ranges;
    }

    /// <summary>
    /// The carrier's frames whose nested frame falls in <paramref name="inner"/>. Same mapping as
    /// <c>TimelineFrameRenderer.NestedTimelineFrame</c>: the carrier's source seconds at the parent
    /// frame, times the nested frame rate, rounded.
    /// </summary>
    private static List<ExportFrameRange> ThroughCarrier(
        Clip carrier, ExportFrameRange extent, FrameRate parentFps, FrameRate nestedFps, List<ExportFrameRange> inner)
    {
        int NestedFrameAt(int frame) => Math.Max(0, (int)Math.Round(
            nestedFps.FramesForSeconds(TimelineFrameResolver.SourceSecondsAt(carrier, frame, parentFps))));

        var runs = new List<ExportFrameRange>();
        if (carrier.Speed > 0)
        {
            // Playing forward, the nested frame never decreases along the carrier, so each inner span is
            // one run of parent frames and two searches find it; a two-hour carrier costs ~40 probes, not
            // a pass over every frame per offline file (WP-170 T1 lead).
            int FirstAtOrPast(int nestedFrame)
            {
                int lo = extent.StartFrame, hi = extent.EndFrame;
                while (lo < hi)
                {
                    var mid = lo + ((hi - lo) >> 1);
                    if (NestedFrameAt(mid) >= nestedFrame) hi = mid;
                    else lo = mid + 1;
                }
                return lo;
            }

            foreach (var span in inner)
            {
                var start = FirstAtOrPast(span.StartFrame);
                var end = FirstAtOrPast(span.EndFrame);
                if (end > start) runs.Add(new ExportFrameRange(start, end));
            }
            return runs;
        }

        var runStart = -1;
        for (var frame = extent.StartFrame; frame < extent.EndFrame; frame++)
        {
            var hit = Contains(inner, NestedFrameAt(frame));
            if (hit && runStart < 0) runStart = frame;
            else if (!hit && runStart >= 0)
            {
                runs.Add(new ExportFrameRange(runStart, frame));
                runStart = -1;
            }
        }
        if (runStart >= 0) runs.Add(new ExportFrameRange(runStart, extent.EndFrame));
        return runs;
    }

    private static bool Contains(List<ExportFrameRange> sorted, int frame)
    {
        int lo = 0, hi = sorted.Count - 1;
        while (lo <= hi)
        {
            var mid = (lo + hi) >> 1;
            if (frame < sorted[mid].StartFrame) hi = mid - 1;
            else if (frame >= sorted[mid].EndFrame) lo = mid + 1;
            else return true;
        }
        return false;
    }

    /// <summary>Sorted, with overlapping or touching spans joined, clipped to [min, max).</summary>
    private static List<ExportFrameRange> Merge(List<ExportFrameRange> ranges, int min, int max)
    {
        var merged = new List<ExportFrameRange>();
        foreach (var r in ranges.OrderBy(r => r.StartFrame))
        {
            var start = Math.Max(min, r.StartFrame);
            var end = Math.Min(max, r.EndFrame);
            if (end <= start) continue;
            if (merged.Count > 0 && start <= merged[^1].EndFrame)
            {
                if (end > merged[^1].EndFrame) merged[^1] = merged[^1] with { EndFrame = end };
                continue;
            }
            merged.Add(new ExportFrameRange(start, end));
        }
        return merged;
    }
}
