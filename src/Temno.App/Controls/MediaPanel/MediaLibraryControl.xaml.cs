using Microsoft.UI.Dispatching;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using Temno.App.Controls.Shared;
using Temno.App.Services;
using Temno.App.Theme;
using Temno.App.ViewModels;
using Temno.App.Views.Editor;
using Temno.Core.Editing;
using Temno.Core.IO;
using Temno.Core.Models;
using Temno.Core.Session;
using Temno.Core.Ui;
using Temno.Media.Cache;
using Temno.Media.Search;

namespace Temno.App.Controls.MediaPanel;

/// <summary>
/// Encapsulated Media Library panel: owns selection, filter/sort/view state,
/// thumbnail cache, breadcrumbs, inline F2 rename, busy/error overlays, and external-media bar.
/// </summary>
public sealed partial class MediaLibraryControl : UserControl, IEditorPanelSurface
{
    internal const string MediaRefDragKey = "temnoMediaRef"; // matches TimelineControl.MediaRefDragKey
    internal const string MediaSegmentStartDragKey = "temnoMediaSegmentStart"; // matches TimelineControl.MediaSegmentStartDragKey
    internal const string MediaSegmentEndDragKey = "temnoMediaSegmentEnd"; // matches TimelineControl.MediaSegmentEndDragKey
    private const string MediaIdsDragKey = "Temno.MediaIds";
    private const string MediaFolderDragKey = "Temno.MediaFolderId";
    private const string FolderHeaderTag = "Temno.MediaFolderHeader";
    private const int PanelBusyDelayMs = 200;

    private readonly MediaImportService _importer = new();
    private readonly ThumbnailCache _thumbnailCache = new(MediaCachePaths.Default);
    private readonly Dictionary<(string Id, string SourcePath, int Height), ImageSource> _mediaThumbCache = new();
    private readonly Dictionary<(string Id, string SourcePath, int TenthSeconds), ImageSource> _momentThumbCache = new();
    private readonly HashSet<string> _collapsedSearchSections = new(StringComparer.Ordinal);
    private readonly Dictionary<string, SelectableMediaBorder> _liveMediaElements = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Border> _liveFolderElements = new(StringComparer.Ordinal);
    private readonly List<GeneratingOverlayControl> _activeGeneratingOverlays = [];
    private readonly HashSet<string> _selectedMediaIds = new(StringComparer.Ordinal);
    private readonly HashSet<string> _expandedFolderIds = new(StringComparer.Ordinal);
    private readonly HashSet<string> _draggingMediaIds = new(StringComparer.Ordinal);

    private ProjectSession? _boundSession;
    private IReadOnlyList<MediaEntryItem> _allMediaItems = [];
    private IReadOnlyList<MediaEntryItem> _workspaceMediaItems = [];
    private List<MediaEntryItem> _visibleOrderedMedia = [];
    private IReadOnlyList<MediaFolderItem> _visibleSubfolders = [];

    // Loaded at construction so BindSession before Loaded sees persisted view mode.
    private MediaLibraryViewState _mediaViewState = MediaLibraryViewStore.Load();
    private MediaLibraryFilter _mediaFilter = MediaLibraryFilter.Empty;
    private string? _currentMediaFolderId;
    private bool _mediaEmptyOffersLibraryRoot;
    private string _mediaLiveSearchText = "";
    private IReadOnlyList<string>? _mediaDeepSearchRefs;
    private string? _mediaDeepSearchQuery;
    private IReadOnlyList<VisualMomentSearchHit> _mediaDeepMomentHits = [];
    private IReadOnlyList<SpokenSearchHit> _mediaDeepSpokenHits = [];
    private string? _mediaDeepSearchIndexMode;
    private LibraryIndexingSnapshot _backgroundIndexing = LibraryIndexingSnapshot.Idle;
    private int _momentThumbGeneration;
    private IReadOnlyDictionary<string, IReadOnlyList<string>> _mediaMatchedTags = new Dictionary<string, IReadOnlyList<string>>();
    private string? _selectionAnchorMediaId;
    private string? _selectedFolderId;
    private string? _renamingMediaId;
    private string? _renamingFolderId;
    private Action? _flushInlineRename;
    private bool _syncingThumbSlider;
    private double _lastMediaGridWidth;
    private string? _draggingFolderId;
    private string? _pendingPlainClickMediaId;
    private bool _deferMediaWorkspaceRebuild;
    private int _thumbnailGeneration;
    private int _mediaSearchGeneration;
    private int _playheadFrame;
    private CancellationTokenSource? _importCts;
    private CancellationTokenSource? _momentCts;
    private DispatcherQueueTimer? _mediaBusyDelay;
    private Action? _mediaBusyCancel;
    private bool _scrollSizeWired;

    // External media bar state
    private ProjectSession? _externalMediaDismissedSession;
    private string? _externalMediaDismissedSignature;
    private bool _externalMediaReviewOpen;

    public Func<XamlRoot, IReadOnlyList<BlockedExternalMedia>, Task<List<string>>>? ChooseExternalMediaHandler { get; set; }
    public Func<XamlRoot, IReadOnlyList<(string Path, string? Target)>, Task<bool>>? ConfirmRedirectedExternalMediaHandler { get; set; }

    public event EventHandler? SessionMutated;
    public event EventHandler<string>? StatusReported;
    public event EventHandler? MediaSelectionChanged;
    public event EventHandler? ClearTimelineSelectionRequested;
    public event EventHandler? MediaFocusRequested;
    public event EventHandler? RestoreKeyboardFocusIfTypingRequested;
    public event EventHandler? ToggleGenerationRequested;
    public event EventHandler<MediaEntryItem>? OpenSourceTabRequested;
    public event EventHandler<MediaSourceSeekRequest>? OpenSourceAtSecondsRequested;
    public event EventHandler<MediaEntryItem>? InsertAtPlayheadRequested;
    public event EventHandler<MediaSegmentInsertRequest>? InsertSegmentAtPlayheadRequested;
    public event EventHandler? FindSimilarFramesRequested;
    public event EventHandler? OpenSearchSettingsRequested;
    public event EventHandler? OpenPropertiesRequested;
    public event EventHandler<MediaClipUsage>? RevealClipInTimelineRequested;
    public event EventHandler<string>? OrganizeWithAgentRequested;
    public event EventHandler<IReadOnlyCollection<string>>? MediaCachesInvalidated;

    public IReadOnlySet<string> SelectedMediaIds => _selectedMediaIds;
    public IReadOnlyList<MediaEntryItem> WorkspaceMediaItems => _workspaceMediaItems;
    public bool IsLiveGestureActive => _renamingMediaId is not null || _renamingFolderId is not null;

    public MediaLibraryControl()
    {
        InitializeComponent();
        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        if (!_scrollSizeWired && MediaWorkspaceScroll is not null)
        {
            MediaWorkspaceScroll.SizeChanged += MediaWorkspaceScroll_SizeChanged;
            _scrollSizeWired = true;
        }
        SyncMediaViewOptions();
        MediaSearchBox.PlaceholderText = "Search media & moments";
        ToolTipService.SetToolTip(
            MediaSearchBox,
            "Type to filter by name or tag. Press Enter to search visual moments and spoken words.");
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        if (_scrollSizeWired && MediaWorkspaceScroll is not null)
        {
            MediaWorkspaceScroll.SizeChanged -= MediaWorkspaceScroll_SizeChanged;
            _scrollSizeWired = false;
        }
        _thumbnailGeneration++;
        _momentThumbGeneration++;
        _mediaSearchGeneration++;
        StopAllGeneratingOverlays();
        CancelMediaMomentDetection();
        _importCts?.Cancel();
        _importCts?.Dispose();
        _importCts = null;
        if (_mediaBusyDelay is not null)
        {
            _mediaBusyDelay.Stop();
            _mediaBusyDelay.Tick -= OnMediaBusyDelayTick;
            _mediaBusyDelay = null;
        }
        _mediaBusyCancel = null;
        _flushInlineRename = null;
        if (MediaBusyOverlay is not null) MediaBusyOverlay.Visibility = Visibility.Collapsed;
        if (MediaBusyRing is not null) MediaBusyRing.IsActive = false;
    }

    public void UpdateMediaItems(IReadOnlyList<MediaEntryItem> items)
        => _allMediaItems = items;

    public void BindSession(ProjectSession? session)
    {
        if (session is null)
        {
            StopAllGeneratingOverlays();
            _mediaThumbCache.Clear();
            _momentThumbCache.Clear();
            _selectedMediaIds.Clear();
            _expandedFolderIds.Clear();
            ClearDeepSearchState();
            _boundSession = null;
            return;
        }

        if (!ReferenceEquals(_boundSession, session))
        {
            _mediaThumbCache.Clear();
            _momentThumbCache.Clear();
            _selectedMediaIds.Clear();
            _selectionAnchorMediaId = null;
            _selectedFolderId = null;
            _expandedFolderIds.Clear();
            _renamingMediaId = null;
            _renamingFolderId = null;
            _flushInlineRename = null;
            _currentMediaFolderId = null;
            _mediaFilter = MediaLibraryFilter.Empty;
            _mediaLiveSearchText = "";
            ClearDeepSearchState();
            if (MediaSearchBox is not null) MediaSearchBox.Text = "";
        }

        _boundSession = session;
        SyncMediaViewOptions();
        RefreshMediaWorkspace();
        RefreshExternalMediaBar();
        _ = LoadMediaThumbnailsAsync(_visibleOrderedMedia);
    }

    public void RefreshFromSession()
    {
        RefreshMediaWorkspace();
        RefreshExternalMediaBar();
        _ = LoadMediaThumbnailsAsync(_visibleOrderedMedia);
    }

    public void SetPlayheadFrame(int frame) => _playheadFrame = Math.Max(0, frame);

    public void SetBackgroundIndexingStatus(LibraryIndexingSnapshot snapshot)
    {
        _backgroundIndexing = snapshot ?? LibraryIndexingSnapshot.Idle;
        UpdateMediaStatusLineForIndexing();
    }

    private void MediaMatchFrameBtn_Click(object sender, RoutedEventArgs e)
        => FindSimilarFramesRequested?.Invoke(this, EventArgs.Empty);

    private void ClearDeepSearchState()
    {
        _mediaDeepSearchRefs = null;
        _mediaDeepSearchQuery = null;
        _mediaDeepMomentHits = [];
        _mediaDeepSpokenHits = [];
        _mediaDeepSearchIndexMode = null;
        _momentThumbGeneration++;
    }

    public void FlushPendingEdits()
    {
        if (_flushInlineRename is { } flush)
        {
            _flushInlineRename = null;
            flush();
            return;
        }
        if (_renamingMediaId is not null || _renamingFolderId is not null)
        {
            _renamingMediaId = null;
            _renamingFolderId = null;
        }
    }

    public void ShowOfflineFilter()
    {
        _mediaFilter = MediaLibraryFilter.Empty with { OfflineOnly = true };
        SyncMediaViewOptions();
        RefreshMediaWorkspace();
    }

    // View controls, slider, filter & sort flyouts ---

    private void SyncMediaViewOptions()
    {
        if (MediaThumbSlider is not null)
        {
            _syncingThumbSlider = true;
            try { MediaThumbSlider.Value = (int)_mediaViewState.ThumbnailSize; }
            finally { _syncingThumbSlider = false; }
        }

        if (MediaLayoutGridBtn is not null && MediaLayoutListBtn is not null)
        {
            var isGrid = _mediaViewState.Layout == MediaLibraryLayout.Grid;
            if (MediaThumbSliderPanel is not null)
                MediaThumbSliderPanel.Visibility = isGrid ? Visibility.Visible : Visibility.Collapsed;
            MediaLayoutGridBtn.Background = isGrid
                ? AppTheme.Accent.SelectedBrush
                : new SolidColorBrush(Microsoft.UI.Colors.Transparent);
            MediaLayoutGridIcon.Fill = isGrid ? AppTheme.Accent.ReadableBrush : AppTheme.Text.TertiaryBrush;
            MediaLayoutListBtn.Background = !isGrid
                ? AppTheme.Accent.SelectedBrush
                : new SolidColorBrush(Microsoft.UI.Colors.Transparent);
            MediaLayoutListIcon.Fill = !isGrid ? AppTheme.Accent.ReadableBrush : AppTheme.Text.TertiaryBrush;
        }

        if (MediaFilterBtn is not null)
        {
            var activeCount = CountActiveFilterFacets();
            var active = activeCount > 0;
            var transparent = new SolidColorBrush(Microsoft.UI.Colors.Transparent);
            MediaFilterBtn.Background = active ? AppTheme.Accent.SelectedBrush : transparent;
            MediaFilterBtn.BorderBrush = active ? AppTheme.Accent.BrandBrush : transparent;
            MediaFilterIcon.Fill = active ? AppTheme.Accent.ReadableBrush : AppTheme.Text.SecondaryBrush;
            MediaFilterBadgeText.Text = active ? activeCount.ToString() : "";
            MediaFilterBadgeText.Visibility = active ? Visibility.Visible : Visibility.Collapsed;
        }

        if (MediaSortBtn is not null)
        {
            var sortLabel = SortFieldDisplayName(_mediaViewState.SortField);
            var dir = _mediaViewState.SortAscending ? "Asc" : "Desc";
            var groupLabel = _mediaViewState.GroupBy switch
            {
                MediaLibraryGroupBy.Folders => "Folders",
                MediaLibraryGroupBy.Type => "Type",
                _ => "None",
            };
            ToolTipService.SetToolTip(MediaSortBtn, $"Sort: {sortLabel} ({dir}) \u00b7 Group: {groupLabel}");
        }
    }

    private int CountActiveFilterFacets()
    {
        var count = 0;
        if (_mediaFilter.Types is { Count: > 0 }) count += _mediaFilter.Types.Count;
        if (_mediaFilter.AiGeneratedOnly) count++;
        if (_mediaFilter.InTimelineOnly) count++;
        if (_mediaFilter.UnusedOnly) count++;
        if (_mediaFilter.OfflineOnly) count++;
        if (!string.IsNullOrWhiteSpace(_mediaFilter.ColorLabel)) count++;
        return count;
    }

    private void MediaLayoutGrid_Click(object sender, RoutedEventArgs e)
    {
        if (_mediaViewState.Layout == MediaLibraryLayout.Grid) return;
        _mediaViewState = _mediaViewState with { Layout = MediaLibraryLayout.Grid };
        MediaLibraryViewStore.Save(_mediaViewState);
        SyncMediaViewOptions();
        RefreshMediaWorkspace();
        _ = LoadMediaThumbnailsAsync(_visibleOrderedMedia);
    }

    private void MediaLayoutList_Click(object sender, RoutedEventArgs e)
    {
        if (_mediaViewState.Layout == MediaLibraryLayout.List) return;
        _mediaViewState = _mediaViewState with { Layout = MediaLibraryLayout.List };
        MediaLibraryViewStore.Save(_mediaViewState);
        SyncMediaViewOptions();
        RefreshMediaWorkspace();
        _ = LoadMediaThumbnailsAsync(_visibleOrderedMedia);
    }

    private void MediaThumbSlider_ValueChanged(object sender, RangeBaseValueChangedEventArgs e)
    {
        if (_syncingThumbSlider) return;
        var next = (MediaThumbnailSize)Math.Clamp((int)Math.Round(e.NewValue), 0, 3);
        if (next == _mediaViewState.ThumbnailSize) return;
        _mediaViewState = _mediaViewState with { ThumbnailSize = next };
        MediaLibraryViewStore.Save(_mediaViewState);
        _mediaThumbCache.Clear();
        foreach (var item in _allMediaItems) item.Thumbnail = null;
        RefreshMediaWorkspace();
        _ = LoadMediaThumbnailsAsync(_visibleOrderedMedia);
    }

    private void MediaWorkspaceScroll_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (_mediaViewState.Layout != MediaLibraryLayout.Grid) return;
        if (Math.Abs(e.NewSize.Width - _lastMediaGridWidth) < 12) return;
        _lastMediaGridWidth = e.NewSize.Width;
        RefreshMediaWorkspace();
    }

    private void MediaFilterBtn_Click(object sender, RoutedEventArgs e)
    {
        var session = AppSession.Current.Session;
        if (session is null) return;

        var flyout = new Flyout
        {
            Placement = FlyoutPlacementMode.BottomEdgeAlignedRight,
            ShouldConstrainToRootBounds = true,
        };

        void RebuildFlyoutContent()
        {
            var counts = MediaLibraryQuery.Execute(
                session, _currentMediaFolderId, _mediaViewState, MediaLibraryFilter.Empty, probeFileMtime: false).Counts;
            var unlabeledCount = session.Manifest.Entries.Count(x => MediaLabelPalette.Find(x.ColorLabel) is null);
            var byColor = session.Manifest.Entries
                .Select(x => MediaLabelPalette.Find(x.ColorLabel)?.Id)
                .Where(c => c is not null)
                .GroupBy(c => c!, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(g => g.Key, g => g.Count(), StringComparer.OrdinalIgnoreCase);

            var panel = new StackPanel { Width = 248, Spacing = AppTheme.Spacing.SmMd };

            panel.Children.Add(BuildFlyoutSectionLabel("Type"));
            panel.Children.Add(BuildFilterCheckbox("Video", counts.Video,
                _mediaFilter.Types?.Contains(ClipType.video) == true,
                on => { ToggleTypeFilter(ClipType.video, on); RebuildFlyoutContent(); }));
            panel.Children.Add(BuildFilterCheckbox("Audio", counts.Audio,
                _mediaFilter.Types?.Contains(ClipType.audio) == true,
                on => { ToggleTypeFilter(ClipType.audio, on); RebuildFlyoutContent(); }));
            panel.Children.Add(BuildFilterCheckbox("Image", counts.Image,
                _mediaFilter.Types?.Contains(ClipType.image) == true,
                on => { ToggleTypeFilter(ClipType.image, on); RebuildFlyoutContent(); }));
            panel.Children.Add(BuildFilterCheckbox("AI Generated", counts.AiGenerated,
                _mediaFilter.AiGeneratedOnly,
                on => { _mediaFilter = _mediaFilter with { AiGeneratedOnly = on }; ApplyFilterChange(); RebuildFlyoutContent(); }));

            panel.Children.Add(BuildFlyoutDivider());
            panel.Children.Add(BuildFlyoutSectionLabel("Status"));
            panel.Children.Add(BuildFilterCheckbox("In timeline", counts.InTimeline,
                _mediaFilter.InTimelineOnly,
                on =>
                {
                    _mediaFilter = _mediaFilter with { InTimelineOnly = on, UnusedOnly = on ? false : _mediaFilter.UnusedOnly };
                    ApplyFilterChange();
                    RebuildFlyoutContent();
                }));
            panel.Children.Add(BuildFilterCheckbox("Unused", counts.Unused,
                _mediaFilter.UnusedOnly,
                on =>
                {
                    _mediaFilter = _mediaFilter with { UnusedOnly = on, InTimelineOnly = on ? false : _mediaFilter.InTimelineOnly };
                    ApplyFilterChange();
                    RebuildFlyoutContent();
                }));
            panel.Children.Add(BuildFilterCheckbox("Offline", counts.Offline,
                _mediaFilter.OfflineOnly,
                on => { _mediaFilter = _mediaFilter with { OfflineOnly = on }; ApplyFilterChange(); RebuildFlyoutContent(); }));

            panel.Children.Add(BuildFlyoutDivider());
            panel.Children.Add(BuildFlyoutSectionLabel("Color label"));

            var swatchRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = AppTheme.Spacing.Xs };
            var hasNoneFilter = string.Equals(_mediaFilter.ColorLabel, MediaLabelPalette.NoneFilterToken, StringComparison.OrdinalIgnoreCase);
            var noneBtn = new Button
            {
                MinWidth = 0,
                MinHeight = 0,
                Width = 22,
                Height = 22,
                Padding = AppTheme.Padding.None,
                CornerRadius = new CornerRadius(11),
                Background = AppTheme.Background.RaisedBrush,
                BorderBrush = hasNoneFilter ? AppTheme.Text.PrimaryBrush : AppTheme.Border.PrimaryBrush,
                BorderThickness = new Thickness(hasNoneFilter ? AppTheme.BorderWidth.Thick : AppTheme.BorderWidth.Thin),
                Content = new FluentIcon { Width = AppTheme.IconSize.Xxs, Height = AppTheme.IconSize.Xxs, Icon = Icons.Dismiss, Fill = AppTheme.Text.TertiaryBrush },
            };
            ToolTipService.SetToolTip(noneBtn, $"No label ({unlabeledCount})");
            noneBtn.Click += (_, _) => { ToggleColorLabelFilter(MediaLabelPalette.NoneFilterToken); RebuildFlyoutContent(); };
            swatchRow.Children.Add(noneBtn);

            foreach (var swatch in MediaLabelPalette.Swatches)
            {
                var selected = string.Equals(_mediaFilter.ColorLabel, swatch.Id, StringComparison.OrdinalIgnoreCase);
                var brush = MediaLabelBrushHelper.BrushFor(swatch.Id) ?? AppTheme.Text.SecondaryBrush;
                byColor.TryGetValue(swatch.Id, out var n);
                var btn = new Button
                {
                    MinWidth = 0,
                    MinHeight = 0,
                    Width = 22,
                    Height = 22,
                    Padding = new Thickness(2),
                    CornerRadius = new CornerRadius(11),
                    Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent),
                    BorderBrush = selected ? AppTheme.Text.PrimaryBrush : new SolidColorBrush(Microsoft.UI.Colors.Transparent),
                    BorderThickness = new Thickness(selected ? AppTheme.BorderWidth.Thick : AppTheme.BorderWidth.Thin),
                    Content = new Ellipse { Width = 14, Height = 14, Fill = brush },
                };
                ToolTipService.SetToolTip(btn, $"{swatch.Name} ({n})");
                var key = swatch.Id;
                btn.Click += (_, _) => { ToggleColorLabelFilter(key); RebuildFlyoutContent(); };
                swatchRow.Children.Add(btn);
            }
            panel.Children.Add(swatchRow);

            if (_mediaFilter.HasActiveFacetFilters)
            {
                panel.Children.Add(BuildFlyoutDivider());
                var clearBtn = new Button
                {
                    HorizontalAlignment = HorizontalAlignment.Stretch,
                    MinHeight = AppTheme.ComponentSize.CompactButtonHeight,
                    Content = "Clear all filters",
                    FontSize = AppTheme.FontSize.SmMd,
                };
                clearBtn.Click += (_, _) =>
                {
                    _mediaFilter = MediaLibraryFilter.Empty;
                    ApplyFilterChange();
                    flyout.Hide();
                };
                panel.Children.Add(clearBtn);
            }

            flyout.Content = panel;
        }

        RebuildFlyoutContent();
        flyout.ShowAt(MediaFilterBtn);
    }

    private void ToggleTypeFilter(ClipType type, bool enabled)
    {
        var set = _mediaFilter.Types is { Count: > 0 }
            ? new HashSet<ClipType>(_mediaFilter.Types)
            : new HashSet<ClipType>();
        if (enabled) set.Add(type);
        else set.Remove(type);
        _mediaFilter = _mediaFilter with { Types = set.Count > 0 ? set : null };
        ApplyFilterChange();
    }

    private void ToggleColorLabelFilter(string token)
    {
        var next = string.Equals(_mediaFilter.ColorLabel, token, StringComparison.OrdinalIgnoreCase)
            ? null
            : token;
        _mediaFilter = _mediaFilter with { ColorLabel = next };
        ApplyFilterChange();
    }

    private void ApplyFilterChange()
    {
        SyncMediaViewOptions();
        RefreshMediaWorkspace();
        _ = LoadMediaThumbnailsAsync(_visibleOrderedMedia);
    }

    private void MediaSortBtn_Click(object sender, RoutedEventArgs e)
    {
        var menu = new MenuFlyout
        {
            Placement = FlyoutPlacementMode.BottomEdgeAlignedRight,
            ShouldConstrainToRootBounds = true,
        };
        WindowPopout.SetConstrainContextMenu(menu, true);

        void AddSortItem(string label, MediaLibrarySortField field)
        {
            var item = new RadioMenuFlyoutItem
            {
                Text = label,
                GroupName = "MediaSortField",
                IsChecked = _mediaViewState.SortField == field,
            };
            item.Click += (_, _) => SetSortField(field);
            menu.Items.Add(item);
        }

        AddSortItem("Sort by Name", MediaLibrarySortField.Name);
        AddSortItem("Sort by Date added", MediaLibrarySortField.DateAdded);
        AddSortItem("Sort by Duration", MediaLibrarySortField.Duration);
        AddSortItem("Sort by Type", MediaLibrarySortField.Type);
        AddSortItem("Sort by In timeline", MediaLibrarySortField.InTimeline);

        menu.Items.Add(new MenuFlyoutSeparator());

        var ascItem = new RadioMenuFlyoutItem
        {
            Text = "Ascending",
            GroupName = "MediaSortDir",
            IsChecked = _mediaViewState.SortAscending,
        };
        ascItem.Click += (_, _) => SetSortDirection(true);
        menu.Items.Add(ascItem);

        var descItem = new RadioMenuFlyoutItem
        {
            Text = "Descending",
            GroupName = "MediaSortDir",
            IsChecked = !_mediaViewState.SortAscending,
        };
        descItem.Click += (_, _) => SetSortDirection(false);
        menu.Items.Add(descItem);

        menu.Items.Add(new MenuFlyoutSeparator());

        void AddGroupItem(string label, MediaLibraryGroupBy groupBy)
        {
            var item = new RadioMenuFlyoutItem
            {
                Text = label,
                GroupName = "MediaGroupBy",
                IsChecked = _mediaViewState.GroupBy == groupBy,
            };
            item.Click += (_, _) => SetGroupBy(groupBy);
            menu.Items.Add(item);
        }

        AddGroupItem("Group by Folders", MediaLibraryGroupBy.Folders);
        AddGroupItem("Group by Type", MediaLibraryGroupBy.Type);
        AddGroupItem("No grouping (Flat)", MediaLibraryGroupBy.None);

        menu.ShowAt(MediaSortBtn);
    }

    private void SetSortField(MediaLibrarySortField field)
    {
        if (_mediaViewState.SortField == field)
            _mediaViewState = _mediaViewState with { SortAscending = !_mediaViewState.SortAscending };
        else
            _mediaViewState = _mediaViewState with
            {
                SortField = field,
                SortAscending = field is MediaLibrarySortField.Name or MediaLibrarySortField.Type,
            };
        MediaLibraryViewStore.Save(_mediaViewState);
        SyncMediaViewOptions();
        RefreshMediaWorkspace();
    }

    private void SetSortDirection(bool ascending)
    {
        if (_mediaViewState.SortAscending == ascending) return;
        _mediaViewState = _mediaViewState with { SortAscending = ascending };
        MediaLibraryViewStore.Save(_mediaViewState);
        SyncMediaViewOptions();
        RefreshMediaWorkspace();
    }

    private void SetGroupBy(MediaLibraryGroupBy groupBy)
    {
        var next = _mediaViewState.WithGroupBy(groupBy);
        if (next == _mediaViewState) return;
        _mediaViewState = next;
        MediaLibraryViewStore.Save(_mediaViewState);
        SyncMediaViewOptions();
        RefreshMediaWorkspace();
        _ = LoadMediaThumbnailsAsync(_visibleOrderedMedia);
    }

    private void MediaMoreBtn_Click(object sender, RoutedEventArgs e)
    {
        var session = AppSession.Current.Session;
        var offlineCount = session is null ? 0 : MediaRelinkPlanner.FindOfflineEntries(session).Count;

        var menu = new MenuFlyout
        {
            Placement = FlyoutPlacementMode.BottomEdgeAlignedRight,
            ShouldConstrainToRootBounds = true,
        };
        WindowPopout.SetConstrainContextMenu(menu, true);

        var importFolder = new MenuFlyoutItem { Text = "Import folder\u2026" };
        importFolder.Click += ImportFolder_Click;
        menu.Items.Add(importFolder);

        menu.Items.Add(new MenuFlyoutSeparator());

        var selectUnused = new MenuFlyoutItem { Text = "Select unused" };
        selectUnused.Click += (_, _) => SelectUnusedMediaAction();
        menu.Items.Add(selectUnused);

        var relink = new MenuFlyoutItem
        {
            Text = offlineCount > 0
                ? $"Relink offline media ({offlineCount})\u2026"
                : "Relink offline media\u2026",
        };
        relink.Click += async (_, _) => await OpenRelinkOfflineMediaDialogAsync(null);
        menu.Items.Add(relink);

        menu.Items.Add(new MenuFlyoutSeparator());

        if (_selectedMediaIds.Count == 1)
        {
            var selectedId = _selectedMediaIds.First();
            var selectedItem = _allMediaItems.FirstOrDefault(m => string.Equals(m.Id, selectedId, StringComparison.Ordinal));
            if (selectedItem is not null && CanDetectMoments(selectedItem))
            {
                menu.Items.Add(BuildDetectMomentsSubMenu(selectedItem));
                menu.Items.Add(new MenuFlyoutSeparator());
            }
        }

        var organizeAgent = new MenuFlyoutItem { Text = "Organize with Agent\u2026" };
        organizeAgent.Click += (_, _) => StartOrganizeWithAgent(scopedToSelection: false);
        menu.Items.Add(organizeAgent);

        menu.ShowAt(MediaMoreBtn);
    }

    private void MediaNewItem_Click(object sender, RoutedEventArgs e)
    {
        var session = AppSession.Current.Session;
        var menu = new MenuFlyout { ShouldConstrainToRootBounds = true };
        var adjustment = new MenuFlyoutItem { Text = ClipPresentation.AdjustmentTitle, IsEnabled = session is not null };
        AutomationProperties.SetName(adjustment, ClipPresentation.AdjustmentTitle);
        ToolTipService.SetToolTip(adjustment, "Create a reusable layer to drag above the clips you want to adjust.");
        adjustment.Click += CreateAdjustmentAsset_Click;
        menu.Items.Add(adjustment);
        var matte = new MenuFlyoutItem { Text = "Color matte\u2026", IsEnabled = session is not null };
        AutomationProperties.SetName(matte, "Color matte");
        ToolTipService.SetToolTip(matte, "Create a solid color image.");
        matte.Click += CreateMatte_Click;
        menu.Items.Add(matte);
        WindowPopout.ShowMenuAt(menu, MediaNewItemBtn, PopoutSide.Bottom, PopoutAlignment.Right);
    }

    private void CreateAdjustmentAsset_Click(object sender, RoutedEventArgs e)
    {
        if (AppSession.Current.Session is not { } session) return;
        FlushPendingEdits();
        var result = MediaLibraryCommands.CreateAdjustmentAsset(session, _currentMediaFolderId, out var asset);
        if (!result.Ok || asset is null)
        {
            ReportStatus(result.Error ?? "Could not create an adjustment layer.");
            return;
        }
        SessionMutated?.Invoke(this, EventArgs.Empty);
        if (!_liveMediaElements.ContainsKey(asset.Id)) ClearAllMediaFiltersAndSearch();
        RequestClearTimelineSelection();
        _selectedMediaIds.Clear();
        _selectedMediaIds.Add(asset.Id);
        _selectedFolderId = null;
        _selectionAnchorMediaId = asset.Id;
        UpdateMediaSelectionVisuals();
        MediaSelectionChanged?.Invoke(this, EventArgs.Empty);
        DispatcherQueue.TryEnqueue(() =>
        {
            if (_liveMediaElements.TryGetValue(asset.Id, out var card)) card.StartBringIntoView();
        });
        ReportStatus($"Created {asset.Name}. Drag it onto a video track or double-click to add it at the playhead.");
    }

    private void RebuildActiveFilterChips()
    {
        if (MediaActiveFiltersPanel is null) return;
        MediaActiveFiltersPanel.Children.Clear();

        var chips = new List<(string Label, Action Remove)>();
        if (_mediaFilter.Types is { Count: > 0 })
        {
            foreach (var t in _mediaFilter.Types.OrderBy(x => x))
            {
                var captured = t;
                chips.Add((MediaKindGroup.DisplayName(t.ToString()), () => ToggleTypeFilter(captured, false)));
            }
        }
        if (_mediaFilter.AiGeneratedOnly)
            chips.Add(("AI Generated", () => { _mediaFilter = _mediaFilter with { AiGeneratedOnly = false }; ApplyFilterChange(); }));
        if (_mediaFilter.InTimelineOnly)
            chips.Add(("In timeline", () => { _mediaFilter = _mediaFilter with { InTimelineOnly = false }; ApplyFilterChange(); }));
        if (_mediaFilter.UnusedOnly)
            chips.Add(("Unused", () => { _mediaFilter = _mediaFilter with { UnusedOnly = false }; ApplyFilterChange(); }));
        if (_mediaFilter.OfflineOnly)
            chips.Add(("Offline", () => { _mediaFilter = _mediaFilter with { OfflineOnly = false }; ApplyFilterChange(); }));
        if (!string.IsNullOrWhiteSpace(_mediaFilter.ColorLabel))
        {
            var c = _mediaFilter.ColorLabel;
            var display = c.Equals(MediaLabelPalette.NoneFilterToken, StringComparison.OrdinalIgnoreCase)
                ? "No label"
                : $"Label: {MediaLabelPalette.DisplayNameFor(c)}";
            chips.Add((display, () => { _mediaFilter = _mediaFilter with { ColorLabel = null }; ApplyFilterChange(); }));
        }
        if (!string.IsNullOrEmpty(_mediaDeepSearchQuery))
            chips.Add(($"Spoken/Visual: \u201c{_mediaDeepSearchQuery}\u201d", ResetMediaSearch));

        if (chips.Count == 0)
        {
            MediaActiveFiltersPanel.Visibility = Visibility.Collapsed;
            return;
        }

        MediaActiveFiltersPanel.Visibility = Visibility.Visible;
        StackPanel? row = null;
        var widthApprox = 0;
        foreach (var (label, remove) in chips)
        {
            var est = Math.Max(64, label.Length * 7 + 28);
            if (row is null || widthApprox + est > 296)
            {
                row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = AppTheme.Spacing.Xs };
                MediaActiveFiltersPanel.Children.Add(row);
                widthApprox = 0;
            }
            widthApprox += est + 4;

            var dismissBtn = new Button
            {
                MinWidth = 0,
                MinHeight = 0,
                Padding = AppTheme.Padding.Xxs,
                Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent),
                BorderThickness = new Thickness(0),
                Content = new FluentIcon { Width = 10, Height = 10, Icon = Icons.Dismiss, Fill = AppTheme.Accent.ReadableBrush },
            };
            AutomationProperties.SetName(dismissBtn, $"Remove filter {label}");
            dismissBtn.Click += (_, _) => remove();

            var sp = new StackPanel { Orientation = Orientation.Horizontal, Spacing = AppTheme.Spacing.Xs };
            sp.Children.Add(new TextBlock
            {
                Text = label,
                FontSize = AppTheme.FontSize.Xs,
                Foreground = AppTheme.Accent.ReadableBrush,
                VerticalAlignment = VerticalAlignment.Center,
            });
            sp.Children.Add(dismissBtn);

            row.Children.Add(new Border
            {
                Background = AppTheme.Accent.SelectedBrush,
                BorderBrush = AppTheme.Accent.BrandBrush,
                BorderThickness = new Thickness(AppTheme.BorderWidth.Thin),
                CornerRadius = AppTheme.CornerRadius.XsSm,
                Padding = AppTheme.Padding.SmXxsRightXs,
                Child = sp,
            });
        }

        var clearAllBtn = new Button
        {
            MinWidth = 0,
            MinHeight = 0,
            Padding = AppTheme.Padding.XsXxs,
            Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent),
            BorderThickness = new Thickness(0),
            Foreground = AppTheme.Text.SecondaryBrush,
            FontSize = AppTheme.FontSize.Xs,
            Content = "Clear all",
        };
        clearAllBtn.Click += (_, _) => ClearAllMediaFiltersAndSearch();
        if (row is null || widthApprox + 60 > 296)
        {
            row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = AppTheme.Spacing.Xs };
            MediaActiveFiltersPanel.Children.Add(row);
        }
        row.Children.Add(clearAllBtn);
    }

    private void ClearAllMediaFiltersAndSearch()
    {
        _mediaFilter = MediaLibraryFilter.Empty;
        _mediaLiveSearchText = "";
        ClearDeepSearchState();
        _mediaSearchGeneration++;
        if (MediaSearchBox is not null) MediaSearchBox.Text = "";
        SyncMediaViewOptions();
        RefreshMediaWorkspace();
        _ = LoadMediaThumbnailsAsync(_visibleOrderedMedia);
    }

    // External media bar & review ---

    private void RefreshExternalMediaBar()
    {
        if (ExternalMediaBar is null) return;
        var session = AppSession.Current.Session;
        var blocked = session?.ExternalMedia.Blocked(session.Manifest) ?? [];
        if (session is null || blocked.Count == 0)
        {
            ExternalMediaBar.IsOpen = false;
            return;
        }

        var signature = ExternalMediaSignature(blocked);
        if (ReferenceEquals(_externalMediaDismissedSession, session) && _externalMediaDismissedSignature == signature)
            return;

        ExternalMediaBar.Title = blocked.Count == 1
            ? "1 file outside this project is blocked"
            : $"{blocked.Count} files outside this project are blocked";
        ExternalMediaBar.Message = "Temno won't play, export, or share them with the agent until you allow them.";
        ExternalMediaBar.IsOpen = true;
    }

    private void ExternalMediaBar_Closed(InfoBar sender, InfoBarClosedEventArgs args)
    {
        var session = AppSession.Current.Session;
        if (session is null) return;
        _externalMediaDismissedSession = session;
        _externalMediaDismissedSignature = ExternalMediaSignature(session.ExternalMedia.Blocked(session.Manifest));
    }

    private async void ExternalMediaReview_Click(object sender, RoutedEventArgs e)
        => await ReviewExternalMediaAsync();

    private static string ExternalMediaSignature(IReadOnlyList<BlockedExternalMedia> blocked)
        => string.Join("\n", blocked.Select(b => b.MediaRef + "|" + b.Path + "|" + b.Concern));

    public async Task<int> ReviewExternalMediaAsync()
    {
        var session = AppSession.Current.Session;
        if (session is null || _externalMediaReviewOpen || ChooseExternalMediaHandler is null || ConfirmRedirectedExternalMediaHandler is null)
            return 0;
        var blocked = session.ExternalMedia.Blocked(session.Manifest);
        if (blocked.Count == 0)
        {
            RefreshExternalMediaBar();
            return 0;
        }

        _externalMediaReviewOpen = true;
        try
        {
            var chosen = await ChooseExternalMediaHandler(XamlRoot, blocked);
            if (chosen.Count == 0) return 0;

            BeginMediaBusy("Checking files…", null);
            List<(string Path, string? Target)> targets;
            try
            {
                targets = await Task.Run(() => chosen.Select(p => (p, ExternalMediaAccess.ResolveTarget(p))).ToList());
            }
            finally
            {
                EndMediaBusy();
            }

            var redirected = targets
                .Where(t => t.Target is not null && !string.Equals(t.Target, ExternalMediaAccess.Normalize(t.Path), StringComparison.OrdinalIgnoreCase))
                .ToList();
            if (redirected.Count > 0 && !await ConfirmRedirectedExternalMediaHandler(XamlRoot, redirected))
                chosen = chosen.Except(redirected.Select(r => r.Path)).ToList();
            if (chosen.Count == 0) return 0;

            BeginMediaBusy("Allowing files…", null);
            int saved;
            try
            {
                saved = await Task.Run(() => session.AllowExternalMedia(chosen));
            }
            finally
            {
                EndMediaBusy();
            }
            if (!ReferenceEquals(AppSession.Current.Session, session)) return saved;
            SessionMutated?.Invoke(this, EventArgs.Empty);
            var noun = chosen.Count == 1 ? "file" : "files";
            ReportStatus(saved == chosen.Count
                ? $"Allowed {chosen.Count} {noun} outside this project"
                : $"Allowed {chosen.Count} {noun} for now · Temno couldn't save this, so it will ask again next time");
            return chosen.Count;
        }
        finally
        {
            _externalMediaReviewOpen = false;
        }
    }

    // --- Busy & Error Overlays ---

    private void ShowMediaError(string title, string message)
    {
        if (MediaErrorBar is null) return;
        MediaErrorBar.Title = title;
        MediaErrorBar.Message = message;
        MediaErrorBar.IsOpen = true;
    }

    private void BeginMediaBusy(string label, Action? cancel)
    {
        _mediaBusyCancel = cancel;
        if (MediaBusyLabel is not null)
            MediaBusyLabel.Text = label;
        if (MediaBusyStopBtn is not null)
            MediaBusyStopBtn.Visibility = cancel is null ? Visibility.Collapsed : Visibility.Visible;
        _mediaBusyDelay ??= DispatcherQueue.CreateTimer();
        _mediaBusyDelay.Interval = TimeSpan.FromMilliseconds(PanelBusyDelayMs);
        _mediaBusyDelay.IsRepeating = false;
        _mediaBusyDelay.Tick -= OnMediaBusyDelayTick;
        _mediaBusyDelay.Tick += OnMediaBusyDelayTick;
        _mediaBusyDelay.Start();
    }

    private void OnMediaBusyDelayTick(DispatcherQueueTimer sender, object args)
    {
        if (MediaBusyOverlay is null) return;
        MediaBusyOverlay.Visibility = Visibility.Visible;
        if (MediaBusyRing is not null)
            MediaBusyRing.IsActive = true;
    }

    private void EndMediaBusy()
    {
        _mediaBusyDelay?.Stop();
        _mediaBusyCancel = null;
        if (MediaBusyOverlay is not null)
            MediaBusyOverlay.Visibility = Visibility.Collapsed;
        if (MediaBusyRing is not null)
            MediaBusyRing.IsActive = false;
    }

    private void MediaBusyStop_Click(object sender, RoutedEventArgs e)
        => _mediaBusyCancel?.Invoke();

    private void MediaGenerate_Click(object sender, RoutedEventArgs e)
        => ToggleGenerationRequested?.Invoke(this, EventArgs.Empty);

    private void ReportStatus(string message) => StatusReported?.Invoke(this, message);

    private static string MediaName(string mediaRef)
    {
        var entry = AppSession.Current.Session?.Manifest.Entries.FirstOrDefault(e => e.Id == mediaRef);
        return string.IsNullOrWhiteSpace(entry?.Name) ? mediaRef : entry!.Name;
    }

    private static TextBlock BuildFlyoutSectionLabel(string text) => new()
    {
        Text = text,
        FontSize = AppTheme.FontSize.Xs,
        FontWeight = FontWeights.SemiBold,
        Foreground = AppTheme.Text.TertiaryBrush,
    };

    private static Border BuildFlyoutDivider() => new()
    {
        Height = 1,
        Background = AppTheme.Border.SubtleBrush,
    };

    private static Grid BuildFilterCheckbox(string label, int count, bool isChecked, Action<bool> onChanged)
    {
        var grid = new Grid { ColumnSpacing = AppTheme.Spacing.Sm };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var cb = new CheckBox
        {
            MinHeight = 0,
            IsChecked = isChecked,
            Content = new TextBlock { Text = label, FontSize = AppTheme.FontSize.SmMd, Foreground = AppTheme.Text.PrimaryBrush },
        };
        cb.Checked += (_, _) => onChanged(true);
        cb.Unchecked += (_, _) => onChanged(false);

        var countText = new TextBlock
        {
            Text = count.ToString(),
            FontSize = AppTheme.FontSize.Xs,
            Foreground = AppTheme.Text.TertiaryBrush,
            VerticalAlignment = VerticalAlignment.Center,
        };
        Grid.SetColumn(cb, 0);
        Grid.SetColumn(countText, 1);
        grid.Children.Add(cb);
        grid.Children.Add(countText);
        return grid;
    }

    private static string SortFieldDisplayName(MediaLibrarySortField field) => field switch
    {
        MediaLibrarySortField.DateAdded => "Date added",
        MediaLibrarySortField.Duration => "Duration",
        MediaLibrarySortField.Type => "Type",
        MediaLibrarySortField.InTimeline => "In timeline",
        _ => "Name",
    };

    private static nint MainWindowHandle()
        => WinRT.Interop.WindowNative.GetWindowHandle(
            App.MainAppWindow ?? throw new InvalidOperationException("No main window is available."));
}
