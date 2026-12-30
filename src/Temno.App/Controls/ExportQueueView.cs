using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Temno.App.Theme;
using Temno.Core.Project;
using Temno.Core.Ui;
using Temno.Media.Export;

namespace Temno.App.Controls;

public sealed class ExportQueueView : UserControl
{
    private readonly StackPanel _rows = new() { Spacing = AppTheme.Spacing.Md };
    private readonly TextBlock _empty = new() { Text = "No exports yet", Foreground = AppTheme.Text.TertiaryBrush };
    private readonly Dictionary<string, JobRow> _jobs = new();

    public event Action<ExportJob>? RetryAudio;
    public event Action<ExportJob>? DiscardRecovery;

    public ExportQueueView()
    {
        Content = new Border
        {
            Background = AppTheme.Background.RaisedBrush,
            CornerRadius = new CornerRadius(AppTheme.Radius.Sm),
            Padding = AppTheme.Padding.Lg,
            Child = _rows,
        };
    }

    public void Refresh(IEnumerable<ExportJob> jobs, string timelineId)
    {
        // Every retained file needs a way to discard it, even after ten more exports.
        var ordered = jobs.OrderByDescending(job => job.CreatedAt).ToLookup(job => job.Recovery is not null);
        var visible = ordered[true].Concat(ordered[false].Take(10)).ToArray();
        foreach (var id in _jobs.Keys.Except(visible.Select(job => job.Id)).ToArray())
        {
            _rows.Children.Remove(_jobs[id].Panel);
            _jobs.Remove(id);
        }
        if (visible.Length == 0)
        {
            if (!_rows.Children.Contains(_empty)) _rows.Children.Add(_empty);
            return;
        }
        _rows.Children.Remove(_empty);
        for (var i = 0; i < visible.Length; i++)
        {
            var job = visible[i];
            if (!_jobs.TryGetValue(job.Id, out var row))
            {
                row = new JobRow(job);
                row.Retry.Click += (_, _) => RetryAudio?.Invoke(row.Job);
                row.Discard.Click += (_, _) => DiscardRecovery?.Invoke(row.Job);
                _jobs.Add(job.Id, row);
            }
            var index = _rows.Children.IndexOf(row.Panel);
            if (index != i)
            {
                if (index >= 0) _rows.Children.RemoveAt(index);
                _rows.Children.Insert(i, row.Panel);
            }
            row.Update(job, timelineId);
        }
    }

    internal bool FocusRetry(string jobId) =>
        _jobs.TryGetValue(jobId, out var row) && row.Retry.Focus(FocusState.Programmatic);

    internal static string? RetryUnavailable(ExportJob job, string timelineId)
    {
        if (job.State.IsPending()) return "This export is already queued or running.";
        if (job.Recovery is not { } saved) return "The saved video is no longer available.";
        if (saved.UnavailableReason is { Length: > 0 } reason) return reason;
        if (saved.ExpiresAt <= DateTimeOffset.UtcNow) return "The saved video has expired.";
        if (saved.TimelineId != timelineId) return $"Open “{saved.TimelineName}” in the original project to retry audio.";
        return null;
    }

    private sealed class JobRow
    {
        public ExportJob Job { get; private set; }
        public StackPanel Panel { get; } = new() { Spacing = AppTheme.Spacing.Sm };
        public Button Retry { get; } = new() { Content = "Retry audio" };
        public Button Discard { get; } = new() { Content = "Discard" };
        private readonly StackPanel _actions = new() { Orientation = Orientation.Horizontal, Spacing = AppTheme.Spacing.Md };
        private readonly TextBlock _state = new() { TextWrapping = TextWrapping.Wrap, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold };
        private readonly TextBlock _audio = Detail();
        private readonly TextBlock _retention = Detail();
        private readonly ProgressBar _progress = new() { Minimum = 0, Maximum = 100 };
        private readonly TextBlock _error = new() { TextWrapping = TextWrapping.Wrap, Foreground = AppTheme.Status.ErrorBrush };

        private static TextBlock Detail() => new()
        {
            Foreground = AppTheme.Text.SecondaryBrush, FontSize = AppTheme.FontSize.SmMd, TextWrapping = TextWrapping.Wrap,
        };

        public JobRow(ExportJob job)
        {
            Job = job;
            var path = job.OutputPath;
            Panel.Children.Add(_state);
            var name = Detail();
            name.Text = Path.GetFileName(path);
            name.TextWrapping = TextWrapping.NoWrap;
            name.TextTrimming = TextTrimming.CharacterEllipsis;
            ToolTipService.SetToolTip(name, path);
            Panel.Children.Add(name);
            Panel.Children.Add(_retention);
            Panel.Children.Add(_audio);
            Panel.Children.Add(_progress);
            AutomationProperties.SetAutomationId(Retry, $"Export.RetryAudio.{job.Id}");
            AutomationProperties.SetAutomationId(Discard, $"Export.DiscardRecovery.{job.Id}");
            AutomationProperties.SetName(Retry, "Retry audio");
            AutomationProperties.SetName(Discard, "Discard");
            AutomationProperties.SetHelpText(Retry, $"Change audio settings for {name.Text} and reuse the saved video.");
            AutomationProperties.SetHelpText(Discard, $"Delete the saved video for {name.Text} after confirmation.");
            ToolTipService.SetToolTip(Retry, "Edit audio settings and reuse the saved video.");
            ToolTipService.SetToolTip(Discard, "Delete the saved copy after confirmation. Your project and exported files stay intact.");
            _actions.Children.Add(Retry);
            _actions.Children.Add(Discard);
            Panel.Children.Add(_actions);
            Panel.Children.Add(_error);
        }

        public void Update(ExportJob job, string timelineId)
        {
            // An audio retry replaces the job but keeps its queue ID.
            Job = job;
            var state = job.State;
            var stage = job.Stage;
            var saved = state is ExportJobState.Failed or ExportJobState.Cancelled ? job.Recovery : null;
            var unavailable = saved is null ? null : RetryUnavailable(job, timelineId);
            _state.Text = state switch
            {
                ExportJobState.Waiting => "Queued",
                ExportJobState.Rendering when !string.IsNullOrEmpty(stage) && stage != "Rendering video" => stage,
                ExportJobState.Rendering when job.Progress >= 1 => "Finishing video…",
                ExportJobState.Rendering => $"Rendering · {Math.Round(job.Progress * 100):0}%",
                ExportJobState.Completed => "Export complete",
                ExportJobState.Cancelled => "Export cancelled",
                _ => "Export failed",
            };
            if (state is ExportJobState.Failed or ExportJobState.Cancelled && (saved?.Stage ?? stage) is { Length: > 0 } failureStage)
                _state.Text += $" · {failureStage}";
            _actions.Visibility = _retention.Visibility = saved is null ? Visibility.Collapsed : Visibility.Visible;
            Retry.IsEnabled = unavailable is null;
            Retry.Opacity = Retry.IsEnabled ? AppTheme.Opacity.Opaque : AppTheme.Opacity.Strong;
            _audio.Text = "";
            if (saved is not null)
            {
                var size = ProjectPackageOperations.FormatByteSize(saved.Bytes);
                _retention.Text = saved.UnavailableReason is not { Length: > 0 } && saved.ExpiresAt > DateTimeOffset.UtcNow
                    ? $"Video complete · {size} saved · Expires {saved.ExpiresAt.ToLocalTime():g}"
                    : "Saved video unavailable";
                var target = saved.Audio.TargetLufs is double value ? $"{value:0.#} LUFS" : "Loudness off";
                _audio.Text = $"Requested · {target} · {(saved.Audio.Limiter ? "−1 dBTP limit" : "Limiter off")}";
            }
            if ((saved?.Measurement ?? job.AudioMeasurement) is { } audio)
            {
                var loudness = audio.IntegratedLufs is double lufs ? $"{lufs:F1} LUFS" : "Below loudness gate";
                var peak = audio.TruePeakDbtp is double db ? $"{db:F2} dBTP" : "Silent";
                if (saved is not null) _audio.Text += "\nMeasured · ";
                _audio.Text += $"{loudness} · {peak}";
            }
            _audio.Visibility = _audio.Text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
            _progress.Value = job.Progress * 100;
            _progress.IsIndeterminate = state == ExportJobState.Waiting || (state == ExportJobState.Rendering
                && (job.Progress >= 1 || job.Progress == 0 && !string.IsNullOrEmpty(stage)));
            _progress.Visibility = state.IsPending() ? Visibility.Visible : Visibility.Collapsed;
            var error = ExportQueueChrome.FailureMessage(job.Error, saved != null);
            _error.Text = unavailable is null ? error ?? "" : string.IsNullOrWhiteSpace(error) || error == unavailable
                ? unavailable : $"{unavailable}\n{error}";
            _error.Visibility = _error.Text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        }
    }
}
