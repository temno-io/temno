using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Temno.App.Controls.Shared;
using Temno.App.Services;
using Temno.App.Theme;
using Temno.App.ViewModels;
using Temno.Core.Editing;
using Temno.Core.Models;
using Temno.Core.Session;
using Temno.Core.Ui;
using Temno.Mcp;
using Windows.ApplicationModel.DataTransfer;
using Windows.Storage;
using Windows.Storage.Pickers;

namespace Temno.App.Controls.MediaPanel;

public sealed partial class MediaLibraryControl
{
    // --- Context Menus ---

    private MenuFlyout BuildMediaContextMenu(MediaEntryItem item)
    {
        var multi = _selectedMediaIds.Count > 1;
        var targetIds = multi ? _selectedMediaIds.ToList() : new List<string> { item.Id };

        var menu = new MenuFlyout { ShouldConstrainToRootBounds = true };
        WindowPopout.SetConstrainContextMenu(menu, true);

        if (!multi)
        {
            if (!item.IsAdjustmentLayer)
            {
                var openSrc = new MenuFlyoutItem { Text = "Open in Source monitor" };
                openSrc.Click += (_, _) => OpenSourceTabRequested?.Invoke(this, item);
                menu.Items.Add(openSrc);
            }

            var addTl = new MenuFlyoutItem { Text = "Add to timeline at playhead" };
            addTl.Click += (_, _) => InsertAtPlayheadRequested?.Invoke(this, item);
            menu.Items.Add(addTl);

            if (CanDetectMoments(item))
                menu.Items.Add(BuildDetectMomentsSubMenu(item));

            if (!item.IsAdjustmentLayer)
            {
                var propsItem = new MenuFlyoutItem { Text = "Properties" };
                propsItem.Click += (_, _) => OpenPropertiesRequested?.Invoke(this, EventArgs.Empty);
                menu.Items.Add(propsItem);
            }

            if (item.UsageCount > 0)
            {
                var revealTl = new MenuFlyoutItem { Text = "Reveal in Timeline" };
                revealTl.Click += (_, _) => RevealClipInTimelineRequested?.Invoke(this, item.Usages[0]);
                menu.Items.Add(revealTl);
            }

            if (!item.IsAdjustmentLayer)
            {
                var revealExp = new MenuFlyoutItem
                {
                    Text = "Reveal in Explorer",
                    IsEnabled = !item.IsOffline && !string.IsNullOrEmpty(item.SourcePath) && File.Exists(item.SourcePath),
                };
                revealExp.Click += (_, _) =>
                {
                    if (!string.IsNullOrEmpty(item.SourcePath) && File.Exists(item.SourcePath))
                        AppSession.RevealInExplorer(item.SourcePath);
                };
                menu.Items.Add(revealExp);
            }

            menu.Items.Add(new MenuFlyoutSeparator());

            if (!item.IsAdjustmentLayer)
            {
                var relink = new MenuFlyoutItem { Text = item.IsOffline ? "Relink offline media\u2026" : "Relink\u2026" };
                relink.Click += async (_, _) => await RelinkMediaAsync(item.Id, item.Name);
                menu.Items.Add(relink);
            }

            var rename = new MenuFlyoutItem { Text = "Rename", KeyboardAcceleratorTextOverride = "F2" };
            rename.Click += (_, _) => DispatcherQueue?.TryEnqueue(DispatcherQueuePriority.Low, () => StartInlineMediaRename(item.Id));
            menu.Items.Add(rename);
        }

        var labelSub = new MenuFlyoutSubItem { Text = "Label" };
        var currentLabel = multi ? null : item.ColorLabel;
        var noneItem = new ToggleMenuFlyoutItem { Text = "None", IsChecked = !multi && currentLabel is null };
        noneItem.Click += (_, _) => SetColorLabelForMedia(targetIds, null);
        labelSub.Items.Add(noneItem);
        labelSub.Items.Add(new MenuFlyoutSeparator());
        foreach (var swatch in MediaLabelPalette.Swatches)
        {
            var key = swatch.Id;
            var swItem = new ToggleMenuFlyoutItem
            {
                Text = swatch.Name,
                IsChecked = !multi && string.Equals(currentLabel, key, StringComparison.OrdinalIgnoreCase),
            };
            swItem.Click += (_, _) => SetColorLabelForMedia(targetIds, key);
            labelSub.Items.Add(swItem);
        }
        menu.Items.Add(labelSub);

        var tagsItem = new MenuFlyoutItem { Text = "Tags\u2026" };
        tagsItem.Click += async (_, _) => await ShowEditTagsDialogAsync(targetIds);
        menu.Items.Add(tagsItem);

        var moveItem = new MenuFlyoutItem { Text = "Move to folder\u2026" };
        moveItem.Click += async (_, _) => await MoveMediaIdsInteractiveAsync(targetIds);
        menu.Items.Add(moveItem);

        var newFolderFromSel = new MenuFlyoutItem { Text = "New folder from selection" };
        newFolderFromSel.Click += (_, _) => DispatcherQueue?.TryEnqueue(DispatcherQueuePriority.Low, () => CreateFolderFromMediaIds(targetIds));
        menu.Items.Add(newFolderFromSel);

        menu.Items.Add(new MenuFlyoutSeparator());

        var selectUnused = new MenuFlyoutItem { Text = "Select unused" };
        selectUnused.Click += (_, _) => SelectUnusedMediaAction();
        menu.Items.Add(selectUnused);

        var orgAgent = new MenuFlyoutItem { Text = "Organize with Agent\u2026" };
        orgAgent.Click += (_, _) => StartOrganizeWithAgent(scopedToSelection: true);
        menu.Items.Add(orgAgent);

        menu.Items.Add(new MenuFlyoutSeparator());

        var remove = new MenuFlyoutItem
        {
            Text = multi ? $"Remove {targetIds.Count} items from project" : "Remove from project",
            KeyboardAcceleratorTextOverride = "Delete",
        };
        remove.Click += (_, _) => RemoveMediaIds(targetIds);
        menu.Items.Add(remove);

        return menu;
    }

    private MenuFlyout BuildFolderContextMenu(MediaFolderItem folder)
    {
        var menu = new MenuFlyout { ShouldConstrainToRootBounds = true };
        WindowPopout.SetConstrainContextMenu(menu, true);

        var open = new MenuFlyoutItem { Text = "Open folder" };
        open.Click += (_, _) => NavigateToMediaFolder(folder.Id);
        menu.Items.Add(open);

        var rename = new MenuFlyoutItem { Text = "Rename", KeyboardAcceleratorTextOverride = "F2" };
        rename.Click += (_, _) => DispatcherQueue?.TryEnqueue(DispatcherQueuePriority.Low, () => StartInlineFolderRename(folder.Id));
        menu.Items.Add(rename);

        var labelSub = new MenuFlyoutSubItem { Text = "Label" };
        var noneItem = new ToggleMenuFlyoutItem { Text = "None", IsChecked = folder.ColorLabel is null };
        noneItem.Click += (_, _) => SetColorLabelForFolder(folder.Id, null);
        labelSub.Items.Add(noneItem);
        labelSub.Items.Add(new MenuFlyoutSeparator());
        foreach (var swatch in MediaLabelPalette.Swatches)
        {
            var key = swatch.Id;
            var swItem = new ToggleMenuFlyoutItem
            {
                Text = swatch.Name,
                IsChecked = string.Equals(folder.ColorLabel, key, StringComparison.OrdinalIgnoreCase),
            };
            swItem.Click += (_, _) => SetColorLabelForFolder(folder.Id, key);
            labelSub.Items.Add(swItem);
        }
        menu.Items.Add(labelSub);

        var move = new MenuFlyoutItem { Text = "Move to folder\u2026" };
        move.Click += async (_, _) => await MoveFolderInteractiveAsync(folder);
        menu.Items.Add(move);

        menu.Items.Add(new MenuFlyoutSeparator());

        var del = new MenuFlyoutItem { Text = "Delete folder\u2026", KeyboardAcceleratorTextOverride = "Delete" };
        del.Click += async (_, _) => await DeleteFolderInteractiveAsync(folder);
        menu.Items.Add(del);

        return menu;
    }

    // --- Keyboard Shortcut Entry Points ---

    public bool TryStartInlineRename()
    {
        if (_selectedMediaIds.Count == 1)
        {
            StartInlineMediaRename(_selectedMediaIds.First());
            return true;
        }
        if (!string.IsNullOrEmpty(_selectedFolderId))
        {
            StartInlineFolderRename(_selectedFolderId);
            return true;
        }
        return false;
    }

    public void SelectAllVisible()
    {
        _selectedFolderId = null;
        _selectedMediaIds.Clear();
        foreach (var item in _visibleOrderedMedia)
            _selectedMediaIds.Add(item.Id);
        _selectionAnchorMediaId = _visibleOrderedMedia.FirstOrDefault()?.Id;
        UpdateMediaSelectionVisuals();
        MediaSelectionChanged?.Invoke(this, EventArgs.Empty);
        ReportStatus(_selectedMediaIds.Count == 1
            ? "1 media item selected"
            : $"{_selectedMediaIds.Count} media items selected");
    }

    public bool TryNavigateUp()
    {
        var session = AppSession.Current.Session;
        if (session is null || _currentMediaFolderId is null) return false;
        var current = session.Manifest.Folders.FirstOrDefault(f => f.Id == _currentMediaFolderId);
        NavigateToMediaFolder(current?.ParentFolderId);
        return true;
    }

    public bool TryDeleteSelected()
    {
        if (_selectedMediaIds.Count > 0)
        {
            var visibleIds = _visibleOrderedMedia.Select(m => m.Id).ToHashSet(StringComparer.Ordinal);
            var targets = _selectedMediaIds.Where(visibleIds.Contains).ToList();
            if (targets.Count == 0) return false;
            RemoveMediaIds(targets);
            return true;
        }
        if (!string.IsNullOrEmpty(_selectedFolderId))
        {
            var folder = _visibleSubfolders.FirstOrDefault(f => f.Id == _selectedFolderId);
            if (folder is not null)
            {
                _ = DeleteFolderInteractiveAsync(folder);
                return true;
            }
        }
        return false;
    }

    // --- Selection Bar Handlers ---

    private void SelectionNewFolder_Click(object sender, RoutedEventArgs e)
        => CreateFolderFromMediaIds(_selectedMediaIds.ToList());

    private async void SelectionMove_Click(object sender, RoutedEventArgs e)
        => await MoveMediaIdsInteractiveAsync(_selectedMediaIds.ToList());

    private void SelectionLabel_Click(object sender, RoutedEventArgs e)
    {
        var targetIds = _selectedMediaIds.ToList();
        if (targetIds.Count == 0) return;

        var menu = new MenuFlyout { Placement = FlyoutPlacementMode.TopEdgeAlignedLeft, ShouldConstrainToRootBounds = true };
        WindowPopout.SetConstrainContextMenu(menu, true);
        var noneItem = new MenuFlyoutItem { Text = "None" };
        noneItem.Click += (_, _) => SetColorLabelForMedia(targetIds, null);
        menu.Items.Add(noneItem);
        menu.Items.Add(new MenuFlyoutSeparator());
        foreach (var swatch in MediaLabelPalette.Swatches)
        {
            var key = swatch.Id;
            var item = new MenuFlyoutItem { Text = swatch.Name };
            item.Click += (_, _) => SetColorLabelForMedia(targetIds, key);
            menu.Items.Add(item);
        }
        menu.ShowAt(SelectionLabelBtn);
    }

    private void SelectionMore_Click(object sender, RoutedEventArgs e)
    {
        var targetIds = _selectedMediaIds.ToList();
        if (targetIds.Count == 0) return;

        var menu = new MenuFlyout { Placement = FlyoutPlacementMode.TopEdgeAlignedRight, ShouldConstrainToRootBounds = true };
        WindowPopout.SetConstrainContextMenu(menu, true);
        var tags = new MenuFlyoutItem { Text = "Add tags\u2026" };
        tags.Click += async (_, _) => await ShowEditTagsDialogAsync(targetIds);
        menu.Items.Add(tags);

        var agent = new MenuFlyoutItem { Text = "Organize with Agent\u2026" };
        agent.Click += (_, _) => StartOrganizeWithAgent(scopedToSelection: true);
        menu.Items.Add(agent);

        menu.Items.Add(new MenuFlyoutSeparator());

        var remove = new MenuFlyoutItem { Text = $"Remove {targetIds.Count} items from project" };
        remove.Click += (_, _) => RemoveMediaIds(targetIds);
        menu.Items.Add(remove);

        menu.ShowAt(SelectionMoreBtn);
    }

    private void SelectionClear_Click(object sender, RoutedEventArgs e)
    {
        _selectedMediaIds.Clear();
        UpdateMediaSelectionVisuals();
        MediaSelectionChanged?.Invoke(this, EventArgs.Empty);
    }

    // --- Import & External Drag/Drop ---

    private async void ImportMedia_Click(object sender, RoutedEventArgs e)
        => await ImportMediaAsync();

    public async Task ImportMediaAsync()
    {
        if (AppSession.Current.Session is null) return;
        try
        {
            var picker = new FileOpenPicker
            {
                ViewMode = PickerViewMode.List,
                SuggestedStartLocation = PickerLocationId.VideosLibrary,
            };
            foreach (var ext in MediaImportService.SupportedExtensions) picker.FileTypeFilter.Add(ext);
            WinRT.Interop.InitializeWithWindow.Initialize(picker, MainWindowHandle());

            var files = await picker.PickMultipleFilesAsync();
            if (files is null || files.Count == 0) return;
            await ImportPathsAsync(files.Select(f => f.Path).ToList());
        }
        catch (Exception ex)
        {
            ReportStatus("Import failed: " + ex.Message);
            ShowMediaError("Import failed", ex.Message + " Check the file path and try again.");
        }
    }

    private async void ImportFolder_Click(object sender, RoutedEventArgs e)
        => await ImportFolderAsync();

    private async Task ImportFolderAsync()
    {
        if (AppSession.Current.Session is null) return;
        try
        {
            var picker = new FolderPicker
            {
                ViewMode = PickerViewMode.List,
                SuggestedStartLocation = PickerLocationId.VideosLibrary,
            };
            picker.FileTypeFilter.Add("*");
            WinRT.Interop.InitializeWithWindow.Initialize(picker, MainWindowHandle());

            var folder = await picker.PickSingleFolderAsync();
            if (folder is null) return;
            await ImportPathsAsync([folder.Path]);
        }
        catch (Exception ex)
        {
            ReportStatus("Folder import failed: " + ex.Message);
            ShowMediaError("Folder import failed", ex.Message + " Check the folder path and try again.");
        }
    }

    private async void LinkMedia_Click(object sender, RoutedEventArgs e)
    {
        if (AppSession.Current.Session is null) return;
        try
        {
            var picker = new FileOpenPicker
            {
                ViewMode = PickerViewMode.List,
                SuggestedStartLocation = PickerLocationId.VideosLibrary,
            };
            foreach (var ext in MediaImportService.SupportedExtensions) picker.FileTypeFilter.Add(ext);
            WinRT.Interop.InitializeWithWindow.Initialize(picker, MainWindowHandle());

            var files = await picker.PickMultipleFilesAsync();
            if (files is null || files.Count == 0) return;
            await ImportPathsAsync(files.Select(f => f.Path).ToList(), referenceInPlace: true);
        }
        catch (Exception ex)
        {
            ReportStatus("Link failed: " + ex.Message);
            ShowMediaError("Link failed", ex.Message + " Check the file path and try again.");
        }
    }

    public void HandleExternalDragOver(DragEventArgs e)
    {
        if (e.Handled) return;
        if (AppSession.Current.Session is not null && e.DataView.Contains(StandardDataFormats.StorageItems))
        {
            e.AcceptedOperation = DataPackageOperation.Copy;
            if (e.DragUIOverride is not null)
            {
                e.DragUIOverride.Caption = "Import media or folder";
                e.DragUIOverride.IsCaptionVisible = true;
                e.DragUIOverride.IsGlyphVisible = true;
            }
        }
        else
        {
            e.AcceptedOperation = DataPackageOperation.None;
        }
    }

    public async Task HandleExternalDropAsync(DragEventArgs e)
    {
        if (AppSession.Current.Session is null || !e.DataView.Contains(StandardDataFormats.StorageItems)) return;
        var deferral = e.GetDeferral();
        try
        {
            var items = await e.DataView.GetStorageItemsAsync();
            var paths = new List<string>();
            foreach (var item in items)
            {
                if (item is StorageFolder folder)
                    paths.Add(folder.Path);
                else if (item is StorageFile file && MediaImportService.IsSupported(file.Path))
                    paths.Add(file.Path);
            }
            if (paths.Count > 0) await ImportPathsAsync(paths);
            else
            {
                ReportStatus("No supported media files or folders were dropped.");
                ShowMediaError("Nothing imported", "No supported media files or folders were dropped. Use video, image, audio, or a folder containing media.");
            }
        }
        catch (Exception ex)
        {
            ReportStatus("Import failed: " + ex.Message);
            ShowMediaError("Import failed", ex.Message + " Check the file path and try again.");
        }
        finally
        {
            deferral.Complete();
        }
    }

    public async Task ImportPathsAsync(IReadOnlyList<string> paths, bool referenceInPlace = false)
    {
        var session = AppSession.Current.Session;
        if (session is null || paths.Count == 0) return;

        _importCts?.Cancel();
        _importCts?.Dispose();
        _importCts = new CancellationTokenSource();
        var ct = _importCts.Token;

        var verb = referenceInPlace ? "Linking" : "Importing";
        ReportStatus($"{verb} {paths.Count} file(s)…");
        BeginMediaBusy(verb + "…", () => _importCts.Cancel());
        MediaImportService.ImportOutcome outcome;
        try
        {
            outcome = await _importer.ImportAsync(session, paths, ct, referenceInPlace, folderId: _currentMediaFolderId);
        }
        catch (OperationCanceledException)
        {
            ReportStatus("Import cancelled.");
            return;
        }
        catch (Exception ex)
        {
            ReportStatus("Import failed: " + ex.Message);
            ShowMediaError("Import failed", ex.Message + " Check the file path and try again.");
            return;
        }
        finally
        {
            EndMediaBusy();
        }

        SessionMutated?.Invoke(this, EventArgs.Empty);
        var cancelled = ct.IsCancellationRequested;
        var msg = outcome.Imported > 0 ? $"Imported {outcome.Imported} file(s)." : "Nothing imported.";
        if (cancelled) msg += " Remaining files were skipped.";
        if (outcome.Errors.Count > 0)
        {
            msg += $"  {outcome.Errors.Count} skipped — {outcome.Errors[0]}";
            ShowMediaError(
                "Some files were skipped",
                outcome.Errors[0] + " Import the files again after fixing the path or type.");
        }
        ReportStatus(msg);
    }

    // --- Library Mutations ---

    private void SetColorLabelForMedia(IReadOnlyList<string> mediaIds, string? colorLabel)
    {
        var session = AppSession.Current.Session;
        if (session is null || mediaIds.Count == 0) return;
        var res = MediaLibraryCommands.SetMediaLabel(session, mediaIds, colorLabel);
        if (!res.Ok)
        {
            ReportStatus(res.Error ?? "Could not set color label");
            return;
        }
        SessionMutated?.Invoke(this, EventArgs.Empty);
        ReportStatus(colorLabel is null
            ? $"Cleared color label on {mediaIds.Count} item{(mediaIds.Count == 1 ? "" : "s")}"
            : $"Labeled {mediaIds.Count} item{(mediaIds.Count == 1 ? "" : "s")} \u00b7 {MediaLabelPalette.DisplayNameFor(colorLabel)}");
    }

    private void SetColorLabelForFolder(string folderId, string? colorLabel)
    {
        var session = AppSession.Current.Session;
        if (session is null) return;
        var res = MediaLibraryCommands.SetFolderLabel(session, [folderId], colorLabel);
        if (!res.Ok)
        {
            ReportStatus(res.Error ?? "Could not set folder label");
            return;
        }
        SessionMutated?.Invoke(this, EventArgs.Empty);
    }

    private async Task ShowEditTagsDialogAsync(IReadOnlyList<string> mediaIds)
    {
        var session = AppSession.Current.Session;
        if (session is null || mediaIds.Count == 0) return;

        var dialog = AppDialog.Create(XamlRoot);
        dialog.Title = mediaIds.Count == 1 ? "Edit tags" : $"Add tags to {mediaIds.Count} items";
        dialog.PrimaryButtonText = "Save";
        dialog.CloseButtonText = "Cancel";
        dialog.DefaultButton = ContentDialogButton.Primary;

        var existingTags = mediaIds.Count == 1
            ? (session.Manifest.Entries.FirstOrDefault(e => e.Id == mediaIds[0])?.Tags ?? [])
            : [];

        var box = new TextBox
        {
            Header = mediaIds.Count == 1 ? "Tags (comma-separated)" : "Tags to add (comma-separated)",
            Text = string.Join(", ", existingTags),
            PlaceholderText = "e.g. b-roll, interview, selects",
            Width = 340,
        };
        dialog.Content = box;

        if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;
        var parsed = (box.Text ?? "").Split([',', ';'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

        var res = mediaIds.Count == 1
            ? MediaLibraryCommands.SetMediaTags(session, mediaIds[0], parsed)
            : MediaLibraryCommands.AddMediaTags(session, mediaIds, parsed);
        if (!res.Ok)
        {
            ReportStatus(res.Error ?? "Could not update tags");
            return;
        }
        SessionMutated?.Invoke(this, EventArgs.Empty);
        ReportStatus("Updated tags");
    }

    private void CreateFolderFromMediaIds(IReadOnlyList<string> mediaIds)
    {
        var session = AppSession.Current.Session;
        if (session is null || mediaIds.Count == 0) return;

        var res = MediaLibraryCommands.CreateFolderFromSelection(session, "New Folder", _currentMediaFolderId, mediaIds, out var folderId);
        if (!res.Ok || folderId is null)
        {
            ReportStatus(res.Error ?? "Could not create folder from selection");
            return;
        }
        _selectedMediaIds.Clear();
        _selectedFolderId = folderId;
        _renamingFolderId = folderId;
        SessionMutated?.Invoke(this, EventArgs.Empty);
        ReportStatus($"Created folder with {mediaIds.Count} item{(mediaIds.Count == 1 ? "" : "s")}");
    }

    private void RemoveMediaIds(IReadOnlyList<string> mediaIds)
    {
        var session = AppSession.Current.Session;
        if (session is null || mediaIds.Count == 0) return;

        var res = MediaLibraryCommands.RemoveMediaEntries(session, mediaIds);
        if (!res.Ok)
        {
            ReportStatus(res.Error ?? "Remove failed");
            return;
        }
        foreach (var id in mediaIds) _selectedMediaIds.Remove(id);
        SessionMutated?.Invoke(this, EventArgs.Empty);
        ReportStatus(mediaIds.Count == 1 ? "Removed 1 item" : $"Removed {mediaIds.Count} items");
    }

    private async Task MoveMediaIdsInteractiveAsync(IReadOnlyList<string> mediaIds)
    {
        if (mediaIds.Count == 0) return;
        var destination = await ChooseMediaDestinationAsync(mediaIds.Count == 1 ? "Move media" : $"Move {mediaIds.Count} items");
        if (destination is null) return;
        var session = AppSession.Current.Session;
        if (session is null) return;

        var result = MediaLibraryCommands.MoveAssets(session, mediaIds, destination.Id);
        if (!result.Ok)
        {
            ReportStatus(result.Error ?? "Could not move media");
            return;
        }
        SessionMutated?.Invoke(this, EventArgs.Empty);
        ReportStatus($"Moved {mediaIds.Count} item{(mediaIds.Count == 1 ? "" : "s")} \u2192 {destination.Label}");
    }

    private async Task MoveFolderInteractiveAsync(MediaFolderItem folder)
    {
        var destination = await ChooseMediaDestinationAsync("Move folder", excludeFolderId: folder.Id);
        if (destination is null) return;
        var session = AppSession.Current.Session;
        if (session is null) return;

        var result = MediaLibraryCommands.MoveFolders(session, [folder.Id], destination.Id);
        if (!result.Ok)
        {
            ReportStatus(result.Error ?? "Could not move folder");
            return;
        }
        SessionMutated?.Invoke(this, EventArgs.Empty);
        ReportStatus($"Moved folder \u00b7 {folder.Name} \u2192 {destination.Label}");
    }

    private async Task DeleteFolderInteractiveAsync(MediaFolderItem folder)
    {
        var session = AppSession.Current.Session;
        if (session is null) return;

        var descendants = MediaLibraryCommands.CollectFolderIdsIncludingDescendants(session.Manifest, [folder.Id]);
        var assetCount = session.Manifest.Entries.Count(e => e.FolderId is not null && descendants.Contains(e.FolderId));
        var subCount = descendants.Count - 1;

        var deleteContents = false;
        if (assetCount > 0 || subCount > 0)
        {
            var dialog = AppDialog.Create(XamlRoot);
            dialog.Title = $"Delete folder \u201c{folder.Name}\u201d?";
            dialog.Content = new TextBlock
            {
                Text = $"This folder contains {assetCount} media item{(assetCount == 1 ? "" : "s")}" +
                       (subCount > 0 ? $" and {subCount} subfolder{(subCount == 1 ? "" : "s")}" : "") +
                       ". Keep the media in the parent folder, or delete the media and any clips using it?",
                TextWrapping = TextWrapping.WrapWholeWords,
                MaxWidth = 420,
                Foreground = AppTheme.Text.SecondaryBrush,
            };
            dialog.PrimaryButtonText = "Move items to parent";
            dialog.SecondaryButtonText = "Delete items too";
            dialog.CloseButtonText = "Cancel";
            dialog.DefaultButton = ContentDialogButton.Primary;

            var choice = await dialog.ShowAsync();
            if (choice == ContentDialogResult.None) return;
            deleteContents = choice == ContentDialogResult.Secondary;
        }

        var res = MediaLibraryCommands.DeleteFolders(session, [folder.Id], deleteContents, out var outcome);
        if (!res.Ok)
        {
            ReportStatus(res.Error ?? "Could not delete folder");
            return;
        }
        _selectedFolderId = null;
        _expandedFolderIds.Remove(folder.Id);
        SessionMutated?.Invoke(this, EventArgs.Empty);
        ReportStatus(deleteContents
            ? $"Deleted folder \u00b7 {folder.Name} ({outcome.AssetsDeleted} item{(outcome.AssetsDeleted == 1 ? "" : "s")} removed)"
            : $"Deleted folder \u00b7 {folder.Name} ({outcome.AssetsMoved} item{(outcome.AssetsMoved == 1 ? "" : "s")} moved to parent)");
    }

    private void SelectUnusedMediaAction()
    {
        var session = AppSession.Current.Session;
        if (session is null) return;

        var unusedIds = MediaLibraryCommands.SelectUnusedMedia(session);
        if (unusedIds.Count == 0)
        {
            ReportStatus("All media items are currently used on a timeline.");
            return;
        }

        _mediaFilter = _mediaFilter with { UnusedOnly = true, InTimelineOnly = false };
        _selectedMediaIds.Clear();
        foreach (var id in unusedIds) _selectedMediaIds.Add(id);
        _selectionAnchorMediaId = unusedIds[0];
        MediaFocusRequested?.Invoke(this, EventArgs.Empty);
        SyncMediaViewOptions();
        RefreshMediaWorkspace();
        MediaSelectionChanged?.Invoke(this, EventArgs.Empty);
        ReportStatus($"Selected {unusedIds.Count} unused media item{(unusedIds.Count == 1 ? "" : "s")}");
    }

    private void StartOrganizeWithAgent(bool scopedToSelection)
    {
        var session = AppSession.Current.Session;
        if (session is null) return;

        var prompt = scopedToSelection && _selectedMediaIds.Count > 0
            ? $"Organize these {_selectedMediaIds.Count} selected media items in my library into clean, logical folders using organize_media: " +
              string.Join(", ", _selectedMediaIds.Take(12).Select(MediaName)) +
              (_selectedMediaIds.Count > 12 ? $" (and {_selectedMediaIds.Count - 12} more)." : ".")
            : "Inspect my media library with get_media and organize all unfiled assets into clean, logical folders (for example Footage, Audio, Images, Graphics) using organize_media. Propose the folder plan before moving anything if it's ambiguous.";

        OrganizeWithAgentRequested?.Invoke(this, prompt);
    }

    private void NewFolder_Click(object sender, RoutedEventArgs e)
        => CreateNewFolder();

    public void CreateNewFolder()
    {
        var session = AppSession.Current.Session;
        if (session is null) return;

        var baseName = "New Folder";
        var siblingNames = session.Manifest.Folders
            .Where(f => f.ParentFolderId == _currentMediaFolderId)
            .Select(f => f.Name)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var candidate = baseName;
        var suffix = 2;
        while (siblingNames.Contains(candidate))
            candidate = $"{baseName} {suffix++}";

        var result = MediaLibraryCommands.CreateFolder(session, candidate, _currentMediaFolderId, out var folderId);
        if (!result.Ok || folderId is null)
        {
            ReportStatus(result.Error ?? "Could not create folder");
            return;
        }
        var folderState = _mediaViewState.WithGroupBy(MediaLibraryGroupBy.Folders);
        if (folderState != _mediaViewState)
        {
            _mediaViewState = folderState;
            MediaLibraryViewStore.Save(_mediaViewState);
        }
        _selectedMediaIds.Clear();
        _selectedFolderId = folderId;
        _renamingFolderId = folderId;
        SessionMutated?.Invoke(this, EventArgs.Empty);
        ReportStatus($"Created folder \u00b7 {candidate}");
    }

    private async void CreateMatte_Click(object sender, RoutedEventArgs e)
    {
        var session = AppSession.Current.Session;
        if (session is null) return;
        var color = new TextBox { Header = "Color", Text = "#000000", PlaceholderText = "#RRGGBB", MaxLength = 7 };
        var aspect = new ComboBox { Header = "Aspect ratio", ItemsSource = new[] { "Project", "16:9", "9:16", "1:1", "4:3", "9:14", "2.4:1" }, SelectedIndex = 0 };
        var content = new StackPanel { Spacing = AppTheme.Spacing.Md };
        content.Children.Add(color);
        content.Children.Add(aspect);
        var dialog = AppDialog.Create(XamlRoot);
        dialog.Title = "Create matte";
        dialog.Content = content;
        dialog.PrimaryButtonText = "Create";
        dialog.CloseButtonText = "Cancel";
        dialog.DefaultButton = ContentDialogButton.Primary;
        if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;
        var result = MediaLibraryCommands.CreateMatte(
            session,
            color.Text,
            aspect.SelectedItem as string,
            name: null,
            folderId: _currentMediaFolderId,
            out var entry);
        if (!result.Ok || entry is null)
        {
            ReportStatus(result.Error ?? "Could not create matte");
            return;
        }
        SessionMutated?.Invoke(this, EventArgs.Empty);
        ReportStatus($"Created matte \u00b7 {entry.Name}");
    }

    private async Task<MediaFolderDestination?> ChooseMediaDestinationAsync(string title, string? excludeFolderId = null)
    {
        var session = AppSession.Current.Session;
        if (session is null) return null;
        var excluded = excludeFolderId is not null
            ? MediaLibraryCommands.CollectFolderIdsIncludingDescendants(session.Manifest, [excludeFolderId])
            : null;
        var choices = new List<MediaFolderDestination> { new(null, "Project media (root)") };
        choices.AddRange(session.Manifest.Folders
            .Where(f => excluded is null || !excluded.Contains(f.Id))
            .Select(folder => new MediaFolderDestination(
                folder.Id,
                string.Join(" / ", MediaLibraryCommands.FolderPath(session.Manifest, folder.Id).Select(path => path.Name))))
            .OrderBy(choice => choice.Label, StringComparer.CurrentCultureIgnoreCase));
        var picker = new ComboBox { ItemsSource = choices, SelectedIndex = 0, MinWidth = 280 };
        var dialog = AppDialog.Create(XamlRoot);
        dialog.Title = title;
        dialog.Content = picker;
        dialog.PrimaryButtonText = "Move";
        dialog.CloseButtonText = "Cancel";
        dialog.DefaultButton = ContentDialogButton.Primary;
        return await dialog.ShowAsync() == ContentDialogResult.Primary
            ? picker.SelectedItem as MediaFolderDestination
            : null;
    }

    // --- Relink Offline & Online Media ---

    public async Task<bool> RelinkMediaAsync(string mediaRef, string displayName)
    {
        var session = AppSession.Current.Session;
        if (session is null) return false;

        var entry = session.Manifest.Entries.FirstOrDefault(e => e.Id == mediaRef);
        if (entry is not null && MediaLibraryQuery.IsEntryOffline(session, entry, out _, out _))
            return await OpenRelinkOfflineMediaDialogAsync(mediaRef);

        var picker = new FileOpenPicker
        {
            ViewMode = PickerViewMode.List,
            SuggestedStartLocation = PickerLocationId.VideosLibrary,
        };
        foreach (var ext in MediaImportService.SupportedExtensions) picker.FileTypeFilter.Add(ext);
        WinRT.Interop.InitializeWithWindow.Initialize(picker, MainWindowHandle());
        var file = await picker.PickSingleFileAsync();
        if (file is null) return false;

        MediaManifestEntry? probed = null;
        if (entry is not null)
        {
            var clipType = entry.Type;
            var targetPath = file.Path;
            probed = await Task.Run(() =>
            {
                var scratch = new MediaManifestEntry { Id = mediaRef, Type = clipType };
                ToolExecutor.TryProbeRelinkedMediaMetadata(scratch, targetPath);
                return scratch;
            }).ConfigureAwait(true);
        }

        var result = EditCommands.RelinkMediaEntry(
            session,
            mediaRef,
            file.Path,
            probeEntry: probed is null ? null : (e, _) => ToolExecutor.CopyRelinkProbedMetadata(probed, e));
        if (!result.Ok)
        {
            ReportStatus(result.Error ?? "Relink failed");
            return false;
        }
        InvalidateRelinkedCaches([mediaRef]);
        SessionMutated?.Invoke(this, EventArgs.Empty);
        ReportStatus($"Relinked · {displayName} → {file.Name}");
        return true;
    }

    public async Task<bool> OpenRelinkOfflineMediaDialogAsync(string? focusMediaId)
    {
        var session = AppSession.Current.Session;
        if (session is null) return false;

        var offline = MediaRelinkPlanner.FindOfflineEntries(session, focusMediaId);
        if (offline.Count == 0)
        {
            ReportStatus("All project media files are online.");
            return false;
        }

        var requests = await RelinkMediaDialog.ShowAsync(XamlRoot, MainWindowHandle(), session, focusMediaId);
        if (requests is null || requests.Count == 0)
            return false;

        var entryTypes = session.Manifest.Entries.ToDictionary(e => e.Id, e => e.Type, StringComparer.Ordinal);
        var probedByRef = await Task.Run(() =>
        {
            var map = new Dictionary<string, MediaManifestEntry>(StringComparer.Ordinal);
            foreach (var req in requests)
            {
                if (!entryTypes.TryGetValue(req.MediaRef, out var clipType)) continue;
                var scratch = new MediaManifestEntry { Id = req.MediaRef, Type = clipType };
                ToolExecutor.TryProbeRelinkedMediaMetadata(scratch, req.TargetPath);
                map[req.MediaRef] = scratch;
            }
            return map;
        }).ConfigureAwait(true);

        var result = EditCommands.RelinkMediaEntries(
            session,
            requests,
            probeEntry: (entry, _) =>
            {
                if (probedByRef.TryGetValue(entry.Id, out var probed))
                    ToolExecutor.CopyRelinkProbedMetadata(probed, entry);
            });
        if (!result.Ok)
        {
            ReportStatus(result.Error ?? "Relink failed");
            ShowMediaError("Relink failed", result.Error ?? "Could not relink the selected files.");
            return false;
        }

        var relinkedIds = requests.Select(r => r.MediaRef).ToList();
        InvalidateRelinkedCaches(relinkedIds);
        SessionMutated?.Invoke(this, EventArgs.Empty);
        ReportStatus(relinkedIds.Count == 1
            ? $"Relinked \u00b7 {MediaName(relinkedIds[0])}"
            : $"Relinked {relinkedIds.Count} offline files");
        return true;
    }

    private void InvalidateRelinkedCaches(IReadOnlyCollection<string> mediaRefs)
    {
        if (mediaRefs.Count == 0) return;
        var idSet = new HashSet<string>(mediaRefs, StringComparer.Ordinal);
        foreach (var key in _mediaThumbCache.Keys.Where(k => idSet.Contains(k.Id)).ToList())
            _mediaThumbCache.Remove(key);
        foreach (var item in _allMediaItems)
        {
            if (idSet.Contains(item.Id))
                item.Thumbnail = null;
        }
        MediaCachesInvalidated?.Invoke(this, idSet);
    }
}
