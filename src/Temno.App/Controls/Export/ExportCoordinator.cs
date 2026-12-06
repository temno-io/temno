using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Temno.App.Services;
using Temno.App.Theme;
using Temno.Core.Export;
using Temno.Core.IO;
using Temno.Core.Models;
using Temno.Core.Project;
using Temno.Core.Session;
using Temno.Core.Ui;
using Temno.Mcp;
using Temno.Media.Compositing;
using Temno.Media.Export;
using Temno.Media.Hardware;
using Windows.Storage.Pickers;

namespace Temno.App.Controls.Export;

/// <summary>
/// Owns export job diagnostics, offline-media export preflight, and execution of video,
/// FCPXML, XMEML, and self-contained .temno package exports without holding UI panel references.
/// </summary>
public sealed class ExportCoordinator
{
    private readonly Dictionary<string, TimelineExporter> _exportersByJob = new(StringComparer.Ordinal);
    private DispatcherQueue? _dispatcherQueue;
    private bool _attached;

    /// <summary>
    /// Off unless TEMNO_EXPORT_PREFLIGHT_TRACE names a file. WP-154's acceptance asks for the
    /// preflight's cost on a fully-online project.
    /// </summary>
    private static readonly string? ExportPreflightTracePath =
        EnvCompat.Get("TEMNO_EXPORT_PREFLIGHT_TRACE");

    public event EventHandler<string>? StatusReported;
    public event EventHandler? QueueStateChanged;

    public void Attach(DispatcherQueue dispatcherQueue)
    {
        if (_attached) return;
        _dispatcherQueue = dispatcherQueue;
        ToolExecutor.ExportQueue.JobChanged += OnExportJobChanged;
        _attached = true;
    }

    public void Detach()
    {
        if (!_attached) return;
        ToolExecutor.ExportQueue.JobChanged -= OnExportJobChanged;
        _attached = false;
        _dispatcherQueue = null;
    }

    public async Task ShowExportDialogAsync(
        XamlRoot xamlRoot,
        DispatcherQueue dispatcherQueue,
        ProjectSession? session,
        string projectName,
        int playheadFrame,
        Func<Task<int>> reviewExternalMediaAsync,
        Func<string, string, Task<bool>> relinkMediaAsync,
        bool initialStillFrame = false)
    {
        if (session is null) return;
        var timeline = session.ActiveTimeline;

        try
        {
            var choice = await ExportDialog.ShowAsync(
                xamlRoot, dispatcherQueue, timeline, projectName, playheadFrame, initialStillFrame, session.PackagePath);
            switch (choice.Action)
            {
                case ExportDialogAction.CancelPendingJobs:
                    var pendingIds = ToolExecutor.ExportQueue.Jobs
                        .Where(j => j.State.IsPending()).Select(j => j.Id).ToList();
                    foreach (var id in ExportQueueChrome.JobsToCancel(pendingIds))
                        ToolExecutor.ExportQueue.Cancel(id);
                    QueueStateChanged?.Invoke(this, EventArgs.Empty);
                    return;

                case ExportDialogAction.ExportStillFrame:
                    await ExportStillFrameAsync(
                        xamlRoot, session, timeline, choice, reviewExternalMediaAsync, relinkMediaAsync);
                    return;

                case ExportDialogAction.ExportFcpXml:
                    await ExportXmlAsync(session, timeline, projectName, fcpxml: true);
                    return;

                case ExportDialogAction.ExportXmeml:
                    await ExportXmlAsync(session, timeline, projectName, fcpxml: false);
                    return;

                case ExportDialogAction.ExportTemnoPackage:
                    await ExportTemnoPackageAsync(session, projectName);
                    return;

                case ExportDialogAction.ExportVideo:
                    break;

                default:
                    return;
            }

            if (timeline.TotalFrames <= 0)
            {
                ReportStatus("Nothing to export — the timeline is empty.");
                return;
            }

            // WP-154 / WP-282: judge the media this timeline (or marked range) actually reaches before encoding.
            var (allowPartialPicture, preflight) = await ConfirmOfflineMediaAsync(
                xamlRoot, session, timeline, choice.Range, reviewExternalMediaAsync, relinkMediaAsync);
            if (preflight is null)
                return;

            var outputPath = choice.OutputPath;
            var preset = choice.Preset;
            if (outputPath is null || preset is null) return;

            if (File.Exists(outputPath))
            {
                var replace = AppDialog.Create(xamlRoot);
                replace.Title = "Replace existing export?";
                replace.Content = new TextBlock { Text = outputPath, TextWrapping = TextWrapping.Wrap };
                replace.PrimaryButtonText = "Replace";
                replace.CloseButtonText = "Cancel";
                if (await replace.ShowAsync() != ContentDialogResult.Primary) return;
            }

            // WP-215 R1: compositor and renderer resolve from one seam.
            var acceleration = choice.PreferHardware
                ? HardwareAccelerationMode.PreferHardware
                : HardwareAccelerationMode.Software;
            var exporter = new TimelineExporter(
                CompositorFactory.Create(),
                new ExportFrameSource(),
                session.Resolver,
                timelineLookup: SessionTimelineLookup.For(session),
                acceleration: acceleration,
                ownsFrameSource: true);
            exporter.AllowPartialPicture = allowPartialPicture;

            var enqueued = ToolExecutor.ExportQueue.EnqueueVideo(
                exporter, timeline, preset, outputPath, range: choice.Range);
            _exportersByJob[enqueued.Id] = exporter;
            ReportStatus(allowPartialPicture && preflight.HasProblems
                ? $"Export queued with missing media · {preflight.Sentence}"
                : $"Export queued · {enqueued.Id[..Math.Min(8, enqueued.Id.Length)]}…");
            QueueStateChanged?.Invoke(this, EventArgs.Empty);
        }
        catch (Exception ex)
        {
            ReportStatus("Export failed: " + ex.Message);
        }
    }

    private async Task ExportStillFrameAsync(
        XamlRoot xamlRoot,
        ProjectSession session,
        Timeline timeline,
        ExportDialogResult choice,
        Func<Task<int>> reviewExternalMediaAsync,
        Func<string, string, Task<bool>> relinkMediaAsync)
    {
        var outputPath = choice.OutputPath;
        if (string.IsNullOrWhiteSpace(outputPath)) return;

        if (StillFrameExport.ValidateFileDestination(outputPath, session.PackagePath) is { } destError)
        {
            ReportStatus("Export failed: " + destError);
            return;
        }

        ExportRange? frameRange = timeline.TotalFrames > 0 && choice.StillFrame < timeline.TotalFrames
            ? new ExportRange(choice.StillFrame, choice.StillFrame + 1)
            : null;
        var (allowPartialPicture, preflight) = await ConfirmOfflineMediaAsync(
            xamlRoot, session, timeline, frameRange, reviewExternalMediaAsync, relinkMediaAsync);
        if (preflight is null)
            return;

        var replaceConfirmed = false;
        if (File.Exists(outputPath))
        {
            var replace = AppDialog.Create(xamlRoot);
            replace.Title = "Replace existing image?";
            replace.Content = new TextBlock { Text = outputPath, TextWrapping = TextWrapping.Wrap };
            replace.PrimaryButtonText = "Replace";
            replace.CloseButtonText = "Cancel";
            if (await replace.ShowAsync() != ContentDialogResult.Primary) return;
            replaceConfirmed = true;
        }

        ReportStatus($"Exporting frame {choice.StillFrame}…");
        var preferHw = UserPreferences.Load().ResolvePreferHardwareEncode();
        var acceleration = preferHw ? HardwareAccelerationMode.PreferHardware : HardwareAccelerationMode.Software;
        using var exporter = new TimelineExporter(
            CompositorFactory.Create(),
            new ExportFrameSource(),
            session.Resolver,
            timelineLookup: SessionTimelineLookup.For(session),
            acceleration: acceleration,
            ownsFrameSource: true);
        exporter.AllowPartialPicture = allowPartialPicture;

        var exported = await Task.Run(() => exporter.ExportFrameAsync(
            timeline,
            choice.StillFrame,
            outputPath,
            choice.StillFormat,
            choice.StillWidth,
            choice.StillHeight,
            overwrite: replaceConfirmed));
        ReportStatus($"Exported frame ({exported.Width}×{exported.Height}) → {exported.OutputPath}");
    }

    private void OnExportJobChanged(ExportJob job)
    {
        _dispatcherQueue?.TryEnqueue(() =>
        {
            if (job.State.IsFinished())
            {
                var message = job.State switch
                {
                    ExportJobState.Completed => "Exported"
                        + (string.IsNullOrEmpty(job.EncoderName) ? "" : $" ({job.EncoderName})")
                        + (string.IsNullOrEmpty(job.EncoderNote) ? "" : $" — {job.EncoderNote}")
                        + " → " + job.OutputPath
                        + DroppedPictureSuffix(job.Id),
                    ExportJobState.Failed => "Export failed: " + (job.Error ?? "unknown"),
                    ExportJobState.Cancelled => "Export canceled",
                    _ => null,
                };
                if (message is not null)
                    ReportStatus(message);
                _exportersByJob.Remove(job.Id);
            }
            else if (job.State == ExportJobState.Rendering)
            {
                var pct = (int)Math.Round(job.Progress * 100);
                ReportStatus($"Exporting… {pct}% ({job.CurrentFrame}/{job.TotalFrames})");
            }
        });
    }

    private string DroppedPictureSuffix(string jobId)
    {
        if (!_exportersByJob.TryGetValue(jobId, out var exporter)) return "";
        var dropped = exporter.LastVideoDiagnostics;
        if (dropped.Count == 0) return "";
        var names = string.Join(", ", dropped.Take(3).Select(d => $"“{MediaName(d.MediaRef)}”"));
        var more = dropped.Count > 3 ? $" and {dropped.Count - 3} more" : "";
        var noun = dropped.Count == 1 ? "clip is" : "clips are";
        return $"  —  {dropped.Count} {noun} missing from the picture: {names}{more}.";
    }

    private static string MediaName(string mediaRef)
    {
        var entry = AppSession.Current.Session?.Manifest.Entries.FirstOrDefault(e => e.Id == mediaRef);
        return string.IsNullOrWhiteSpace(entry?.Name) ? mediaRef : entry!.Name;
    }

    /// <summary>
    /// Runs the export preflight and, if anything the timeline uses will not appear, asks. Returns
    /// the report and whether the user accepted a partial picture; a null report means cancel.
    /// </summary>
    private static async Task<(bool AllowPartial, ExportMediaPreflightReport? Report)> ConfirmOfflineMediaAsync(
        XamlRoot xamlRoot,
        ProjectSession session,
        Timeline timeline,
        ExportRange? range,
        Func<Task<int>> reviewExternalMediaAsync,
        Func<string, string, Task<bool>> relinkMediaAsync)
    {
        while (true)
        {
            var sw = System.Diagnostics.Stopwatch.StartNew();
            var plan = ProjectHub.RunSerialized(() => ExportMediaPreflight.Collect(
                timeline,
                session.Manifest,
                SessionTimelineLookup.For(session),
                session.PackagePath,
                range));
            var projectIsSaved = !string.IsNullOrEmpty(session.PackagePath);
            var report = await Task.Run(
                () => ExportMediaPreflight.Classify(plan, session.Resolver, projectIsSaved));
            sw.Stop();
            TraceExportPreflight(sw.Elapsed.TotalMilliseconds, report);

            if (!report.HasProblems)
                return (false, report);

            var body = new StackPanel { Spacing = AppTheme.Spacing.SmMd, MinWidth = 380 };
            body.Children.Add(new TextBlock
            {
                Text = report.Sentence,
                TextWrapping = TextWrapping.Wrap,
            });
            body.Children.Add(new TextBlock
            {
                Text = "Exporting now leaves those parts of the picture blank.",
                FontSize = 12,
                Foreground = AppTheme.Text.SecondaryBrush,
                TextWrapping = TextWrapping.Wrap,
            });

            var relinkable = report.Problems.FirstOrDefault(
                p => session.Manifest.Entries.Any(e => e.Id == p.Reference));
            // WP-399: a file outside the project that is only waiting for the user's yes is allowed, not relinked.
            var allowable = session.ExternalMedia.Blocked(session.Manifest)
                .Where(b => b.CanAllow).Select(b => b.MediaRef).ToHashSet(StringComparer.Ordinal);
            var needsAllow = report.Problems.Any(p => p.State == ExportMediaState.NotAllowed && allowable.Contains(p.Reference));
            var dialog = new ContentDialog
            {
                Title = "Some media will not appear",
                Content = body,
                PrimaryButtonText = needsAllow ? "Review…" : relinkable is null ? "" : "Relink…",
                SecondaryButtonText = "Export anyway",
                CloseButtonText = "Cancel",
                DefaultButton = relinkable is null && !needsAllow ? ContentDialogButton.Close : ContentDialogButton.Primary,
                XamlRoot = xamlRoot,
            };

            var choice = await dialog.ShowAsync();
            if (choice == ContentDialogResult.Secondary)
                return (true, report);
            if (choice == ContentDialogResult.Primary && needsAllow)
            {
                await reviewExternalMediaAsync();
                continue;
            }
            if (choice != ContentDialogResult.Primary || relinkable is null)
                return (false, null);

            await relinkMediaAsync(relinkable.Reference, relinkable.Name);
        }
    }

    private static void TraceExportPreflight(double milliseconds, ExportMediaPreflightReport report)
    {
        if (string.IsNullOrEmpty(ExportPreflightTracePath)) return;
        try
        {
            File.AppendAllText(
                ExportPreflightTracePath,
                $"{DateTime.UtcNow:HH:mm:ss.fff} preflight {milliseconds:F3} ms, "
                + $"{report.Items.Count} refs, {report.Problems.Count} problems, "
                + $"{report.NetworkUncheckedCount} network-unchecked{Environment.NewLine}");
        }
        catch { /* a diagnostic must never break the editor */ }
    }

    private async Task ExportXmlAsync(ProjectSession session, Timeline timeline, string projectName, bool fcpxml)
    {
        var picker = new FileSavePicker
        {
            SuggestedStartLocation = PickerLocationId.DocumentsLibrary,
            SuggestedFileName = projectName,
        };
        picker.FileTypeChoices.Add(fcpxml ? "Final Cut Pro XML" : "XMEML XML", new List<string> { ".xml" });
        WinRT.Interop.InitializeWithWindow.Initialize(picker, MainWindowHandle());
        var file = await picker.PickSaveFileAsync();
        if (file is null) return;

        var lookup = SessionTimelineLookup.For(session);
        var report = fcpxml
            ? FcpXmlExporter.Export(timeline, session.Resolver, file.Path, resolveTimeline: lookup)
            : XmemlExporter.Export(timeline, session.Resolver, file.Path, resolveTimeline: lookup);
        // WP-236: name what the file does not carry rather than a bare "Exported".
        var exported = (fcpxml ? "Exported FCPXML → " : "Exported XMEML → ") + file.Name;
        ReportStatus(report.OmissionSummary is { } left
            ? exported + " · not carried: " + left
            : exported);
    }

    private async Task ExportTemnoPackageAsync(ProjectSession session, string projectName)
    {
        var folderPicker = new FolderPicker { SuggestedStartLocation = PickerLocationId.DocumentsLibrary };
        folderPicker.FileTypeFilter.Add("*");
        WinRT.Interop.InitializeWithWindow.Initialize(folderPicker, MainWindowHandle());
        var folder = await folderPicker.PickSingleFolderAsync();
        if (folder is null) return;

        var dest = AppSession.AllocateUniquePackagePath(folder.Path, projectName);
        var report = TemnoProjectExporter.Export(
            session.ProjectFile,
            session.Manifest,
            session.PackagePath,
            dest,
            generationLogBytes: null,
            resolver: session.Resolver);
        var missing = report.Missing.Count > 0 ? $" · {report.Missing.Count} missing media" : "";
        // WP-399: files outside the project that the user has not allowed stay out of the package.
        var notAllowed = report.NotAllowed.Count > 0 ? $" · {report.NotAllowed.Count} not allowed, left out" : "";
        ReportStatus("Exported package → " + Path.GetFileName(dest) + missing + notAllowed);
    }

    private void ReportStatus(string message)
        => StatusReported?.Invoke(this, message);

    private static nint MainWindowHandle()
        => WinRT.Interop.WindowNative.GetWindowHandle(
            App.MainAppWindow ?? throw new InvalidOperationException("No main window is available."));
}
