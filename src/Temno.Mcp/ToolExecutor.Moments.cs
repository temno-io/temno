using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Temno.Core.IO;
using Temno.Core.Models;
using Temno.Core.Project;
using Temno.Core.Session;
using Temno.Core.Ui;
using Temno.Media.Analysis;
using Temno.Media.Audio;
using Temno.Media.Search;

namespace Temno.Mcp;

/// <summary>Request payload passed from <c>detect_shot_cuts</c> to the detector backend.</summary>
public sealed record ShotCutMcpRequest(
    string? MediaPath,
    string? MediaRef,
    Timeline? Timeline,
    Func<string, string?>? ResolvePath,
    double Sensitivity,
    double? Threshold,
    bool IncludeFades,
    double MinScore,
    int? MaxResults);

/// <summary>Request payload passed from <c>detect_audio_moments</c> to the detector backend.</summary>
public sealed record AudioMomentMcpRequest(
    string? MediaPath,
    string? MediaRef,
    Timeline? Timeline,
    Func<string, string?>? ResolvePath,
    Func<string, Timeline?>? TimelineLookup,
    int? TrackIndex,
    bool PerTrack,
    double MinScore,
    double MinDurationSeconds,
    double MergeGapSeconds,
    int? MaxResults);

/// <summary>Request payload passed from <c>find_similar_frames</c> to the visual similarity backend.</summary>
public sealed record VisualSimilarityMcpRequest(
    IReadOnlyList<VisualSearchAsset> Assets,
    string? ExampleImagePath,
    string? ExampleMediaPath,
    double ExampleTimeSeconds,
    double? MinScore,
    double SampleFps,
    int? MaxResults,
    string CacheScope);

/// <summary>One detected moment range normalized across all three detectors.</summary>
public sealed record MomentDetectionItem(
    double StartSeconds,
    double EndSeconds,
    double PeakSeconds,
    double Score,
    string Kind,
    string SubKind,
    int? TrackIndex = null,
    string? MediaRef = null,
    string? Label = null);

/// <summary>Normalized output returned by a moment detector backend.</summary>
public sealed record MomentDetectionOutput(
    bool FromCache,
    string DetectorVersion,
    IReadOnlyList<MomentDetectionItem> Moments,
    string? Backend = null,
    string? ModelId = null,
    string? Notes = null);

/// <summary>
/// Injectable adapter seam between <see cref="ToolExecutor"/> and the media-layer detectors
/// (<c>ShotCutDetector</c>, <c>AudioMomentDetector</c>, <c>VisualSimilarityDetector</c>).
/// </summary>
public interface IMomentDetectionBackend
{
    Task<MomentDetectionOutput> DetectShotCutsAsync(
        ShotCutMcpRequest request,
        CancellationToken cancellationToken = default);

    Task<MomentDetectionOutput> DetectAudioMomentsAsync(
        AudioMomentMcpRequest request,
        CancellationToken cancellationToken = default);

    Task<MomentDetectionOutput> FindSimilarFramesAsync(
        VisualSimilarityMcpRequest request,
        CancellationToken cancellationToken = default);
}

public static partial class ToolExecutor
{
    private const int MaxMomentResultsCap = 2000;
    private const int MaxSimilarFramesCap = 500;
    private const int DefaultSimilarFramesMaxResults = 50;

    private static readonly HashSet<string> SupportedExampleImageExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".png", ".jpg", ".jpeg", ".webp", ".gif", ".bmp", ".tif", ".tiff", ".heic", ".heif",
    };

    /// <summary>Test/runtime override moment detectors.</summary>
    public static IMomentDetectionBackend? MomentDetectionBackendOverride { get; set; }

    private static IMomentDetectionBackend GetMomentDetectionBackend()
        => MomentDetectionBackendOverride ?? DefaultMomentDetectionBackend.Instance;

    private static double? ReadOptionalDouble(JsonNode? node, string label)
    {
        if (node is null)
            return null;
        if (Num(node) is double value && double.IsFinite(value))
            return value;
        throw new InvalidOperationException($"{label} must be a finite number.");
    }

    private static bool? ReadOptionalBool(JsonNode? node, string label)
    {
        if (node is null)
            return null;
        if (node is JsonValue value && value.TryGetValue<bool>(out var flag))
            return flag;
        throw new InvalidOperationException($"{label} must be a boolean.");
    }

    private static object DetectShotCuts(JsonObject args)
    {
        var mediaRef = args["mediaRef"]?.GetValue<string>();
        var timelineFlag = ReadOptionalBool(args["timeline"], "timeline");
        var sensitivity = ReadOptionalDouble(args["sensitivity"], "sensitivity") ?? 0.5;
        var threshold = ReadOptionalDouble(args["threshold"], "threshold");
        var includeFades = ReadOptionalBool(args["includeFades"], "includeFades") ?? true;
        var minScore = ReadOptionalDouble(args["minScore"], "minScore") ?? 0.0;
        var maxResults = ReadOptionalInt(args["maxResults"], "maxResults");
        var writeMarkers = ReadOptionalBool(args["writeMarkers"], "writeMarkers") ?? false;
        var replaceExistingKind = ReadOptionalBool(args["replaceExistingKind"], "replaceExistingKind") ?? true;

        var hasMediaRef = !string.IsNullOrWhiteSpace(mediaRef);
        if (hasMediaRef && timelineFlag == true)
            throw new InvalidOperationException("detect_shot_cuts: pass either mediaRef or timeline: true, not both.");
        if (!hasMediaRef && timelineFlag == false)
            throw new InvalidOperationException("detect_shot_cuts: pass mediaRef or set timeline: true.");

        ValidateUnitInterval(sensitivity, "detect_shot_cuts: sensitivity");
        if (threshold is double th && (!double.IsFinite(th) || th < 0.05 || th > 0.95))
            throw new InvalidOperationException("detect_shot_cuts: threshold must be between 0.05 and 0.95.");
        ValidateUnitInterval(minScore, "detect_shot_cuts: minScore");
        if (maxResults is int max && (max < 1 || max > MaxMomentResultsCap))
            throw new InvalidOperationException($"detect_shot_cuts: maxResults must be between 1 and {MaxMomentResultsCap}.");

        var snapshot = SnapshotForMomentDetection();
        var manifest = MediaManifest.Decode(snapshot.ManifestBytes);
        var resolver = new MediaResolver(() => manifest, () => snapshot.PackagePath, snapshot.ExternalMedia).ForTransfer();
        var timelines = ProjectFile.Decode(snapshot.ProjectBytes).Timelines.ToDictionary(t => t.Id, StringComparer.Ordinal);
        var activeTimeline = timelines[snapshot.ActiveTimelineId];
        var rate = activeTimeline.Rate;

        string? mediaPath = null;
        if (hasMediaRef)
        {
            var entry = manifest.Entries.FirstOrDefault(e => string.Equals(e.Id, mediaRef, StringComparison.Ordinal))
                ?? throw new InvalidOperationException($"Media asset not found: {mediaRef}");
            if (entry.Type != ClipType.video)
                throw new InvalidOperationException($"Media {mediaRef} is {entry.Type}; detect_shot_cuts needs a video asset.");
            mediaPath = ResolveTransferPathOrThrow(resolver, entry, mediaRef!, "detect shot cuts");
        }

        var request = new ShotCutMcpRequest(
            MediaPath: mediaPath,
            MediaRef: hasMediaRef ? mediaRef : null,
            Timeline: hasMediaRef ? null : activeTimeline,
            ResolvePath: hasMediaRef ? null : id => ResolveTimelineMediaPath(resolver, id),
            Sensitivity: sensitivity,
            Threshold: threshold,
            IncludeFades: includeFades,
            MinScore: minScore,
            MaxResults: maxResults);

        var backend = GetMomentDetectionBackend();
        var output = Task.Run(() => backend.DetectShotCutsAsync(request, CancellationToken.None), CancellationToken.None)
            .GetAwaiter().GetResult();

        var filtered = FilterAndCapMoments(
            output.Moments,
            minScore,
            maxResults,
            item => includeFades || !IsFadeSubKind(item.SubKind));

        var placedClips = hasMediaRef
            ? FindPlacedClips(activeTimeline, mediaRef!, ClipType.video)
            : [];
        var assetNames = manifest.Entries.ToDictionary(e => e.Id, e => e.Name, StringComparer.Ordinal);

        var rows = new List<Dictionary<string, object>>(filtered.Count);
        var markerInputs = new List<MomentMarkerInput>();
        var usedUnplacedFallback = false;

        foreach (var item in filtered)
        {
            var subKind = string.IsNullOrWhiteSpace(item.SubKind) ? "hard_cut" : item.SubKind;
            var label = string.IsNullOrWhiteSpace(item.Label)
                ? (IsFadeSubKind(subKind) ? "Fade" : "Shot cut")
                : item.Label;
            var clampedScore = Math.Clamp(item.Score, 0.0, 1.0);
            var itemMediaRef = hasMediaRef ? mediaRef : item.MediaRef;
            var itemMediaName = itemMediaRef is not null ? assetNames.GetValueOrDefault(itemMediaRef) : null;

            int startFrame;
            int endFrame;
            if (!hasMediaRef)
            {
                startFrame = SecondsToFrame(rate, item.StartSeconds);
                endFrame = Math.Max(startFrame, SecondsToFrame(rate, item.EndSeconds));
                if (writeMarkers)
                {
                    markerInputs.Add(BuildMomentMarkerInput(
                        startFrame,
                        endFrame,
                        label,
                        MarkerKinds.ShotCut,
                        clampedScore,
                        BuildMomentNote(subKind, clampedScore, null, itemMediaName)));
                }
            }
            else
            {
                var mappedSpans = MapSourceMomentToClips(placedClips, rate, item.StartSeconds, item.EndSeconds, item.PeakSeconds);
                if (mappedSpans.Count > 0)
                {
                    startFrame = mappedSpans[0].StartFrame;
                    endFrame = mappedSpans[0].EndFrame;
                    if (writeMarkers)
                    {
                        foreach (var span in mappedSpans)
                        {
                            markerInputs.Add(BuildMomentMarkerInput(
                                span.StartFrame,
                                span.EndFrame,
                                label,
                                MarkerKinds.ShotCut,
                                clampedScore,
                                BuildMomentNote(subKind, clampedScore, null, itemMediaName)));
                        }
                    }
                }
                else
                {
                    startFrame = SecondsToFrame(rate, item.StartSeconds);
                    endFrame = Math.Max(startFrame, SecondsToFrame(rate, item.EndSeconds));
                    if (placedClips.Count == 0 && writeMarkers)
                    {
                        usedUnplacedFallback = true;
                        markerInputs.Add(BuildMomentMarkerInput(
                            startFrame,
                            endFrame,
                            label,
                            MarkerKinds.ShotCut,
                            clampedScore,
                            BuildMomentNote(subKind, clampedScore, null, itemMediaName)));
                    }
                }
            }

            rows.Add(FormatMomentRow(
                item.StartSeconds,
                item.EndSeconds,
                item.PeakSeconds,
                startFrame,
                endFrame,
                clampedScore,
                MarkerKinds.ShotCut,
                subKind,
                trackIndex: null,
                mediaRef: hasMediaRef ? mediaRef : item.MediaRef,
                mediaName: null,
                label: label));
        }

        var markersWritten = 0;
        if (writeMarkers)
        {
            markersWritten = CommitMomentMarkers(
                snapshot,
                MarkerKinds.ShotCut,
                markerInputs,
                replaceExistingKind,
                "detect_shot_cuts");
        }

        var response = new Dictionary<string, object>
        {
            ["status"] = "ok",
            ["subject"] = hasMediaRef ? "media" : "timeline",
            ["timelineId"] = activeTimeline.Id,
            ["kind"] = MarkerKinds.ShotCut,
            ["cached"] = output.FromCache,
            ["detectorVersion"] = output.DetectorVersion,
            ["count"] = rows.Count,
            ["markersWritten"] = markersWritten,
            ["moments"] = rows,
            ["localOnly"] = true,
        };
        if (hasMediaRef)
            response["mediaRef"] = mediaRef!;

        var notes = new List<string>();
        if (!string.IsNullOrWhiteSpace(output.Notes))
            notes.Add(output.Notes);
        if (usedUnplacedFallback)
            notes.Add("Media is not placed on the active timeline; marker frames use source time at the active timeline's frame rate.");
        notes.Add("No clips were cut. Pass writeMarkers: true to place shot_cut markers on the active timeline.");
        response["note"] = string.Join(" ", notes);
        return response;
    }

    private static object DetectAudioMoments(JsonObject args)
    {
        var mediaRef = args["mediaRef"]?.GetValue<string>();
        var timelineFlag = ReadOptionalBool(args["timeline"], "timeline");
        var trackIndex = ReadOptionalInt(args["trackIndex"], "trackIndex");
        var perTrack = ReadOptionalBool(args["perTrack"], "perTrack") ?? true;
        var minScore = ReadOptionalDouble(args["minScore"], "minScore") ?? 0.25;
        var minDurationSeconds = ReadOptionalDouble(args["minDurationSeconds"], "minDurationSeconds") ?? 0.4;
        var mergeGapSeconds = ReadOptionalDouble(args["mergeGapSeconds"], "mergeGapSeconds") ?? 1.0;
        var maxResults = ReadOptionalInt(args["maxResults"], "maxResults");
        var writeMarkers = ReadOptionalBool(args["writeMarkers"], "writeMarkers") ?? false;
        var replaceExistingKind = ReadOptionalBool(args["replaceExistingKind"], "replaceExistingKind") ?? true;

        var hasMediaRef = !string.IsNullOrWhiteSpace(mediaRef);
        if (hasMediaRef && timelineFlag == true)
            throw new InvalidOperationException("detect_audio_moments: pass either mediaRef or timeline: true, not both.");
        if (hasMediaRef && trackIndex.HasValue)
            throw new InvalidOperationException("detect_audio_moments: trackIndex applies only to timeline analysis, not mediaRef.");
        if (!hasMediaRef && timelineFlag == false)
            throw new InvalidOperationException("detect_audio_moments: pass mediaRef or set timeline: true.");

        ValidateUnitInterval(minScore, "detect_audio_moments: minScore");
        if (!double.IsFinite(minDurationSeconds) || minDurationSeconds < 0.1 || minDurationSeconds > 120.0)
            throw new InvalidOperationException("detect_audio_moments: minDurationSeconds must be between 0.1 and 120.");
        if (!double.IsFinite(mergeGapSeconds) || mergeGapSeconds < 0.0 || mergeGapSeconds > 60.0)
            throw new InvalidOperationException("detect_audio_moments: mergeGapSeconds must be between 0 and 60.");
        if (maxResults is int max && (max < 1 || max > MaxMomentResultsCap))
            throw new InvalidOperationException($"detect_audio_moments: maxResults must be between 1 and {MaxMomentResultsCap}.");

        var snapshot = SnapshotForMomentDetection();
        var manifest = MediaManifest.Decode(snapshot.ManifestBytes);
        var resolver = new MediaResolver(() => manifest, () => snapshot.PackagePath, snapshot.ExternalMedia).ForTransfer();
        var timelines = ProjectFile.Decode(snapshot.ProjectBytes).Timelines.ToDictionary(t => t.Id, StringComparer.Ordinal);
        var activeTimeline = timelines[snapshot.ActiveTimelineId];
        var rate = activeTimeline.Rate;

        string? mediaPath = null;
        if (hasMediaRef)
        {
            var entry = manifest.Entries.FirstOrDefault(e => string.Equals(e.Id, mediaRef, StringComparison.Ordinal))
                ?? throw new InvalidOperationException($"Media asset not found: {mediaRef}");
            if (entry.Type is not (ClipType.audio or ClipType.video))
                throw new InvalidOperationException($"Media {mediaRef} is {entry.Type}; detect_audio_moments needs an audio or video asset.");
            mediaPath = ResolveTransferPathOrThrow(resolver, entry, mediaRef!, "detect audio moments");
        }
        else if (trackIndex is int ti)
        {
            if (ti < 0 || ti >= activeTimeline.Tracks.Count || activeTimeline.Tracks[ti].Type != ClipType.audio)
                throw new InvalidOperationException($"Track {ti} must be an audio track on the active timeline.");
        }

        var request = new AudioMomentMcpRequest(
            MediaPath: mediaPath,
            MediaRef: hasMediaRef ? mediaRef : null,
            Timeline: hasMediaRef ? null : activeTimeline,
            ResolvePath: hasMediaRef ? null : id => ResolveTimelineMediaPath(resolver, id),
            TimelineLookup: hasMediaRef ? null : id => timelines.GetValueOrDefault(id),
            TrackIndex: trackIndex,
            PerTrack: perTrack,
            MinScore: minScore,
            MinDurationSeconds: minDurationSeconds,
            MergeGapSeconds: mergeGapSeconds,
            MaxResults: maxResults);

        var backend = GetMomentDetectionBackend();
        var output = Task.Run(() => backend.DetectAudioMomentsAsync(request, CancellationToken.None), CancellationToken.None)
            .GetAwaiter().GetResult();

        var filtered = FilterAndCapMoments(output.Moments, minScore, maxResults);
        var placedClips = hasMediaRef
            ? FindPlacedAudioClips(activeTimeline, mediaRef!)
            : [];
        var assetNames = manifest.Entries.ToDictionary(e => e.Id, e => e.Name, StringComparer.Ordinal);

        var rows = new List<Dictionary<string, object>>(filtered.Count);
        var trackBuckets = new SortedDictionary<int, List<Dictionary<string, object>>>();
        var markerInputs = new List<MomentMarkerInput>();
        var usedUnplacedFallback = false;

        foreach (var item in filtered)
        {
            var subKind = string.IsNullOrWhiteSpace(item.SubKind) ? "loudness_jump" : item.SubKind;
            var resolvedTrackIndex = item.TrackIndex ?? trackIndex;
            var trackLabel = !hasMediaRef && resolvedTrackIndex is int tIdx && tIdx >= 0 && tIdx < activeTimeline.Tracks.Count
                ? TrackLabel(activeTimeline, tIdx)
                : null;
            var label = string.IsNullOrWhiteSpace(item.Label)
                ? (trackLabel is not null ? $"{trackLabel} audio moment" : "Audio moment")
                : item.Label;
            var markerName = MarkerCardText.AudioMomentName(trackLabel);
            var clampedScore = Math.Clamp(item.Score, 0.0, 1.0);
            var itemMediaRef = hasMediaRef ? mediaRef : item.MediaRef;
            var itemMediaName = itemMediaRef is not null ? assetNames.GetValueOrDefault(itemMediaRef) : null;

            int startFrame;
            int endFrame;
            if (!hasMediaRef)
            {
                startFrame = SecondsToFrame(rate, item.StartSeconds);
                endFrame = Math.Max(startFrame, SecondsToFrame(rate, item.EndSeconds));
                if (writeMarkers)
                {
                    markerInputs.Add(BuildMomentMarkerInput(
                        startFrame,
                        endFrame,
                        markerName,
                        MarkerKinds.AudioMoment,
                        clampedScore,
                        BuildMomentNote(subKind: null, clampedScore, trackLabel, itemMediaName)));
                }
            }
            else
            {
                var mappedSpans = MapSourceMomentToClips(placedClips, rate, item.StartSeconds, item.EndSeconds, item.PeakSeconds);
                if (mappedSpans.Count > 0)
                {
                    startFrame = mappedSpans[0].StartFrame;
                    endFrame = mappedSpans[0].EndFrame;
                    if (writeMarkers)
                    {
                        foreach (var span in mappedSpans)
                        {
                            markerInputs.Add(BuildMomentMarkerInput(
                                span.StartFrame,
                                span.EndFrame,
                                markerName,
                                MarkerKinds.AudioMoment,
                                clampedScore,
                                BuildMomentNote(subKind: null, clampedScore, null, itemMediaName)));
                        }
                    }
                }
                else
                {
                    startFrame = SecondsToFrame(rate, item.StartSeconds);
                    endFrame = Math.Max(startFrame, SecondsToFrame(rate, item.EndSeconds));
                    if (placedClips.Count == 0 && writeMarkers)
                    {
                        usedUnplacedFallback = true;
                        markerInputs.Add(BuildMomentMarkerInput(
                            startFrame,
                            endFrame,
                            markerName,
                            MarkerKinds.AudioMoment,
                            clampedScore,
                            BuildMomentNote(subKind: null, clampedScore, null, itemMediaName)));
                    }
                }
            }

            var row = FormatMomentRow(
                item.StartSeconds,
                item.EndSeconds,
                item.PeakSeconds,
                startFrame,
                endFrame,
                clampedScore,
                MarkerKinds.AudioMoment,
                subKind,
                trackIndex: resolvedTrackIndex,
                mediaRef: hasMediaRef ? mediaRef : item.MediaRef,
                mediaName: null,
                label: label);
            rows.Add(row);

            var bucketKey = resolvedTrackIndex ?? -1;
            if (!trackBuckets.TryGetValue(bucketKey, out var list))
                trackBuckets[bucketKey] = list = [];
            list.Add(row);
        }

        var tracksPayload = trackBuckets.Select(kvp =>
        {
            var tDict = new Dictionary<string, object>
            {
                ["count"] = kvp.Value.Count,
                ["moments"] = kvp.Value,
            };
            if (kvp.Key >= 0)
            {
                tDict["trackIndex"] = kvp.Key;
                if (!hasMediaRef && kvp.Key < activeTimeline.Tracks.Count)
                    tDict["label"] = TrackLabel(activeTimeline, kvp.Key);
            }
            else
            {
                tDict["label"] = hasMediaRef ? "source" : "mix";
            }
            return tDict;
        }).ToList();

        var markersWritten = 0;
        if (writeMarkers)
        {
            markersWritten = CommitMomentMarkers(
                snapshot,
                MarkerKinds.AudioMoment,
                markerInputs,
                replaceExistingKind,
                "detect_audio_moments");
        }

        var response = new Dictionary<string, object>
        {
            ["status"] = "ok",
            ["subject"] = hasMediaRef ? "media" : "timeline",
            ["timelineId"] = activeTimeline.Id,
            ["kind"] = MarkerKinds.AudioMoment,
            ["perTrack"] = !hasMediaRef && trackIndex is null && perTrack,
            ["cached"] = output.FromCache,
            ["detectorVersion"] = output.DetectorVersion,
            ["count"] = rows.Count,
            ["markersWritten"] = markersWritten,
            ["moments"] = rows,
            ["tracks"] = tracksPayload,
            ["localOnly"] = true,
        };
        if (hasMediaRef)
            response["mediaRef"] = mediaRef!;
        if (trackIndex is int tiOut)
            response["trackIndex"] = tiOut;

        var notes = new List<string>();
        if (!string.IsNullOrWhiteSpace(output.Notes))
            notes.Add(output.Notes);
        if (usedUnplacedFallback)
            notes.Add("Media is not placed on the active timeline; marker frames use source time at the active timeline's frame rate.");
        notes.Add("No clips were cut. Pass writeMarkers: true to place audio_moment markers on the active timeline.");
        response["note"] = string.Join(" ", notes);
        return response;
    }

    private static object FindSimilarFrames(JsonObject args)
    {
        var mediaRef = args["mediaRef"]?.GetValue<string>();
        var timelineFlag = ReadOptionalBool(args["timeline"], "timeline");
        var exampleMediaRef = args["exampleMediaRef"]?.GetValue<string>();
        var exampleTimeSeconds = ReadOptionalDouble(args["exampleTimeSeconds"], "exampleTimeSeconds");
        var rawExampleImagePath = args["exampleImagePath"]?.GetValue<string>();
        var minScore = ReadOptionalDouble(args["minScore"], "minScore");
        var sampleFps = ReadOptionalDouble(args["sampleFps"], "sampleFps") ?? 2.0;
        var maxResults = ReadOptionalInt(args["maxResults"], "maxResults") ?? DefaultSimilarFramesMaxResults;
        var writeMarkers = ReadOptionalBool(args["writeMarkers"], "writeMarkers") ?? false;
        var replaceExistingKind = ReadOptionalBool(args["replaceExistingKind"], "replaceExistingKind") ?? true;

        var hasMediaRef = !string.IsNullOrWhiteSpace(mediaRef);
        var useTimeline = timelineFlag == true;
        if (hasMediaRef && useTimeline)
            throw new InvalidOperationException("find_similar_frames: pass either mediaRef or timeline: true, not both.");

        var hasExampleMedia = !string.IsNullOrWhiteSpace(exampleMediaRef);
        var hasExampleImage = !string.IsNullOrWhiteSpace(rawExampleImagePath);
        if (hasExampleMedia && hasExampleImage)
            throw new InvalidOperationException("find_similar_frames: supply either exampleMediaRef or exampleImagePath, not both.");
        if (!hasExampleMedia && !hasExampleImage)
            throw new InvalidOperationException("find_similar_frames: either exampleMediaRef or exampleImagePath is required.");
        if (hasExampleImage && exampleTimeSeconds.HasValue)
            throw new InvalidOperationException("find_similar_frames: exampleTimeSeconds cannot be combined with exampleImagePath.");
        if (exampleTimeSeconds is double ets && ets < 0.0)
            throw new InvalidOperationException("find_similar_frames: exampleTimeSeconds cannot be negative.");
        if (minScore is double ms) ValidateUnitInterval(ms, "find_similar_frames: minScore");
        if (!double.IsFinite(sampleFps) || sampleFps < 0.1 || sampleFps > 10.0)
            throw new InvalidOperationException("find_similar_frames: sampleFps must be between 0.1 and 10.");
        if (maxResults < 1 || maxResults > MaxSimilarFramesCap)
            throw new InvalidOperationException($"find_similar_frames: maxResults must be between 1 and {MaxSimilarFramesCap}.");

        string? validatedExampleImagePath = null;
        if (hasExampleImage)
            validatedExampleImagePath = ValidateExampleImagePath(rawExampleImagePath!);

        var snapshot = SnapshotForMomentDetection();
        var manifest = MediaManifest.Decode(snapshot.ManifestBytes);
        var resolver = new MediaResolver(() => manifest, () => snapshot.PackagePath, snapshot.ExternalMedia).ForTransfer();
        var timelines = ProjectFile.Decode(snapshot.ProjectBytes).Timelines.ToDictionary(t => t.Id, StringComparer.Ordinal);
        var activeTimeline = timelines[snapshot.ActiveTimelineId];
        var rate = activeTimeline.Rate;

        string? validatedExampleMediaPath = null;
        var resolvedExampleTime = exampleTimeSeconds ?? 0.0;
        if (hasExampleMedia)
        {
            var exampleEntry = manifest.Entries.FirstOrDefault(e => string.Equals(e.Id, exampleMediaRef, StringComparison.Ordinal))
                ?? throw new InvalidOperationException($"Example media asset not found: {exampleMediaRef}");
            if (exampleEntry.Type is not (ClipType.video or ClipType.image))
                throw new InvalidOperationException($"Example media {exampleMediaRef} is {exampleEntry.Type}; find_similar_frames needs a video or image asset.");
            validatedExampleMediaPath = ResolveTransferPathOrThrow(resolver, exampleEntry, exampleMediaRef!, "extract an example frame");
            if (exampleEntry.Type == ClipType.video && exampleEntry.Duration > 0 && resolvedExampleTime > exampleEntry.Duration + 0.05)
                throw new InvalidOperationException($"find_similar_frames: exampleTimeSeconds ({resolvedExampleTime:0.###}) exceeds media duration ({exampleEntry.Duration:0.###}s).");
        }

        var targetAssets = new List<VisualSearchAsset>();
        var skippedBlocked = 0;
        var skippedOffline = 0;
        var assetNames = new Dictionary<string, string>(StringComparer.Ordinal);

        if (hasMediaRef)
        {
            var targetEntry = manifest.Entries.FirstOrDefault(e => string.Equals(e.Id, mediaRef, StringComparison.Ordinal))
                ?? throw new InvalidOperationException($"Media asset not found: {mediaRef}");
            if (targetEntry.Type is not (ClipType.video or ClipType.image))
                throw new InvalidOperationException($"Media {mediaRef} is {targetEntry.Type}; find_similar_frames needs a video or image asset.");
            var path = ResolveTransferPathOrThrow(resolver, targetEntry, mediaRef!, "search for similar frames");
            var name = string.IsNullOrWhiteSpace(targetEntry.Name) ? targetEntry.Id : targetEntry.Name;
            assetNames[targetEntry.Id] = name;
            targetAssets.Add(new VisualSearchAsset(targetEntry.Id, name, targetEntry.Type, path, targetEntry.Duration));
        }
        else
        {
            HashSet<string>? timelineMediaRefs = null;
            if (useTimeline)
            {
                timelineMediaRefs = activeTimeline.Tracks
                    .SelectMany(t => t.Clips)
                    .Where(c => c.Enabled && c.DurationFrames > 0 && c.MediaType is ClipType.video or ClipType.image && !string.IsNullOrWhiteSpace(c.MediaRef))
                    .Select(c => c.MediaRef)
                    .ToHashSet(StringComparer.Ordinal);
            }

            foreach (var entry in manifest.Entries)
            {
                if (entry.Type is not (ClipType.video or ClipType.image))
                    continue;
                if (timelineMediaRefs is not null && !timelineMediaRefs.Contains(entry.Id))
                    continue;

                var state = resolver.ExternalState(entry);
                if (state != ExternalMediaState.Allowed)
                {
                    skippedBlocked++;
                    continue;
                }

                var path = resolver.ResolvePath(entry);
                if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
                {
                    skippedOffline++;
                    continue;
                }

                var name = string.IsNullOrWhiteSpace(entry.Name) ? entry.Id : entry.Name;
                assetNames[entry.Id] = name;
                targetAssets.Add(new VisualSearchAsset(entry.Id, name, entry.Type, path, entry.Duration));
            }
        }

        var request = new VisualSimilarityMcpRequest(
            Assets: targetAssets,
            ExampleImagePath: validatedExampleImagePath,
            ExampleMediaPath: validatedExampleMediaPath,
            ExampleTimeSeconds: resolvedExampleTime,
            MinScore: minScore,
            SampleFps: sampleFps,
            MaxResults: useTimeline ? null : maxResults,
            CacheScope: snapshot.CacheScope);

        MomentDetectionOutput output;
        if (targetAssets.Count == 0 && MomentDetectionBackendOverride is null)
        {
            output = new MomentDetectionOutput(
                FromCache: false,
                DetectorVersion: "visual-similarity-v1",
                Moments: [],
                Backend: "perceptual_hash_fallback",
                ModelId: "none",
                Notes: "No locally readable visual media matched the requested scope.");
        }
        else
        {
            var backend = GetMomentDetectionBackend();
            output = Task.Run(() => backend.FindSimilarFramesAsync(request, CancellationToken.None), CancellationToken.None)
                .GetAwaiter().GetResult();
        }

        var filtered = FilterAndCapMoments(output.Moments, minScore ?? 0.0, useTimeline ? null : maxResults);

        var rows = new List<Dictionary<string, object>>();
        var markerInputs = new List<MomentMarkerInput>();
        var timelineMapped = new List<(Dictionary<string, object> Row, MomentMarkerInput? Marker, double Score, int StartFrame, int EndFrame, string MediaKey)>();
        var usedUnplacedFallback = false;
        var skippedUnplacedLibraryMatches = 0;

        foreach (var item in filtered)
        {
            var itemMediaRef = item.MediaRef ?? (hasMediaRef ? mediaRef : null);
            var subKind = string.IsNullOrWhiteSpace(item.SubKind) ? "visual_match" : item.SubKind;
            var label = string.IsNullOrWhiteSpace(item.Label) ? "Visual match" : item.Label;
            var clampedScore = Math.Clamp(item.Score, 0.0, 1.0);
            var mediaName = itemMediaRef is not null ? assetNames.GetValueOrDefault(itemMediaRef) : null;
            var placedClips = itemMediaRef is not null
                ? FindPlacedClips(activeTimeline, itemMediaRef, ClipType.video, ClipType.image)
                : [];

            if (useTimeline)
            {
                var mappedSpans = MapSourceMomentToClips(placedClips, rate, item.StartSeconds, item.EndSeconds, item.PeakSeconds);
                foreach (var span in mappedSpans)
                {
                    var tlStartSec = rate.SecondsForFrames(span.StartFrame);
                    var tlEndSec = rate.SecondsForFrames(span.EndFrame);
                    var tlPeakSec = rate.SecondsForFrames(span.PeakFrame);
                    var row = FormatMomentRow(
                        tlStartSec,
                        tlEndSec,
                        tlPeakSec,
                        span.StartFrame,
                        span.EndFrame,
                        clampedScore,
                        MarkerKinds.VisualMatch,
                        subKind,
                        trackIndex: null,
                        mediaRef: itemMediaRef,
                        mediaName: mediaName,
                        label: label);
                    MomentMarkerInput? marker = writeMarkers
                        ? BuildMomentMarkerInput(
                            span.StartFrame,
                            span.EndFrame,
                            label,
                            MarkerKinds.VisualMatch,
                            clampedScore,
                            BuildMomentNote(subKind, clampedScore, null, mediaName))
                        : null;
                    timelineMapped.Add((row, marker, clampedScore, span.StartFrame, span.EndFrame, itemMediaRef ?? ""));
                }
                continue;
            }

            var mapped = MapSourceMomentToClips(placedClips, rate, item.StartSeconds, item.EndSeconds, item.PeakSeconds);
            int startFrame;
            int endFrame;
            if (mapped.Count > 0)
            {
                startFrame = mapped[0].StartFrame;
                endFrame = mapped[0].EndFrame;
                if (writeMarkers)
                {
                    foreach (var span in mapped)
                    {
                        markerInputs.Add(BuildMomentMarkerInput(
                            span.StartFrame,
                            span.EndFrame,
                            label,
                            MarkerKinds.VisualMatch,
                            clampedScore,
                            BuildMomentNote(subKind, clampedScore, null, mediaName)));
                    }
                }
            }
            else
            {
                startFrame = SecondsToFrame(rate, item.StartSeconds);
                endFrame = Math.Max(startFrame, SecondsToFrame(rate, item.EndSeconds));
                if (writeMarkers)
                {
                    if (hasMediaRef && placedClips.Count == 0)
                    {
                        usedUnplacedFallback = true;
                        markerInputs.Add(BuildMomentMarkerInput(
                            startFrame,
                            endFrame,
                            label,
                            MarkerKinds.VisualMatch,
                            clampedScore,
                            BuildMomentNote(subKind, clampedScore, null, mediaName)));
                    }
                    else if (!hasMediaRef && placedClips.Count == 0)
                    {
                        skippedUnplacedLibraryMatches++;
                    }
                }
            }

            rows.Add(FormatMomentRow(
                item.StartSeconds,
                item.EndSeconds,
                item.PeakSeconds,
                startFrame,
                endFrame,
                clampedScore,
                MarkerKinds.VisualMatch,
                subKind,
                trackIndex: null,
                mediaRef: itemMediaRef,
                mediaName: mediaName,
                label: label));
        }

        if (useTimeline && timelineMapped.Count > 0)
        {
            var deduped = timelineMapped
                .GroupBy(e => (e.StartFrame, e.EndFrame, e.MediaKey))
                .Select(g => g.OrderByDescending(x => x.Score).First())
                .ToList();

            if (deduped.Count > maxResults)
            {
                deduped = deduped
                    .OrderByDescending(e => e.Score)
                    .ThenBy(e => e.StartFrame)
                    .Take(maxResults)
                    .ToList();
            }

            foreach (var entry in deduped.OrderBy(e => e.StartFrame).ThenByDescending(e => e.Score))
            {
                rows.Add(entry.Row);
                if (entry.Marker is not null)
                    markerInputs.Add(entry.Marker);
            }
        }

        var markersWritten = 0;
        if (writeMarkers)
        {
            markersWritten = CommitMomentMarkers(
                snapshot,
                MarkerKinds.VisualMatch,
                markerInputs,
                replaceExistingKind,
                "find_similar_frames");
        }

        var resolvedBackend = string.IsNullOrWhiteSpace(output.Backend)
            ? "perceptual_hash_fallback"
            : output.Backend;

        var response = new Dictionary<string, object>
        {
            ["status"] = "ok",
            ["subject"] = hasMediaRef ? "media" : useTimeline ? "timeline" : "library",
            ["timelineId"] = activeTimeline.Id,
            ["kind"] = MarkerKinds.VisualMatch,
            ["backend"] = resolvedBackend,
            ["cached"] = output.FromCache,
            ["detectorVersion"] = output.DetectorVersion,
            ["count"] = rows.Count,
            ["markersWritten"] = markersWritten,
            ["moments"] = rows,
            ["skippedOffline"] = skippedOffline,
            ["skippedBlocked"] = skippedBlocked,
            ["localOnly"] = true,
        };
        if (hasMediaRef)
            response["mediaRef"] = mediaRef!;
        if (!string.IsNullOrWhiteSpace(output.ModelId))
            response["modelId"] = output.ModelId;

        var notes = new List<string>();
        if (!string.IsNullOrWhiteSpace(output.Notes))
            notes.Add(output.Notes);
        if (usedUnplacedFallback)
            notes.Add("Media is not placed on the active timeline; marker frames use source time at the active timeline's frame rate.");
        if (skippedUnplacedLibraryMatches > 0)
            notes.Add($"{skippedUnplacedLibraryMatches} match(es) belonged to library assets not placed on the active timeline and were omitted from markers.");
        notes.Add("No clips were cut. Pass writeMarkers: true to place visual_match markers on the active timeline.");
        response["note"] = string.Join(" ", notes);
        return response;
    }

    private sealed record MomentSessionSnapshot(
        ProjectSession Session,
        byte[] ProjectBytes,
        byte[] ManifestBytes,
        string ActiveTimelineId,
        string? PackagePath,
        ExternalMediaAccess ExternalMedia,
        string CacheScope);

    private static MomentSessionSnapshot SnapshotForMomentDetection()
    {
        return ProjectHub.RunSerialized(() =>
        {
            var session = GetSession();
            return new MomentSessionSnapshot(
                Session: session,
                ProjectBytes: session.ProjectFile.Encode(),
                ManifestBytes: JsonSerializer.SerializeToUtf8Bytes(session.Manifest, JsonOptions.ForProject),
                ActiveTimelineId: session.ActiveTimeline.Id,
                PackagePath: session.PackagePath,
                ExternalMedia: session.ExternalMedia,
                CacheScope: GetVisualSearchCacheScope(session));
        });
    }

    private static int CommitMomentMarkers(
        MomentSessionSnapshot snapshot,
        string kind,
        IReadOnlyList<MomentMarkerInput> inputs,
        bool replaceExistingKind,
        string toolName)
    {
        return ProjectHub.RunSerialized(() =>
        {
            var current = GetSession();
            if (!ReferenceEquals(current, snapshot.Session)
                || !string.Equals(current.ActiveTimeline.Id, snapshot.ActiveTimelineId, StringComparison.Ordinal))
            {
                throw new InvalidOperationException(
                    $"{toolName}: active project or timeline changed while analyzing; retry {toolName}.");
            }

            var edit = EditCommands.ReplaceMomentMarkers(
                current,
                kind,
                inputs,
                replaceExisting: replaceExistingKind);
            if (!edit.Ok)
                throw new InvalidOperationException(edit.Error ?? $"{toolName}: failed to write markers.");
            return inputs.Count;
        });
    }

    private static string ResolveTransferPathOrThrow(
        MediaResolver transferResolver,
        MediaManifestEntry entry,
        string mediaRef,
        string actionDescription)
    {
        var state = transferResolver.ExternalState(entry);
        if (state == ExternalMediaState.NotAllowed)
            throw new InvalidOperationException(NotAllowedMessage(mediaRef));
        if (state == ExternalMediaState.TargetChanged)
            throw new InvalidOperationException(TargetChangedMessage(mediaRef));

        var path = transferResolver.ResolvePath(entry);
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
            throw new InvalidOperationException($"Media {mediaRef} is offline; cannot {actionDescription}.");
        return path;
    }

    private static string? ResolveTimelineMediaPath(MediaResolver transferResolver, string mediaRef)
    {
        var entry = transferResolver.Entry(mediaRef);
        if (entry is null)
            return null;
        if (transferResolver.ExternalState(entry) != ExternalMediaState.Allowed)
            return null;
        return transferResolver.ResolvePath(entry);
    }

    private static string ValidateExampleImagePath(string rawPath)
    {
        var normalized = ExternalMediaAccess.Normalize(rawPath)
            ?? throw new InvalidOperationException(
                "find_similar_frames: exampleImagePath must be a fully qualified local path (device namespaces and alternate data streams are not allowed).");

        var ext = Path.GetExtension(normalized);
        if (string.IsNullOrWhiteSpace(ext) || !SupportedExampleImageExtensions.Contains(ext))
            throw new InvalidOperationException(
                $"find_similar_frames: exampleImagePath has unsupported image extension '{ext}'.");

        if (Directory.Exists(normalized))
            throw new InvalidOperationException(
                $"find_similar_frames: exampleImagePath is a directory, not an image file: {normalized}");
        if (!File.Exists(normalized))
            throw new InvalidOperationException(
                $"find_similar_frames: example image file not found: {normalized}");

        // Walk the leaf and every ancestor directory up to the volume root so neither the
        // file nor any redirected/junctioned parent folder traverses a reparse point.
        var root = Path.GetPathRoot(normalized);
        var current = normalized;
        while (!string.IsNullOrEmpty(current)
            && !string.Equals(current, root, StringComparison.OrdinalIgnoreCase))
        {
            if ((File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0)
                throw new InvalidOperationException(
                    "find_similar_frames: exampleImagePath cannot traverse a symbolic link, junction, or reparse point.");
            var parent = Path.GetDirectoryName(current);
            if (string.IsNullOrEmpty(parent) || string.Equals(parent, current, StringComparison.OrdinalIgnoreCase))
                break;
            current = parent;
        }

        return normalized;
    }

    private static void ValidateUnitInterval(double value, string label)
    {
        if (!double.IsFinite(value) || value < 0.0 || value > 1.0)
            throw new InvalidOperationException($"{label} must be between 0 and 1.");
    }

    private static bool IsFadeSubKind(string? subKind)
        => subKind is not null && (
            subKind.Equals("fade", StringComparison.OrdinalIgnoreCase)
            || subKind.Equals("fade_in", StringComparison.OrdinalIgnoreCase)
            || subKind.Equals("fade_out", StringComparison.OrdinalIgnoreCase)
            || subKind.Equals("dissolve", StringComparison.OrdinalIgnoreCase));

    private static List<MomentDetectionItem> FilterAndCapMoments(
        IReadOnlyList<MomentDetectionItem> moments,
        double minScore,
        int? maxResults,
        Func<MomentDetectionItem, bool>? predicate = null)
    {
        IEnumerable<MomentDetectionItem> query = moments.Where(m => double.IsFinite(m.Score) && m.Score >= minScore);
        if (predicate is not null)
            query = query.Where(predicate);

        var list = query.ToList();
        if (maxResults is int cap && list.Count > cap)
        {
            list = list
                .OrderByDescending(m => m.Score)
                .ThenBy(m => m.StartSeconds)
                .Take(cap)
                .ToList();
        }

        return list
            .OrderBy(m => m.StartSeconds)
            .ThenBy(m => m.TrackIndex ?? -1)
            .ThenByDescending(m => m.Score)
            .ToList();
    }

    private static List<Clip> FindPlacedAudioClips(Timeline timeline, string mediaRef)
    {
        var audioClips = FindPlacedClips(timeline, mediaRef, ClipType.audio);
        return audioClips.Count > 0
            ? audioClips
            : FindPlacedClips(timeline, mediaRef, ClipType.video);
    }

    private static List<Clip> FindPlacedClips(Timeline timeline, string mediaRef, params ClipType[] allowedTypes)
    {
        var typeSet = allowedTypes.Length > 0 ? allowedTypes : [ClipType.video];
        return timeline.Tracks
            .SelectMany(t => t.Clips)
            .Where(c => c.Enabled
                && c.DurationFrames > 0
                && typeSet.Contains(c.MediaType)
                && string.Equals(c.MediaRef, mediaRef, StringComparison.Ordinal))
            .OrderBy(c => c.StartFrame)
            .ToList();
    }

    private readonly record struct MappedFrameSpan(int StartFrame, int EndFrame, int PeakFrame);

    private static List<MappedFrameSpan> MapSourceMomentToClips(
        IReadOnlyList<Clip> clips,
        FrameRate rate,
        double startSeconds,
        double endSeconds,
        double peakSeconds)
    {
        var results = new List<MappedFrameSpan>();
        if (clips.Count == 0 || rate.FramesPerSecond <= 0)
            return results;

        var fps = rate.FramesPerSecond;
        var normEnd = Math.Max(startSeconds, endSeconds);
        var normPeak = Math.Clamp(peakSeconds, startSeconds, normEnd);

        foreach (var clip in clips)
        {
            var clipSourceStart = clip.TrimStartFrame / fps;
            var clipSourceEnd = (clip.TrimStartFrame + clip.SourceFramesConsumed) / fps;
            if (clipSourceEnd <= clipSourceStart)
                continue;

            if (normEnd <= startSeconds + 1e-6)
            {
                var frame = clip.TimelineFrameFromSourceSeconds(normPeak, fps);
                if (frame is int f)
                    results.Add(new MappedFrameSpan(f, f, f));
                continue;
            }

            if (normEnd <= clipSourceStart || startSeconds >= clipSourceEnd)
                continue;

            var clampedStart = Math.Max(startSeconds, clipSourceStart);
            var clampedEnd = Math.Min(normEnd, clipSourceEnd);
            var clampedPeak = Math.Clamp(normPeak, clampedStart, clampedEnd);

            var speed = Math.Max(clip.Speed, 0.0001);
            var tlStart = Math.Clamp(
                (int)Math.Round(clip.StartFrame + (clampedStart * fps - clip.TrimStartFrame) / speed, MidpointRounding.AwayFromZero),
                clip.StartFrame,
                clip.EndFrame - 1);
            var tlEnd = Math.Clamp(
                (int)Math.Round(clip.StartFrame + (clampedEnd * fps - clip.TrimStartFrame) / speed, MidpointRounding.AwayFromZero),
                tlStart,
                clip.EndFrame);
            var tlPeak = Math.Clamp(
                (int)Math.Round(clip.StartFrame + (clampedPeak * fps - clip.TrimStartFrame) / speed, MidpointRounding.AwayFromZero),
                tlStart,
                Math.Max(tlStart, tlEnd));

            results.Add(new MappedFrameSpan(tlStart, tlEnd, tlPeak));
        }

        return results
            .GroupBy(s => (s.StartFrame, s.EndFrame))
            .Select(g => g.First())
            .OrderBy(s => s.StartFrame)
            .ThenBy(s => s.EndFrame)
            .ToList();
    }

    private static int SecondsToFrame(FrameRate rate, double seconds)
        => Math.Max(0, (int)Math.Round(rate.FramesForSeconds(Math.Max(0.0, seconds)), MidpointRounding.AwayFromZero));

    private static MomentMarkerInput BuildMomentMarkerInput(
        int startFrame,
        int endFrame,
        string label,
        string kind,
        double score,
        string note)
        => new(
            Frame: Math.Max(0, startFrame),
            Name: label,
            Color: MarkerKinds.DefaultColorFor(kind),
            Note: note,
            Score: Math.Round(Math.Clamp(score, 0.0, 1.0), 4),
            EndFrame: endFrame > startFrame ? endFrame : null);

    private static string BuildMomentNote(string? subKind, double score, string? trackLabel, string? mediaName)
    {
        var parts = new List<string>();
        if (subKind is not null)
            parts.Add(FormatMomentSubKindLabel(subKind));
        parts.Add($"{Math.Round(Math.Clamp(score, 0.0, 1.0) * 100.0):0}%");
        if (!string.IsNullOrWhiteSpace(trackLabel))
            parts.Add($"Track {trackLabel.Trim()}");
        if (!string.IsNullOrWhiteSpace(mediaName))
            parts.Add(mediaName.Trim());
        return string.Join(MarkerCardText.Separator, parts);
    }

    private static string FormatMomentSubKindLabel(string? subKind)
    {
        var key = subKind?.Trim();
        if (string.IsNullOrEmpty(key))
            return "Detected moment";
        return key.ToLowerInvariant() switch
        {
            MomentSubKinds.HardCut => "Hard cut",
            MomentSubKinds.Fade => "Fade",
            MomentSubKinds.FadeIn => "Fade in",
            MomentSubKinds.FadeOut => "Fade out",
            MomentSubKinds.Dissolve => "Dissolve",
            MomentSubKinds.LoudnessJump => "Audio moment",
            MomentSubKinds.VisualMatch => "Visual match",
            _ => HumanizeSubKind(key),
        };
    }

    private static string HumanizeSubKind(string raw)
    {
        var cleaned = raw.Replace('_', ' ').Trim();
        return cleaned.Length == 0
            ? "Detected moment"
            : char.ToUpperInvariant(cleaned[0]) + cleaned[1..];
    }

    private static Dictionary<string, object> FormatMomentRow(
        double startSeconds,
        double endSeconds,
        double peakSeconds,
        int startFrame,
        int endFrame,
        double score,
        string kind,
        string subKind,
        int? trackIndex,
        string? mediaRef,
        string? mediaName,
        string? label)
    {
        var row = new Dictionary<string, object>
        {
            ["startSeconds"] = Math.Round(Math.Max(0.0, startSeconds), 3),
            ["endSeconds"] = Math.Round(Math.Max(Math.Max(0.0, startSeconds), endSeconds), 3),
            ["peakSeconds"] = Math.Round(Math.Max(0.0, peakSeconds), 3),
            ["startFrame"] = startFrame,
            ["endFrame"] = Math.Max(startFrame, endFrame),
            ["score"] = Math.Round(Math.Clamp(score, 0.0, 1.0), 4),
            ["kind"] = kind,
            ["subKind"] = subKind,
        };
        if (trackIndex is int ti)
            row["trackIndex"] = ti;
        if (!string.IsNullOrWhiteSpace(mediaRef))
            row["mediaRef"] = mediaRef;
        if (!string.IsNullOrWhiteSpace(mediaName))
            row["name"] = mediaName;
        if (!string.IsNullOrWhiteSpace(label))
            row["label"] = label;
        return row;
    }

    private sealed class DefaultMomentDetectionBackend : IMomentDetectionBackend
    {
        public static readonly DefaultMomentDetectionBackend Instance = new();

        private readonly object _visualLock = new();
        private VisualSimilarityDetector? _visualDetector;
        private string? _visualCacheRoot;

        public async Task<MomentDetectionOutput> DetectShotCutsAsync(
            ShotCutMcpRequest request,
            CancellationToken cancellationToken = default)
        {
            var detector = new ShotCutDetector();
            var options = new ShotCutDetectionOptions
            {
                Sensitivity = request.Sensitivity,
                Threshold = request.Threshold,
                IncludeFades = request.IncludeFades,
                MinScore = request.MinScore,
                MaxResults = request.MaxResults,
            };

            var detected = request.MediaPath is not null
                ? await detector.DetectAsync(request.MediaPath, request.MediaRef, options, progress: null, cancellationToken)
                    .ConfigureAwait(false)
                : await detector.DetectTimelineAsync(request.Timeline!, request.ResolvePath!, options, progress: null, cancellationToken)
                    .ConfigureAwait(false);

            return MapMomentResult(detected);
        }

        public async Task<MomentDetectionOutput> DetectAudioMomentsAsync(
            AudioMomentMcpRequest request,
            CancellationToken cancellationToken = default)
        {
            var detector = new AudioMomentDetector();
            var options = new AudioMomentDetectionOptions
            {
                TrackIndex = request.TrackIndex,
                PerTrack = request.PerTrack,
                MinScore = request.MinScore,
                MinDurationSeconds = request.MinDurationSeconds,
                MergeGapSeconds = request.MergeGapSeconds,
                MaxResults = request.MaxResults,
            };

            var detected = request.MediaPath is not null
                ? await detector.DetectAsync(request.MediaPath, request.MediaRef, options, progress: null, cancellationToken)
                    .ConfigureAwait(false)
                : await detector.DetectTimelineAsync(
                        request.Timeline!,
                        request.ResolvePath!,
                        options,
                        request.TimelineLookup,
                        progress: null,
                        cancellationToken)
                    .ConfigureAwait(false);

            return MapMomentResult(detected);
        }

        public async Task<MomentDetectionOutput> FindSimilarFramesAsync(
            VisualSimilarityMcpRequest request,
            CancellationToken cancellationToken = default)
        {
            var example = request.ExampleImagePath is not null
                ? VisualSimilarityExample.FromImagePath(request.ExampleImagePath)
                : VisualSimilarityExample.FromMediaTimestamp(request.ExampleMediaPath!, request.ExampleTimeSeconds);

            var options = new VisualSimilarityOptions
            {
                MinScore = request.MinScore,
                SampleFps = request.SampleFps,
                MaxResults = request.MaxResults,
                CacheScope = request.CacheScope,
            };

            var detector = GetVisualDetector();
            var found = await detector.FindSimilarFramesAsync(
                    request.Assets,
                    example,
                    options,
                    progress: null,
                    cancellationToken)
                .ConfigureAwait(false);

            var items = found.Matches
                .Select(m => new MomentDetectionItem(
                    StartSeconds: m.StartSeconds,
                    EndSeconds: m.EndSeconds,
                    PeakSeconds: m.PeakSeconds,
                    Score: m.Score,
                    Kind: MarkerKinds.VisualMatch,
                    SubKind: MomentSubKinds.VisualMatch,
                    TrackIndex: null,
                    MediaRef: m.MediaRef,
                    Label: m.Label))
                .ToList();

            return new MomentDetectionOutput(
                FromCache: found.FromCache,
                DetectorVersion: found.DetectorVersion,
                Moments: items,
                Backend: found.Backend,
                ModelId: found.ModelId,
                Notes: found.Notes);
        }

        private VisualSimilarityDetector GetVisualDetector()
        {
            var cache = new VisualSearchCache();
            lock (_visualLock)
            {
                if (_visualDetector is not null
                    && string.Equals(_visualCacheRoot, cache.RootDirectory, StringComparison.OrdinalIgnoreCase))
                {
                    return _visualDetector;
                }

                _visualDetector?.Dispose();
                _visualCacheRoot = cache.RootDirectory;
                _visualDetector = new VisualSimilarityDetector(cache: cache);
                return _visualDetector;
            }
        }

        private static MomentDetectionOutput MapMomentResult(MomentDetectionResult detected)
        {
            var items = detected.Moments
                .Select(m => new MomentDetectionItem(
                    StartSeconds: m.StartSeconds,
                    EndSeconds: m.EndSeconds,
                    PeakSeconds: m.PeakSeconds,
                    Score: m.Score,
                    Kind: m.Kind.ToWireString(),
                    SubKind: m.SubKind,
                    TrackIndex: m.TrackIndex,
                    MediaRef: null,
                    Label: m.Label))
                .ToList();

            return new MomentDetectionOutput(
                FromCache: detected.FromCache,
                DetectorVersion: detected.DetectorVersion,
                Moments: items,
                Notes: detected.Notes);
        }
    }
}
