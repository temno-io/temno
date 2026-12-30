using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Temno.App.Controls.Shared;
using Temno.App.Services;
using Temno.App.Theme;
using Temno.App.ViewModels;
using Temno.Core.Project;
using Temno.Core.Ui;
using Windows.Foundation;
using Windows.System;

namespace Temno.App.Views;

/// <summary>
/// Project management commands, menus, keyboard shortcuts, and busy-overlay work for <see cref="HomePage"/>.
/// </summary>
public sealed partial class HomePage
{
    private void HomeRoot_PreviewKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (_busy)
            return;

        var focusedIsTextInput = FocusManager.GetFocusedElement(XamlRoot) is TextBox;
        if (focusedIsTextInput)
        {
            if (e.Key == VirtualKey.Escape)
            {
                if (!string.IsNullOrEmpty(SearchBox.Text))
                {
                    SearchBox.Text = "";
                    e.Handled = true;
                }
                else if (_selectionMode || _selectedPaths.Count > 0)
                {
                    SetSelectionMode(false);
                    e.Handled = true;
                }
            }
            return;
        }

        if (IsCtrlDown())
        {
            if (e.Key == VirtualKey.A && _shownProjects.Count > 0)
            {
                e.Handled = true;
                _selectionMode = true;
                foreach (var p in _shownProjects)
                    _selectedPaths.Add(p.Path);
                SyncSelectionStateToItems();
                UpdateSelectionChrome();
                UpdateContextualBanners();
                return;
            }

            if (e.Key == VirtualKey.N)
            {
                e.Handled = true;
                _ = CreateProjectInteractiveAsync();
                return;
            }

            if (e.Key == VirtualKey.O)
            {
                e.Handled = true;
                _ = OpenProjectPickerAsync();
                return;
            }
        }

        if (e.Key == VirtualKey.Escape && (_selectionMode || _selectedPaths.Count > 0))
        {
            e.Handled = true;
            SetSelectionMode(false);
            return;
        }

        if (e.Key == VirtualKey.Delete && _selectedPaths.Count > 0)
        {
            e.Handled = true;
            _ = DeleteProjectsInteractiveAsync(GetSelectedProjects());
            return;
        }

        if (e.Key == VirtualKey.F2 && _selectedPaths.Count == 1)
        {
            var single = GetSelectedProjects().FirstOrDefault();
            if (single is { IsAccessible: true })
            {
                e.Handled = true;
                _ = RenameProjectInteractiveAsync(single);
            }
        }
    }

    private void MoreActions_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement anchor)
            return;

        var menu = new MenuFlyout { MenuFlyoutPresenterStyle = TemnoMenu.MenuPresenterStyle };

        var scanItem = new MenuFlyoutItem { Text = "Find unlisted projects…" };
        scanItem.Click += (_, _) => _ = OpenUnlistedProjectsDialogAsync();
        menu.Items.Add(scanItem);

        var folderItem = new MenuFlyoutItem { Text = "Open Projects folder" };
        folderItem.Click += (_, _) =>
        {
            try { AppSession.OpenProjectsFolder(); }
            catch (Exception ex) { ShowError("Could not open Projects folder", ex.Message); }
        };
        menu.Items.Add(folderItem);

        var missingCount = _allProjects.Count(p => !p.IsAccessible);
        if (missingCount > 0)
        {
            menu.Items.Add(new MenuFlyoutSeparator());
            var cleanupItem = new MenuFlyoutItem
            {
                Text = missingCount == 1
                    ? "Clean up 1 missing entry"
                    : $"Clean up {missingCount} missing entries",
            };
            cleanupItem.Click += (_, _) => CleanupMissingProjects();
            menu.Items.Add(cleanupItem);
        }

        WindowPopout.ShowMenuAt(menu, anchor, PopoutSide.Bottom, PopoutAlignment.Right);
    }

    private void ShowItemMenu(FrameworkElement anchor, ProjectItemViewModel item, Point? pointerPosition)
    {
        var menu = new MenuFlyout { MenuFlyoutPresenterStyle = TemnoMenu.MenuPresenterStyle };
        var bulkContext = item.IsSelected && _selectedPaths.Count > 1;
        var selectedItems = bulkContext ? GetSelectedProjects() : [item];

        var openItem = new MenuFlyoutItem { Text = item.IsAccessible ? "Open" : "Locate or remove…" };
        openItem.Click += (_, _) => TryOpen(item);
        menu.Items.Add(openItem);

        var revealItem = new MenuFlyoutItem { Text = "Reveal in Explorer" };
        revealItem.Click += (_, _) => AppSession.RevealInExplorer(item.Path);
        menu.Items.Add(revealItem);

        if (!bulkContext)
        {
            menu.Items.Add(new MenuFlyoutSeparator());

            var renameItem = new MenuFlyoutItem
            {
                Text = "Rename…",
                IsEnabled = item.IsAccessible,
                KeyboardAcceleratorTextOverride = "F2",
            };
            renameItem.Click += (_, _) => _ = RenameProjectInteractiveAsync(item);
            menu.Items.Add(renameItem);

            var duplicateItem = new MenuFlyoutItem
            {
                Text = "Duplicate",
                IsEnabled = item.IsAccessible,
            };
            duplicateItem.Click += (_, _) => _ = DuplicateProjectInteractiveAsync(item);
            menu.Items.Add(duplicateItem);
        }

        menu.Items.Add(new MenuFlyoutSeparator());

        var removeItem = new MenuFlyoutItem
        {
            Text = bulkContext
                ? $"Remove {selectedItems.Count} projects from list"
                : "Remove from list",
        };
        removeItem.Click += (_, _) => RemoveProjectsFromList(selectedItems);
        menu.Items.Add(removeItem);

        var deleteItem = new MenuFlyoutItem
        {
            Text = bulkContext
                ? $"Delete {selectedItems.Count} projects…"
                : "Delete project…",
            Foreground = AppTheme.Status.ErrorBrush,
            KeyboardAcceleratorTextOverride = "Del",
        };
        deleteItem.Click += (_, _) => _ = DeleteProjectsInteractiveAsync(selectedItems);
        menu.Items.Add(deleteItem);

        if (pointerPosition is { } at)
            WindowPopout.ShowContextMenuAt(menu, anchor, at);
        else
            WindowPopout.ShowMenuAt(menu, anchor, PopoutSide.Bottom, PopoutAlignment.Right);
    }

    private void BulkRemove_Click(object sender, RoutedEventArgs e)
    {
        if (_busy)
            return;
        var selected = GetSelectedProjects();
        if (selected.Count > 0)
            RemoveProjectsFromList(selected);
    }

    private async void BulkDelete_Click(object sender, RoutedEventArgs e)
    {
        if (_busy)
            return;
        var selected = GetSelectedProjects();
        if (selected.Count > 0)
            await DeleteProjectsInteractiveAsync(selected);
    }

    private void CleanupMissing_Click(object sender, RoutedEventArgs e)
    {
        if (!_busy)
            CleanupMissingProjects();
    }

    private async void ManageUnlisted_Click(object sender, RoutedEventArgs e)
        => await OpenUnlistedProjectsDialogAsync();

    private void DismissUnlisted_Click(object sender, RoutedEventArgs e)
    {
        _unlistedBannerDismissed = true;
        UpdateContextualBanners();
    }

    private void RemoveProjectsFromList(IReadOnlyList<ProjectItemViewModel> items)
    {
        if (_busy || items.Count == 0)
            return;

        try
        {
            var removed = AppSession.Current.RemoveManyFromRegistry(items.Select(i => i.Path));
            ReloadProjects(preserveSelection: false);
            if (removed > 0)
            {
                var summary = removed == 1
                    ? $"Removed “{items[0].Name}” from the list. Its files remain on disk."
                    : $"Removed {removed} projects from the list. Their files remain on disk.";
                ShowSuccess("Removed from list", summary);
            }
        }
        catch (Exception ex)
        {
            ShowError("Could not remove from list", ex.Message);
        }
    }

    private void CleanupMissingProjects()
    {
        if (_busy)
            return;
        try
        {
            var removed = AppSession.Current.RemoveMissingFromRegistry();
            ReloadProjects(preserveSelection: false);
            if (removed > 0)
            {
                ShowSuccess(
                    "Missing entries cleaned up",
                    removed == 1
                        ? "Removed 1 missing project from your list."
                        : $"Removed {removed} missing projects from your list.");
            }
        }
        catch (Exception ex)
        {
            ShowError("Could not clean up missing projects", ex.Message);
        }
    }

    private async Task DeleteProjectsInteractiveAsync(IReadOnlyList<ProjectItemViewModel> items)
    {
        if (_busy || items.Count == 0)
            return;

        // Partition up front so an item confirmed as "missing -> remove from list" can never be recycled
        // if its folder reappears on disk while the confirmation dialog is open.
        var toRecycle = items.Where(i => i.IsAccessible).ToList();
        var toUnlistMissing = items.Where(i => !i.IsAccessible).ToList();

        var summaries = items
            .Select(i => new DeleteTargetSummary(i.Name, i.Path, i.IsAccessible, i.Storage?.Size.PackageBytes))
            .ToList();

        if (!await ProjectManagerDialogs.ShowDeleteConfirmationAsync(XamlRoot, summaries))
            return;

        if (toRecycle.Count == 0)
        {
            RemoveProjectsFromList(toUnlistMissing);
            return;
        }

        var label = toRecycle.Count == 1
            ? $"Moving “{toRecycle[0].Name}” to Recycle Bin…"
            : $"Moving {toRecycle.Count} projects to Recycle Bin…";

        BatchDeleteResult? result = null;
        var unlistedMissingCount = 0;
        Exception? unexpectedError = null;
        await RunBusyAsync(label, async () =>
        {
            try
            {
                await CancelAndWaitBackgroundLoadAsync();
                result = await Task.Run(() =>
                    AppSession.Current.DeleteProjectsToRecycleBin(toRecycle.Select(i => i.Path)));
                if (toUnlistMissing.Count > 0)
                    unlistedMissingCount = AppSession.Current.RemoveManyFromRegistry(toUnlistMissing.Select(i => i.Path));
            }
            catch (Exception ex)
            {
                unexpectedError = ex;
            }
        });

        ReloadProjects(preserveSelection: false);
        if (unexpectedError is not null)
        {
            ShowError("Could not delete project", unexpectedError.Message);
            return;
        }

        if (result is not null)
            ReportBatchDeleteOutcome(result, extraRemovedMissing: unlistedMissingCount);
    }

    private async Task RenameProjectInteractiveAsync(ProjectItemViewModel item)
    {
        if (_busy || !item.IsAccessible)
            return;

        var newName = await ProjectManagerDialogs.ShowRenameDialogAsync(XamlRoot, item.Name, item.Path);
        if (string.IsNullOrWhiteSpace(newName))
            return;

        try
        {
            await CancelAndWaitBackgroundLoadAsync();
            AppSession.Current.RenameProject(item.Path, newName);
            ReloadProjects(preserveSelection: false);
            ShowSuccess("Project renamed", $"Renamed “{item.Name}” to “{newName}”.");
        }
        catch (Exception ex)
        {
            ShowError("Could not rename project", ex.Message);
        }
    }

    private async Task DuplicateProjectInteractiveAsync(ProjectItemViewModel item)
    {
        if (_busy || !item.IsAccessible)
            return;

        string? createdPath = null;
        Exception? failure = null;

        await RunBusyAsync($"Duplicating “{item.Name}”…", async () =>
        {
            try
            {
                createdPath = await Task.Run(() => AppSession.Current.DuplicateProject(item.Path));
            }
            catch (Exception ex)
            {
                failure = ex;
            }
        });

        if (failure is not null)
        {
            ShowError("Could not duplicate project", failure.Message);
            return;
        }

        ReloadProjects(preserveSelection: false);
        if (!string.IsNullOrWhiteSpace(createdPath))
        {
            var copyName = ProjectPackageOperations.DisplayNameFromPath(createdPath);
            ShowSuccess("Project duplicated", $"Created “{copyName}”.");
        }
    }

    private async Task OpenUnlistedProjectsDialogAsync()
    {
        if (_busy)
            return;

        IReadOnlyList<DiscoveredProject> discovered = [];
        await RunBusyAsync("Scanning Projects folder…", async () =>
        {
            discovered = await Task.Run(() => AppSession.Current.DiscoverUnmanagedProjects());
        });

        _unlistedProjects = discovered;
        _unlistedBannerDismissed = false;
        UpdateContextualBanners();

        var choice = await ProjectManagerDialogs.ShowUnlistedProjectsDialogAsync(
            XamlRoot,
            discovered,
            AppSession.ProjectsDirectory);
        if (choice is null || choice.Selected.Count == 0)
            return;

        if (choice.Action == UnlistedProjectsAction.AddToList)
        {
            try
            {
                var added = AppSession.Current.RegisterManyProjects(choice.Selected.Select(s => s.Path));
                ReloadProjects(preserveSelection: false);
                ShowSuccess(
                    "Projects added",
                    added == 1
                        ? $"Added “{choice.Selected[0].Name}” back to Home."
                        : $"Added {added} projects back to Home.");
            }
            catch (Exception ex)
            {
                ShowError("Could not add projects", ex.Message);
            }
            return;
        }

        // Delete unlisted packages to Recycle Bin (always confirm with count + size first).
        var targets = choice.Selected
            .Select(s => new DeleteTargetSummary(s.Name, s.Path, IsAccessible: true, s.SizeBytes))
            .ToList();
        if (!await ProjectManagerDialogs.ShowDeleteConfirmationAsync(XamlRoot, targets))
            return;

        BatchDeleteResult? result = null;
        Exception? unexpectedError = null;
        var busyLabel = choice.Selected.Count == 1
            ? $"Moving “{choice.Selected[0].Name}” to Recycle Bin…"
            : $"Moving {choice.Selected.Count} projects to Recycle Bin…";
        await RunBusyAsync(busyLabel, async () =>
        {
            try
            {
                await CancelAndWaitBackgroundLoadAsync();
                result = await Task.Run(() =>
                    AppSession.Current.DeleteProjectsToRecycleBin(
                        choice.Selected.Select(s => s.Path),
                        removeFromRegistry: false));
            }
            catch (Exception ex)
            {
                unexpectedError = ex;
            }
        });

        ReloadProjects(preserveSelection: false);
        if (unexpectedError is not null)
        {
            ShowError("Could not delete project", unexpectedError.Message);
            return;
        }
        if (result is not null)
            ReportBatchDeleteOutcome(result);
    }

    private void ReportBatchDeleteOutcome(BatchDeleteResult result, int extraRemovedMissing = 0)
    {
        var deleted = result.DeletedFromDiskCount;
        var missingRemoved = result.RemovedMissingCount + extraRemovedMissing;
        var sizeLabel = ProjectPackageOperations.FormatByteSize(result.TotalFreedBytes);

        if (result.Failures.Count == 0)
        {
            if (deleted > 0 && missingRemoved > 0)
            {
                ShowSuccess(
                    "Moved to Recycle Bin",
                    $"Moved {deleted} {(deleted == 1 ? "project" : "projects")} ({sizeLabel}) to the Recycle Bin and removed {missingRemoved} missing {(missingRemoved == 1 ? "entry" : "entries")}.");
            }
            else if (deleted > 0)
            {
                var noun = deleted == 1 ? $"“{result.Succeeded[0].Name}”" : $"{deleted} projects";
                ShowSuccess("Moved to Recycle Bin", $"Moved {noun} ({sizeLabel}) to the Recycle Bin.");
            }
            else if (missingRemoved > 0)
            {
                ShowSuccess(
                    "Removed missing entries",
                    missingRemoved == 1
                        ? "Removed 1 missing project from the list."
                        : $"Removed {missingRemoved} missing projects from the list.");
            }
            return;
        }

        var firstFailure = result.Failures[0];
        var failureDetail = result.Failures.Count == 1
            ? $"Could not delete “{firstFailure.Name}”: {firstFailure.Reason}"
            : $"{result.Failures.Count} projects could not be deleted (for example “{firstFailure.Name}”: {firstFailure.Reason}).";

        if (deleted > 0 || missingRemoved > 0)
        {
            ShowWarning(
                "Some projects could not be deleted",
                $"Moved {deleted} ({sizeLabel}) to the Recycle Bin. {failureDetail}");
        }
        else
        {
            ShowError("Could not delete project", failureDetail);
        }
    }

    /// <summary>
    /// The designed state for a missing project — locate it, remove the row, or keep it.
    /// </summary>
    private async Task ShowMissingProjectAsync(ProjectItemViewModel item)
    {
        var dialog = AppDialog.Create(XamlRoot);
        dialog.Title = "Project missing";
        dialog.Content = new TextBlock
        {
            Text = $"“{item.Name}” is no longer at:\n{item.Path}\n\nLocate the moved package, remove it from the list, or keep the entry.",
            TextWrapping = TextWrapping.WrapWholeWords,
        };
        dialog.PrimaryButtonText = "Locate…";
        dialog.SecondaryButtonText = "Remove from list";
        dialog.CloseButtonText = "Keep";
        var choice = await dialog.ShowAsync();
        if (choice == ContentDialogResult.Primary)
        {
            await OpenProjectPickerAsync();
        }
        else if (choice == ContentDialogResult.Secondary)
        {
            RemoveProjectsFromList([item]);
        }
    }

    /// <summary>
    /// DESIGN §4: work under ~200 ms shows nothing; longer work dims Home with a labelled scrim.
    /// </summary>
    private async Task RunBusyAsync(string label, Func<Task> work)
    {
        _busy = true;
        using var delayCts = new CancellationTokenSource();
        var shown = false;

        var showTimer = Task.Delay(200, delayCts.Token).ContinueWith(t =>
        {
            if (t.IsCanceled)
                return;
            DispatcherQueue.TryEnqueue(() =>
            {
                if (delayCts.IsCancellationRequested)
                    return;
                shown = true;
                HomeBusyLabel.Text = label;
                HomeBusyRing.IsActive = true;
                HomeBusyOverlay.Visibility = Visibility.Visible;
            });
        }, TaskScheduler.Default);

        try
        {
            await work();
        }
        finally
        {
            delayCts.Cancel();
            try { await showTimer; } catch { /* expected on cancel */ }
            if (shown || HomeBusyOverlay.Visibility == Visibility.Visible)
            {
                HomeBusyRing.IsActive = false;
                HomeBusyOverlay.Visibility = Visibility.Collapsed;
            }
            _busy = false;
        }
    }
}
