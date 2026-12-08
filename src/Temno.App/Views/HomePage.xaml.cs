using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Navigation;
using Temno.App.Controls.Shared;
using Temno.App.Services;
using Temno.App.Theme;
using Temno.App.ViewModels;
using Temno.App.Views.Editor;
using Temno.Core.IO;
using Temno.Core.Project;
using Temno.Core.Ui;
using Temno.Core.Updates;
using Windows.ApplicationModel.DataTransfer;
using Windows.Storage;
using Windows.Storage.Pickers;
using Windows.System;
using Windows.UI.Core;
using WinRT.Interop;

namespace Temno.App.Views;

public sealed partial class HomePage : Page
{
    // The unfiltered registry load; ApplyFilterAndSort projects it into ProjectsGrid / ProjectsList.
    private List<ProjectItemViewModel> _allProjects = [];
    private List<ProjectItemViewModel> _shownProjects = [];

    // Multi-select state, view/sort preferences, and background metadata/unlisted discovery.
    private readonly HashSet<string> _selectedPaths = new(StringComparer.OrdinalIgnoreCase);
    private bool _selectionMode;
    private string? _selectionAnchorPath;
    private HomeViewMode _viewMode = HomeViewMode.Grid;
    private HomeProjectSort _sortBy = HomeProjectSort.LastOpened;
    private bool _suppressPreferenceSave;
    private CancellationTokenSource? _backgroundLoadCts;
    private Task? _backgroundLoadTask;
    private IReadOnlyList<DiscoveredProject> _unlistedProjects = [];
    private bool _unlistedBannerDismissed;
    private bool _busy;

    // SortBox.SelectionChanged fires during InitializeComponent, before the rest of the
    // tree (ProjectsGrid, states) exists. The filter/sort handlers stay silent until construction
    // is done; ApplyFilterAndSort null-guards anyway so a stray event can never crash launch.
    private bool _treeReady;

    public HomePage()
    {
        InitializeComponent();
        LoadHomePreferences();
        _treeReady = true;
    }

    protected override void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);
        AppSession.Current.SessionChanged += OnAppSessionChanged;
        AppUpdateService.Current.Changed += OnAppUpdateChanged;
        ApplyUpdateSidebar(AppUpdateService.Current.LastResult);
        _ = AppUpdateService.Current.CheckIfStaleAsync();
        if (AppSession.Current.Session is not null)
        {
            NavigateToEditor();
            return;
        }

        ReloadProjects();
    }

    protected override void OnNavigatedFrom(NavigationEventArgs e)
    {
        base.OnNavigatedFrom(e);
        CancelBackgroundLoad();
        AppSession.Current.SessionChanged -= OnAppSessionChanged;
        AppUpdateService.Current.Changed -= OnAppUpdateChanged;
    }

    private void OnAppSessionChanged(object? sender, EventArgs e)
    {
        DispatcherQueue.TryEnqueue(() =>
        {
            if (AppSession.Current.Session is not null)
                NavigateToEditor();
            else
                ReloadProjects();
        });
    }

    private void OnAppUpdateChanged(object? sender, EventArgs e)
        => DispatcherQueue.TryEnqueue(() => ApplyUpdateSidebar(AppUpdateService.Current.LastResult));

    private void LoadHomePreferences()
    {
        _suppressPreferenceSave = true;
        try
        {
            var prefs = UserPreferences.Load();
            _viewMode = HomeProjectQuery.ParseViewMode(prefs.Home.ViewMode);
            _sortBy = HomeProjectQuery.ParseSort(prefs.Home.SortBy);

            var targetTag = HomeProjectQuery.ToTag(_sortBy);
            foreach (var item in SortBox.Items.OfType<ComboBoxItem>())
            {
                if (string.Equals(item.Tag as string, targetTag, StringComparison.OrdinalIgnoreCase))
                {
                    SortBox.SelectedItem = item;
                    break;
                }
            }

            SyncViewModeButtons();
        }
        finally
        {
            _suppressPreferenceSave = false;
        }
    }

    private void SaveHomePreferences()
    {
        if (_suppressPreferenceSave)
            return;
        try
        {
            var prefs = UserPreferences.Load();
            prefs.Home.ViewMode = HomeProjectQuery.ToTag(_viewMode);
            prefs.Home.SortBy = HomeProjectQuery.ToTag(_sortBy);
            UserPreferences.Save(prefs);
        }
        catch
        {
            // View preference persistence is best-effort; never interrupt browsing.
        }
    }

    private void CancelBackgroundLoad()
    {
        var previous = Interlocked.Exchange(ref _backgroundLoadCts, null);
        if (previous is not null)
        {
            previous.Cancel();
            previous.Dispose();
        }
    }

    private async Task CancelAndWaitBackgroundLoadAsync()
    {
        CancelBackgroundLoad();
        var pending = _backgroundLoadTask;
        if (pending is not null && !pending.IsCompleted)
        {
            try
            {
                await Task.WhenAny(pending, Task.Delay(500));
            }
            catch
            {
                // Background metadata work cancels cooperatively.
            }
        }
    }

    private void ReloadProjects(bool preserveSelection = false)
    {
        CancelBackgroundLoad();

        List<ProjectItemViewModel> items;
        try
        {
            items = AppSession.Current.LoadRecentProjects()
                .Select(e => new ProjectItemViewModel(e))
                .ToList();
        }
        catch (Exception ex)
        {
            ShowError("Could not load projects", ex.Message);
            return;
        }

        if (!preserveSelection)
        {
            _selectedPaths.Clear();
            _selectionAnchorPath = null;
            _selectionMode = false;
        }
        else
        {
            var valid = items.Select(i => i.Path).ToHashSet(StringComparer.OrdinalIgnoreCase);
            _selectedPaths.RemoveWhere(p => !valid.Contains(p));
            if (_selectedPaths.Count == 0 && items.Count == 0)
                _selectionMode = false;
        }

        _allProjects = items;
        SyncSelectionStateToItems();
        ApplyFilterAndSort();
        StartBackgroundMetadataAndDiscovery(items);
    }

    private void StartBackgroundMetadataAndDiscovery(IReadOnlyList<ProjectItemViewModel> items)
    {
        var cts = new CancellationTokenSource();
        _backgroundLoadCts = cts;
        var ct = cts.Token;

        // 1. Load thumbnails through an in-memory buffer so WinUI never holds file handles on packages.
        var thumbTask = LoadThumbnailsAsync(items, ct);

        // 2. Compute disk sizes off the UI thread and update cards/list/totals progressively.
        var sizeTask = Task.Run(() =>
        {
            foreach (var item in items)
            {
                if (ct.IsCancellationRequested)
                    return;
                if (!item.IsAccessible)
                    continue;

                var bytes = ProjectPackageOperations.CalculateDirectorySizeBytes(item.Path, ct);
                if (ct.IsCancellationRequested)
                    return;

                DispatcherQueue.TryEnqueue(() =>
                {
                    if (ct.IsCancellationRequested)
                        return;
                    item.SetSizeBytes(bytes);
                    UpdateTotalSizeHeader();
                    if (_selectedPaths.Contains(item.Path))
                        UpdateSelectionChrome();
                });
            }

            if (!ct.IsCancellationRequested && _sortBy == HomeProjectSort.Size)
            {
                DispatcherQueue.TryEnqueue(() =>
                {
                    if (!ct.IsCancellationRequested && _sortBy == HomeProjectSort.Size)
                        ApplyFilterAndSort();
                });
            }
        }, ct);

        // 3. Scan Documents\Temno\Projects for previously unlisted packages (e.g., from older Remove from list).
        var discoveryTask = Task.Run(() =>
        {
            IReadOnlyList<DiscoveredProject> discovered;
            try
            {
                discovered = AppSession.Current.DiscoverUnmanagedProjects(ct);
            }
            catch
            {
                return;
            }

            if (ct.IsCancellationRequested)
                return;

            DispatcherQueue.TryEnqueue(() =>
            {
                if (ct.IsCancellationRequested)
                    return;
                _unlistedProjects = discovered;
                UpdateContextualBanners();
            });
        }, ct);

        _backgroundLoadTask = Task.WhenAll(thumbTask, sizeTask, discoveryTask);
    }

    private static async Task LoadThumbnailsAsync(IReadOnlyList<ProjectItemViewModel> items, CancellationToken ct)
    {
        foreach (var item in items)
        {
            if (ct.IsCancellationRequested)
                return;
            await item.LoadThumbnailAsync(ct);
        }
    }

    /// <summary>
    /// Search (name or folder, case-insensitive substring) then the SortBox order.
    /// Projects into either ProjectsGrid or ProjectsList according to the user's persisted view mode.
    /// </summary>
    private void ApplyFilterAndSort()
    {
        if (!_treeReady || ProjectsGrid is null || ProjectsList is null)
            return;

        var query = SearchBox?.Text?.Trim() ?? "";
        var shown = HomeProjectQuery.Apply(
            _allProjects,
            query,
            _sortBy,
            i => i.Name,
            i => i.Path,
            i => i.LastOpened,
            i => i.DurationSeconds,
            i => i.SizeBytes);

        _shownProjects = shown;

        // Keep selection strictly within currently visible projects so filtered-out items can never be deleted blindly.
        if (_selectedPaths.Count > 0)
        {
            var visibleSet = shown.Select(p => p.Path).ToHashSet(StringComparer.OrdinalIgnoreCase);
            if (_selectedPaths.RemoveWhere(p => !visibleSet.Contains(p)) > 0)
                SyncSelectionStateToItems();
        }

        var registryEmpty = _allProjects.Count == 0;
        var noResults = !registryEmpty && shown.Count == 0;
        var showItems = shown.Count > 0;
        var isGrid = _viewMode == HomeViewMode.Grid;

        ProjectsGrid.ItemsSource = isGrid && showItems ? shown : null;
        ProjectsList.ItemsSource = !isGrid && showItems ? shown : null;

        EmptyState.Visibility = registryEmpty ? Visibility.Visible : Visibility.Collapsed;
        NoResultsState.Visibility = noResults ? Visibility.Visible : Visibility.Collapsed;
        ProjectsGrid.Visibility = isGrid && showItems ? Visibility.Visible : Visibility.Collapsed;
        ProjectsList.Visibility = !isGrid && showItems ? Visibility.Visible : Visibility.Collapsed;

        if (NoResultsBody is not null && noResults)
            NoResultsBody.Text = $"Nothing in your project list matches “{query}”.";

        // One New Project control on screen — the empty state's while empty, the header's otherwise.
        NewProjectButton.Visibility = registryEmpty ? Visibility.Collapsed : Visibility.Visible;
        SearchSortRow.Visibility = registryEmpty ? Visibility.Collapsed : Visibility.Visible;
        ProjectsHeading.Text = registryEmpty ? "Projects" : $"Projects · {shown.Count}";

        UpdateTotalSizeHeader();
        UpdateSelectionChrome();
        UpdateContextualBanners();
    }

    private void UpdateTotalSizeHeader()
    {
        if (TotalSizeText is null)
            return;

        var accessible = _shownProjects.Where(p => p.IsAccessible).ToList();
        var sized = accessible.Where(p => p.SizeBytes.HasValue).ToList();
        if (_shownProjects.Count == 0 || sized.Count == 0)
        {
            TotalSizeText.Visibility = Visibility.Collapsed;
            return;
        }

        var total = sized.Sum(p => p.SizeBytes!.Value);
        TotalSizeText.Text = ProjectPackageOperations.FormatByteSize(total);
        TotalSizeText.Visibility = Visibility.Visible;
    }

    private void SyncViewModeButtons()
    {
        if (GridViewButton is null || ListViewButton is null)
            return;

        var isGrid = _viewMode == HomeViewMode.Grid;
        GridViewButton.IsChecked = isGrid;
        ListViewButton.IsChecked = !isGrid;
        GridViewIcon.Fill = isGrid ? AppTheme.Accent.ReadableBrush : AppTheme.Text.SecondaryBrush;
        ListViewIcon.Fill = !isGrid ? AppTheme.Accent.ReadableBrush : AppTheme.Text.SecondaryBrush;
    }

    private void SyncSelectionStateToItems()
    {
        foreach (var item in _allProjects)
        {
            item.IsSelectionMode = _selectionMode;
            item.IsSelected = _selectedPaths.Contains(item.Path);
        }
    }

    private void UpdateSelectionChrome()
    {
        if (SelectionActionBar is null || SelectModeButton is null)
            return;

        var registryEmpty = _allProjects.Count == 0;
        var active = !registryEmpty && (_selectionMode || _selectedPaths.Count > 0);
        SelectionActionBar.Visibility = active ? Visibility.Visible : Visibility.Collapsed;

        SelectModeButton.IsChecked = active;
        SelectModeButtonText.Text = active ? "Done" : "Select";

        var selectedItems = GetSelectedProjects();
        var selectedCount = selectedItems.Count;
        var sizedBytes = selectedItems.Where(i => i.IsAccessible && i.SizeBytes.HasValue).Sum(i => i.SizeBytes!.Value);
        var hasAccessible = selectedItems.Any(i => i.IsAccessible);

        if (selectedCount == 0)
        {
            SelectionSummaryText.Text = "Select projects to manage";
        }
        else if (hasAccessible && sizedBytes > 0)
        {
            SelectionSummaryText.Text = $"{selectedCount} selected · {ProjectPackageOperations.FormatByteSize(sizedBytes)}";
        }
        else
        {
            SelectionSummaryText.Text = $"{selectedCount} selected";
        }

        BulkRemoveButton.IsEnabled = selectedCount > 0;
        BulkDeleteButton.IsEnabled = selectedCount > 0;
        BulkDeleteButton.Opacity = selectedCount > 0 ? AppTheme.Opacity.Opaque : AppTheme.Opacity.Strong;

        var allVisibleSelected = _shownProjects.Count > 0
            && _shownProjects.All(p => _selectedPaths.Contains(p.Path));
        SelectAllButton.Content = allVisibleSelected ? "Deselect all" : "Select all";
        SelectAllButton.IsEnabled = _shownProjects.Count > 0;
    }

    private void UpdateContextualBanners()
    {
        if (MissingProjectsBanner is null || UnlistedProjectsBanner is null)
            return;

        var inSelection = _selectionMode || _selectedPaths.Count > 0;
        var missingCount = _allProjects.Count(p => !p.IsAccessible);
        MissingProjectsBanner.Visibility = !inSelection && missingCount > 0
            ? Visibility.Visible
            : Visibility.Collapsed;
        if (missingCount > 0)
        {
            MissingProjectsText.Text = missingCount == 1
                ? "1 project in your list is missing from disk."
                : $"{missingCount} projects in your list are missing from disk.";
        }

        var showUnlisted = !inSelection && !_unlistedBannerDismissed && _unlistedProjects.Count > 0;
        UnlistedProjectsBanner.Visibility = showUnlisted ? Visibility.Visible : Visibility.Collapsed;
        if (showUnlisted)
        {
            var bytes = _unlistedProjects.Sum(u => u.SizeBytes);
            var noun = _unlistedProjects.Count == 1 ? "unlisted project" : "unlisted projects";
            UnlistedProjectsText.Text =
                $"Found {_unlistedProjects.Count} {noun} ({ProjectPackageOperations.FormatByteSize(bytes)}) in your Projects folder.";
        }
    }

    private List<ProjectItemViewModel> GetSelectedProjects()
        => _shownProjects.Where(p => _selectedPaths.Contains(p.Path)).ToList();

    private void SetSelectionMode(bool enabled)
    {
        if (_selectionMode == enabled && (enabled || _selectedPaths.Count == 0))
            return;

        _selectionMode = enabled;
        if (!enabled)
        {
            _selectedPaths.Clear();
            _selectionAnchorPath = null;
        }

        SyncSelectionStateToItems();
        UpdateSelectionChrome();
        UpdateContextualBanners();
    }

    private void ToggleItemSelection(ProjectItemViewModel item, bool rangeSelect)
    {
        if (rangeSelect && _selectionAnchorPath is not null)
        {
            var anchorIndex = _shownProjects.FindIndex(p => string.Equals(p.Path, _selectionAnchorPath, StringComparison.OrdinalIgnoreCase));
            var targetIndex = _shownProjects.FindIndex(p => string.Equals(p.Path, item.Path, StringComparison.OrdinalIgnoreCase));
            if (anchorIndex >= 0 && targetIndex >= 0)
            {
                var start = Math.Min(anchorIndex, targetIndex);
                var end = Math.Max(anchorIndex, targetIndex);
                for (var i = start; i <= end; i++)
                    _selectedPaths.Add(_shownProjects[i].Path);

                _selectionMode = true;
                SyncSelectionStateToItems();
                UpdateSelectionChrome();
                UpdateContextualBanners();
                return;
            }
        }

        if (!_selectedPaths.Add(item.Path))
            _selectedPaths.Remove(item.Path);

        _selectionAnchorPath = item.Path;
        if (_selectedPaths.Count > 0)
            _selectionMode = true;

        SyncSelectionStateToItems();
        UpdateSelectionChrome();
        UpdateContextualBanners();
    }

    private static bool IsCtrlDown()
        => (InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Control) & CoreVirtualKeyStates.Down) != 0;

    private static bool IsShiftDown()
        => (InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Shift) & CoreVirtualKeyStates.Down) != 0;

    private void HomeRoot_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        var compact = e.NewSize.Width < AppTheme.ComponentSize.HomeCompactBreakpoint;
        if (HomeContent is not null)
            HomeContent.Padding = compact ? AppTheme.Padding.R3PageCompact : AppTheme.Padding.R3Page;
        if (SearchBox is not null)
        {
            if (compact)
            {
                SearchBox.Width = double.NaN;
                SearchBox.HorizontalAlignment = HorizontalAlignment.Stretch;
            }
            else
            {
                SearchBox.Width = AppTheme.ComponentSize.ProjectSearchWidth;
                SearchBox.HorizontalAlignment = HorizontalAlignment.Left;
            }
        }
    }

    public void OpenSettings() => Settings_Click(this, new RoutedEventArgs());

    private void SearchBox_TextChanged(object sender, TextChangedEventArgs e)
        => ApplyFilterAndSort();

    private void SortBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_treeReady)
            return;
        var tag = (SortBox?.SelectedItem as ComboBoxItem)?.Tag as string;
        _sortBy = HomeProjectQuery.ParseSort(tag);
        SaveHomePreferences();
        ApplyFilterAndSort();
    }

    private void GridViewButton_Click(object sender, RoutedEventArgs e)
    {
        _viewMode = HomeViewMode.Grid;
        SyncViewModeButtons();
        SaveHomePreferences();
        ApplyFilterAndSort();
    }

    private void ListViewButton_Click(object sender, RoutedEventArgs e)
    {
        _viewMode = HomeViewMode.List;
        SyncViewModeButtons();
        SaveHomePreferences();
        ApplyFilterAndSort();
    }

    private void SelectModeButton_Click(object sender, RoutedEventArgs e)
        => SetSelectionMode(!_selectionMode);

    private void DoneSelect_Click(object sender, RoutedEventArgs e)
        => SetSelectionMode(false);

    private void SelectAll_Click(object sender, RoutedEventArgs e)
    {
        if (_shownProjects.Count == 0)
            return;

        var allSelected = _shownProjects.All(p => _selectedPaths.Contains(p.Path));
        if (allSelected)
        {
            foreach (var p in _shownProjects)
                _selectedPaths.Remove(p.Path);
        }
        else
        {
            _selectionMode = true;
            foreach (var p in _shownProjects)
                _selectedPaths.Add(p.Path);
        }

        SyncSelectionStateToItems();
        UpdateSelectionChrome();
        UpdateContextualBanners();
    }

    private void ClearSearch_Click(object sender, RoutedEventArgs e)
    {
        SearchBox.Text = "";
        ApplyFilterAndSort();
    }

    private void HomeRoot_DragOver(object sender, DragEventArgs e)
    {
        // Accept a dropped package folder; anything else gets the stock refusal cursor.
        e.AcceptedOperation = HasDroppedPackageAsync(e) ? DataPackageOperation.Link : DataPackageOperation.None;
        e.Handled = true;
    }

    private static bool HasDroppedPackageAsync(DragEventArgs e)
    {
        try { return e.DataView.Contains(StandardDataFormats.StorageItems); }
        catch { return false; }
    }

    private async void HomeRoot_DropAsync(object sender, DragEventArgs e)
    {
        IReadOnlyList<IStorageItem>? items = null;
        try { items = await e.DataView.GetStorageItemsAsync(); }
        catch (Exception ex)
        {
            ShowError("Could not open the dropped item", ex.Message);
            return;
        }

        var folder = items.OfType<StorageFolder>().FirstOrDefault();
        if (folder is null)
        {
            ShowError("Drop a project to open it", "Drop a .temno or .palmier package folder onto Home.");
            return;
        }

        OpenPackageFolder(folder.Path);
    }

    private void OpenPackageFolder(string folderPath)
    {
        try
        {
            AppSession.Current.Open(folderPath);
            NavigateToEditor();
        }
        catch (Exception ex)
        {
            ShowError("Could not open project", ex.Message);
        }
    }

    private async void NewProject_Click(object sender, RoutedEventArgs e)
        => await CreateProjectInteractiveAsync();

    private async void EmptyNew_Click(object sender, RoutedEventArgs e)
        => await CreateProjectInteractiveAsync();

    private async void OpenProject_Click(object sender, RoutedEventArgs e)
        => await OpenProjectPickerAsync();

    private async void Settings_Click(object sender, RoutedEventArgs e)
    {
        if (!await SettingsDialog.ShowAsync(XamlRoot))
            return;
        _ = AppUpdateService.Current.CheckAsync(force: true);
    }

    private async void UpdateSidebar_Click(object sender, RoutedEventArgs e)
        => await AppUpdateService.Current.PromptInstallAsync(XamlRoot);

    private void UpdateSidebar_PointerEntered(object sender, PointerRoutedEventArgs e)
        => UpdateSidebarCard.Background = AppTheme.Background.ProminentBrush;

    private void UpdateSidebar_PointerExited(object sender, PointerRoutedEventArgs e)
        => UpdateSidebarCard.Background = AppTheme.Background.RaisedBrush;

    private void ApplyUpdateSidebar(UpdateCheckResult? result)
    {
        var available = result?.Kind == UpdateCheckKind.UpdateAvailable;
        UpdateSidebarCard.Visibility = available ? Visibility.Visible : Visibility.Collapsed;
        UpdateSidebarCard.Background = AppTheme.Background.RaisedBrush;
        if (!available)
            return;

        UpdateSidebarVersion.Text = string.IsNullOrWhiteSpace(result!.FeedVersion)
            ? "New version available"
            : "Version " + result.FeedVersion;
        var tip = !AppUpdateService.InstallsPackages
            ? AppUpdateService.FormatStatus(result)
            : string.IsNullOrWhiteSpace(result.Message) ? "Click to install update" : result.Message;
        ToolTipService.SetToolTip(UpdateSidebarCard, tip);
        // In a build from source the card opens the merge note, and in a copy that runs from a folder
        // the note with temno.io, not an install.
        AutomationProperties.SetName(UpdateSidebarCard, AppUpdateService.InstallsPackages
            ? "Click to install update " + (result.FeedVersion ?? "")
            : UpdateOffer.Name(result, AppUpdateService.Delivery));
    }

    private void ProjectsView_ItemClick(object sender, ItemClickEventArgs e)
    {
        if (e.ClickedItem is not ProjectItemViewModel item)
            return;

        if (_selectionMode || IsCtrlDown() || IsShiftDown())
        {
            ToggleItemSelection(item, rangeSelect: IsShiftDown());
            return;
        }

        TryOpen(item);
    }

    private void ProjectItem_DoubleTapped(object sender, DoubleTappedRoutedEventArgs e)
    {
        if (_selectionMode && sender is FrameworkElement { Tag: ProjectItemViewModel item })
        {
            e.Handled = true;
            TryOpen(item);
        }
    }

    private void SuppressDoubleTap(object sender, DoubleTappedRoutedEventArgs e)
        => e.Handled = true;

    private void ProjectItem_PointerEntered(object sender, PointerRoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: ProjectItemViewModel item })
            item.IsPointerOver = true;
    }

    private void ProjectItem_PointerExited(object sender, PointerRoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: ProjectItemViewModel item })
            item.IsPointerOver = false;
    }

    private void ItemSelectToggle_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: ProjectItemViewModel item })
            ToggleItemSelection(item, rangeSelect: IsShiftDown());
    }

    private void ItemMoreButton_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: ProjectItemViewModel item } anchor)
            ShowItemMenu(anchor, item, pointerPosition: null);
    }

    private void ProjectItem_ContextRequested(UIElement sender, ContextRequestedEventArgs args)
    {
        if (sender is not FrameworkElement { Tag: ProjectItemViewModel item } anchor)
            return;

        args.Handled = true;
        if (args.TryGetPosition(anchor, out var point))
            ShowItemMenu(anchor, item, pointerPosition: point);
        else
            ShowItemMenu(anchor, item, pointerPosition: null);
    }

    private async Task CreateProjectInteractiveAsync()
    {
        // Name-only creation still works; canvas and frame rate presets are optional.
        var request = await NewProjectDialog.ShowAsync(XamlRoot);
        if (request is null)
            return;

        try
        {
            AppSession.Current.CreateNew(request.Name, request.Fps, request.Width, request.Height);
            NavigateToEditor();
        }
        catch (Exception ex)
        {
            ShowError("Could not create project", ex.Message);
        }
    }

    private async Task OpenProjectPickerAsync()
    {
        try
        {
            var window = App.MainAppWindow
                ?? throw new InvalidOperationException("Main window not ready.");
            var hwnd = WindowNative.GetWindowHandle(window);

            // Prefer folder package (.temno or legacy .palmier directory).
            var folderPicker = new FolderPicker();
            InitializeWithWindow.Initialize(folderPicker, hwnd);
            folderPicker.SuggestedStartLocation = PickerLocationId.DocumentsLibrary;
            folderPicker.FileTypeFilter.Add("*");
            folderPicker.CommitButtonText = "Open Project";

            var folder = await folderPicker.PickSingleFolderAsync();
            if (folder is null)
                return;

            AppSession.Current.Open(folder.Path);
            NavigateToEditor();
        }
        catch (Exception ex)
        {
            ShowError("Could not open project", ex.Message);
        }
    }

    private void TryOpen(ProjectItemViewModel item)
    {
        try
        {
            if (!item.IsAccessible)
            {
                _ = ShowMissingProjectAsync(item);
                return;
            }

            AppSession.Current.Open(item.Path);
            NavigateToEditor();
        }
        catch (Exception ex)
        {
            ShowError("Could not open project", ex.Message);
        }
    }

    private void NavigateToEditor()
    {
        if (Frame is null) return;
        Frame.Navigate(typeof(EditorPage));
    }

    private void ShowError(string title, string message)
        => ShowNotice(title, message, InfoBarSeverity.Error);

    private void ShowWarning(string title, string message)
        => ShowNotice(title, message, InfoBarSeverity.Warning);

    private void ShowSuccess(string title, string message)
        => ShowNotice(title, message, InfoBarSeverity.Success);

    private void ShowNotice(string title, string message, InfoBarSeverity severity)
    {
        StatusBar.Title = title;
        StatusBar.Message = message;
        StatusBar.Severity = severity;
        StatusBar.IsOpen = true;
    }
}
