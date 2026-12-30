using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Temno.App.Controls.Shared;
using Temno.App.Theme;
using Temno.App.ViewModels;
using Temno.Core.Project;

namespace Temno.App.Services;

public enum UnlistedProjectsAction
{
    AddToList,
    DeleteToRecycleBin,
}

public sealed record UnlistedProjectsDialogResult(
    UnlistedProjectsAction Action,
    IReadOnlyList<DiscoveredProject> Selected);

public sealed record DeleteTargetSummary(
    string Name,
    string Path,
    bool IsAccessible,
    long? SizeBytes);

/// <summary>
/// Themed dialogs for Home project management (Recycle Bin confirmation, Rename, Unlisted projects).
/// </summary>
public static class ProjectManagerDialogs
{
    private const int MaxNamedRowsInDeleteSummary = 8;

    public static async Task<bool> ShowDeleteConfirmationAsync(
        XamlRoot? xamlRoot,
        IReadOnlyList<DeleteTargetSummary> targets)
    {
        if (targets.Count == 0)
            return false;

        var accessible = targets.Where(t => t.IsAccessible).ToList();
        var missingCount = targets.Count - accessible.Count;
        var knownBytes = accessible.Where(t => t.SizeBytes.HasValue).Sum(t => t.SizeBytes!.Value);
        var hasUnknownSize = accessible.Any(t => !t.SizeBytes.HasValue);

        var body = new StackPanel
        {
            Spacing = AppTheme.Spacing.MdLg,
            MinWidth = AppTheme.ComponentSize.DialogMinContentWidth,
        };

        string leadText;
        if (accessible.Count == 0)
        {
            leadText = targets.Count == 1
                ? $"“{targets[0].Name}” is already missing from disk. Remove its entry from your project list?"
                : $"All {targets.Count} selected projects are already missing from disk. Remove their entries from your project list?";
        }
        else if (targets.Count == 1)
        {
            leadText = $"“{targets[0].Name}” will be moved to the Windows Recycle Bin and removed from your project list. You can restore it from the Recycle Bin later.";
        }
        else
        {
            leadText = missingCount > 0
                ? $"{accessible.Count} project packages will be moved to the Windows Recycle Bin, and {missingCount} missing {(missingCount == 1 ? "entry" : "entries")} will be removed from your project list."
                : $"{accessible.Count} project packages will be moved to the Windows Recycle Bin and removed from your project list. You can restore them from the Recycle Bin later.";
        }

        body.Children.Add(new TextBlock
        {
            Text = accessible.Count == 0 ? leadText : leadText + " Linked files outside the project folders stay in place.",
            FontSize = AppTheme.FontSize.MdLg,
            Foreground = AppTheme.Text.PrimaryBrush,
            TextWrapping = TextWrapping.WrapWholeWords,
        });

        var listStack = new StackPanel { Spacing = AppTheme.Spacing.Xs };
        foreach (var target in targets.Take(MaxNamedRowsInDeleteSummary))
        {
            var row = new Grid { ColumnSpacing = AppTheme.Spacing.Md };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var nameBlock = new TextBlock
            {
                Text = target.Name,
                FontSize = AppTheme.FontSize.Md,
                Foreground = target.IsAccessible ? AppTheme.Text.PrimaryBrush : AppTheme.Text.TertiaryBrush,
                TextTrimming = TextTrimming.CharacterEllipsis,
            };
            var detailBlock = new TextBlock
            {
                Text = !target.IsAccessible
                    ? "Missing"
                    : target.SizeBytes is { } b
                        ? ProjectPackageOperations.FormatStorageSize(b)
                        : "Calculating…",
                FontSize = AppTheme.FontSize.SmMd,
                Foreground = AppTheme.Text.TertiaryBrush,
            };
            Grid.SetColumn(detailBlock, 1);
            row.Children.Add(nameBlock);
            row.Children.Add(detailBlock);
            listStack.Children.Add(row);
        }

        if (targets.Count > MaxNamedRowsInDeleteSummary)
        {
            var extra = targets.Count - MaxNamedRowsInDeleteSummary;
            listStack.Children.Add(new TextBlock
            {
                Text = $"+ {extra} more {(extra == 1 ? "project" : "projects")}",
                FontSize = AppTheme.FontSize.SmMd,
                Foreground = AppTheme.Text.TertiaryBrush,
            });
        }

        if (accessible.Count > 0)
        {
            listStack.Children.Add(new Border
            {
                Height = AppTheme.BorderWidth.Thin,
                Background = AppTheme.Border.DividerBrush,
                Margin = AppTheme.Padding.VXs,
            });
            var totalRow = new Grid { ColumnSpacing = AppTheme.Spacing.Md };
            totalRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            totalRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            totalRow.Children.Add(new TextBlock
            {
                Text = "Project files to move",
                FontSize = AppTheme.FontSize.SmMd,
                FontWeight = FontWeights.SemiBold,
                Foreground = AppTheme.Text.SecondaryBrush,
            });
            var totalValue = new TextBlock
            {
                Text = hasUnknownSize && knownBytes == 0
                    ? "Calculating…"
                    : hasUnknownSize
                        ? $"At least {ProjectPackageOperations.FormatStorageSize(knownBytes)}"
                        : ProjectPackageOperations.FormatStorageSize(knownBytes),
                FontSize = AppTheme.FontSize.SmMd,
                FontWeight = FontWeights.SemiBold,
                Foreground = AppTheme.Text.PrimaryBrush,
            };
            Grid.SetColumn(totalValue, 1);
            totalRow.Children.Add(totalValue);
            listStack.Children.Add(totalRow);
        }

        body.Children.Add(new Border
        {
            Background = AppTheme.Background.RaisedBrush,
            BorderBrush = AppTheme.Border.SubtleBrush,
            BorderThickness = new Thickness(AppTheme.BorderWidth.Thin),
            CornerRadius = AppTheme.CornerRadius.Sm,
            Padding = AppTheme.Padding.Md,
            Child = listStack,
        });

        if (accessible.Count > 0)
        {
            body.Children.Add(new TextBlock
            {
                Text = "To keep project files on disk and only hide them from Home, use Remove from list instead.",
                FontSize = AppTheme.FontSize.Sm,
                Foreground = AppTheme.Text.TertiaryBrush,
                TextWrapping = TextWrapping.WrapWholeWords,
            });
        }

        var dialog = AppDialog.Create(xamlRoot);
        dialog.Title = accessible.Count == 0
            ? (targets.Count == 1 ? "Remove missing entry?" : $"Remove {targets.Count} missing entries?")
            : (targets.Count == 1 ? "Move project to Recycle Bin?" : $"Move {targets.Count} projects to Recycle Bin?");
        dialog.Content = body;
        dialog.PrimaryButtonText = accessible.Count == 0 ? "Remove from list" : "Move to Recycle Bin";
        dialog.CloseButtonText = "Cancel";
        // Destructive default stays on Cancel so an accidental Enter cannot delete projects.
        dialog.DefaultButton = ContentDialogButton.Close;

        if (accessible.Count > 0
            && Application.Current.Resources.TryGetValue("TemnoDialogDangerButton", out var danger)
            && danger is Style dangerStyle)
        {
            dialog.PrimaryButtonStyle = dangerStyle;
        }

        return await dialog.ShowAsync() == ContentDialogResult.Primary;
    }

    public static async Task<string?> ShowRenameDialogAsync(
        XamlRoot? xamlRoot,
        string currentName,
        string currentPath)
    {
        var nameBox = new TextBox
        {
            Text = currentName,
            PlaceholderText = "Project name",
            MaxLength = ProjectPackageOperations.MaxDisplayNameLength,
        };
        AutomationProperties.SetName(nameBox, "New project name");
        ToolTipService.SetToolTip(nameBox, "Enter a new name for this project package");

        var errorText = new TextBlock
        {
            FontSize = AppTheme.FontSize.Sm,
            Foreground = AppTheme.Status.ErrorBrush,
            TextWrapping = TextWrapping.WrapWholeWords,
            Visibility = Visibility.Collapsed,
        };

        var panel = new StackPanel
        {
            Spacing = AppTheme.Spacing.SmMd,
            MinWidth = AppTheme.ComponentSize.DialogMinContentWidth,
        };
        panel.Children.Add(new TextBlock
        {
            Text = "Project name",
            FontSize = AppTheme.FontSize.Md,
            Foreground = AppTheme.Text.SecondaryBrush,
        });
        panel.Children.Add(nameBox);
        panel.Children.Add(errorText);
        panel.Children.Add(new TextBlock
        {
            Text = "Renames the project package folder on disk and updates your project list.",
            FontSize = AppTheme.FontSize.Sm,
            Foreground = AppTheme.Text.TertiaryBrush,
            TextWrapping = TextWrapping.WrapWholeWords,
        });

        var dialog = AppDialog.Create(xamlRoot);
        dialog.Title = "Rename project";
        dialog.Content = panel;
        dialog.PrimaryButtonText = "Rename";
        dialog.CloseButtonText = "Cancel";
        dialog.DefaultButton = ContentDialogButton.Primary;
        dialog.IsPrimaryButtonEnabled = false;

        var parentDir = Path.GetDirectoryName(currentPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)) ?? "";
        var extension = Path.GetExtension(currentPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
        if (!ProjectConstants.IsPackageExtension(extension))
            extension = "." + ProjectConstants.FileExtension;
        var currentFull = Path.TrimEndingDirectorySeparator(Path.GetFullPath(currentPath));

        void Validate()
        {
            var check = ProjectPackageOperations.ValidateDisplayName(nameBox.Text);
            if (!check.IsValid)
            {
                errorText.Text = check.Error ?? "Invalid project name.";
                errorText.Visibility = Visibility.Visible;
                dialog.IsPrimaryButtonEnabled = false;
                return;
            }

            var candidate = Path.TrimEndingDirectorySeparator(
                Path.GetFullPath(Path.Combine(parentDir, check.NormalizedName + extension)));

            if (string.Equals(candidate, currentFull, StringComparison.Ordinal))
            {
                errorText.Visibility = Visibility.Collapsed;
                dialog.IsPrimaryButtonEnabled = false;
                return;
            }

            var isCaseOnly = OperatingSystem.IsWindows()
                && string.Equals(candidate, currentFull, StringComparison.OrdinalIgnoreCase);

            if (!isCaseOnly && (Directory.Exists(candidate) || File.Exists(candidate)))
            {
                errorText.Text = $"A project named “{check.NormalizedName}” already exists in this folder.";
                errorText.Visibility = Visibility.Visible;
                dialog.IsPrimaryButtonEnabled = false;
                return;
            }

            errorText.Visibility = Visibility.Collapsed;
            dialog.IsPrimaryButtonEnabled = true;
        }

        nameBox.TextChanged += (_, _) => Validate();
        dialog.Opened += (_, _) =>
        {
            nameBox.Focus(FocusState.Programmatic);
            nameBox.SelectAll();
            Validate();
        };

        if (await dialog.ShowAsync() != ContentDialogResult.Primary)
            return null;

        var finalCheck = ProjectPackageOperations.ValidateDisplayName(nameBox.Text);
        return finalCheck.IsValid ? finalCheck.NormalizedName : null;
    }

    public static async Task<UnlistedProjectsDialogResult?> ShowUnlistedProjectsDialogAsync(
        XamlRoot? xamlRoot,
        IReadOnlyList<DiscoveredProject> discovered,
        string projectsDirectory)
    {
        var panel = new StackPanel
        {
            Spacing = AppTheme.Spacing.Md,
            MinWidth = AppTheme.ComponentSize.ExportContentMaxWidth - AppTheme.ComponentSize.DialogHorizontalInset,
        };

        var dialog = AppDialog.Create(xamlRoot);
        dialog.Title = "Unlisted projects on disk";
        dialog.CloseButtonText = "Close";
        dialog.DefaultButton = ContentDialogButton.None;

        if (discovered.Count == 0)
        {
            panel.Children.Add(new TextBlock
            {
                Text = "Every project package in your Projects folder is already in your Home list.",
                FontSize = AppTheme.FontSize.MdLg,
                Foreground = AppTheme.Text.PrimaryBrush,
                TextWrapping = TextWrapping.WrapWholeWords,
            });
            panel.Children.Add(new TextBlock
            {
                Text = "Use Open Projects Folder if you want to check disk storage directly in File Explorer.",
                FontSize = AppTheme.FontSize.SmMd,
                Foreground = AppTheme.Text.TertiaryBrush,
                TextWrapping = TextWrapping.WrapWholeWords,
            });
            dialog.PrimaryButtonText = "Open Projects Folder";
            dialog.Content = panel;
            if (await dialog.ShowAsync() == ContentDialogResult.Primary)
                AppSession.OpenProjectsFolder();
            return null;
        }

        var totalBytes = discovered.Sum(d => d.SizeBytes);
        panel.Children.Add(new TextBlock
        {
            Text = $"Found {discovered.Count} unlisted {(discovered.Count == 1 ? "project" : "projects")} ({ProjectPackageOperations.FormatStorageSize(totalBytes)}) in your Projects folder. Add them back to Home or move them to the Recycle Bin.",
            FontSize = AppTheme.FontSize.Md,
            Foreground = AppTheme.Text.SecondaryBrush,
            TextWrapping = TextWrapping.WrapWholeWords,
        });

        var selected = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var checkboxes = new List<(CheckBox Box, DiscoveredProject Item)>(discovered.Count);

        var headerRow = new Grid { ColumnSpacing = AppTheme.Spacing.SmMd };
        headerRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        headerRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        var selectAllBox = new CheckBox { Content = "Select all", IsThreeState = true };
        AutomationProperties.SetName(selectAllBox, "Select all unlisted projects");
        var summaryText = new TextBlock
        {
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Center,
            FontSize = AppTheme.FontSize.SmMd,
            Foreground = AppTheme.Text.TertiaryBrush,
        };
        Grid.SetColumn(summaryText, 1);
        headerRow.Children.Add(selectAllBox);
        headerRow.Children.Add(summaryText);
        panel.Children.Add(headerRow);

        var rowsStack = new StackPanel { Spacing = AppTheme.Spacing.Xs };
        var syncingSelectAll = false;

        void UpdateSummary()
        {
            var chosen = discovered.Where(d => selected.Contains(d.Path)).ToList();
            var bytes = chosen.Sum(d => d.SizeBytes);
            summaryText.Text = chosen.Count == 0
                ? "None selected"
                : $"{chosen.Count} selected · {ProjectPackageOperations.FormatStorageSize(bytes)}";

            dialog.IsPrimaryButtonEnabled = chosen.Count > 0;
            dialog.IsSecondaryButtonEnabled = chosen.Count > 0;

            syncingSelectAll = true;
            try
            {
                selectAllBox.IsChecked = chosen.Count == 0
                    ? false
                    : chosen.Count == discovered.Count
                        ? true
                        : null;
            }
            finally
            {
                syncingSelectAll = false;
            }
        }

        selectAllBox.Click += (_, _) =>
        {
            if (syncingSelectAll)
                return;
            var selectAll = selected.Count < discovered.Count;
            selected.Clear();
            foreach (var (box, item) in checkboxes)
            {
                box.IsChecked = selectAll;
                if (selectAll)
                    selected.Add(item.Path);
            }
            UpdateSummary();
        };

        foreach (var item in discovered)
        {
            var rowGrid = new Grid { ColumnSpacing = AppTheme.Spacing.SmMd };
            rowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            rowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            rowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            rowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var box = new CheckBox
            {
                MinWidth = 0,
                VerticalAlignment = VerticalAlignment.Center,
            };
            AutomationProperties.SetName(box, $"Select {item.Name}");
            box.Checked += (_, _) => { selected.Add(item.Path); UpdateSummary(); };
            box.Unchecked += (_, _) => { selected.Remove(item.Path); UpdateSummary(); };
            checkboxes.Add((box, item));

            var textStack = new StackPanel
            {
                VerticalAlignment = VerticalAlignment.Center,
                Spacing = AppTheme.Spacing.Xxs,
            };
            textStack.Children.Add(new TextBlock
            {
                Text = item.Name,
                FontSize = AppTheme.FontSize.Md,
                FontWeight = FontWeights.SemiBold,
                Foreground = AppTheme.Text.PrimaryBrush,
                TextTrimming = TextTrimming.CharacterEllipsis,
            });
            textStack.Children.Add(new TextBlock
            {
                Text = $"Modified {ProjectItemViewModel.FormatRelative(item.LastModified)}",
                FontSize = AppTheme.FontSize.Sm,
                Foreground = AppTheme.Text.TertiaryBrush,
            });
            Grid.SetColumn(textStack, 1);

            var sizeText = new TextBlock
            {
                Text = ProjectPackageOperations.FormatStorageSize(item.SizeBytes),
                VerticalAlignment = VerticalAlignment.Center,
                FontSize = AppTheme.FontSize.SmMd,
                Foreground = AppTheme.Text.SecondaryBrush,
            };
            Grid.SetColumn(sizeText, 2);

            var revealBtn = new Button
            {
                MinWidth = AppTheme.ComponentSize.CompactButtonHeight,
                MinHeight = AppTheme.ComponentSize.CompactButtonHeight,
                Padding = AppTheme.Padding.Xs,
                Background = new Microsoft.UI.Xaml.Media.SolidColorBrush(Microsoft.UI.Colors.Transparent),
                BorderThickness = new Thickness(0),
                Content = new FluentIcon
                {
                    Width = AppTheme.IconSize.Xs,
                    Height = AppTheme.IconSize.Xs,
                    Fill = AppTheme.Text.SecondaryBrush,
                    Icon = Icons.Folder,
                },
            };
            AutomationProperties.SetName(revealBtn, $"Reveal {item.Name} in Explorer");
            ToolTipService.SetToolTip(revealBtn, item.Path);
            revealBtn.Click += (_, _) => AppSession.RevealInExplorer(item.Path);
            Grid.SetColumn(revealBtn, 3);

            rowGrid.Children.Add(box);
            rowGrid.Children.Add(textStack);
            rowGrid.Children.Add(sizeText);
            rowGrid.Children.Add(revealBtn);

            rowsStack.Children.Add(new Border
            {
                Background = AppTheme.Background.RaisedBrush,
                BorderBrush = AppTheme.Border.SubtleBrush,
                BorderThickness = new Thickness(AppTheme.BorderWidth.Thin),
                CornerRadius = AppTheme.CornerRadius.XsSm,
                Padding = AppTheme.Padding.SmMdXs,
                Child = rowGrid,
            });
        }

        panel.Children.Add(new ScrollViewer
        {
            MaxHeight = AppTheme.GenerationPanel.MaxHeight,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            Content = rowsStack,
        });

        dialog.Content = panel;
        dialog.PrimaryButtonText = "Add to Projects";
        dialog.SecondaryButtonText = "Move to Recycle Bin…";
        dialog.IsPrimaryButtonEnabled = false;
        dialog.IsSecondaryButtonEnabled = false;
        if (Application.Current.Resources.TryGetValue("TemnoDialogDangerButton", out var danger)
            && danger is Style dangerStyle)
        {
            dialog.SecondaryButtonStyle = dangerStyle;
        }

        UpdateSummary();

        var choice = await dialog.ShowAsync();
        var chosenItems = discovered.Where(d => selected.Contains(d.Path)).ToList();
        if (chosenItems.Count == 0)
            return null;

        return choice switch
        {
            ContentDialogResult.Primary => new UnlistedProjectsDialogResult(UnlistedProjectsAction.AddToList, chosenItems),
            ContentDialogResult.Secondary => new UnlistedProjectsDialogResult(UnlistedProjectsAction.DeleteToRecycleBin, chosenItems),
            _ => null,
        };
    }
}
