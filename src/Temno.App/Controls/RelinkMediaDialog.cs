using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Microsoft.UI.Xaml.Shapes;
using Temno.App.Controls.Shared;
using Temno.App.Services;
using Temno.App.Theme;
using Temno.Core.Editing;
using Temno.Core.Models;
using Temno.Core.Session;
using Temno.Core.Ui;
using Temno.Mcp;
using Windows.Foundation;
using Windows.Storage.Pickers;
using Windows.UI;
using WinRT.Interop;
using Path = System.IO.Path;

namespace Temno.App.Controls;

/// <summary>
/// WP-459: Relink Offline Media dialog matching Figma 03-relink-dialog (11:2214).
/// Supports folder-wide filename matching, single-file locate with automatic sibling match,
/// unreferenced package-media suggestions, portability indicators, and optional display-name updates.
/// </summary>
public static class RelinkMediaDialog
{
    private sealed class RowState
    {
        public required OfflineMediaEntry Offline { get; init; }
        public RelinkCandidate? Candidate { get; set; }
        public bool IsChecked { get; set; }
        public bool UpdateDisplayName { get; set; }
        public string? ErrorMessage { get; set; }
    }

    public static async Task<IReadOnlyList<RelinkMediaRequest>?> ShowAsync(
        XamlRoot xamlRoot,
        nint windowHandle,
        ProjectSession session,
        string? focusMediaId = null)
    {
        ArgumentNullException.ThrowIfNull(xamlRoot);
        ArgumentNullException.ThrowIfNull(session);

        var offlineEntries = await Task.Run(() =>
            MediaRelinkPlanner.FindOfflineEntries(
                session,
                focusMediaId,
                ToolExecutor.TryProbeCandidateDimensions)).ConfigureAwait(true);
        if (offlineEntries.Count == 0)
            return null;

        var rows = new List<RowState>(offlineEntries.Count);
        foreach (var entry in offlineEntries)
        {
            rows.Add(new RowState
            {
                Offline = entry,
                Candidate = entry.SuggestedMatch,
                IsChecked = entry.SuggestedMatch is not null,
                UpdateDisplayName = false,
            });
        }

        var dialog = AppDialog.Create(xamlRoot);
        dialog.Title = "Relink Offline Media";
        dialog.CloseButtonText = "Cancel";
        dialog.DefaultButton = ContentDialogButton.Primary;
        dialog.Resources["ContentDialogMaxWidth"] = 700.0;

        var leadText = new TextBlock
        {
            Text = rows.Count == 1
                ? "1 file in this project could not be found. Pick a replacement file below, or scan a folder to match filenames."
                : $"{rows.Count} files in this project could not be found. Pick a folder to match by filename, or locate individual files below.",
            FontSize = AppTheme.FontSize.SmMd,
            Foreground = AppTheme.Text.SecondaryBrush,
            TextWrapping = TextWrapping.WrapWholeWords,
        };

        var folderStatusText = new TextBlock
        {
            FontSize = AppTheme.FontSize.Xs,
            Foreground = AppTheme.Accent.ReadableBrush,
            TextWrapping = TextWrapping.WrapWholeWords,
            Visibility = Visibility.Collapsed,
        };

        var readyCountText = new TextBlock
        {
            FontSize = AppTheme.FontSize.SmMd,
            Foreground = AppTheme.Text.TertiaryBrush,
            VerticalAlignment = VerticalAlignment.Center,
        };

        var rowsHost = new StackPanel { Spacing = AppTheme.Spacing.SmMd };

        void SyncPrimaryButton()
        {
            var ready = rows.Count(r => r.Candidate is not null);
            var selected = rows.Count(r => r.Candidate is not null && r.IsChecked);
            readyCountText.Text = $"{ready} of {rows.Count} ready to relink";
            dialog.PrimaryButtonText = selected == 1 ? "Relink 1 file" : $"Relink {selected} files";
            dialog.IsPrimaryButtonEnabled = selected > 0;
        }

        void RebuildRows()
        {
            rowsHost.Children.Clear();
            foreach (var row in rows)
                rowsHost.Children.Add(BuildRowCard(row, session, windowHandle, rows, folderStatusText, RebuildRows, SyncPrimaryButton));
            SyncPrimaryButton();
        }

        // Top "Relink from folder…" action card
        var chooseFolderBtn = new Button
        {
            MinHeight = AppTheme.ComponentSize.ControlHeight,
            Padding = AppTheme.Padding.Control,
            CornerRadius = AppTheme.CornerRadius.XsSm,
            Background = AppTheme.Background.ProminentBrush,
            BorderBrush = AppTheme.Border.PrimaryBrush,
            BorderThickness = new Thickness(AppTheme.BorderWidth.Thin),
            Foreground = AppTheme.Text.PrimaryBrush,
            VerticalAlignment = VerticalAlignment.Center,
            Content = BuildIconLabel(Icons.Folder, "Choose folder\u2026", AppTheme.Text.PrimaryBrush),
        };
        AutomationProperties.SetName(chooseFolderBtn, "Choose folder to match offline media");

        chooseFolderBtn.Click += async (_, _) =>
        {
            chooseFolderBtn.IsEnabled = false;
            try
            {
                var picker = new FolderPicker
                {
                    SuggestedStartLocation = PickerLocationId.VideosLibrary,
                    ViewMode = PickerViewMode.List,
                };
                picker.FileTypeFilter.Add("*");
                InitializeWithWindow.Initialize(picker, windowHandle);
                var folder = await picker.PickSingleFolderAsync();
                if (folder is null) return;

                var matches = await Task.Run(() =>
                    MediaRelinkPlanner.PlanFolderRelink(
                        session.PackagePath,
                        rows.Select(r => r.Offline).ToList(),
                        folder.Path,
                        ToolExecutor.TryProbeCandidateDimensions)).ConfigureAwait(true);

                var matched = 0;
                foreach (var row in rows)
                {
                    if (!matches.TryGetValue(row.Offline.MediaRef, out var cand)) continue;
                    row.Candidate = cand;
                    row.IsChecked = true;
                    row.ErrorMessage = null;
                    matched++;
                }

                folderStatusText.Text = matched > 0
                    ? $"Matched {matched} of {rows.Count} offline file{(rows.Count == 1 ? "" : "s")} in {folder.Name}."
                    : $"No matching filenames found in {folder.Name}.";
                folderStatusText.Foreground = matched > 0 ? AppTheme.Status.SuccessBrush : AppTheme.Status.WarningBrush;
                folderStatusText.Visibility = Visibility.Visible;
                RebuildRows();
            }
            catch (Exception ex)
            {
                folderStatusText.Text = $"Could not scan folder: {ex.Message}";
                folderStatusText.Foreground = AppTheme.Status.ErrorBrush;
                folderStatusText.Visibility = Visibility.Visible;
            }
            finally
            {
                chooseFolderBtn.IsEnabled = true;
            }
        };

        var folderCardGrid = new Grid { ColumnSpacing = AppTheme.Spacing.MdLg };
        folderCardGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        folderCardGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var folderLeft = new StackPanel { Spacing = AppTheme.Spacing.Xxs };
        folderLeft.Children.Add(new TextBlock
        {
            Text = "Relink from folder\u2026",
            FontSize = AppTheme.FontSize.Md,
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
            Foreground = AppTheme.Text.PrimaryBrush,
        });
        folderLeft.Children.Add(new TextBlock
        {
            Text = "Search a folder and its subfolders for matching filenames.",
            FontSize = AppTheme.FontSize.Sm,
            Foreground = AppTheme.Text.TertiaryBrush,
            TextWrapping = TextWrapping.WrapWholeWords,
        });
        folderLeft.Children.Add(folderStatusText);
        Grid.SetColumn(folderLeft, 0);
        Grid.SetColumn(chooseFolderBtn, 1);
        folderCardGrid.Children.Add(folderLeft);
        folderCardGrid.Children.Add(chooseFolderBtn);

        var folderCard = new Border
        {
            Background = AppTheme.Background.RaisedBrush,
            BorderBrush = AppTheme.Border.SubtleBrush,
            BorderThickness = new Thickness(AppTheme.BorderWidth.Thin),
            CornerRadius = AppTheme.CornerRadius.Sm,
            Padding = AppTheme.Padding.MdLg,
            Child = folderCardGrid,
        };

        var sectionHeader = new Grid();
        sectionHeader.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        sectionHeader.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var sectionTitle = new TextBlock
        {
            Text = "Offline media",
            FontSize = AppTheme.FontSize.SmMd,
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
            Foreground = AppTheme.Text.SecondaryBrush,
            VerticalAlignment = VerticalAlignment.Center,
        };
        Grid.SetColumn(sectionTitle, 0);
        Grid.SetColumn(readyCountText, 1);
        sectionHeader.Children.Add(sectionTitle);
        sectionHeader.Children.Add(readyCountText);

        var scroll = new ScrollViewer
        {
            MaxHeight = 380,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            Content = rowsHost,
        };

        var root = new StackPanel
        {
            Width = 600,
            Spacing = AppTheme.Spacing.MdLg,
        };
        root.Children.Add(leadText);
        root.Children.Add(folderCard);
        root.Children.Add(sectionHeader);
        root.Children.Add(scroll);

        RebuildRows();
        dialog.Content = root;

        var result = await dialog.ShowAsync();
        if (result != ContentDialogResult.Primary)
            return null;

        var requests = rows
            .Where(r => r.IsChecked && r.Candidate is not null)
            .Select(r => new RelinkMediaRequest(
                r.Offline.MediaRef,
                r.Candidate!.FullPath,
                UpdateDisplayName: r.UpdateDisplayName))
            .ToList();
        return requests.Count > 0 ? requests : null;
    }

    private static Border BuildRowCard(
        RowState row,
        ProjectSession session,
        nint windowHandle,
        List<RowState> allRows,
        TextBlock folderStatusText,
        Action rebuildRows,
        Action syncPrimaryButton)
    {
        var stack = new StackPanel { Spacing = AppTheme.Spacing.SmMd };

        // Header strip: CheckBox | Offline hatched well | Name + Missing path | Usage pill
        var header = new Grid { ColumnSpacing = AppTheme.Spacing.Md };
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var check = new CheckBox
        {
            MinWidth = 0,
            MinHeight = 0,
            Padding = AppTheme.Padding.None,
            IsEnabled = row.Candidate is not null,
            IsChecked = row.Candidate is not null && row.IsChecked,
            VerticalAlignment = VerticalAlignment.Center,
        };
        AutomationProperties.SetName(check, $"Relink {row.Offline.Name}");
        check.Checked += (_, _) => { row.IsChecked = true; syncPrimaryButton(); };
        check.Unchecked += (_, _) => { row.IsChecked = false; syncPrimaryButton(); };
        Grid.SetColumn(check, 0);
        header.Children.Add(check);

        var offlineWell = BuildHatchedOfflineWell(52, 34);
        Grid.SetColumn(offlineWell, 1);
        header.Children.Add(offlineWell);

        var titleStack = new StackPanel { Spacing = AppTheme.Spacing.Xxs, VerticalAlignment = VerticalAlignment.Center };
        titleStack.Children.Add(new TextBlock
        {
            Text = row.Offline.Name,
            FontSize = AppTheme.FontSize.Md,
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
            Foreground = AppTheme.Text.PrimaryBrush,
            TextTrimming = TextTrimming.CharacterEllipsis,
        });
        var shortMissing = MediaRelinkPlanner.FormatShortDisplayPath(row.Offline.MissingDisplayPath);
        var missingLabel = new TextBlock
        {
            Text = $"Missing {shortMissing}",
            FontSize = AppTheme.FontSize.Xs,
            Foreground = AppTheme.Text.TertiaryBrush,
            TextTrimming = TextTrimming.CharacterEllipsis,
        };
        ToolTipService.SetToolTip(missingLabel, row.Offline.MissingDisplayPath);
        titleStack.Children.Add(missingLabel);
        Grid.SetColumn(titleStack, 2);
        header.Children.Add(titleStack);

        if (row.Offline.TimelineClipCount > 0)
        {
            var n = row.Offline.TimelineClipCount;
            var usagePill = new Border
            {
                Background = AppTheme.Background.ProminentBrush,
                BorderBrush = AppTheme.Border.PrimaryBrush,
                BorderThickness = new Thickness(AppTheme.BorderWidth.Thin),
                CornerRadius = AppTheme.CornerRadius.XsSm,
                Padding = AppTheme.Padding.SmXxs,
                VerticalAlignment = VerticalAlignment.Center,
                Child = BuildIconLabel(
                    Icons.Timeline,
                    $"In timeline \u00b7 {n} clip{(n == 1 ? "" : "s")}",
                    AppTheme.Text.SecondaryBrush,
                    iconSize: AppTheme.IconSize.Xxs,
                    fontSize: AppTheme.FontSize.Xs),
            };
            Grid.SetColumn(usagePill, 3);
            header.Children.Add(usagePill);
        }

        stack.Children.Add(header);

        if (row.Candidate is { } cand)
        {
            stack.Children.Add(BuildCandidateSubCard(row, cand, session, windowHandle, allRows, folderStatusText, rebuildRows));
        }
        else
        {
            stack.Children.Add(BuildUnresolvedSubCard(row, session, windowHandle, allRows, folderStatusText, rebuildRows));
        }

        return new Border
        {
            Background = AppTheme.Background.RaisedBrush,
            BorderBrush = row.Candidate is not null && row.IsChecked
                ? AppTheme.Accent.BrandBrush
                : AppTheme.Border.SubtleBrush,
            BorderThickness = new Thickness(AppTheme.BorderWidth.Thin),
            CornerRadius = AppTheme.CornerRadius.Sm,
            Padding = AppTheme.Padding.Md,
            Child = stack,
        };
    }

    private static Border BuildCandidateSubCard(
        RowState row,
        RelinkCandidate cand,
        ProjectSession session,
        nint windowHandle,
        List<RowState> allRows,
        TextBlock folderStatusText,
        Action rebuildRows)
    {
        var body = new StackPanel { Spacing = AppTheme.Spacing.Sm };

        var topGrid = new Grid { ColumnSpacing = AppTheme.Spacing.SmMd };
        topGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        topGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        topGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var thumbWell = BuildCandidateThumb(cand, row.Offline.Type);
        Grid.SetColumn(thumbWell, 0);
        topGrid.Children.Add(thumbWell);

        var infoStack = new StackPanel { Spacing = AppTheme.Spacing.Xxs, VerticalAlignment = VerticalAlignment.Center };
        var displayPath = cand.ProjectRelativePath ?? MediaRelinkPlanner.FormatShortDisplayPath(cand.FullPath);
        var pathText = new TextBlock
        {
            Text = displayPath,
            FontSize = AppTheme.FontSize.SmMd,
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
            Foreground = AppTheme.Text.PrimaryBrush,
            TextTrimming = TextTrimming.CharacterEllipsis,
        };
        ToolTipService.SetToolTip(pathText, cand.FullPath);
        infoStack.Children.Add(pathText);

        var metaParts = new List<string> { CapitalizeKind(row.Offline.Type) };
        if (cand.Width is > 0 && cand.Height is > 0)
            metaParts.Add($"{cand.Width} \u00d7 {cand.Height}");
        if (cand.FileSizeBytes > 0)
            metaParts.Add(MediaRelinkPlanner.FormatFileSize(cand.FileSizeBytes));
        if (!string.IsNullOrWhiteSpace(cand.Reason))
            metaParts.Add(cand.Reason);
        infoStack.Children.Add(new TextBlock
        {
            Text = string.Join(" \u00b7 ", metaParts),
            FontSize = AppTheme.FontSize.Xs,
            Foreground = AppTheme.Text.TertiaryBrush,
            TextWrapping = TextWrapping.WrapWholeWords,
        });
        Grid.SetColumn(infoStack, 1);
        topGrid.Children.Add(infoStack);

        var changeBtn = new Button
        {
            MinHeight = AppTheme.ComponentSize.CompactButtonHeight,
            Padding = AppTheme.Padding.SmMdXs,
            CornerRadius = AppTheme.CornerRadius.XsSm,
            Background = AppTheme.Background.RaisedBrush,
            BorderBrush = AppTheme.Border.PrimaryBrush,
            BorderThickness = new Thickness(AppTheme.BorderWidth.Thin),
            Foreground = AppTheme.Text.SecondaryBrush,
            FontSize = AppTheme.FontSize.Sm,
            VerticalAlignment = VerticalAlignment.Center,
            Content = "Choose a different file\u2026",
        };
        changeBtn.Click += async (_, _) => await PickSingleFileAsync(row, session, windowHandle, allRows, folderStatusText, rebuildRows);
        Grid.SetColumn(changeBtn, 2);
        topGrid.Children.Add(changeBtn);

        body.Children.Add(topGrid);

        // Badges strip: source kind badge + portability pill
        var badges = new StackPanel { Orientation = Orientation.Horizontal, Spacing = AppTheme.Spacing.Sm };
        var kindLabel = cand.SourceKind switch
        {
            "suggested" => "Suggested match",
            "folder" => "Matched in folder",
            "sibling" => "Sibling match",
            _ => "Located file",
        };
        badges.Children.Add(new Border
        {
            Background = AppTheme.Accent.SelectedBrush,
            CornerRadius = AppTheme.CornerRadius.XsSm,
            Padding = AppTheme.Padding.SmXxs,
            Child = new TextBlock
            {
                Text = kindLabel,
                FontSize = AppTheme.FontSize.Xs,
                Foreground = AppTheme.Accent.ReadableBrush,
            },
        });

        badges.Children.Add(new Border
        {
            Background = cand.IsPortable ? AppTheme.Status.SuccessFillBrush : AppTheme.Background.RaisedBrush,
            BorderBrush = cand.IsPortable ? AppTheme.Status.SuccessBrush : AppTheme.Border.SubtleBrush,
            BorderThickness = new Thickness(AppTheme.BorderWidth.Thin),
            CornerRadius = AppTheme.CornerRadius.XsSm,
            Padding = AppTheme.Padding.SmXxs,
            Child = BuildIconLabel(
                cand.IsPortable ? Icons.CheckmarkCircle : Icons.Link,
                cand.IsPortable
                    ? "In the project folder \u00b7 stays portable"
                    : "Linked from outside the project",
                cand.IsPortable ? AppTheme.Status.SuccessBrush : AppTheme.Text.SecondaryBrush,
                iconSize: AppTheme.IconSize.Xxs,
                fontSize: AppTheme.FontSize.Xs),
        });
        body.Children.Add(badges);

        // Optional display name update toggle (OFF by default)
        if (!string.Equals(row.Offline.Name, cand.SuggestedDisplayName, StringComparison.Ordinal))
        {
            var renameCheck = new CheckBox
            {
                MinHeight = 0,
                Padding = AppTheme.Padding.LeftXxs,
                IsChecked = row.UpdateDisplayName,
                Content = new TextBlock
                {
                    Text = $"Update display name to \u201c{cand.SuggestedDisplayName}\u201d",
                    FontSize = AppTheme.FontSize.Sm,
                    Foreground = AppTheme.Text.SecondaryBrush,
                    TextTrimming = TextTrimming.CharacterEllipsis,
                },
            };
            renameCheck.Checked += (_, _) => row.UpdateDisplayName = true;
            renameCheck.Unchecked += (_, _) => row.UpdateDisplayName = false;
            body.Children.Add(renameCheck);
        }

        if (!string.IsNullOrEmpty(row.ErrorMessage))
        {
            body.Children.Add(new TextBlock
            {
                Text = row.ErrorMessage,
                FontSize = AppTheme.FontSize.Xs,
                Foreground = AppTheme.Status.ErrorBrush,
                TextWrapping = TextWrapping.WrapWholeWords,
            });
        }

        return new Border
        {
            Background = AppTheme.Background.SurfaceBrush,
            BorderBrush = AppTheme.Border.PrimaryBrush,
            BorderThickness = new Thickness(AppTheme.BorderWidth.Thin),
            CornerRadius = AppTheme.CornerRadius.Sm,
            Padding = AppTheme.Padding.SmMd,
            Child = body,
        };
    }

    private static Border BuildUnresolvedSubCard(
        RowState row,
        ProjectSession session,
        nint windowHandle,
        List<RowState> allRows,
        TextBlock folderStatusText,
        Action rebuildRows)
    {
        var grid = new Grid { ColumnSpacing = AppTheme.Spacing.SmMd };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var hasError = !string.IsNullOrEmpty(row.ErrorMessage);
        var msgRow = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = AppTheme.Spacing.Sm,
            VerticalAlignment = VerticalAlignment.Center,
        };
        msgRow.Children.Add(new FluentIcon
        {
            Width = AppTheme.IconSize.Xs,
            Height = AppTheme.IconSize.Xs,
            Icon = hasError ? Icons.Warning : Icons.Info,
            Fill = hasError ? AppTheme.Status.ErrorBrush : AppTheme.Text.TertiaryBrush,
            VerticalAlignment = VerticalAlignment.Center,
        });
        msgRow.Children.Add(new TextBlock
        {
            Text = hasError
                ? row.ErrorMessage!
                : "No automatic match found \u2014 locate the replacement file on disk.",
            FontSize = AppTheme.FontSize.Sm,
            Foreground = hasError ? AppTheme.Status.ErrorBrush : AppTheme.Text.TertiaryBrush,
            TextWrapping = TextWrapping.WrapWholeWords,
            MaxWidth = 390,
        });
        Grid.SetColumn(msgRow, 0);
        grid.Children.Add(msgRow);

        var locateBtn = new Button
        {
            MinHeight = AppTheme.ComponentSize.CompactButtonHeight,
            Padding = AppTheme.Padding.SmMdXs,
            CornerRadius = AppTheme.CornerRadius.XsSm,
            Background = AppTheme.Background.ProminentBrush,
            BorderBrush = AppTheme.Border.PrimaryBrush,
            BorderThickness = new Thickness(AppTheme.BorderWidth.Thin),
            Foreground = AppTheme.Text.PrimaryBrush,
            VerticalAlignment = VerticalAlignment.Center,
            Content = BuildIconLabel(Icons.Folder, "Locate\u2026", AppTheme.Text.PrimaryBrush, iconSize: AppTheme.IconSize.Xs, fontSize: AppTheme.FontSize.Sm),
        };
        AutomationProperties.SetName(locateBtn, $"Locate replacement for {row.Offline.Name}");
        locateBtn.Click += async (_, _) => await PickSingleFileAsync(row, session, windowHandle, allRows, folderStatusText, rebuildRows);
        Grid.SetColumn(locateBtn, 1);
        grid.Children.Add(locateBtn);

        return new Border
        {
            Background = AppTheme.Background.SurfaceBrush,
            BorderBrush = hasError ? AppTheme.Status.ErrorBrush : AppTheme.Border.SubtleBrush,
            BorderThickness = new Thickness(AppTheme.BorderWidth.Thin),
            CornerRadius = AppTheme.CornerRadius.Sm,
            Padding = AppTheme.Padding.SmMd,
            Child = grid,
        };
    }

    private static async Task PickSingleFileAsync(
        RowState row,
        ProjectSession session,
        nint windowHandle,
        List<RowState> allRows,
        TextBlock folderStatusText,
        Action rebuildRows)
    {
        var picker = new FileOpenPicker
        {
            ViewMode = PickerViewMode.Thumbnail,
            SuggestedStartLocation = PickerLocationId.VideosLibrary,
        };
        foreach (var ext in ExtensionsForClipType(row.Offline.Type))
            picker.FileTypeFilter.Add(ext);
        if (picker.FileTypeFilter.Count == 0)
            picker.FileTypeFilter.Add("*");
        InitializeWithWindow.Initialize(picker, windowHandle);

        var file = await picker.PickSingleFileAsync();
        if (file is null) return;

        var extPicked = Path.GetExtension(file.Path);
        if (MediaLibraryCommands.TryGetTypeFromExtension(extPicked, out var pickedType) && pickedType != row.Offline.Type)
        {
            row.ErrorMessage = $"Cannot relink {row.Offline.Type} asset '{row.Offline.Name}' to {pickedType} file '{file.Name}'.";
            rebuildRows();
            return;
        }

        if (MediaRelinkPlanner.IsRedirectedPath(file.Path, out var resolvedTarget))
        {
            row.ErrorMessage = string.IsNullOrWhiteSpace(resolvedTarget)
                ? $"'{file.Name}' is a link or redirected path. Pick the real target file directly."
                : $"'{file.Name}' links to '{resolvedTarget}'. Pick the target file directly to confirm it.";
            rebuildRows();
            return;
        }

        var candidate = await Task.Run(() =>
        {
            var (w, h) = ToolExecutor.TryProbeCandidateDimensions(file.Path, row.Offline.Type);
            return MediaRelinkPlanner.BuildCandidate(
                session.PackagePath,
                file.Path,
                row.Offline.Type,
                sourceKind: "located",
                reason: "selected manually",
                width: w,
                height: h);
        }).ConfigureAwait(true);

        row.Candidate = candidate;
        row.IsChecked = true;
        row.ErrorMessage = null;

        // Automatically match remaining unresolved siblings in the same directory
        var unresolved = allRows.Where(r => r != row && r.Candidate is null).Select(r => r.Offline).ToList();
        if (unresolved.Count > 0)
        {
            var siblingMatches = await Task.Run(() =>
                MediaRelinkPlanner.MatchSiblings(
                    session.PackagePath,
                    unresolved,
                    file.Path,
                    ToolExecutor.TryProbeCandidateDimensions)).ConfigureAwait(true);

            var autoMatched = 0;
            foreach (var other in allRows)
            {
                if (other == row || other.Candidate is not null) continue;
                if (!siblingMatches.TryGetValue(other.Offline.MediaRef, out var sib)) continue;
                other.Candidate = sib;
                other.IsChecked = true;
                other.ErrorMessage = null;
                autoMatched++;
            }

            if (autoMatched > 0)
            {
                folderStatusText.Text = $"Also matched {autoMatched} sibling offline file{(autoMatched == 1 ? "" : "s")} in the same folder.";
                folderStatusText.Foreground = AppTheme.Status.SuccessBrush;
                folderStatusText.Visibility = Visibility.Visible;
            }
        }

        rebuildRows();
    }

    private static IReadOnlyList<string> ExtensionsForClipType(ClipType type)
    {
        var list = new List<string>();
        foreach (var ext in MediaLibraryCommands.SupportedFileExtensions)
        {
            if (MediaLibraryCommands.TryGetTypeFromExtension(ext, out var mapped) && mapped == type)
                list.Add(ext);
        }
        return list;
    }

    private static Border BuildCandidateThumb(RelinkCandidate cand, ClipType type)
    {
        const double w = 48;
        const double h = 32;
        var container = new Grid { Width = w, Height = h };

        if (type == ClipType.image && File.Exists(cand.FullPath))
        {
            try
            {
                var bmp = new BitmapImage
                {
                    DecodePixelWidth = 96,
                    CreateOptions = BitmapCreateOptions.IgnoreImageCache,
                    UriSource = new Uri(cand.FullPath),
                };
                container.Children.Add(new Image
                {
                    Source = bmp,
                    Stretch = Stretch.UniformToFill,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center,
                });
            }
            catch
            {
                container.Children.Add(BuildTypeGlyph(type));
            }
        }
        else
        {
            container.Children.Add(BuildTypeGlyph(type));
        }

        return new Border
        {
            Width = w,
            Height = h,
            Background = AppTheme.Background.BaseBrush,
            BorderBrush = AppTheme.Border.SubtleBrush,
            BorderThickness = new Thickness(AppTheme.BorderWidth.Thin),
            CornerRadius = AppTheme.CornerRadius.XsSm,
            Child = container,
        };
    }

    private static FluentIcon BuildTypeGlyph(ClipType type) => new()
    {
        Width = AppTheme.IconSize.Xs,
        Height = AppTheme.IconSize.Xs,
        Icon = type switch
        {
            ClipType.video => Icons.Video,
            ClipType.audio => Icons.MusicNote2,
            ClipType.image => Icons.Image,
            _ => Icons.Document,
        },
        Fill = AppTheme.Text.TertiaryBrush,
        HorizontalAlignment = HorizontalAlignment.Center,
        VerticalAlignment = VerticalAlignment.Center,
    };

    public static Border BuildHatchedOfflineWell(double width, double height)
    {
        var grid = new Grid { Width = width, Height = height };
        var canvas = new Canvas
        {
            Width = width,
            Height = height,
            IsHitTestVisible = false,
            Clip = new RectangleGeometry { Rect = new Rect(0, 0, width, height) },
        };
        var hatchBrush = new SolidColorBrush(Color.FromArgb(0x28, 0xF2, 0xC9, 0x4C));
        for (double x = -height; x < width + height; x += 8)
        {
            canvas.Children.Add(new Line
            {
                X1 = x,
                Y1 = height,
                X2 = x + height,
                Y2 = 0,
                Stroke = hatchBrush,
                StrokeThickness = 1,
            });
        }
        grid.Children.Add(canvas);
        grid.Children.Add(new FluentIcon
        {
            Width = AppTheme.IconSize.Xs,
            Height = AppTheme.IconSize.Xs,
            Icon = Icons.Warning,
            Fill = AppTheme.Status.WarningBrush,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
        });

        return new Border
        {
            Width = width,
            Height = height,
            Background = AppTheme.Background.BaseBrush,
            BorderBrush = AppTheme.Status.WarningBrush,
            BorderThickness = new Thickness(AppTheme.BorderWidth.Thin),
            CornerRadius = AppTheme.CornerRadius.XsSm,
            Child = grid,
        };
    }

    private static StackPanel BuildIconLabel(
        IconDefinition icon,
        string label,
        Brush brush,
        double iconSize = AppTheme.IconSize.Xs,
        double fontSize = AppTheme.FontSize.SmMd)
    {
        var sp = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = AppTheme.Spacing.Xs,
            VerticalAlignment = VerticalAlignment.Center,
        };
        sp.Children.Add(new FluentIcon
        {
            Width = iconSize,
            Height = iconSize,
            Icon = icon,
            Fill = brush,
            VerticalAlignment = VerticalAlignment.Center,
        });
        sp.Children.Add(new TextBlock
        {
            Text = label,
            FontSize = fontSize,
            Foreground = brush,
            VerticalAlignment = VerticalAlignment.Center,
        });
        return sp;
    }

    private static string CapitalizeKind(ClipType type) => type switch
    {
        ClipType.video => "Video",
        ClipType.audio => "Audio",
        ClipType.image => "Image",
        ClipType.lottie => "Lottie",
        ClipType.subtitle => "Subtitle",
        _ => type.ToString(),
    };
}
