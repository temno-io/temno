using System.Text.Json;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using Temno.App.Theme;
using Temno.App.Controls.Shared;
using Temno.App.Services;
using Temno.Core.Project;
using Temno.Core.Ui;
using Temno.App.ViewModels;
using Temno.Core.Editing;
using Temno.Core.Models;
using Temno.Core.Session;
using Temno.Mcp;
using Temno.Media.Text;
using Windows.ApplicationModel.DataTransfer;
using Windows.Foundation;
using ClipModel = Temno.Core.Models.Clip;
using TextAlign = Temno.Core.Models.TextAlignment;
using TransformModel = Temno.Core.Models.Transform;

namespace Temno.App.Controls;

public sealed partial class InspectorControl : UserControl
{
    private void WireProjectSettingsFields()
    {
        foreach (var rate in FrameRate.ProjectPresets)
            SettingsFpsBox.Items.Add(new ComboBoxItem { Content = $"{rate.Label} fps", Tag = rate.Label });
        SettingsFpsBox.Items.Add(new ComboBoxItem { Content = "Custom", Tag = "custom" });
        SettingsCustomFpsBox.Spec = new UnitFieldSpec
        {
            Unit = " fps",
            Minimum = CanvasSizePresets.MinProjectFps,
            Maximum = CanvasSizePresets.MaxProjectFps,
            Step = 1,
            Decimals = 0,
            UnitsPerPixel = 0.25,
            Default = 30,
        };
        SettingsCustomFpsBox.CommitRequested += (_, _) => CommitCustomProjectFps();
        SettingsCustomFpsBox.LostFocus += (_, _) => CommitCustomProjectFps();
        SettingsCustomFpsBox.ScrubCompleted += (_, _) => CommitCustomProjectFps();
    }

    private void CommitCustomProjectFps()
    {
        if (_projectSettingsSuppress || _session is null) return;
        if (SettingsCustomFpsBox.Visibility != Visibility.Visible) return;
        var fps = Math.Clamp(
            (int)Math.Round(SettingsCustomFpsBox.Value),
            CanvasSizePresets.MinProjectFps,
            CanvasSizePresets.MaxProjectFps);
        if (_session.ProjectFile.Timelines.All(t => t.Rate == new FrameRate(fps))) return;
        var result = EditCommands.SetProjectSettings(
            _session, fps: fps, width: null, height: null, aspectRatio: null, quality: null);
        if (result.Ok)
        {
            RefreshProjectPanel();
            ProjectSettingsChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    private void RefreshProjectPanel()
    {
        _projectSettingsSuppress = true;
        try
        {
            if (_session is null)
            {
                ProjectNameText.Text = "—";
                ProjectPathText.Text = "—";
                ToolTipService.SetToolTip(ProjectPathTooltipHost, null);
                ProjectPathActions.Visibility = Visibility.Collapsed;
                ProjectDurationText.Text = "0:00";
                SettingsResolutionText.Text = "—";
                SettingsCustomFpsLabel.Visibility = Visibility.Collapsed;
                SettingsCustomFpsBox.Visibility = Visibility.Collapsed;
                SettingsTimecodeLabel.Visibility = SettingsTimecodeBox.Visibility = Visibility.Collapsed;
                ApplyProjectSummary(InspectorProjectSummary.Empty);
                return;
            }

            var path = _session.PackagePath ?? "";
            ProjectNameText.Text = string.IsNullOrEmpty(path)
                ? "Untitled Project"
                : System.IO.Path.GetFileNameWithoutExtension(path.TrimEnd(System.IO.Path.DirectorySeparatorChar, System.IO.Path.AltDirectorySeparatorChar));
            ProjectPathText.Text = string.IsNullOrEmpty(path) ? "—" : path;
            ToolTipService.SetToolTip(ProjectPathTooltipHost, string.IsNullOrEmpty(path) ? null : path);
            ToolTipService.SetToolTip(ProjectPathText, string.IsNullOrEmpty(path) ? null : path);
            var hasPath = !string.IsNullOrEmpty(path);
            ProjectPathActions.Visibility = hasPath ? Visibility.Visible : Visibility.Collapsed;
            RevealProjectPathBtn.IsEnabled = hasPath && (System.IO.Directory.Exists(path) || System.IO.File.Exists(path));
            CopyProjectPathLabel.Text = "Copy";

            var tl = _session.ActiveTimeline;
            var rate = tl.Rate;
            var totalSec = rate.SecondsForFrames(tl.TotalFrames);
            var ts = TimeSpan.FromSeconds(totalSec);
            ProjectDurationText.Text = ts.TotalHours >= 1 ? ts.ToString(@"h\:mm\:ss") : ts.ToString(@"m\:ss");
            SettingsResolutionText.Text = $"{tl.Width} × {tl.Height} · {rate.Label} fps";

            var fpsTag = CanvasSizePresets.MatchProjectFpsTag(rate);
            SelectComboByTag(SettingsFpsBox, fpsTag);
            var customFps = fpsTag == "custom";
            SettingsCustomFpsLabel.Visibility = customFps ? Visibility.Visible : Visibility.Collapsed;
            SettingsCustomFpsBox.Visibility = customFps ? Visibility.Visible : Visibility.Collapsed;
            SettingsCustomFpsBox.Value = Math.Clamp(rate.Nominal, CanvasSizePresets.MinProjectFps, CanvasSizePresets.MaxProjectFps);

            SettingsTimecodeLabel.Visibility = SettingsTimecodeBox.Visibility =
                rate.SupportsDropFrame ? Visibility.Visible : Visibility.Collapsed;
            SelectComboByTag(SettingsTimecodeBox, tl.UsesDropFrame ? "DF" : "NDF");

            var aspectTag = CanvasSizePresets.MatchAspectTag(tl.Width, tl.Height);
            SettingsAspectCustomItem.Visibility = aspectTag is null ? Visibility.Visible : Visibility.Collapsed;
            SelectComboByTag(SettingsAspectBox, aspectTag ?? "custom");

            var qualityTag = CanvasSizePresets.MatchQualityTag(tl.Width, tl.Height);
            SettingsQualityCustomItem.Visibility = qualityTag is null ? Visibility.Visible : Visibility.Collapsed;
            SelectComboByTag(SettingsQualityBox, qualityTag ?? "custom");

            ApplyProjectSummary(InspectorProjectSummary.FromSession(_session));
        }
        finally
        {
            _projectSettingsSuppress = false;
        }
    }

    private void CopyProjectPath_Click(object sender, RoutedEventArgs e)
    {
        var path = _session?.PackagePath;
        if (string.IsNullOrEmpty(path)) return;
        CopyPathToClipboard(path, CopyProjectPathLabel);
    }

    private void RevealProjectPath_Click(object sender, RoutedEventArgs e)
    {
        var path = _session?.PackagePath;
        if (!string.IsNullOrEmpty(path) && (System.IO.Directory.Exists(path) || System.IO.File.Exists(path)))
            AppSession.RevealInExplorer(path);
    }

    private void CopyMediaPath_Click(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrEmpty(_mediaAssetPath)) return;
        CopyPathToClipboard(_mediaAssetPath, CopyMediaPathLabel);
    }

    private void RevealMediaPath_Click(object sender, RoutedEventArgs e)
    {
        if (!string.IsNullOrEmpty(_mediaAssetPath) && (System.IO.File.Exists(_mediaAssetPath) || System.IO.Directory.Exists(_mediaAssetPath)))
            AppSession.RevealInExplorer(_mediaAssetPath);
    }

    private void CopyPathToClipboard(string path, TextBlock feedbackLabel)
    {
        try
        {
            var data = new DataPackage();
            data.SetText(path);
            Clipboard.SetContent(data);
            feedbackLabel.Text = "Copied";
            var timer = DispatcherQueue.CreateTimer();
            timer.Interval = TimeSpan.FromSeconds(1.5);
            timer.IsRepeating = false;
            timer.Tick += (s, _) =>
            {
                s.Stop();
                feedbackLabel.Text = "Copy";
            };
            timer.Start();
        }
        catch
        {
            // Clipboard access can be briefly contended by another process; ignore non-fatally.
        }
    }

    /// <summary>
    /// WP-148 / WP-459: the no-selection state's project-scope facts and offline recovery actions.
    /// </summary>
    private void ApplyProjectSummary(InspectorProjectSummary summary)
    {
        ProjectTimelineCountText.Text = summary.TimelineLabel;

        var title = summary.AttentionTitle;
        var body = summary.AttentionBody ?? summary.ProblemLabel;
        ProjectAttentionTitle.Text = title ?? "";
        ProjectAttentionText.Text = body ?? "";
        ProjectAttentionCard.Visibility = body is null ? Visibility.Collapsed : Visibility.Visible;
        ProjectAttentionActions.Visibility = summary.ReportableProblemCount > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void ProjectAttentionRelink_Click(object sender, RoutedEventArgs e)
        => RelinkRequested?.Invoke(this, null);

    private void ProjectAttentionShowMedia_Click(object sender, RoutedEventArgs e)
        => ShowOfflineInMediaRequested?.Invoke(this, EventArgs.Empty);

    private void RelinkMediaAsset_Click(object sender, RoutedEventArgs e)
        => RelinkRequested?.Invoke(this, _mediaAssetId);

    private void MediaAssetRename_Click(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrEmpty(_mediaAssetId)) return;
        _mediaAssetRenaming = true;
        MediaAssetName.Visibility = Visibility.Collapsed;
        MediaAssetRenameBtn.Visibility = Visibility.Collapsed;
        MediaAssetRenameBox.Text = MediaAssetName.Text;
        MediaAssetRenameBox.Visibility = Visibility.Visible;
        MediaAssetRenameBox.Focus(FocusState.Programmatic);
        MediaAssetRenameBox.SelectAll();
    }

    private void MediaAssetRenameBox_KeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == Windows.System.VirtualKey.Enter)
        {
            e.Handled = true;
            EndMediaAssetRename(commit: true);
        }
        else if (e.Key == Windows.System.VirtualKey.Escape)
        {
            e.Handled = true;
            EndMediaAssetRename(commit: false);
        }
    }

    private void MediaAssetRenameBox_LostFocus(object sender, RoutedEventArgs e)
        => EndMediaAssetRename(commit: true);

    private void EndMediaAssetRename(bool commit)
    {
        if (!_mediaAssetRenaming) return;
        _mediaAssetRenaming = false;
        var newName = MediaAssetRenameBox.Text?.Trim();
        MediaAssetRenameBox.Visibility = Visibility.Collapsed;
        MediaAssetName.Visibility = Visibility.Visible;
        MediaAssetRenameBtn.Visibility = Visibility.Visible;

        if (!commit || _session is null || string.IsNullOrEmpty(_mediaAssetId) || string.IsNullOrWhiteSpace(newName))
            return;

        if (string.Equals(newName, MediaAssetName.Text, StringComparison.Ordinal))
            return;

        var res = EditCommands.RenameMediaEntry(_session, _mediaAssetId, newName);
        if (res.Ok)
        {
            MediaAssetName.Text = newName;
            MediaLibraryChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    private void MediaAssetAddTag_Click(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrEmpty(_mediaAssetId)) return;
        _mediaAssetAddingTag = true;
        MediaAssetAddTagBtn.Visibility = Visibility.Collapsed;
        MediaAssetAddTagBox.Text = "";
        MediaAssetAddTagBox.Visibility = Visibility.Visible;
        MediaAssetAddTagBox.Focus(FocusState.Programmatic);
    }

    private void MediaAssetAddTagBox_KeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == Windows.System.VirtualKey.Enter)
        {
            e.Handled = true;
            EndMediaAssetAddTag(commit: true);
        }
        else if (e.Key == Windows.System.VirtualKey.Escape)
        {
            e.Handled = true;
            EndMediaAssetAddTag(commit: false);
        }
    }

    private void MediaAssetAddTagBox_LostFocus(object sender, RoutedEventArgs e)
        => EndMediaAssetAddTag(commit: true);

    private void EndMediaAssetAddTag(bool commit)
    {
        if (!_mediaAssetAddingTag) return;
        _mediaAssetAddingTag = false;
        var raw = MediaAssetAddTagBox.Text ?? "";
        MediaAssetAddTagBox.Visibility = Visibility.Collapsed;
        MediaAssetAddTagBtn.Visibility = Visibility.Visible;

        if (!commit || _session is null || string.IsNullOrEmpty(_mediaAssetId) || string.IsNullOrWhiteSpace(raw))
            return;

        var parsed = raw.Split([',', ';'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (parsed.Length == 0) return;

        var res = MediaLibraryCommands.AddMediaTags(_session, [_mediaAssetId], parsed);
        if (res.Ok)
            MediaLibraryChanged?.Invoke(this, EventArgs.Empty);
    }

    private void BuildMediaLabelSwatches(string? activeLabel)
    {
        MediaAssetSwatchHost.Children.Clear();
        var normalizedActive = MediaLabelPalette.Find(activeLabel)?.Id;

        // "None" clear swatch
        var noneBtn = new Button
        {
            MinWidth = 0,
            MinHeight = 0,
            Width = 17,
            Height = 17,
            Padding = AppTheme.Padding.None,
            CornerRadius = new CornerRadius(9),
            Background = AppTheme.Background.RaisedBrush,
            BorderBrush = normalizedActive is null ? AppTheme.Text.PrimaryBrush : AppTheme.Border.PrimaryBrush,
            BorderThickness = new Thickness(normalizedActive is null ? AppTheme.BorderWidth.Thick : AppTheme.BorderWidth.Thin),
            Content = new FluentIcon
            {
                Width = AppTheme.IconSize.Xxs,
                Height = AppTheme.IconSize.Xxs,
                Icon = Icons.Dismiss,
                Fill = AppTheme.Text.TertiaryBrush,
            },
        };
        ToolTipService.SetToolTip(noneBtn, "No label");
        AutomationProperties.SetName(noneBtn, "Clear color label");
        noneBtn.Click += (_, _) => ApplyMediaColorLabel(null);
        MediaAssetSwatchHost.Children.Add(noneBtn);

        foreach (var swatch in MediaLabelPalette.Swatches)
        {
            var isSelected = string.Equals(normalizedActive, swatch.Id, StringComparison.OrdinalIgnoreCase);
            var brush = MediaLabelBrushHelper.BrushFor(swatch.Id) ?? AppTheme.Text.SecondaryBrush;
            var btn = new Button
            {
                MinWidth = 0,
                MinHeight = 0,
                Width = 17,
                Height = 17,
                Padding = new Thickness(1),
                CornerRadius = new CornerRadius(9),
                Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent),
                BorderBrush = isSelected ? AppTheme.Text.PrimaryBrush : new SolidColorBrush(Microsoft.UI.Colors.Transparent),
                BorderThickness = new Thickness(isSelected ? AppTheme.BorderWidth.Thick : AppTheme.BorderWidth.Thin),
                Content = new Ellipse { Width = 11, Height = 11, Fill = brush },
            };
            ToolTipService.SetToolTip(btn, swatch.Name);
            AutomationProperties.SetName(btn, $"Label {swatch.Name}");
            var key = swatch.Id;
            btn.Click += (_, _) => ApplyMediaColorLabel(isSelected ? null : key);
            MediaAssetSwatchHost.Children.Add(btn);
        }
    }

    private void ApplyMediaColorLabel(string? label)
    {
        if (_session is null || string.IsNullOrEmpty(_mediaAssetId)) return;
        var res = MediaLibraryCommands.SetMediaLabel(_session, [_mediaAssetId], label);
        if (res.Ok)
            MediaLibraryChanged?.Invoke(this, EventArgs.Empty);
    }

    private void BuildMediaTagChips(IReadOnlyList<string> tags)
    {
        MediaAssetTagsHost.Children.Clear();
        if (tags.Count == 0) return;

        // Pack chips into clean horizontal rows (max ~3 per row for 344 DIP inspector width)
        StackPanel? currentRow = null;
        var rowWidthApprox = 0;
        foreach (var tag in tags)
        {
            var approx = Math.Max(40, tag.Length * 7 + 28);
            if (currentRow is null || rowWidthApprox + approx > 205)
            {
                currentRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = AppTheme.Spacing.Xs };
                MediaAssetTagsHost.Children.Add(currentRow);
                rowWidthApprox = 0;
            }
            rowWidthApprox += approx + 4;

            var removeBtn = new Button
            {
                MinWidth = 0,
                MinHeight = 0,
                Padding = AppTheme.Padding.Xxs,
                Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent),
                BorderThickness = new Thickness(0),
                Content = new FluentIcon
                {
                    Width = 10,
                    Height = 10,
                    Icon = Icons.Dismiss,
                    Fill = AppTheme.Text.TertiaryBrush,
                },
            };
            AutomationProperties.SetName(removeBtn, $"Remove tag {tag}");
            var capturedTag = tag;
            removeBtn.Click += (_, _) =>
            {
                if (_session is null || string.IsNullOrEmpty(_mediaAssetId)) return;
                if (MediaLibraryCommands.RemoveMediaTag(_session, [_mediaAssetId], capturedTag).Ok)
                    MediaLibraryChanged?.Invoke(this, EventArgs.Empty);
            };

            var rowContent = new StackPanel { Orientation = Orientation.Horizontal, Spacing = AppTheme.Spacing.Xxs };
            rowContent.Children.Add(new TextBlock
            {
                Text = tag,
                FontSize = AppTheme.FontSize.Xs,
                Foreground = AppTheme.Text.SecondaryBrush,
                VerticalAlignment = VerticalAlignment.Center,
            });
            rowContent.Children.Add(removeBtn);

            currentRow.Children.Add(new Border
            {
                Background = AppTheme.Background.RaisedBrush,
                BorderBrush = AppTheme.Border.PrimaryBrush,
                BorderThickness = new Thickness(AppTheme.BorderWidth.Thin),
                CornerRadius = AppTheme.CornerRadius.XsSm,
                Padding = AppTheme.Padding.SmXxsRightXs,
                Child = rowContent,
            });
        }
    }

    private void BuildMediaUsageList(IReadOnlyList<MediaClipUsage> usages)
    {
        MediaAssetUsageList.Children.Clear();
        if (usages.Count == 0)
        {
            MediaAssetUsageEmpty.Visibility = Visibility.Visible;
            MediaAssetUsageContent.Visibility = Visibility.Collapsed;
            return;
        }

        MediaAssetUsageEmpty.Visibility = Visibility.Collapsed;
        MediaAssetUsageContent.Visibility = Visibility.Visible;
        MediaAssetUsageSummary.Text = usages.Count == 1
            ? "In timeline \u00b7 1 clip"
            : $"In timeline \u00b7 {usages.Count} clips";

        var multiTimeline = (_session?.ProjectFile.Timelines.Count ?? 0) > 1;
        foreach (var usage in usages.Take(8))
        {
            var tc = FormatUsageTimecode(usage.StartFrame, usage.Rate);

            var rowGrid = new Grid { ColumnSpacing = AppTheme.Spacing.Sm };
            rowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            rowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            rowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var tcBlock = new TextBlock
            {
                Text = tc,
                FontFamily = AppTheme.FontFamily.Mono,
                FontSize = AppTheme.FontSize.Xs,
                Foreground = AppTheme.Accent.ReadableBrush,
                VerticalAlignment = VerticalAlignment.Center,
            };
            var desc = multiTimeline ? $"{usage.TimelineName} \u00b7 {usage.TrackLabel}" : $"Track {usage.TrackLabel}";
            var trackBlock = new TextBlock
            {
                Text = desc,
                FontSize = AppTheme.FontSize.Xs,
                Foreground = AppTheme.Text.SecondaryBrush,
                TextTrimming = TextTrimming.CharacterEllipsis,
                VerticalAlignment = VerticalAlignment.Center,
            };
            var openIcon = new FluentIcon
            {
                Width = AppTheme.IconSize.Xxs,
                Height = AppTheme.IconSize.Xxs,
                Icon = Icons.ChevronRight,
                Fill = AppTheme.Text.TertiaryBrush,
                VerticalAlignment = VerticalAlignment.Center,
            };
            Grid.SetColumn(tcBlock, 0);
            Grid.SetColumn(trackBlock, 1);
            Grid.SetColumn(openIcon, 2);
            rowGrid.Children.Add(tcBlock);
            rowGrid.Children.Add(trackBlock);
            rowGrid.Children.Add(openIcon);

            var btn = new Button
            {
                HorizontalAlignment = HorizontalAlignment.Stretch,
                HorizontalContentAlignment = HorizontalAlignment.Stretch,
                MinHeight = AppTheme.ComponentSize.CompactButtonHeight,
                Padding = AppTheme.Padding.SmMdXs,
                Background = AppTheme.Background.RaisedBrush,
                BorderBrush = AppTheme.Border.SubtleBrush,
                BorderThickness = new Thickness(AppTheme.BorderWidth.Thin),
                CornerRadius = AppTheme.CornerRadius.XsSm,
                Content = rowGrid,
            };
            var captured = usage;
            btn.Click += (_, _) => RevealClipInTimelineRequested?.Invoke(this, captured);
            MediaAssetUsageList.Children.Add(btn);
        }

        if (usages.Count > 8)
        {
            MediaAssetUsageList.Children.Add(new TextBlock
            {
                Text = $"+ {usages.Count - 8} more clip{(usages.Count - 8 == 1 ? "" : "s")}",
                FontSize = AppTheme.FontSize.Xs,
                Foreground = AppTheme.Text.TertiaryBrush,
            });
        }
    }

    private void MediaAssetRevealInTimeline_Click(object sender, RoutedEventArgs e)
    {
        if (_mediaAssetUsages.Count > 0)
            RevealClipInTimelineRequested?.Invoke(this, _mediaAssetUsages[0]);
    }

    private static string FormatUsageTimecode(int frame, FrameRate rate)
    {
        var fps = Math.Max(1, rate.Nominal);
        var f = Math.Max(0, frame);
        var frames = f % fps;
        var totalSeconds = f / fps;
        var seconds = totalSeconds % 60;
        var minutes = (totalSeconds / 60) % 60;
        var hours = totalSeconds / 3600;
        return hours > 0
            ? $"{hours:D2}:{minutes:D2}:{seconds:D2}:{frames:D2}"
            : $"{minutes:D2}:{seconds:D2}:{frames:D2}";
    }
}
