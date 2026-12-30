using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media.Imaging;
using Temno.App.Controls.Shared;
using Temno.App.Services;
using Temno.App.Theme;
using Temno.App.ViewModels;
using Temno.App.Views.Editor;
using Temno.Core.Editing;
using Temno.Core.Models;
using Temno.Core.Session;
using Temno.Core.Ui;
using Temno.Media.Analysis;
using Temno.Media.Audio;
using Temno.Media.Playback;
using Temno.Media.Search;
using Temno.Media.Text;
using Windows.Storage.Pickers;

namespace Temno.App.Controls.MediaPanel;

internal enum MomentActionKind
{
    ShotCuts,
    AudioMoments,
    VisualMatch,
}

public sealed partial class MediaLibraryControl
{
    private bool CanDetectMoments(MediaEntryItem item)
        => !item.IsOffline
           && !item.IsBlocked
           && !item.IsGenerating
           && !item.IsGenerationFailed
           && (IsVideoMedia(item) || HasAudioMedia(item));

    private static bool IsVideoMedia(MediaEntryItem item)
        => string.Equals(item.Kind, nameof(ClipType.video), StringComparison.OrdinalIgnoreCase);

    private static bool HasAudioMedia(MediaEntryItem item)
    {
        if (string.Equals(item.Kind, nameof(ClipType.audio), StringComparison.OrdinalIgnoreCase))
            return true;
        if (!IsVideoMedia(item))
            return false;
        var entry = AppSession.Current.Session?.Resolver.Entry(item.Id);
        return entry?.HasAudio != false;
    }

    private MenuFlyoutSubItem BuildDetectMomentsSubMenu(MediaEntryItem item)
    {
        var isVideo = IsVideoMedia(item);
        var hasAudio = HasAudioMedia(item);

        var sub = new MenuFlyoutSubItem { Text = "Detect moments" };

        var shotCuts = new MenuFlyoutItem { Text = "Shot cuts", IsEnabled = isVideo };
        shotCuts.Click += (_, _) => _ = RunMediaMomentDetectionAsync(item, MomentActionKind.ShotCuts);
        sub.Items.Add(shotCuts);

        var audioMoments = new MenuFlyoutItem { Text = "Audio moments", IsEnabled = hasAudio };
        audioMoments.Click += (_, _) => _ = RunMediaMomentDetectionAsync(item, MomentActionKind.AudioMoments);
        sub.Items.Add(audioMoments);

        var similarFrames = new MenuFlyoutItem { Text = "Find similar frames\u2026", IsEnabled = isVideo };
        similarFrames.Click += (_, _) => _ = RunMediaMomentDetectionAsync(item, MomentActionKind.VisualMatch);
        sub.Items.Add(similarFrames);

        return sub;
    }

    private Task RunMediaMomentDetectionAsync(MediaEntryItem item, MomentActionKind action)
        => RunMediaMomentDetectionCoreAsync(item, action, initialTimestampSeconds: null);

    private Task RunMediaMomentDetectionAtTimestampAsync(MediaEntryItem item, double sourceSeconds)
        => RunMediaMomentDetectionCoreAsync(item, MomentActionKind.VisualMatch, initialTimestampSeconds: Math.Max(0, sourceSeconds));

    private async Task RunMediaMomentDetectionCoreAsync(
        MediaEntryItem item,
        MomentActionKind action,
        double? initialTimestampSeconds)
    {
        var session = AppSession.Current.Session;
        if (session is null)
            return;

        var resolvedPath = session.Resolver.ResolvePath(item.Id);
        if (string.IsNullOrWhiteSpace(resolvedPath) || !File.Exists(resolvedPath))
        {
            var reason = item.IsBlocked
                ? "Allow access to this file before detecting moments."
                : "Relink this media file before detecting moments.";
            ShowMediaError("Media unavailable", $"{item.Name} cannot be read. {reason}");
            ReportStatus($"Detect moments unavailable \u00b7 {item.Name}");
            return;
        }

        MomentDetectionUi.FindSimilarRequest? visualRequest = null;
        if (action == MomentActionKind.VisualMatch)
        {
            visualRequest = await MomentDetectionUi.ShowFindSimilarFramesDialogAsync(
                XamlRoot,
                session,
                _playheadFrame,
                targetItem: item,
                targetPath: resolvedPath,
                MainWindowHandle,
                initialTimestampSeconds: initialTimestampSeconds);
            if (visualRequest is null)
                return;
        }

        CancelMediaMomentDetection();
        var targetTimelineId = session.ActiveTimeline.Id;
        var cts = new CancellationTokenSource();
        _momentCts = cts;
        var ct = cts.Token;

        var verb = MomentDetectionUi.ProgressVerb(action);
        ReportStatus($"{verb} \u00b7 {item.Name}");
        BeginMediaBusy(verb, () => cts.Cancel());

        var progress = new Progress<double>(fraction =>
        {
            if (ct.IsCancellationRequested)
                return;
            var label = MomentDetectionUi.FormatProgressLabel(action, fraction);
            DispatcherQueue?.TryEnqueue(() =>
            {
                if (ReferenceEquals(_momentCts, cts) && MediaBusyLabel is not null)
                    MediaBusyLabel.Text = label;
            });
        });

        MomentDetectionUi.MediaRunOutcome outcome;
        try
        {
            outcome = await Task.Run(
                () => MomentDetectionUi.DetectForMediaAsync(resolvedPath, item.Id, action, visualRequest, progress, ct),
                ct).ConfigureAwait(true);
        }
        catch (OperationCanceledException)
        {
            if (ReferenceEquals(_momentCts, cts))
            {
                EndMediaBusy();
                ReportStatus("Moment detection cancelled.");
            }
            return;
        }
        catch (Exception ex)
        {
            if (ReferenceEquals(_momentCts, cts))
            {
                EndMediaBusy();
                ReportStatus("Moment detection failed: " + ex.Message);
                ShowMediaError("Moment detection failed", ex.Message + " Confirm the media is readable and try again.");
            }
            return;
        }
        finally
        {
            if (ReferenceEquals(_momentCts, cts))
            {
                EndMediaBusy();
                _momentCts = null;
            }
            cts.Dispose();
        }

        if (!ReferenceEquals(AppSession.Current.Session, session))
            return;

        var wireKind = MomentDetectionUi.WireKindFor(action);
        var cacheNote = outcome.FromCache ? " (cached)" : "";

        if (outcome.Moments.Count == 0)
        {
            ReportStatus($"No {MomentDetectionUi.PluralLabel(action)} found in {item.Name}{cacheNote}.");
            return;
        }

        var timeline = session.ProjectFile.Timelines
            .FirstOrDefault(t => string.Equals(t.Id, targetTimelineId, StringComparison.Ordinal));
        if (timeline is null)
        {
            ReportStatus($"Found {outcome.Moments.Count} {MomentDetectionUi.CountNoun(action, outcome.Moments.Count)} in {item.Name}{cacheNote}, but the original timeline was removed.");
            return;
        }
        var hasClipsOnTimeline = MomentDetectionUi.HasClipsForMedia(timeline, item.Id);
        if (hasClipsOnTimeline)
        {
            var inputs = MomentDetectionUi.MapMediaMomentsToTimelineInputs(timeline, item.Id, wireKind, outcome.Moments);
            if (inputs.Count == 0)
            {
                ReportStatus(
                    $"Found {outcome.Moments.Count} {MomentDetectionUi.CountNoun(action, outcome.Moments.Count)} in {item.Name}{cacheNote}, " +
                    "but none fell inside the trimmed clip range on the target timeline.");
                return;
            }

            var edit = EditCommands.ReplaceMomentMarkers(
                session,
                wireKind,
                inputs,
                replaceExisting: true,
                timelineId: targetTimelineId);
            if (!edit.Ok)
            {
                ShowMediaError("Could not write markers", edit.Error ?? "Could not add detected markers to the timeline.");
                ReportStatus(edit.Error ?? "Could not write markers");
                return;
            }

            SessionMutated?.Invoke(this, EventArgs.Empty);
            ReportStatus(MomentDetectionUi.FormatCompletedStatus(action, inputs.Count, outcome.FromCache, outcome.FastFallback));
            return;
        }

        var summaryAction = await MomentDetectionUi.ShowUnplacedMomentsSummaryAsync(
            XamlRoot,
            item.Name,
            action,
            outcome,
            timeline.Fps,
            timeline.UsesDropFrame,
            canOpenInSource: true);

        if (summaryAction == MomentDetectionUi.UnplacedSummaryAction.OpenInSource
            && ReferenceEquals(AppSession.Current.Session, session))
        {
            var firstSeconds = outcome.Moments.OrderBy(m => m.StartSeconds).First().StartSeconds;
            OpenSourceAtSecondsRequested?.Invoke(this, new MediaSourceSeekRequest(item, firstSeconds));
            ReportStatus($"Opened {item.Name} at {FormatCompactTime(firstSeconds)} ({outcome.Moments.Count} {MomentDetectionUi.CountNoun(action, outcome.Moments.Count)}).");
            return;
        }

        if (summaryAction == MomentDetectionUi.UnplacedSummaryAction.AddAndMark && ReferenceEquals(AppSession.Current.Session, session))
        {
            var insertTimelineId = session.ActiveTimeline.Id;
            InsertAtPlayheadRequested?.Invoke(this, item);
            var insertTimeline = session.ProjectFile.Timelines
                .FirstOrDefault(t => string.Equals(t.Id, insertTimelineId, StringComparison.Ordinal));
            var inputs = insertTimeline is null
                ? []
                : MomentDetectionUi.MapMediaMomentsToTimelineInputs(insertTimeline, item.Id, wireKind, outcome.Moments);
            if (inputs.Count > 0)
            {
                var edit = EditCommands.ReplaceMomentMarkers(
                    session,
                    wireKind,
                    inputs,
                    replaceExisting: true,
                    timelineId: insertTimelineId);
                if (edit.Ok)
                {
                    SessionMutated?.Invoke(this, EventArgs.Empty);
                    ReportStatus(MomentDetectionUi.FormatCompletedStatus(action, inputs.Count, outcome.FromCache, outcome.FastFallback));
                    return;
                }
            }
        }

        ReportStatus($"Found {outcome.Moments.Count} {MomentDetectionUi.CountNoun(action, outcome.Moments.Count)} in {item.Name}{cacheNote}.");
    }

    private void CancelMediaMomentDetection()
    {
        if (_momentCts is null)
            return;
        try { _momentCts.Cancel(); }
        catch (ObjectDisposedException) { }
        _momentCts = null;
    }
}

/// <summary>
/// Shared off-UI-thread moment detection coordinator, reference-frame picker dialog,
/// and marker-mapping helpers shared across media library and timeline commands.
/// Writes scored markers only — never cuts clips automatically (D-4).
/// </summary>
internal static class MomentDetectionUi
{
    private const double DefaultSimilarityPercent = 75.0;
    private static CancellationTokenSource? _timelineCts;

    public static void CancelTimelineRun()
    {
        if (_timelineCts is { } prior)
        {
            try { prior.Cancel(); }
            catch (ObjectDisposedException) { }
            _timelineCts = null;
        }
    }

    public static Task TryExecuteTimelineCommandAsync(
        EditorCommand command,
        XamlRoot? xamlRoot,
        DispatcherQueue? dispatcherQueue,
        ProjectSession? session,
        int playheadFrame,
        Action flushEdits,
        Action<bool, string?, Action?> setProgress,
        Action<string> setStatus,
        Action onMutated,
        Func<string, string, Task> showError,
        ActivePreviewFrameReference? activePreviewRef = null)
    {
        switch (command)
        {
            case EditorCommand.DetectShotCuts:
                flushEdits();
                return RunTimelineInteractiveAsync(MomentActionKind.ShotCuts, xamlRoot, dispatcherQueue, session, playheadFrame, setProgress, setStatus, onMutated, showError, activePreviewRef);
            case EditorCommand.DetectAudioMoments:
                flushEdits();
                return RunTimelineInteractiveAsync(MomentActionKind.AudioMoments, xamlRoot, dispatcherQueue, session, playheadFrame, setProgress, setStatus, onMutated, showError, activePreviewRef);
            case EditorCommand.FindSimilarFrames:
                flushEdits();
                return RunTimelineInteractiveAsync(MomentActionKind.VisualMatch, xamlRoot, dispatcherQueue, session, playheadFrame, setProgress, setStatus, onMutated, showError, activePreviewRef);
            case EditorCommand.ClearDetectedMarkers:
                flushEdits();
                ClearAllDetectedMarkers(session, setStatus, onMutated);
                return Task.CompletedTask;
            default:
                return Task.CompletedTask;
        }
    }

    private static void ClearAllDetectedMarkers(ProjectSession? session, Action<string> setStatus, Action onMutated)
    {
        if (session is null)
            return;
        var counts = MarkerPalette.CountByKind(session.ActiveTimeline.Markers);
        if (counts.Detected == 0)
        {
            setStatus("No detected markers on this timeline");
            return;
        }

        var removedTotal = 0;
        foreach (var kind in new[] { MarkerKinds.ShotCut, MarkerKinds.AudioMoment, MarkerKinds.VisualMatch })
        {
            var res = EditCommands.ClearMarkersByKind(session, kind, out var removed);
            if (!res.Ok)
            {
                setStatus(res.Error ?? "Could not clear detected markers");
                return;
            }
            removedTotal += removed;
        }

        if (removedTotal > 0)
            onMutated();
        setStatus(removedTotal == 1
            ? "Cleared 1 detected marker"
            : $"Cleared {removedTotal} detected markers");
    }

    private static async Task RunTimelineInteractiveAsync(
        MomentActionKind action,
        XamlRoot? xamlRoot,
        DispatcherQueue? dispatcherQueue,
        ProjectSession? session,
        int playheadFrame,
        Action<bool, string?, Action?> setProgress,
        Action<string> setStatus,
        Action onMutated,
        Func<string, string, Task> showError,
        ActivePreviewFrameReference? activePreviewRef = null)
    {
        if (session is null)
            return;

        var targetTimeline = session.ActiveTimeline;
        var targetTimelineId = targetTimeline.Id;

        FindSimilarRequest? visualRequest = null;
        if (action == MomentActionKind.VisualMatch)
        {
            visualRequest = await ShowFindSimilarFramesDialogAsync(
                xamlRoot,
                session,
                playheadFrame,
                targetItem: null,
                targetPath: null,
                () => WinRT.Interop.WindowNative.GetWindowHandle(
                    App.MainAppWindow ?? throw new InvalidOperationException("No main window is available.")),
                activePreviewRef: activePreviewRef);
            if (visualRequest is null)
                return;
        }

        CancelTimelineRun();
        var cts = new CancellationTokenSource();
        _timelineCts = cts;
        var ct = cts.Token;

        var verb = ProgressVerb(action);
        setStatus(verb);
        setProgress(true, verb, () => cts.Cancel());

        var progress = new Progress<double>(fraction =>
        {
            if (ct.IsCancellationRequested)
                return;
            var label = FormatProgressLabel(action, fraction);
            dispatcherQueue?.TryEnqueue(() =>
            {
                if (ReferenceEquals(_timelineCts, cts))
                {
                    setProgress(true, label, () => cts.Cancel());
                    setStatus(label);
                }
            });
        });

        TimelineRunOutcome outcome;
        try
        {
            outcome = await Task.Run(
                () => RunTimelineDetectionAsync(session, targetTimeline, action, visualRequest, progress, ct),
                ct).ConfigureAwait(true);
        }
        catch (OperationCanceledException)
        {
            if (ReferenceEquals(_timelineCts, cts))
            {
                setProgress(false, null, null);
                setStatus("Moment detection cancelled.");
            }
            return;
        }
        catch (Exception ex)
        {
            if (ReferenceEquals(_timelineCts, cts))
            {
                setProgress(false, null, null);
                setStatus("Moment detection failed: " + ex.Message);
                if (xamlRoot is not null)
                    await showError("Moment detection failed", ex.Message);
            }
            return;
        }
        finally
        {
            if (ReferenceEquals(_timelineCts, cts))
            {
                setProgress(false, null, null);
                _timelineCts = null;
            }
            cts.Dispose();
        }

        if (!ReferenceEquals(AppSession.Current.Session, session))
            return;

        if (!outcome.Ok)
        {
            setStatus(outcome.StatusMessage);
            if (xamlRoot is not null && !string.IsNullOrWhiteSpace(outcome.ErrorMessage))
                await showError(outcome.ErrorTitle ?? "Detect Moments", outcome.ErrorMessage);
            return;
        }

        var liveTargetTimeline = session.ProjectFile.Timelines
            .FirstOrDefault(t => string.Equals(t.Id, targetTimelineId, StringComparison.Ordinal));
        if (liveTargetTimeline is null)
        {
            setStatus("Moment detection finished, but the target timeline was removed.");
            return;
        }

        var inputs = TakePendingInputs(outcome);
        if (inputs.Count > 0)
        {
            var wireKind = WireKindFor(action);
            var edit = EditCommands.ReplaceMomentMarkers(
                session,
                wireKind,
                inputs,
                replaceExisting: true,
                timelineId: targetTimelineId);
            if (!edit.Ok)
            {
                setStatus(edit.Error ?? "Could not add detected markers");
                if (xamlRoot is not null)
                    await showError("Could not add markers", edit.Error ?? "Could not write markers to the target timeline.");
                return;
            }
            onMutated();
        }

        setStatus(outcome.StatusMessage);
    }

    internal sealed record FindSimilarRequest(VisualSimilarityExample Example, double? MinScore, string Summary);

    internal sealed record MediaRunOutcome(
        IReadOnlyList<DetectedMoment> Moments,
        bool FromCache,
        bool FastFallback,
        string? Notes);

    internal sealed record TimelineRunOutcome(
        bool Ok,
        int MarkersWritten,
        bool FromCache,
        bool FastFallback,
        string StatusMessage,
        string? ErrorTitle = null,
        string? ErrorMessage = null,
        IReadOnlyList<MomentMarkerInput>? PendingInputs = null);

    public static string WireKindFor(MomentActionKind action) => action switch
    {
        MomentActionKind.ShotCuts => MarkerKinds.ShotCut,
        MomentActionKind.AudioMoments => MarkerKinds.AudioMoment,
        MomentActionKind.VisualMatch => MarkerKinds.VisualMatch,
        _ => MarkerKinds.ShotCut,
    };

    public static string ProgressVerb(MomentActionKind action) => action switch
    {
        MomentActionKind.ShotCuts => "Detecting shot cuts\u2026",
        MomentActionKind.AudioMoments => "Detecting audio moments\u2026",
        MomentActionKind.VisualMatch => "Finding similar frames\u2026",
        _ => "Detecting moments\u2026",
    };

    public static string FormatProgressLabel(MomentActionKind action, double fraction)
    {
        var baseVerb = action switch
        {
            MomentActionKind.ShotCuts => "Shot cuts",
            MomentActionKind.AudioMoments => "Audio moments",
            MomentActionKind.VisualMatch => "Similar frames",
            _ => "Detecting",
        };
        if (!double.IsFinite(fraction) || fraction <= 0)
            return baseVerb + "\u2026";
        var pct = (int)Math.Round(Math.Clamp(fraction, 0.0, 1.0) * 100.0);
        return $"{baseVerb} {pct}%";
    }

    public static string PluralLabel(MomentActionKind action) => action switch
    {
        MomentActionKind.ShotCuts => "shot cuts",
        MomentActionKind.AudioMoments => "audio moments",
        MomentActionKind.VisualMatch => "similar frames",
        _ => "moments",
    };

    public static string CountNoun(MomentActionKind action, int count) => action switch
    {
        MomentActionKind.ShotCuts => count == 1 ? "shot cut" : "shot cuts",
        MomentActionKind.AudioMoments => count == 1 ? "audio moment" : "audio moments",
        MomentActionKind.VisualMatch => count == 1 ? "visual match" : "visual matches",
        _ => count == 1 ? "moment" : "moments",
    };

    public static string FormatCompletedStatus(MomentActionKind action, int markerCount, bool fromCache, bool fastFallback)
    {
        var cacheText = fromCache ? " (cached)" : "";
        var modeText = fastFallback ? " \u00b7 fast visual match" : "";
        var noun = CountNoun(action, markerCount);
        var markerWord = markerCount == 1 ? "marker" : "markers";
        return $"Detected {markerCount} {noun}{cacheText}{modeText} \u00b7 {markerCount} {markerWord} added";
    }

    public static bool HasClipsForMedia(Timeline timeline, string mediaRef)
        => timeline.Tracks.Any(t => t.Clips.Any(c => string.Equals(c.MediaRef, mediaRef, StringComparison.Ordinal)));

    public static async Task<MediaRunOutcome> DetectForMediaAsync(
        string mediaPath,
        string mediaRef,
        MomentActionKind action,
        FindSimilarRequest? visualRequest,
        IProgress<double>? progress,
        CancellationToken ct)
    {
        switch (action)
        {
            case MomentActionKind.ShotCuts:
            {
                var detector = new ShotCutDetector();
                var result = await detector.DetectAsync(
                    mediaPath,
                    mediaRef,
                    new ShotCutDetectionOptions(),
                    progress,
                    ct).ConfigureAwait(false);
                return new MediaRunOutcome(result.Moments, result.FromCache, FastFallback: false, result.Notes);
            }
            case MomentActionKind.AudioMoments:
            {
                var detector = new AudioMomentDetector();
                var result = await detector.DetectAsync(
                    mediaPath,
                    mediaRef,
                    new AudioMomentDetectionOptions(),
                    progress,
                    ct).ConfigureAwait(false);
                return new MediaRunOutcome(result.Moments, result.FromCache, FastFallback: false, result.Notes);
            }
            case MomentActionKind.VisualMatch:
            {
                if (visualRequest is null)
                    throw new InvalidOperationException("No reference frame was provided.");
                using var detector = new VisualSimilarityDetector();
                var options = new VisualSimilarityOptions { MinScore = visualRequest.MinScore };
                var result = await detector.FindSimilarFramesAsync(
                    mediaPath,
                    visualRequest.Example,
                    mediaRef,
                    options,
                    progress,
                    ct).ConfigureAwait(false);
                var moments = result.Matches
                    .Select(m => new DetectedMoment(
                        m.StartSeconds,
                        m.EndSeconds,
                        m.PeakSeconds,
                        m.Score,
                        MomentKind.VisualMatch,
                        MomentSubKinds.VisualMatch,
                        TrackIndex: null,
                        Label: m.Label))
                    .ToList();
                var fastFallback = string.Equals(
                    result.Backend,
                    VisualSimilarityBackends.PerceptualHashFallback,
                    StringComparison.OrdinalIgnoreCase);
                return new MediaRunOutcome(moments, result.FromCache, fastFallback, result.Notes);
            }
            default:
                throw new ArgumentOutOfRangeException(nameof(action));
        }
    }

    public static async Task<TimelineRunOutcome> RunTimelineDetectionAsync(
        ProjectSession session,
        Timeline targetTimeline,
        MomentActionKind action,
        FindSimilarRequest? visualRequest,
        IProgress<double>? progress,
        CancellationToken ct)
    {
        var timeline = targetTimeline;
        var fps = timeline.Rate.FramesPerSecond;
        if (timeline.TotalFrames <= 0)
        {
            return new TimelineRunOutcome(
                Ok: false,
                MarkersWritten: 0,
                FromCache: false,
                FastFallback: false,
                StatusMessage: "Add clips to the timeline before detecting moments.",
                ErrorTitle: "Timeline is empty",
                ErrorMessage: "Place video or audio clips on the active timeline, then run Detect Moments again.");
        }

        switch (action)
        {
            case MomentActionKind.ShotCuts:
            {
                var detector = new ShotCutDetector();
                var result = await detector.DetectTimelineAsync(
                    timeline,
                    session.Resolver.ResolvePath,
                    new ShotCutDetectionOptions(),
                    progress,
                    ct).ConfigureAwait(false);
                var inputs = MapTimelineSecondsToInputs(fps, MarkerKinds.ShotCut, result.Moments);
                return new TimelineRunOutcome(
                    Ok: true,
                    MarkersWritten: inputs.Count,
                    FromCache: result.FromCache,
                    FastFallback: false,
                    StatusMessage: inputs.Count == 0
                        ? $"No shot cuts found on {timeline.Name}{(result.FromCache ? " (cached)" : "")}."
                        : FormatCompletedStatus(action, inputs.Count, result.FromCache, fastFallback: false))
                {
                    PendingInputs = inputs,
                };
            }
            case MomentActionKind.AudioMoments:
            {
                var detector = new AudioMomentDetector();
                var result = await detector.DetectTimelineAsync(
                    timeline,
                    session.Resolver.ResolvePath,
                    new AudioMomentDetectionOptions { PerTrack = true },
                    SessionTimelineLookup.For(session),
                    progress,
                    ct).ConfigureAwait(false);
                var inputs = MapTimelineSecondsToInputs(fps, MarkerKinds.AudioMoment, result.Moments);
                return new TimelineRunOutcome(
                    Ok: true,
                    MarkersWritten: inputs.Count,
                    FromCache: result.FromCache,
                    FastFallback: false,
                    StatusMessage: inputs.Count == 0
                        ? $"No audio moments found on {timeline.Name}{(result.FromCache ? " (cached)" : "")}."
                        : FormatCompletedStatus(action, inputs.Count, result.FromCache, fastFallback: false))
                {
                    PendingInputs = inputs,
                };
            }
            case MomentActionKind.VisualMatch:
            {
                if (visualRequest is null)
                {
                    return new TimelineRunOutcome(
                        Ok: false,
                        MarkersWritten: 0,
                        FromCache: false,
                        FastFallback: false,
                        StatusMessage: "No reference frame selected.");
                }

                var assets = CollectTimelineVisualAssets(session, timeline);
                if (assets.Count == 0)
                {
                    return new TimelineRunOutcome(
                        Ok: false,
                        MarkersWritten: 0,
                        FromCache: false,
                        FastFallback: false,
                        StatusMessage: "No readable video clips on the active timeline.",
                        ErrorTitle: "No visual clips found",
                        ErrorMessage: "Place a readable video clip on the timeline before searching for similar frames.");
                }

                using var detector = new VisualSimilarityDetector();
                var options = new VisualSimilarityOptions { MinScore = visualRequest.MinScore };
                var result = await detector.FindSimilarFramesAsync(
                    assets,
                    visualRequest.Example,
                    options,
                    progress,
                    ct).ConfigureAwait(false);

                var inputs = new List<MomentMarkerInput>();
                foreach (var group in result.Matches.GroupBy(m => m.MediaRef, StringComparer.Ordinal))
                {
                    var moments = group.Select(m => new DetectedMoment(
                        m.StartSeconds,
                        m.EndSeconds,
                        m.PeakSeconds,
                        m.Score,
                        MomentKind.VisualMatch,
                        MomentSubKinds.VisualMatch,
                        TrackIndex: null,
                        Label: m.Label)).ToList();
                    inputs.AddRange(MapMediaMomentsToTimelineInputs(timeline, group.Key, MarkerKinds.VisualMatch, moments));
                }
                inputs.Sort((a, b) => a.Frame.CompareTo(b.Frame));

                var fastFallback = string.Equals(
                    result.Backend,
                    VisualSimilarityBackends.PerceptualHashFallback,
                    StringComparison.OrdinalIgnoreCase);

                return new TimelineRunOutcome(
                    Ok: true,
                    MarkersWritten: inputs.Count,
                    FromCache: result.FromCache,
                    FastFallback: fastFallback,
                    StatusMessage: inputs.Count == 0
                        ? $"No similar frames found on {timeline.Name}{(result.FromCache ? " (cached)" : "")}."
                        : FormatCompletedStatus(action, inputs.Count, result.FromCache, fastFallback))
                {
                    PendingInputs = inputs,
                };
            }
            default:
                throw new ArgumentOutOfRangeException(nameof(action));
        }
    }

    internal static IReadOnlyList<MomentMarkerInput> TakePendingInputs(TimelineRunOutcome outcome)
        => outcome.PendingInputs ?? [];

    private sealed record PlayheadReference(string MediaRef, string MediaName, string MediaPath, double SourceSeconds, int PlayheadFrame);

    private static PlayheadReference? ResolvePlayheadReference(ProjectSession session, int playheadFrame)
    {
        var timeline = session.ActiveTimeline;
        var layers = TimelineFrameResolver.Resolve(timeline, Math.Max(0, playheadFrame), session.Resolver);
        for (var i = layers.Count - 1; i >= 0; i--)
        {
            var layer = layers[i];
            if (layer.MediaType is not (ClipType.video or ClipType.image))
                continue;
            if (string.IsNullOrWhiteSpace(layer.MediaPath) || !File.Exists(layer.MediaPath))
                continue;
            var entry = session.Resolver.Entry(layer.MediaRef);
            var name = string.IsNullOrWhiteSpace(entry?.Name) ? layer.MediaRef : entry!.Name;
            return new PlayheadReference(layer.MediaRef, name, layer.MediaPath, Math.Max(0, layer.SourceSeconds), Math.Max(0, playheadFrame));
        }
        return null;
    }

    private static IReadOnlyList<VisualSearchAsset> CollectTimelineVisualAssets(ProjectSession session, Timeline timeline)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var assets = new List<VisualSearchAsset>();
        foreach (var track in timeline.Tracks)
        {
            if (track.Type == ClipType.audio)
                continue;
            foreach (var clip in track.Clips)
            {
                if (clip.MediaType != ClipType.video || string.IsNullOrWhiteSpace(clip.MediaRef))
                    continue;
                if (!seen.Add(clip.MediaRef))
                    continue;
                var entry = session.Resolver.Entry(clip.MediaRef);
                if (entry is null)
                    continue;
                var path = session.Resolver.ResolvePath(entry);
                if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
                    continue;
                assets.Add(new VisualSearchAsset(
                    entry.Id,
                    string.IsNullOrWhiteSpace(entry.Name) ? entry.Id : entry.Name,
                    entry.Type,
                    path,
                    entry.Duration));
            }
        }
        return assets;
    }

    public static List<MomentMarkerInput> MapMediaMomentsToTimelineInputs(
        Timeline timeline,
        string mediaRef,
        string wireKind,
        IReadOnlyList<DetectedMoment> moments)
    {
        var fps = timeline.Rate.FramesPerSecond;
        // The wire default name, as the MCP writer stores it, so the marker follows the kind colour.
        var color = MarkerKinds.DefaultColorFor(wireKind);
        var results = new List<MomentMarkerInput>();

        foreach (var track in timeline.Tracks)
        {
            foreach (var clip in track.Clips)
            {
                if (!string.Equals(clip.MediaRef, mediaRef, StringComparison.Ordinal))
                    continue;
                if (clip.DurationFrames <= 0)
                    continue;

                foreach (var moment in moments)
                {
                    var anchorSeconds = moment.Kind == MomentKind.ShotCut ? moment.PeakSeconds : moment.StartSeconds;
                    var startFrame = clip.TimelineFrameFromSourceSeconds(anchorSeconds, fps);
                    if (startFrame is not int frame)
                    {
                        startFrame = clip.TimelineFrameFromSourceSeconds(moment.PeakSeconds, fps);
                        if (startFrame is not int fallback)
                            continue;
                        frame = fallback;
                    }

                    int? endFrame = null;
                    if (moment.EndSeconds > moment.StartSeconds + 0.05)
                    {
                        var mappedEnd = clip.TimelineFrameFromSourceSeconds(moment.EndSeconds, fps)
                            ?? Math.Min(clip.EndFrame, frame + (int)Math.Round((moment.EndSeconds - moment.StartSeconds) * fps / Math.Max(clip.Speed, 0.0001)));
                        if (mappedEnd > frame)
                            endFrame = mappedEnd;
                    }

                    results.Add(new MomentMarkerInput(
                        Frame: Math.Max(0, frame),
                        Name: FormatMarkerName(moment),
                        Color: color,
                        Note: FormatMarkerNote(moment),
                        Score: Math.Clamp(moment.Score, 0.0, 1.0),
                        EndFrame: endFrame));
                }
            }
        }

        results.Sort((a, b) => a.Frame.CompareTo(b.Frame));
        return results;
    }

    public static List<MomentMarkerInput> MapTimelineSecondsToInputs(
        double fps,
        string wireKind,
        IReadOnlyList<DetectedMoment> moments)
    {
        // The wire default name, as the MCP writer stores it, so the marker follows the kind colour.
        var color = MarkerKinds.DefaultColorFor(wireKind);
        var results = new List<MomentMarkerInput>(moments.Count);
        foreach (var moment in moments)
        {
            var anchorSeconds = moment.Kind == MomentKind.ShotCut ? moment.PeakSeconds : moment.StartSeconds;
            var frame = Math.Max(0, (int)Math.Round(anchorSeconds * fps, MidpointRounding.AwayFromZero));
            int? endFrame = null;
            if (moment.EndSeconds > moment.StartSeconds + 0.05)
            {
                var end = Math.Max(0, (int)Math.Round(moment.EndSeconds * fps, MidpointRounding.AwayFromZero));
                if (end > frame)
                    endFrame = end;
            }
            results.Add(new MomentMarkerInput(
                Frame: frame,
                Name: FormatMarkerName(moment),
                Color: color,
                Note: FormatMarkerNote(moment),
                Score: Math.Clamp(moment.Score, 0.0, 1.0),
                EndFrame: endFrame));
        }
        results.Sort((a, b) => a.Frame.CompareTo(b.Frame));
        return results;
    }

    private static string FormatMarkerName(DetectedMoment moment)
    {
        if (moment.Kind == MomentKind.AudioMoment)
            return MarkerCardText.AudioMomentName(moment.TrackIndex is int track ? $"A{track + 1}" : null);

        if (!string.IsNullOrWhiteSpace(moment.Label))
            return moment.Label.Trim();

        return moment.Kind switch
        {
            MomentKind.ShotCut => MomentSubKinds.IsFade(moment.SubKind) ? "Fade / Dissolve" : "Shot cut",
            MomentKind.VisualMatch => "Visual match",
            _ => "Detected moment",
        };
    }

    private static string? FormatMarkerNote(DetectedMoment moment)
    {
        var parts = new List<string>();
        if (moment.Kind == MomentKind.ShotCut && MomentSubKinds.IsFade(moment.SubKind))
            parts.Add("Transition");
        else if (moment.Kind == MomentKind.AudioMoment && moment.TrackIndex is int ti)
            parts.Add($"Audio track {ti + 1}");

        var duration = moment.EndSeconds - moment.StartSeconds;
        if (duration >= 0.1)
            parts.Add($"{duration:0.0} s");

        return parts.Count == 0 ? null : string.Join(" \u00b7 ", parts);
    }

    public static async Task<FindSimilarRequest?> ShowFindSimilarFramesDialogAsync(
        XamlRoot? xamlRoot,
        ProjectSession session,
        int playheadFrame,
        MediaEntryItem? targetItem,
        string? targetPath,
        Func<nint> getWindowHandle,
        double? initialTimestampSeconds = null,
        ActivePreviewFrameReference? activePreviewRef = null)
    {
        if (xamlRoot is null)
            return null;

        var timeline = session.ActiveTimeline;
        var playheadRef = ResolvePlayheadReference(session, playheadFrame);
        var sourceRef = activePreviewRef is { IsSourceMonitor: true } && File.Exists(activePreviewRef.MediaPath)
            ? activePreviewRef
            : null;
        var defaultClipSeconds = initialTimestampSeconds is double initSec
            ? Math.Max(0, initSec)
            : playheadRef is not null && targetItem is not null
                && string.Equals(playheadRef.MediaRef, targetItem.Id, StringComparison.Ordinal)
                    ? playheadRef.SourceSeconds
                    : 0.0;
        var canUseTimestamp = targetItem is not null && !string.IsNullOrWhiteSpace(targetPath);

        // The choice names the source; the preview under it shows the frame and says where it is from.
        var modeCombo = new ComboBox
        {
            HorizontalAlignment = HorizontalAlignment.Stretch,
            FontSize = AppTheme.FontSize.SmMd,
        };
        AutomationProperties.SetName(modeCombo, "Reference frame source");
        ToolTipService.SetToolTip(modeCombo, "Choose which frame to match across the media");

        var modeTags = new List<string>();
        if (sourceRef is not null)
        {
            modeCombo.Items.Add("Frame in Source monitor");
            modeTags.Add("source");
        }
        modeCombo.Items.Add("Frame at the playhead");
        modeTags.Add("playhead");
        if (canUseTimestamp)
        {
            modeCombo.Items.Add($"Frame at a time in {targetItem!.Name}");
            modeTags.Add("timestamp");
        }
        modeCombo.Items.Add("Reference image file\u2026");
        modeTags.Add("image");

        if (initialTimestampSeconds.HasValue && canUseTimestamp)
            modeCombo.SelectedIndex = modeTags.IndexOf("timestamp");
        else if (sourceRef is not null)
            modeCombo.SelectedIndex = modeTags.IndexOf("source");
        else if (playheadRef is not null)
            modeCombo.SelectedIndex = modeTags.IndexOf("playhead");
        else if (canUseTimestamp)
            modeCombo.SelectedIndex = modeTags.IndexOf("timestamp");
        else
            modeCombo.SelectedIndex = modeTags.Count - 1;

        var maxDuration = Math.Max(1.0, targetItem?.DurationSeconds ?? 3600.0);
        var timeField = new UnitNumberField
        {
            Spec = new UnitFieldSpec
            {
                Unit = "s",
                Minimum = 0,
                Maximum = maxDuration,
                Step = 0.5,
                UnitsPerPixel = 0.1,
                Default = Math.Clamp(defaultClipSeconds, 0, maxDuration),
            },
            Value = Math.Clamp(defaultClipSeconds, 0, maxDuration),
        };
        AutomationProperties.SetName(timeField, "Reference timestamp in seconds");
        ToolTipService.SetToolTip(timeField, "Time in this clip to sample the reference frame");
        var timeRow = new EditorRow
        {
            Label = "Time",
            LabelHelp = "Seconds from the start of the clip to use as the example frame.",
            RowContent = timeField,
            CanReset = timeField.DiffersFromDefault,
        };
        timeRow.ResetRequested += (_, _) => timeField.ResetToDefault();

        string? pickedImagePath = null;
        var imagePathText = new TextBlock
        {
            Text = "No image chosen",
            FontSize = AppTheme.FontSize.SmMd,
            Foreground = AppTheme.Text.TertiaryBrush,
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis,
        };
        var browseBtn = new Button
        {
            Content = "Choose image\u2026",
            FontSize = AppTheme.FontSize.Sm,
            Padding = AppTheme.Padding.Control,
        };
        AutomationProperties.SetName(browseBtn, "Choose reference image file");
        ToolTipService.SetToolTip(browseBtn, "Select a PNG, JPG, or WebP frame image to match");

        var imagePickerGrid = new Grid { ColumnSpacing = AppTheme.Spacing.SmMd };
        imagePickerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        imagePickerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        Grid.SetColumn(imagePathText, 0);
        Grid.SetColumn(browseBtn, 1);
        imagePickerGrid.Children.Add(imagePathText);
        imagePickerGrid.Children.Add(browseBtn);

        var imageRow = new EditorRow
        {
            Label = "Image",
            LabelHelp = "Pick an example still image to find visually similar moments.",
            RowContent = imagePickerGrid,
        };

        var minMatchField = new UnitNumberField
        {
            Spec = new UnitFieldSpec
            {
                Unit = "%",
                Minimum = 25,
                Maximum = 99,
                Step = 1,
                UnitsPerPixel = 0.5,
                Default = DefaultSimilarityPercent,
            },
            Value = DefaultSimilarityPercent,
        };
        AutomationProperties.SetName(minMatchField, "Minimum visual match percentage");
        ToolTipService.SetToolTip(minMatchField, "Higher values require closer visual matches. Reset uses the automatic default.");
        var minMatchRow = new EditorRow
        {
            Label = "Min match",
            LabelHelp = "Minimum similarity score for returned matches. Leave at default for automatic tuning.",
            RowContent = minMatchField,
            CanReset = minMatchField.DiffersFromDefault,
        };
        minMatchField.ValueChanged += (_, _) => minMatchRow.CanReset = minMatchField.DiffersFromDefault;
        minMatchRow.ResetRequested += (_, _) => minMatchField.ResetToDefault();

        var sourceRow = new EditorRow
        {
            Label = "Reference",
            LabelHelp = "Where to sample the example frame to match.",
            RowContent = modeCombo,
        };

        // The reference frame itself, under the rows that choose it and aligned with their values.
        var previewImage = new Image { Stretch = Microsoft.UI.Xaml.Media.Stretch.Uniform };
        var previewStatus = new TextBlock
        {
            FontSize = AppTheme.FontSize.Sm,
            Foreground = AppTheme.Text.TertiaryBrush,
            TextAlignment = Microsoft.UI.Xaml.TextAlignment.Center,
            TextWrapping = TextWrapping.WrapWholeWords,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = AppTheme.Padding.Md,
        };
        var previewRing = new ProgressRing
        {
            Width = AppTheme.IconSize.SmMd,
            Height = AppTheme.IconSize.SmMd,
            IsActive = false,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
        };
        var previewFrame = new Grid
        {
            Width = AppTheme.Marker.ReferencePreviewWidth,
            Height = AppTheme.Marker.ReferencePreviewHeight,
            HorizontalAlignment = HorizontalAlignment.Left,
            Background = AppTheme.Background.BaseBrush,
            BorderBrush = AppTheme.Border.SubtleBrush,
            BorderThickness = new Thickness(AppTheme.BorderWidth.Thin),
            CornerRadius = AppTheme.CornerRadius.Sm,
        };
        previewFrame.Children.Add(previewImage);
        previewFrame.Children.Add(previewStatus);
        previewFrame.Children.Add(previewRing);
        AutomationProperties.SetName(previewFrame, "Reference frame preview");
        var previewCaption = new TextBlock
        {
            FontSize = AppTheme.FontSize.Xs,
            Foreground = AppTheme.Text.TertiaryBrush,
            TextTrimming = TextTrimming.CharacterEllipsis,
            MaxLines = 1,
        };
        var previewStack = new StackPanel { Spacing = AppTheme.Spacing.Xs };
        previewStack.Children.Add(previewFrame);
        previewStack.Children.Add(previewCaption);
        var previewRow = new Grid
        {
            ColumnSpacing = AppTheme.Spacing.SmMd,
            Padding = AppTheme.Padding.VXs,
        };
        previewRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(EditorRow.LabelColumnWidth) });
        previewRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        Grid.SetColumn(previewStack, 1);
        previewRow.Children.Add(previewStack);

        var hintText = new TextBlock
        {
            FontSize = AppTheme.FontSize.Sm,
            Foreground = AppTheme.Text.TertiaryBrush,
            TextWrapping = TextWrapping.WrapWholeWords,
        };

        var divider = new Border
        {
            Height = AppTheme.BorderWidth.Thin,
            Background = AppTheme.Border.DividerBrush,
            Margin = AppTheme.Padding.VXs,
        };

        var content = new StackPanel
        {
            Spacing = AppTheme.Spacing.Xxs,
            MinWidth = AppTheme.ComponentSize.DialogMinContentWidth,
        };
        content.Children.Add(sourceRow);
        content.Children.Add(timeRow);
        content.Children.Add(imageRow);
        content.Children.Add(previewRow);
        content.Children.Add(divider);
        content.Children.Add(minMatchRow);
        content.Children.Add(hintText);

        var dialog = AppDialog.Create(xamlRoot);
        dialog.Title = targetItem is not null ? $"Find similar frames \u00b7 {targetItem.Name}" : "Find similar frames";
        dialog.Content = content;
        dialog.PrimaryButtonText = "Find matches";
        dialog.CloseButtonText = "Cancel";
        dialog.DefaultButton = ContentDialogButton.Primary;

        using var previewCts = new CancellationTokenSource();
        var previewGeneration = 0;
        var dispatcher = DispatcherQueue.GetForCurrentThread();
        DispatcherQueueTimer? timeDebounce = null;

        string SelectedMode()
            => modeCombo.SelectedIndex >= 0 && modeCombo.SelectedIndex < modeTags.Count
                ? modeTags[modeCombo.SelectedIndex]
                : "playhead";

        void ShowPreviewMessage(string message)
        {
            previewRow.Visibility = Visibility.Visible;
            previewImage.Source = null;
            previewRing.IsActive = false;
            previewStatus.Text = message;
            previewStatus.Visibility = Visibility.Visible;
        }

        // With no frame to show, the preview row folds away; the hint under the rows says what is missing.
        void HidePreview()
        {
            previewGeneration++;
            previewRow.Visibility = Visibility.Collapsed;
            previewImage.Source = null;
            previewRing.IsActive = false;
            previewCaption.Text = "";
        }

        async Task LoadVideoPreviewAsync(string path, double seconds, string caption)
        {
            var generation = ++previewGeneration;
            previewRow.Visibility = Visibility.Visible;
            previewCaption.Text = caption;
            previewImage.Source = null;
            previewStatus.Visibility = Visibility.Collapsed;
            previewRing.IsActive = true;
            try
            {
                var frame = await Task.Run(
                    () => new Temno.Media.FfmpegFrameSource().GetPreviewFrameAsync(path, seconds, ReferencePreviewMaxDimension, previewCts.Token),
                    previewCts.Token).ConfigureAwait(true);
                using (frame)
                {
                    if (generation != previewGeneration)
                        return;
                    var bgra = new byte[checked(frame.Width * frame.Height * 4)];
                    var written = CaptionPreview.ToPremultipliedBgra(frame, bgra);
                    var bitmap = new WriteableBitmap(frame.Width, frame.Height);
                    using (var stream = System.Runtime.InteropServices.WindowsRuntime.WindowsRuntimeBufferExtensions.AsStream(bitmap.PixelBuffer))
                        stream.Write(bgra, 0, Math.Min(written, (int)bitmap.PixelBuffer.Capacity));
                    bitmap.Invalidate();
                    previewImage.Source = bitmap;
                    previewRing.IsActive = false;
                }
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception)
            {
                if (generation == previewGeneration)
                    ShowPreviewMessage("This frame could not be read.");
            }
        }

        async Task LoadImagePreviewAsync(string path)
        {
            var generation = ++previewGeneration;
            previewRow.Visibility = Visibility.Visible;
            previewCaption.Text = Path.GetFileName(path);
            previewStatus.Visibility = Visibility.Collapsed;
            previewRing.IsActive = true;
            try
            {
                var bitmap = new BitmapImage { DecodePixelWidth = ReferencePreviewMaxDimension };
                using var stream = File.OpenRead(path).AsRandomAccessStream();
                await bitmap.SetSourceAsync(stream);
                if (generation != previewGeneration)
                    return;
                previewImage.Source = bitmap;
                previewRing.IsActive = false;
            }
            catch (Exception)
            {
                if (generation == previewGeneration)
                    ShowPreviewMessage("This image could not be read.");
            }
        }

        void RefreshPreview()
        {
            switch (SelectedMode())
            {
                case "source" when sourceRef is not null:
                    _ = LoadVideoPreviewAsync(
                        sourceRef.MediaPath,
                        sourceRef.SourceSeconds,
                        $"{sourceRef.MediaName} \u00b7 {TimelineGeometry.FormatTimecodeFull(sourceRef.PlayheadFrame, timeline.Fps, timeline.UsesDropFrame)}");
                    break;
                case "playhead" when playheadRef is not null:
                    _ = LoadVideoPreviewAsync(
                        playheadRef.MediaPath,
                        playheadRef.SourceSeconds,
                        $"{playheadRef.MediaName} \u00b7 {TimelineGeometry.FormatTimecodeFull(playheadRef.PlayheadFrame, timeline.Fps, timeline.UsesDropFrame)}");
                    break;
                case "playhead":
                    HidePreview();
                    break;
                case "timestamp" when canUseTimestamp && File.Exists(targetPath):
                    _ = LoadVideoPreviewAsync(
                        targetPath!,
                        Math.Max(0, timeField.Value),
                        $"{targetItem!.Name} \u00b7 {timeField.Value:0.0} s");
                    break;
                case "image" when !string.IsNullOrWhiteSpace(pickedImagePath) && File.Exists(pickedImagePath):
                    _ = LoadImagePreviewAsync(pickedImagePath);
                    break;
                default:
                    HidePreview();
                    break;
            }
        }

        void SyncModeUi()
        {
            var mode = SelectedMode();
            timeRow.Visibility = mode == "timestamp" ? Visibility.Visible : Visibility.Collapsed;
            imageRow.Visibility = mode == "image" ? Visibility.Visible : Visibility.Collapsed;
            var ready = mode switch
            {
                "source" => sourceRef is not null && File.Exists(sourceRef.MediaPath),
                "playhead" => playheadRef is not null,
                "timestamp" => !string.IsNullOrWhiteSpace(targetPath) && File.Exists(targetPath),
                "image" => !string.IsNullOrWhiteSpace(pickedImagePath) && File.Exists(pickedImagePath),
                _ => false,
            };
            dialog.IsPrimaryButtonEnabled = ready;
            // The hint says why Find matches is unavailable, or what it will do.
            hintText.Text = ready
                ? "Adds a scored marker at each match on the active timeline. Nothing is cut."
                : mode switch
                {
                    "playhead" => "Move the playhead over a video clip, or choose another reference.",
                    "image" => "Choose an image to match against the video.",
                    _ => "This media cannot be read. Relink it, or choose another reference.",
                };
            hintText.Foreground = ready ? AppTheme.Text.TertiaryBrush : AppTheme.Text.SecondaryBrush;
            RefreshPreview();
        }

        timeField.ValueChanged += (_, _) =>
        {
            timeRow.CanReset = timeField.DiffersFromDefault;
            if (dispatcher is null)
                return;
            timeDebounce ??= dispatcher.CreateTimer();
            timeDebounce.Interval = ReferencePreviewDebounce;
            timeDebounce.IsRepeating = false;
            timeDebounce.Tick -= OnTimeDebounce;
            timeDebounce.Tick += OnTimeDebounce;
            timeDebounce.Start();
        };
        void OnTimeDebounce(DispatcherQueueTimer sender, object args)
        {
            if (SelectedMode() == "timestamp")
                RefreshPreview();
        }

        modeCombo.SelectionChanged += (_, _) => SyncModeUi();
        browseBtn.Click += async (_, _) =>
        {
            try
            {
                var picker = new FileOpenPicker
                {
                    ViewMode = PickerViewMode.Thumbnail,
                    SuggestedStartLocation = PickerLocationId.PicturesLibrary,
                };
                picker.FileTypeFilter.Add(".png");
                picker.FileTypeFilter.Add(".jpg");
                picker.FileTypeFilter.Add(".jpeg");
                picker.FileTypeFilter.Add(".webp");
                picker.FileTypeFilter.Add(".bmp");
                WinRT.Interop.InitializeWithWindow.Initialize(picker, getWindowHandle());

                var file = await picker.PickSingleFileAsync();
                if (file is null)
                    return;
                pickedImagePath = file.Path;
                imagePathText.Text = Path.GetFileName(file.Path);
                imagePathText.Foreground = AppTheme.Text.PrimaryBrush;
                ToolTipService.SetToolTip(imagePathText, file.Path);
                SyncModeUi();
            }
            catch
            {
                // Ignore picker cancellation or transient dialog failure.
            }
        };

        SyncModeUi();

        ContentDialogResult result;
        try
        {
            result = await dialog.ShowAsync();
        }
        finally
        {
            timeDebounce?.Stop();
            previewCts.Cancel();
        }
        if (result != ContentDialogResult.Primary)
            return null;

        double? minScore = minMatchField.DiffersFromDefault
            ? Math.Clamp(minMatchField.Value / 100.0, 0.0, 1.0)
            : null;

        return SelectedMode() switch
        {
            "source" when sourceRef is not null => new FindSimilarRequest(
                VisualSimilarityExample.FromMediaTimestamp(sourceRef.MediaPath, sourceRef.SourceSeconds),
                minScore,
                $"source ({sourceRef.MediaName})"),
            "playhead" when playheadRef is not null => new FindSimilarRequest(
                VisualSimilarityExample.FromMediaTimestamp(playheadRef.MediaPath, playheadRef.SourceSeconds),
                minScore,
                $"playhead ({playheadRef.MediaName})"),
            "timestamp" when !string.IsNullOrWhiteSpace(targetPath) => new FindSimilarRequest(
                VisualSimilarityExample.FromMediaTimestamp(targetPath, Math.Max(0, timeField.Value)),
                minScore,
                $"{timeField.Value:0.0} s"),
            "image" when !string.IsNullOrWhiteSpace(pickedImagePath) => new FindSimilarRequest(
                VisualSimilarityExample.FromImagePath(pickedImagePath),
                minScore,
                Path.GetFileName(pickedImagePath)),
            _ => null,
        };
    }

    internal enum UnplacedSummaryAction
    {
        Close,
        AddAndMark,
        OpenInSource,
    }

    /// <summary>The reference preview decodes at most this many pixels on its long side.</summary>
    private const int ReferencePreviewMaxDimension = 384;
    private static readonly TimeSpan ReferencePreviewDebounce = TimeSpan.FromMilliseconds(250);

    public static async Task<UnplacedSummaryAction> ShowUnplacedMomentsSummaryAsync(
        XamlRoot? xamlRoot,
        string mediaName,
        MomentActionKind action,
        MediaRunOutcome outcome,
        int fps,
        bool dropFrame,
        bool canOpenInSource = false)
    {
        if (xamlRoot is null)
            return UnplacedSummaryAction.Close;

        var count = outcome.Moments.Count;
        var cacheNote = outcome.FromCache ? " (from the cache)" : "";
        var intro = new TextBlock
        {
            Text = $"Found {count} {CountNoun(action, count)} in {mediaName}{cacheNote}. " +
                   "It is not on the active timeline, so nothing was marked yet.",
            FontSize = AppTheme.FontSize.SmMd,
            Foreground = AppTheme.Text.SecondaryBrush,
            TextWrapping = TextWrapping.WrapWholeWords,
        };

        // A table, not lines of text: the kind's diamond, time, name and confidence in columns
        // under one header, rows split by hairlines, inside one framed list.
        var shown = outcome.Moments.OrderByDescending(m => m.Score).Take(8).OrderBy(m => m.StartSeconds).ToList();
        var kindBrush = MarkerPalette.SemanticBrushForKind(WireKindFor(action));
        var table = new Grid { ColumnSpacing = AppTheme.Spacing.SmMd };
        table.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        table.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        table.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        table.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        void AddCell(UIElement cell, int row, int column)
        {
            Grid.SetRow((FrameworkElement)cell, row);
            Grid.SetColumn((FrameworkElement)cell, column);
            table.Children.Add(cell);
        }

        TextBlock Heading(string text, Microsoft.UI.Xaml.TextAlignment alignment = Microsoft.UI.Xaml.TextAlignment.Left) => new()
        {
            Text = text,
            FontSize = AppTheme.FontSize.Sm,
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
            Foreground = AppTheme.Text.TertiaryBrush,
            TextAlignment = alignment,
            Margin = AppTheme.Padding.VXs,
        };

        table.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        AddCell(Heading("Time"), 0, 1);
        AddCell(Heading("Moment"), 0, 2);
        AddCell(Heading("Confidence", Microsoft.UI.Xaml.TextAlignment.Right), 0, 3);

        for (var i = 0; i < shown.Count; i++)
        {
            var moment = shown[i];
            var row = i + 1;
            table.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

            var rule = new Border
            {
                BorderBrush = AppTheme.Border.DividerBrush,
                BorderThickness = new Thickness(0, AppTheme.BorderWidth.Thin, 0, 0),
                IsHitTestVisible = false,
            };
            Grid.SetColumnSpan(rule, 4);
            AddCell(rule, row, 0);

            var startFrame = Math.Max(0, (int)Math.Round(moment.StartSeconds * fps));
            var glyph = MarkerPalette.BuildGlyph(kindBrush, AppTheme.Marker.GlyphSize);
            glyph.Margin = AppTheme.Padding.VXs;
            AddCell(glyph, row, 0);
            AddCell(new TextBlock
            {
                Text = TimelineGeometry.FormatTimecodeFull(startFrame, fps, dropFrame),
                FontFamily = AppTheme.FontFamily.Mono,
                FontSize = AppTheme.FontSize.Xs,
                Foreground = AppTheme.Text.TertiaryBrush,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = AppTheme.Padding.VXs,
            }, row, 1);
            AddCell(new TextBlock
            {
                Text = FormatMarkerName(moment),
                FontSize = AppTheme.FontSize.SmMd,
                Foreground = AppTheme.Text.PrimaryBrush,
                TextTrimming = TextTrimming.CharacterEllipsis,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = AppTheme.Padding.VXs,
            }, row, 2);
            if (MarkerPalette.BuildScoreText(moment.Score) is { } score)
            {
                score.Margin = AppTheme.Padding.VXs;
                AddCell(score, row, 3);
            }
        }

        var list = new Border
        {
            Background = AppTheme.Background.SurfaceBrush,
            BorderBrush = AppTheme.Border.SubtleBrush,
            BorderThickness = new Thickness(AppTheme.BorderWidth.Thin),
            CornerRadius = AppTheme.CornerRadius.Sm,
            Padding = AppTheme.Padding.SmMdXxs,
            Child = table,
        };
        AutomationProperties.SetName(list, $"{count} {CountNoun(action, count)} found");

        var body = new StackPanel
        {
            Spacing = AppTheme.Spacing.Md,
            MinWidth = AppTheme.ComponentSize.DialogMinContentWidth,
        };
        body.Children.Add(intro);
        body.Children.Add(list);
        body.Children.Add(new TextBlock
        {
            Text = count > shown.Count
                ? $"The {shown.Count} strongest of {count}, in timeline order. Add the clip to mark all {count}."
                : "Add the clip to the timeline to mark them.",
            FontSize = AppTheme.FontSize.Sm,
            Foreground = AppTheme.Text.TertiaryBrush,
            TextWrapping = TextWrapping.WrapWholeWords,
        });

        var dialog = AppDialog.Create(xamlRoot);
        dialog.Title = "Moments detected";
        dialog.Content = body;
        dialog.PrimaryButtonText = "Add to timeline & mark";
        if (canOpenInSource)
            dialog.SecondaryButtonText = "Preview in Source";
        dialog.CloseButtonText = "Close";
        dialog.DefaultButton = ContentDialogButton.Primary;
        return await dialog.ShowAsync() switch
        {
            ContentDialogResult.Primary => UnplacedSummaryAction.AddAndMark,
            ContentDialogResult.Secondary => UnplacedSummaryAction.OpenInSource,
            _ => UnplacedSummaryAction.Close,
        };
    }
}
