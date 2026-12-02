using System.Text.Json.Nodes;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Input;
using Microsoft.UI.Text;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Automation.Provider;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Microsoft.UI.Xaml.Shapes;
using Temno.App.Controls;
using Temno.App.Controls.Shared;
using Temno.App.Services;
using Temno.App.Theme;
using Temno.App.ViewModels;
using Temno.App.Views;
using Temno.Core.Captions;
using Temno.Core.Editing;
using Temno.Core.Export;
using Temno.Core.IO;
using Temno.Core.Models;
using Temno.Core.Project;
using Temno.Core.Session;
using Temno.Core.Transcription;
using Temno.Core.Ui;
using Temno.Core.Updates;
using Temno.Mcp;
using Temno.Media;
using Temno.Media.Audio;
using Temno.Media.Cache;
using Temno.Media.Compositing;
using Temno.Media.Export;
using Temno.Media.Hardware;
using Temno.Media.Search;
using Temno.Media.Transcription;
using Windows.ApplicationModel.DataTransfer;
using Windows.Foundation;
using Windows.Graphics.Imaging;
using Windows.Storage;
using Windows.System;
using Windows.UI.Core;
using Path = System.IO.Path;

namespace Temno.App.Views.Editor;

public sealed partial class EditorPage : Page
{
    private readonly Dictionary<(string Id, string SourcePath, int Height), ImageSource> _mediaThumbCache = new();
    private readonly Dictionary<string, SelectableMediaBorder> _liveMediaElements = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Border> _liveFolderElements = new(StringComparer.Ordinal);
    private const string FolderHeaderTag = "Temno.MediaFolderHeader";
    private List<MediaEntryItem> _visibleOrderedMedia = [];
    private string? _pendingPlainClickMediaId;
    private bool _deferMediaWorkspaceRebuild;

    private void BindSession(bool resetPreview = false)
    {
        var session = AppSession.Current.Session;
        if (session is null)
        {
            _mediaThumbCache.Clear();
            _selectedMediaIds.Clear();
            _expandedFolderIds.Clear();
            _boundSession = null;
            AttachSessionSignal(null);
            Frame?.Navigate(typeof(HomePage));
            return;
        }

        if (!ReferenceEquals(_boundSession, session))
        {
            _mediaThumbCache.Clear();
            _selectedMediaIds.Clear();
            _selectionAnchorMediaId = null;
            _selectedFolderId = null;
            _expandedFolderIds.Clear();
            _renamingMediaId = null;
            _renamingFolderId = null;
            _currentMediaFolderId = null;
            _mediaFilter = MediaLibraryFilter.Empty;
            _mediaLiveSearchText = "";
            _mediaDeepSearchRefs = null;
            _mediaDeepSearchQuery = null;
            if (MediaSearchBox is not null) MediaSearchBox.Text = "";
        }

        _boundSession = session;
        AttachSessionSignal(session);
        _renderedRevision = session.Revision;
        _vm.RefreshFromSession();

        ProjectTitleText.Text = _vm.TitleBarLabel;
        TimelineSummaryText.Text = _vm.TimelineSummary;
        StatusText.Text = _vm.StatusText;
        RefreshStatusPath();
        InstallEditorTitleBar();

        SyncMediaViewOptions();
        RefreshMediaWorkspace();
        RefreshExternalMediaBar();
        _ = LoadMediaThumbnailsAsync(_visibleOrderedMedia);
        SyncTimelineTabsSource(force: true);
        RefreshLibraryTimelines();

        _syncingPlayhead = true;
        try
        {
            Timeline.Bind(session);
            _timelineFitPending = true; // WP-185: sized once the shell has a real height
            if (_layoutLoaded && RootGrid.ActualHeight > 0)
            {
                _timelineFitPending = false;
                FitTimelineHeightToTracks(RootGrid.ActualHeight);
            }
            Preview.Bind(session, resetMonitor: resetPreview);
            Timeline.IsPlaying = Preview.IsPlaying;
            Inspector.Bind(session);
            Inspector.PlayheadFrame = Timeline.PlayheadFrame;
            TranscriptIndex.SetPlayheadFrame(Timeline.PlayheadFrame);
        }
        finally
        {
            _syncingPlayhead = false;
        }
        ShowInspectorForTimelineSelection();
        SyncInspectorForMediaSelection();
        TranscriptIndex.NotifySessionChanged();
        ApplyPanelVisibility();
        SyncZoomSliderFromTimeline();
        SyncTimelineToolbar();
        UpdateTimelineToolbarLayout();
        ScrollActiveTimelineTabIntoView();
        SetFocusedPanel(ShellPanel.Timeline);
        _ = RefreshAudioMeterAsync(force: false);
        RefreshCaptionFormFromTimeline();
        RefreshAudioEmpty();
    }

    private void RefreshAfterEdit()
    {
        // WP-153: stamp before drawing, not after.
        _renderedRevision = AppSession.Current.Session?.Revision ?? -1;
        TraceRefresh();
        _vm.RefreshFromSession();
        ProjectTitleText.Text = _vm.TitleBarLabel;
        TimelineSummaryText.Text = _vm.TimelineSummary;
        StatusText.Text = _vm.StatusText;
        RefreshStatusPath();
        if (App.MainAppWindow is not null)
            App.MainAppWindow.Title = _vm.TitleBarLabel;
        RefreshMediaWorkspace();
        RefreshExternalMediaBar();
        _ = LoadMediaThumbnailsAsync(_visibleOrderedMedia);
        var tabsChanged = SyncTimelineTabsSource();
        RefreshLibraryTimelines();
        _syncingPlayhead = true;
        try
        {
            Timeline.Rebuild();
            Preview.Bind(AppSession.Current.Session, resetMonitor: false);
            Preview.SyncMediaSourceTabs();
            Inspector.Bind(AppSession.Current.Session);
            Inspector.PlayheadFrame = Timeline.PlayheadFrame;
            TranscriptIndex.SetPlayheadFrame(Timeline.PlayheadFrame);
        }
        finally
        {
            _syncingPlayhead = false;
        }
        ShowInspectorForTimelineSelection();
        SyncInspectorForMediaSelection();
        TranscriptIndex.NotifySessionChanged();
        SyncZoomSliderFromTimeline();
        SyncTimelineToolbar();
        UpdateTimelineToolbarLayout();
        if (tabsChanged)
            ScrollActiveTimelineTabIntoView();
        _ = RefreshAudioMeterAsync(force: false);
        RefreshCaptionFormFromTimeline();
        RefreshAudioEmpty();
    }

    private void SyncInspectorForMediaSelection()
    {
        if (Timeline.SelectedTransition is not null || Timeline.SelectedClipIds.Count > 0)
        {
            SyncAgentInspectorBanner();
            return;
        }
        if (_selectedMediaIds.Count == 1)
        {
            var id = _selectedMediaIds.First();
            var item = _vm.MediaItems.FirstOrDefault(m => m.Id == id);
            if (item is not null)
            {
                Inspector.ShowMediaAsset(item);
                SyncAgentInspectorBanner();
                return;
            }
        }
        Inspector.ShowMediaAsset(null);
        SyncAgentInspectorBanner();
    }

    // --- WP-459: View controls, slider, filter & sort flyouts ---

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
        foreach (var item in _vm.MediaItems) item.Thumbnail = null;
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

            var panel = new StackPanel
            {
                Width = 248,
                Spacing = AppTheme.Spacing.SmMd,
            };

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
        if (_mediaViewState.GroupBy == groupBy) return;
        _mediaViewState = _mediaViewState.WithGroupBy(groupBy);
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

        var matte = new MenuFlyoutItem { Text = "Create matte\u2026" };
        matte.Click += CreateMatte_Click;
        menu.Items.Add(matte);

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

        var organizeAgent = new MenuFlyoutItem { Text = "Organize with Agent\u2026" };
        organizeAgent.Click += (_, _) => StartOrganizeWithAgent(scopedToSelection: false);
        menu.Items.Add(organizeAgent);

        menu.ShowAt(MediaMoreBtn);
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
        {
            chips.Add(($"Spoken/Visual: \u201c{_mediaDeepSearchQuery}\u201d", ResetMediaSearch));
        }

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
        _mediaDeepSearchRefs = null;
        _mediaDeepSearchQuery = null;
        _mediaSearchGeneration++;
        if (MediaSearchBox is not null) MediaSearchBox.Text = "";
        SyncMediaViewOptions();
        RefreshMediaWorkspace();
        _ = LoadMediaThumbnailsAsync(_visibleOrderedMedia);
    }

    // --- WP-459: Core workspace refresh & rendering ---

    private void RefreshMediaWorkspace()
    {
        if (MediaWorkspaceStack is null) return;
        if (_deferMediaWorkspaceRebuild)
        {
            UpdateMediaSelectionVisuals();
            return;
        }
        MediaWorkspaceStack.Children.Clear();
        _liveMediaElements.Clear();
        _liveFolderElements.Clear();

        var session = AppSession.Current.Session;
        if (session is null)
        {
            _currentMediaFolderId = null;
            _workspaceMediaItems = [];
            _visibleOrderedMedia = [];
            _visibleSubfolders = [];
            _selectedMediaIds.Clear();
            SyncMediaSelectionBar();
            RebuildActiveFilterChips();
            UpdateSpokenSearchHint();
            SetMediaEmptyCopy(MediaLibraryEmptyReason.ProjectHasNoMedia);
            MediaEmpty.Visibility = Visibility.Visible;
            MediaSearchStatus.Text = "0 items";
            MediaScopeBadge.Visibility = Visibility.Collapsed;
            RebuildMediaBreadcrumb();
            return;
        }

        if (_currentMediaFolderId is not null && session.Manifest.Folders.All(f => f.Id != _currentMediaFolderId))
            _currentMediaFolderId = null;

        var byId = _vm.MediaItems.ToDictionary(m => m.Id, StringComparer.Ordinal);
        _selectedMediaIds.RemoveWhere(id => !byId.ContainsKey(id));
        if (_selectedFolderId is not null && session.Manifest.Folders.All(f => f.Id != _selectedFolderId))
            _selectedFolderId = null;

        var activeFilter = _mediaFilter with { SearchText = _mediaLiveSearchText };
        var queryResult = MediaLibraryQuery.Execute(
            session,
            _currentMediaFolderId,
            _mediaViewState,
            activeFilter);

        var matchedTags = new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal);
        List<MediaEntryItem> items;
        if (_mediaDeepSearchRefs is not null)
        {
            items = [];
            var filterAllowed = _mediaFilter.HasActiveFacetFilters
                ? MediaLibraryQuery.Execute(session, _currentMediaFolderId, _mediaViewState, _mediaFilter with { SearchText = "" }).Items
                    .Select(x => x.Entry.Id).ToHashSet(StringComparer.Ordinal)
                : null;
            foreach (var refId in _mediaDeepSearchRefs)
            {
                if (filterAllowed is not null && !filterAllowed.Contains(refId)) continue;
                if (byId.TryGetValue(refId, out var item) && !items.Contains(item))
                    items.Add(item);
            }
        }
        else
        {
            items = new List<MediaEntryItem>(queryResult.Items.Count);
            foreach (var r in queryResult.Items)
            {
                if (!byId.TryGetValue(r.Entry.Id, out var item)) continue;
                items.Add(item);
                if (r.MatchedTags.Count > 0)
                    matchedTags[item.Id] = r.MatchedTags;
            }
        }
        _mediaMatchedTags = matchedTags;

        // Restore cached thumbnails on matching MediaEntryItems
        var thumbHeight = _mediaViewState.Layout == MediaLibraryLayout.Grid
            ? _mediaViewState.ThumbnailSize.ToGridPixels()
            : _mediaViewState.ThumbnailSize.ToPixels();
        foreach (var item in _vm.MediaItems)
        {
            if (item.IsVisual && !item.HasThumbnail && !string.IsNullOrEmpty(item.SourcePath)
                && _mediaThumbCache.TryGetValue((item.Id, item.SourcePath, thumbHeight), out var cachedThumb))
            {
                item.Thumbnail = cachedThumb;
            }
        }

        var filteringOrSearching = activeFilter.HasAnyFilter || _mediaDeepSearchRefs is not null;

        var showSubfolders = _mediaViewState.GroupBy == MediaLibraryGroupBy.Folders && !filteringOrSearching;
        _visibleSubfolders = !showSubfolders
            ? []
            : session.Manifest.Folders
                .Where(f => f.ParentFolderId == _currentMediaFolderId)
                .OrderBy(f => f.Name, StringComparer.CurrentCultureIgnoreCase)
                .Select(f => new MediaFolderItem(
                    f.Id,
                    f.Name,
                    f.ParentFolderId,
                    f.ColorLabel,
                    MediaLibraryCommands.CountItemsInFolder(session.Manifest, f.Id),
                    MediaLibraryCommands.FolderPathString(session.Manifest, f.Id) ?? ""))
                .ToList();

        _workspaceMediaItems = items;
        _visibleOrderedMedia = [];

        // Render folders (collapsible sections)
        if (showSubfolders && _visibleSubfolders.Count > 0)
        {
            var folderPreviewState = _mediaViewState.WithGroupBy(MediaLibraryGroupBy.Folders);
            foreach (var folder in _visibleSubfolders)
            {
                var isExpanded = _expandedFolderIds.Contains(folder.Id);
                MediaWorkspaceStack.Children.Add(BuildFolderHeaderRow(folder, isExpanded));
                if (isExpanded)
                {
                    var childQuery = MediaLibraryQuery.Execute(
                        session,
                        folder.Id,
                        folderPreviewState,
                        MediaLibraryFilter.Empty);
                    var childItems = childQuery.Items
                        .Select(ci => byId.TryGetValue(ci.Entry.Id, out var m) ? m : null)
                        .OfType<MediaEntryItem>()
                        .ToList();
                    if (childItems.Count > 0)
                    {
                        _visibleOrderedMedia.AddRange(childItems);
                        var container = new Border
                        {
                            Margin = new Thickness(12, 0, 0, 6),
                            Padding = new Thickness(8, 2, 0, 2),
                            Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent),
                            BorderBrush = AppTheme.Border.PrimaryBrush,
                            BorderThickness = new Thickness(1, 0, 0, 0),
                            AllowDrop = true,
                            Child = _mediaViewState.Layout == MediaLibraryLayout.Grid
                                ? BuildMediaGridPanel(childItems, indentWidth: 22)
                                : BuildMediaListRows(childItems, includeHeader: false),
                        };
                        WireDropTarget(container, folder.Id, folder.Name,
                            onEnter: () =>
                            {
                                container.Background = AppTheme.Accent.SelectedBrush;
                                container.BorderBrush = AppTheme.Accent.BrandBrush;
                            },
                            onLeave: () =>
                            {
                                container.Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent);
                                container.BorderBrush = AppTheme.Border.PrimaryBrush;
                            });
                        MediaWorkspaceStack.Children.Add(container);
                    }
                    else
                    {
                        var emptyDrop = new Border
                        {
                            Margin = new Thickness(16, 0, 0, 4),
                            Padding = AppTheme.Padding.SmMdXs,
                            Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent),
                            BorderBrush = AppTheme.Border.SubtleBrush,
                            BorderThickness = new Thickness(AppTheme.BorderWidth.Thin),
                            CornerRadius = AppTheme.CornerRadius.XsSm,
                            AllowDrop = true,
                            Child = new TextBlock
                            {
                                Text = "Empty folder \u2014 drop media here",
                                FontSize = AppTheme.FontSize.Xs,
                                Foreground = AppTheme.Text.TertiaryBrush,
                            },
                        };
                        WireDropTarget(emptyDrop, folder.Id, folder.Name,
                            onEnter: () =>
                            {
                                emptyDrop.Background = AppTheme.Accent.SelectedBrush;
                                emptyDrop.BorderBrush = AppTheme.Accent.BrandBrush;
                            },
                            onLeave: () =>
                            {
                                emptyDrop.Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent);
                                emptyDrop.BorderBrush = AppTheme.Border.SubtleBrush;
                            });
                        MediaWorkspaceStack.Children.Add(emptyDrop);
                    }
                }
            }
        }

        // Render items in active scope
        if (items.Count > 0)
        {
            if (_mediaViewState.GroupBy == MediaLibraryGroupBy.Type && _mediaDeepSearchRefs is null)
            {
                var groups = MediaKindGroup.FromItems(items);
                foreach (var group in groups)
                {
                    _visibleOrderedMedia.AddRange(group);
                    MediaWorkspaceStack.Children.Add(BuildTypeGroupHeader(group.Key, group.Count));
                    MediaWorkspaceStack.Children.Add(_mediaViewState.Layout == MediaLibraryLayout.Grid
                        ? BuildMediaGridPanel(group)
                        : BuildMediaListRows(group, includeHeader: false));
                }
            }
            else
            {
                _visibleOrderedMedia.AddRange(items);
                MediaWorkspaceStack.Children.Add(_mediaViewState.Layout == MediaLibraryLayout.Grid
                    ? BuildMediaGridPanel(items)
                    : BuildMediaListRows(items, includeHeader: true));
            }
        }

        // Empty state
        var reason = MediaLibraryScope.EmptyReason(
            _vm.MediaItems.Count,
            items.Count,
            _visibleSubfolders.Count,
            hasActiveFilters: filteringOrSearching);
        if (_mediaDeepSearchRefs is not null && items.Count == 0 && !string.IsNullOrEmpty(_mediaDeepSearchQuery))
        {
            SetMediaEmptySearchMissCopy(_mediaDeepSearchQuery);
            MediaEmpty.Visibility = Visibility.Visible;
        }
        else
        {
            SetMediaEmptyCopy(reason);
            MediaEmpty.Visibility = reason == MediaLibraryEmptyReason.None ? Visibility.Collapsed : Visibility.Visible;
        }

        // Count & scope badge
        if (filteringOrSearching)
        {
            MediaSearchStatus.Text = $"{items.Count} of {_vm.MediaItems.Count} items";
            MediaScopeBadgeText.Text = $"{items.Count} of {_vm.MediaItems.Count}";
            MediaScopeBadge.Visibility = Visibility.Visible;
        }
        else
        {
            MediaSearchStatus.Text = MediaLibraryScope.CountLabel(_visibleSubfolders.Count, items.Count);
            MediaScopeBadge.Visibility = Visibility.Collapsed;
        }

        RebuildMediaBreadcrumb();
        RebuildActiveFilterChips();
        UpdateSpokenSearchHint();

        // Keep selection scoped to items actually visible in the current filter/folder view so
        // hidden off-filter assets can never be deleted or acted upon blindly.
        var visibleIds = _visibleOrderedMedia.Select(m => m.Id).ToHashSet(StringComparer.Ordinal);
        if (_selectedMediaIds.RemoveWhere(id => !visibleIds.Contains(id)) > 0)
            SyncInspectorForMediaSelection();

        SyncMediaSelectionBar();
        SyncMediaViewOptions();
    }

    private void UpdateSpokenSearchHint()
    {
        if (MediaSpokenSearchHintBtn is null) return;
        var show = !string.IsNullOrWhiteSpace(_mediaLiveSearchText) && _mediaDeepSearchRefs is null;
        MediaSpokenSearchHintBtn.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        if (show)
            MediaSpokenSearchHintText.Text = $"Search spoken words & visuals for \u201c{_mediaLiveSearchText}\u201d";
    }

    private void SyncMediaSelectionBar()
    {
        if (MediaSelectionBar is null) return;
        var show = _selectedMediaIds.Count >= 2;
        MediaSelectionBar.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        if (show)
            MediaSelectionCountText.Text = $"{_selectedMediaIds.Count} selected";
        if (MediaWorkspaceStack is not null)
            MediaWorkspaceStack.Padding = show ? new Thickness(0, 0, 0, 56) : AppTheme.Padding.None;
    }

    // --- Breadcrumbs (clickable + drag-drop targets) ---

    private void RebuildMediaBreadcrumb()
    {
        MediaBreadcrumbBar.Children.Clear();
        AddBreadcrumbSegment("Project media", null, isCurrent: _currentMediaFolderId is null);
        var session = AppSession.Current.Session;
        if (session is null) return;
        var chain = MediaLibraryCommands.FolderPath(session.Manifest, _currentMediaFolderId);
        for (var i = 0; i < chain.Count; i++)
        {
            MediaBreadcrumbBar.Children.Add(FluentPath.At(Icons.ChevronRight, AppTheme.IconSize.Xxs, AppTheme.Text.TertiaryBrush));
            AddBreadcrumbSegment(chain[i].Name, chain[i].Id, isCurrent: i == chain.Count - 1);
        }
    }

    private void AddBreadcrumbSegment(string label, string? folderId, bool isCurrent)
    {
        var button = new Button
        {
            Content = label,
            MinWidth = 0,
            MinHeight = 0,
            Padding = AppTheme.Padding.SmXxs,
            FontSize = AppTheme.FontSize.SmMd,
            FontWeight = isCurrent ? FontWeights.SemiBold : FontWeights.Normal,
            Foreground = isCurrent ? AppTheme.Text.PrimaryBrush : AppTheme.Text.SecondaryBrush,
            Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent),
            BorderBrush = new SolidColorBrush(Microsoft.UI.Colors.Transparent),
            BorderThickness = new Thickness(AppTheme.BorderWidth.Thin),
            CornerRadius = AppTheme.CornerRadius.XsSm,
            AllowDrop = true,
            Tag = folderId,
        };
        button.Click += (_, _) => NavigateToMediaFolder(folderId);
        WireDropTarget(button, folderId, label,
            onEnter: () =>
            {
                button.Background = AppTheme.Accent.SelectedBrush;
                button.BorderBrush = AppTheme.Accent.BrandBrush;
            },
            onLeave: () =>
            {
                button.Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent);
                button.BorderBrush = new SolidColorBrush(Microsoft.UI.Colors.Transparent);
            });
        MediaBreadcrumbBar.Children.Add(button);
    }

    private void NavigateToMediaFolder(string? folderId)
    {
        _currentMediaFolderId = folderId;
        _selectedFolderId = null;
        _renamingFolderId = null;
        _renamingMediaId = null;
        if (_mediaDeepSearchRefs is not null)
        {
            _mediaDeepSearchRefs = null;
            _mediaDeepSearchQuery = null;
        }
        RefreshMediaWorkspace();
        _ = LoadMediaThumbnailsAsync(_visibleOrderedMedia);
    }

    // --- Collapsible Folder Section Row ---

    private UIElement BuildFolderHeaderRow(MediaFolderItem folder, bool isExpanded)
    {
        var isSelected = string.Equals(_selectedFolderId, folder.Id, StringComparison.Ordinal);
        var isRenaming = string.Equals(_renamingFolderId, folder.Id, StringComparison.Ordinal);

        var grid = new Grid { ColumnSpacing = AppTheme.Spacing.Sm };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var chevronBtn = new Button
        {
            MinWidth = 0,
            MinHeight = 0,
            Padding = AppTheme.Padding.Xxs,
            Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent),
            BorderThickness = new Thickness(0),
            Content = new FluentIcon
            {
                Width = AppTheme.IconSize.Xxs,
                Height = AppTheme.IconSize.Xxs,
                Icon = isExpanded ? Icons.ChevronDown : Icons.ChevronRight,
                Fill = AppTheme.Text.TertiaryBrush,
            },
        };
        AutomationProperties.SetName(chevronBtn, isExpanded ? $"Collapse {folder.Name}" : $"Expand {folder.Name}");
        chevronBtn.Click += (_, _) =>
        {
            if (!_expandedFolderIds.Add(folder.Id))
                _expandedFolderIds.Remove(folder.Id);
            RefreshMediaWorkspace();
            _ = LoadMediaThumbnailsAsync(_visibleOrderedMedia);
        };
        Grid.SetColumn(chevronBtn, 0);
        grid.Children.Add(chevronBtn);

        var folderIcon = new FluentIcon
        {
            Width = AppTheme.IconSize.Xs,
            Height = AppTheme.IconSize.Xs,
            Icon = Icons.Folder,
            Fill = folder.ColorLabelBrush ?? AppTheme.Text.SecondaryBrush,
            VerticalAlignment = VerticalAlignment.Center,
        };
        Grid.SetColumn(folderIcon, 1);
        grid.Children.Add(folderIcon);

        if (isRenaming)
        {
            var renameBox = CreateInlineRenameTextBox(
                folder.Name,
                onCommit: newName => CommitInlineFolderRename(folder.Id, newName),
                onCancel: CancelInlineRename);
            Grid.SetColumn(renameBox, 2);
            grid.Children.Add(renameBox);
        }
        else
        {
            var nameBlock = new TextBlock
            {
                Text = folder.Name,
                FontSize = AppTheme.FontSize.SmMd,
                FontWeight = FontWeights.SemiBold,
                Foreground = AppTheme.Text.PrimaryBrush,
                TextTrimming = TextTrimming.CharacterEllipsis,
                VerticalAlignment = VerticalAlignment.Center,
            };
            Grid.SetColumn(nameBlock, 2);
            grid.Children.Add(nameBlock);
        }

        var countLabel = new TextBlock
        {
            Text = folder.ChildCount == 0 ? "Empty" : folder.ChildCount == 1 ? "1 item" : $"{folder.ChildCount} items",
            FontSize = AppTheme.FontSize.Xs,
            Foreground = AppTheme.Text.TertiaryBrush,
            VerticalAlignment = VerticalAlignment.Center,
        };
        Grid.SetColumn(countLabel, 3);
        grid.Children.Add(countLabel);

        var restBg = isSelected ? AppTheme.Accent.SelectedBrush : AppTheme.Background.RaisedBrush;
        var restBorder = isSelected ? AppTheme.Accent.BrandBrush : AppTheme.Border.SubtleBrush;

        var border = new Border
        {
            Padding = AppTheme.Padding.SmMdSm,
            Background = restBg,
            BorderBrush = restBorder,
            BorderThickness = new Thickness(AppTheme.BorderWidth.Thin),
            CornerRadius = AppTheme.CornerRadius.Sm,
            AllowDrop = true,
            CanDrag = !isRenaming,
            Opacity = string.Equals(_draggingFolderId, folder.Id, StringComparison.Ordinal) ? 0.45 : 1.0,
            Tag = FolderHeaderTag,
            Child = grid,
        };
        _liveFolderElements[folder.Id] = border;
        AutomationProperties.SetName(border, $"Folder {folder.Name}");

        border.PointerPressed += (_, args) =>
        {
            if (isRenaming) return;
            if (!args.GetCurrentPoint(border).Properties.IsLeftButtonPressed) return;
            ClearTimelineSelectionForMedia();
            SetFocusedPanel(ShellPanel.Media);
            _selectedFolderId = folder.Id;
            _selectedMediaIds.Clear();
            UpdateMediaSelectionVisuals();
            SyncInspectorForMediaSelection();
        };
        border.PointerReleased += (_, _) =>
        {
            if (!isRenaming)
                RestoreMediaKeyboardFocusIfTyping();
        };
        border.DoubleTapped += (_, args) =>
        {
            if (isRenaming) return;
            args.Handled = true;
            NavigateToMediaFolder(folder.Id);
        };
        border.RightTapped += (_, args) =>
        {
            args.Handled = true;
            ClearTimelineSelectionForMedia();
            SetFocusedPanel(ShellPanel.Media);
            _selectedFolderId = folder.Id;
            _selectedMediaIds.Clear();
            UpdateMediaSelectionVisuals();
            SyncInspectorForMediaSelection();
            BuildFolderContextMenu(folder).ShowAt(border, new FlyoutShowOptions { Position = args.GetPosition(border) });
        };

        border.DragStarting += (_, args) =>
        {
            _draggingFolderId = folder.Id;
            args.Data.Properties[MediaFolderDragKey] = folder.Id;
            args.Data.RequestedOperation = DataPackageOperation.Move;
            UpdateMediaSelectionVisuals();
        };
        border.DropCompleted += (_, _) =>
        {
            _draggingFolderId = null;
            UpdateMediaSelectionVisuals();
        };

        WireDropTarget(border, folder.Id, folder.Name,
            onEnter: () =>
            {
                border.Background = AppTheme.Accent.SelectedBrush;
                border.BorderBrush = AppTheme.Accent.BrandBrush;
            },
            onLeave: () =>
            {
                var sel = string.Equals(_selectedFolderId, folder.Id, StringComparison.Ordinal);
                border.Background = sel ? AppTheme.Accent.SelectedBrush : AppTheme.Background.RaisedBrush;
                border.BorderBrush = sel ? AppTheme.Accent.BrandBrush : AppTheme.Border.SubtleBrush;
            });

        return border;
    }

    private static UIElement BuildTypeGroupHeader(string title, int count)
    {
        var grid = new Grid { Margin = AppTheme.Padding.TopXs };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var label = new TextBlock
        {
            Text = title,
            FontSize = AppTheme.FontSize.SmMd,
            FontWeight = FontWeights.SemiBold,
            Foreground = AppTheme.Text.SecondaryBrush,
        };
        var countText = new TextBlock
        {
            Text = count.ToString(),
            FontSize = AppTheme.FontSize.Xs,
            Foreground = AppTheme.Text.TertiaryBrush,
            VerticalAlignment = VerticalAlignment.Center,
        };
        Grid.SetColumn(label, 0);
        Grid.SetColumn(countText, 1);
        grid.Children.Add(label);
        grid.Children.Add(countText);
        return grid;
    }

    // --- Grid Layout (Figma 01-grid) ---

    private UIElement BuildMediaGridPanel(IReadOnlyList<MediaEntryItem> items, double indentWidth = 0)
    {
        var availableWidth = Math.Max(220, (MediaWorkspaceScroll?.ActualWidth > 40 ? MediaWorkspaceScroll.ActualWidth : _mediaWidth) - 24 - indentWidth);
        var minCardW = _mediaViewState.ThumbnailSize.ToGridCardWidth();
        var gap = AppTheme.Spacing.SmMd;
        var cols = Math.Clamp((int)Math.Floor((availableWidth + gap) / (minCardW + gap)), 1, 4);
        var cardW = Math.Max(84, Math.Floor((availableWidth - gap * (cols - 1)) / cols));
        var thumbH = Math.Max(48, Math.Round(cardW * 9.0 / 16.0));
        var compact = _mediaViewState.ThumbnailSize == MediaThumbnailSize.Small;

        var rowsStack = new StackPanel { Spacing = gap };
        for (var i = 0; i < items.Count; i += cols)
        {
            var rowGrid = new Grid { ColumnSpacing = gap };
            for (var c = 0; c < cols; c++)
                rowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

            for (var c = 0; c < cols && i + c < items.Count; c++)
            {
                var card = BuildMediaGridCard(items[i + c], thumbH, compact);
                Grid.SetColumn(card, c);
                rowGrid.Children.Add(card);
            }
            rowsStack.Children.Add(rowGrid);
        }
        return rowsStack;
    }

    private FrameworkElement BuildMediaGridCard(MediaEntryItem item, double thumbH, bool compact)
    {
        var isSelected = _selectedMediaIds.Contains(item.Id);
        var isRenaming = string.Equals(_renamingMediaId, item.Id, StringComparison.Ordinal);

        var thumbWell = new Grid
        {
            Height = thumbH,
            Background = AppTheme.Background.BaseBrush,
        };

        if (item.IsOffline)
        {
            var hatch = RelinkMediaDialog.BuildHatchedOfflineWell(320, thumbH);
            hatch.Width = double.NaN;
            hatch.HorizontalAlignment = HorizontalAlignment.Stretch;
            hatch.BorderThickness = new Thickness(0);
            hatch.CornerRadius = AppTheme.CornerRadius.None;
            thumbWell.Children.Add(hatch);
        }
        else
        {
            thumbWell.Children.Add(new FluentIcon
            {
                Width = AppTheme.IconSize.Sm,
                Height = AppTheme.IconSize.Sm,
                Icon = item.TypeIcon,
                Fill = AppTheme.Text.MutedBrush,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
            });
            var img = new Image
            {
                Source = item.Thumbnail,
                Stretch = Stretch.UniformToFill,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
            };
            void OnThumbChanged(object? s, System.ComponentModel.PropertyChangedEventArgs args)
            {
                if (args.PropertyName == nameof(MediaEntryItem.Thumbnail))
                    img.Source = item.Thumbnail;
            }
            item.PropertyChanged += OnThumbChanged;
            img.Unloaded += (_, _) => item.PropertyChanged -= OnThumbChanged;
            thumbWell.Children.Add(img);
        }

        // Top-left corner badge: Offline (clickable -> Relink!) or AI Generated
        if (item.IsOffline)
        {
            var badgeContent = new StackPanel { Orientation = Orientation.Horizontal, Spacing = AppTheme.Spacing.Xxs };
            badgeContent.Children.Add(new FluentIcon
            {
                Width = AppTheme.IconSize.Xxs,
                Height = AppTheme.IconSize.Xxs,
                Icon = Icons.Warning,
                Fill = AppTheme.Status.WarningBrush,
            });
            if (!compact)
            {
                badgeContent.Children.Add(new TextBlock
                {
                    Text = "Offline",
                    FontSize = AppTheme.FontSize.Xs,
                    FontWeight = FontWeights.SemiBold,
                    Foreground = AppTheme.Status.WarningBrush,
                });
            }
            var offlineBtn = new Button
            {
                MinWidth = 0,
                MinHeight = 0,
                Margin = AppTheme.Padding.Xs,
                Padding = AppTheme.Padding.XsXxs,
                HorizontalAlignment = HorizontalAlignment.Left,
                VerticalAlignment = VerticalAlignment.Top,
                Background = AppTheme.Background.OverlayPillBrush,
                BorderBrush = AppTheme.Status.WarningBrush,
                BorderThickness = new Thickness(AppTheme.BorderWidth.Thin),
                CornerRadius = AppTheme.CornerRadius.Xs,
                Content = badgeContent,
            };
            ToolTipService.SetToolTip(offlineBtn, "Offline \u2014 click to relink");
            AutomationProperties.SetName(offlineBtn, $"Relink offline {item.Name}");
            offlineBtn.Click += async (_, _) => await OpenRelinkOfflineMediaDialogAsync(item.Id);
            thumbWell.Children.Add(offlineBtn);
        }
        else if (item.IsAiGenerated)
        {
            var aiSp = new StackPanel { Orientation = Orientation.Horizontal, Spacing = AppTheme.Spacing.Xxs };
            aiSp.Children.Add(new FluentIcon
            {
                Width = AppTheme.IconSize.Xxs,
                Height = AppTheme.IconSize.Xxs,
                Icon = Icons.Sparkle,
                Fill = AppTheme.Accent.ReadableBrush,
            });
            if (!compact)
            {
                aiSp.Children.Add(new TextBlock
                {
                    Text = "AI",
                    FontSize = AppTheme.FontSize.Xs,
                    Foreground = AppTheme.Accent.ReadableBrush,
                });
            }
            thumbWell.Children.Add(new Border
            {
                Margin = AppTheme.Padding.Xs,
                Padding = AppTheme.Padding.XsXxs,
                HorizontalAlignment = HorizontalAlignment.Left,
                VerticalAlignment = VerticalAlignment.Top,
                Background = AppTheme.Background.OverlayPillBrush,
                CornerRadius = AppTheme.CornerRadius.Xs,
                Child = aiSp,
            });
        }

        // Bottom-left badge: In timeline
        if (item.UsageCount > 0)
        {
            var usageSp = new StackPanel { Orientation = Orientation.Horizontal, Spacing = AppTheme.Spacing.Xxs };
            usageSp.Children.Add(new FluentIcon
            {
                Width = AppTheme.IconSize.Xxs,
                Height = AppTheme.IconSize.Xxs,
                Icon = Icons.Timeline,
                Fill = AppTheme.Accent.ReadableBrush,
            });
            if (!compact && item.UsageCount > 1)
            {
                usageSp.Children.Add(new TextBlock
                {
                    Text = $"\u00d7{item.UsageCount}",
                    FontSize = AppTheme.FontSize.Xs,
                    Foreground = AppTheme.Accent.ReadableBrush,
                });
            }
            var usageBorder = new Border
            {
                Margin = AppTheme.Padding.Xs,
                Padding = AppTheme.Padding.XsXxs,
                HorizontalAlignment = HorizontalAlignment.Left,
                VerticalAlignment = VerticalAlignment.Bottom,
                Background = AppTheme.Background.OverlayPillBrush,
                CornerRadius = AppTheme.CornerRadius.Xs,
                Child = usageSp,
            };
            ToolTipService.SetToolTip(usageBorder, item.UsageCount == 1 ? "Used in 1 clip on timeline" : $"Used in {item.UsageCount} clips on timeline");
            thumbWell.Children.Add(usageBorder);
        }

        // Bottom-right pill: Duration (Roboto Mono)
        if (item.DurationSeconds > 0 && item.DurationLabel != "—")
        {
            thumbWell.Children.Add(new Border
            {
                Margin = AppTheme.Padding.Xs,
                Padding = AppTheme.Padding.XsXxs,
                HorizontalAlignment = HorizontalAlignment.Right,
                VerticalAlignment = VerticalAlignment.Bottom,
                Background = AppTheme.Background.OverlayPillBrush,
                CornerRadius = AppTheme.CornerRadius.Xs,
                Child = new TextBlock
                {
                    Text = item.DurationLabel,
                    FontFamily = AppTheme.FontFamily.Mono,
                    FontSize = AppTheme.FontSize.Xs,
                    Foreground = AppTheme.Text.PrimaryBrush,
                },
            });
        }

        // Metadata area below thumbnail
        var metaStack = new StackPanel
        {
            Padding = AppTheme.Padding.SmXs,
            Spacing = AppTheme.Spacing.Xxs,
        };

        var titleGrid = new Grid { ColumnSpacing = AppTheme.Spacing.Xs };
        titleGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        titleGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        if (item.ColorLabelBrush is { } labelBrush)
        {
            var dot = new Ellipse
            {
                Width = 7,
                Height = 7,
                Fill = labelBrush,
                VerticalAlignment = VerticalAlignment.Center,
            };
            Grid.SetColumn(dot, 0);
            titleGrid.Children.Add(dot);
        }

        if (isRenaming)
        {
            var renameBox = CreateInlineRenameTextBox(
                item.Name,
                onCommit: newName => CommitInlineMediaRename(item.Id, newName),
                onCancel: CancelInlineRename);
            Grid.SetColumn(renameBox, 1);
            titleGrid.Children.Add(renameBox);
        }
        else
        {
            var nameText = new TextBlock
            {
                Text = item.Name,
                FontSize = AppTheme.FontSize.SmMd,
                Foreground = AppTheme.Text.PrimaryBrush,
                TextTrimming = TextTrimming.CharacterEllipsis,
                VerticalAlignment = VerticalAlignment.Center,
            };
            ToolTipService.SetToolTip(nameText, item.Name);
            Grid.SetColumn(nameText, 1);
            titleGrid.Children.Add(nameText);
        }
        metaStack.Children.Add(titleGrid);

        var subParts = new List<string> { item.KindLabel };
        if ((_mediaFilter.HasActiveFacetFilters || !string.IsNullOrWhiteSpace(_mediaLiveSearchText)) && !string.IsNullOrEmpty(item.FolderPath))
            subParts.Add(item.FolderPath);
        metaStack.Children.Add(new TextBlock
        {
            Text = string.Join(" \u00b7 ", subParts),
            FontSize = AppTheme.FontSize.Xs,
            Foreground = item.IsOffline ? AppTheme.Status.WarningBrush : AppTheme.Text.TertiaryBrush,
            TextTrimming = TextTrimming.CharacterEllipsis,
        });

        if (_mediaMatchedTags.TryGetValue(item.Id, out var matchedTags) && matchedTags.Count > 0)
        {
            metaStack.Children.Add(BuildInlineTagStrip(matchedTags, highlighted: true));
        }

        var cardStack = new StackPanel();
        cardStack.Children.Add(thumbWell);
        cardStack.Children.Add(metaStack);

        var card = new SelectableMediaBorder
        {
            Background = isSelected ? AppTheme.Accent.SelectedBrush : AppTheme.Background.RaisedBrush,
            BorderBrush = isSelected ? AppTheme.Accent.BrandBrush : AppTheme.Border.SubtleBrush,
            BorderThickness = new Thickness(isSelected ? AppTheme.BorderWidth.Medium : AppTheme.BorderWidth.Thin),
            CornerRadius = AppTheme.CornerRadius.Sm,
            CanDrag = !isRenaming,
            Opacity = _draggingMediaIds.Contains(item.Id) ? 0.45 : 1.0,
            Child = cardStack,
            InvokeAction = () =>
            {
                SelectMediaItemWithModifiers(item);
                RestoreMediaKeyboardFocusIfTyping();
            },
        };
        _liveMediaElements[item.Id] = card;
        AutomationProperties.SetName(card, item.IsOffline ? $"{item.Name}, offline" : item.Name);

        WireMediaItemInteractions(card, item, isRenaming);
        return card;
    }

    // --- List Layout (Figma 02a / 02b) ---

    private UIElement BuildMediaListRows(IReadOnlyList<MediaEntryItem> items, bool includeHeader)
    {
        var stack = new StackPanel { Spacing = AppTheme.Spacing.Xs };
        if (includeHeader)
            stack.Children.Add(BuildListSortHeaderRow());

        var (rowH, thumbW, thumbH) = _mediaViewState.ThumbnailSize switch
        {
            MediaThumbnailSize.Small => (46.0, 52.0, 30.0),
            MediaThumbnailSize.Medium => (54.0, 64.0, 36.0),
            MediaThumbnailSize.Large => (64.0, 78.0, 44.0),
            _ => (74.0, 92.0, 52.0),
        };

        foreach (var item in items)
            stack.Children.Add(BuildMediaListRow(item, rowH, thumbW, thumbH));

        return stack;
    }

    private UIElement BuildListSortHeaderRow()
    {
        var grid = new Grid
        {
            Padding = AppTheme.Padding.SmXxs,
            ColumnSpacing = AppTheme.Spacing.Sm,
        };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var nameBtn = BuildSortColumnHeader("Name", MediaLibrarySortField.Name);
        var typeBtn = BuildSortColumnHeader("Type", MediaLibrarySortField.Type);
        var durBtn = BuildSortColumnHeader("Duration", MediaLibrarySortField.Duration);
        Grid.SetColumn(nameBtn, 0);
        Grid.SetColumn(typeBtn, 1);
        Grid.SetColumn(durBtn, 2);
        grid.Children.Add(nameBtn);
        grid.Children.Add(typeBtn);
        grid.Children.Add(durBtn);
        return grid;
    }

    private Button BuildSortColumnHeader(string label, MediaLibrarySortField field)
    {
        var active = _mediaViewState.SortField == field;
        var sp = new StackPanel { Orientation = Orientation.Horizontal, Spacing = AppTheme.Spacing.Xxs };
        sp.Children.Add(new TextBlock
        {
            Text = label,
            FontSize = AppTheme.FontSize.Xs,
            FontWeight = active ? FontWeights.SemiBold : FontWeights.Normal,
            Foreground = active ? AppTheme.Text.SecondaryBrush : AppTheme.Text.TertiaryBrush,
        });
        if (active)
        {
            sp.Children.Add(new FluentIcon
            {
                Width = 10,
                Height = 10,
                Icon = _mediaViewState.SortAscending ? Icons.ArrowUp : Icons.ArrowDown,
                Fill = AppTheme.Accent.ReadableBrush,
                VerticalAlignment = VerticalAlignment.Center,
            });
        }
        var btn = new Button
        {
            MinWidth = 0,
            MinHeight = 0,
            Padding = AppTheme.Padding.Xxs,
            Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent),
            BorderThickness = new Thickness(0),
            Content = sp,
        };
        btn.Click += (_, _) => SetSortField(field);
        return btn;
    }

    private UIElement BuildMediaListRow(MediaEntryItem item, double minHeight, double thumbW, double thumbH)
    {
        var isSelected = _selectedMediaIds.Contains(item.Id);
        var isRenaming = string.Equals(_renamingMediaId, item.Id, StringComparison.Ordinal);

        var grid = new Grid
        {
            MinHeight = minHeight,
            ColumnSpacing = AppTheme.Spacing.SmMd,
        };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto }); // 3px color bar
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto }); // thumb
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) }); // info
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto }); // duration / Relink button

        if (item.ColorLabelBrush is { } labelBrush)
        {
            var bar = new Border
            {
                Width = 3,
                Margin = new Thickness(0, 4, 0, 4),
                Background = labelBrush,
                CornerRadius = AppTheme.CornerRadius.Hairline,
            };
            Grid.SetColumn(bar, 0);
            grid.Children.Add(bar);
        }

        // Thumbnail or hatched offline well
        FrameworkElement thumbEl;
        if (item.IsOffline)
        {
            thumbEl = RelinkMediaDialog.BuildHatchedOfflineWell(thumbW, thumbH);
        }
        else
        {
            var inner = new Grid { Width = thumbW, Height = thumbH };
            inner.Children.Add(new FluentIcon
            {
                Width = AppTheme.IconSize.Xs,
                Height = AppTheme.IconSize.Xs,
                Icon = item.TypeIcon,
                Fill = AppTheme.Text.MutedBrush,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
            });
            var img = new Image { Source = item.Thumbnail, Stretch = Stretch.UniformToFill };
            void OnThumbChanged(object? s, System.ComponentModel.PropertyChangedEventArgs args)
            {
                if (args.PropertyName == nameof(MediaEntryItem.Thumbnail))
                    img.Source = item.Thumbnail;
            }
            item.PropertyChanged += OnThumbChanged;
            img.Unloaded += (_, _) => item.PropertyChanged -= OnThumbChanged;
            inner.Children.Add(img);
            thumbEl = new Border
            {
                Width = thumbW,
                Height = thumbH,
                Background = AppTheme.Background.BaseBrush,
                CornerRadius = AppTheme.CornerRadius.Xs,
                VerticalAlignment = VerticalAlignment.Center,
                Child = inner,
            };
        }
        Grid.SetColumn(thumbEl, 1);
        grid.Children.Add(thumbEl);

        // Info stack
        var infoStack = new StackPanel
        {
            VerticalAlignment = VerticalAlignment.Center,
            Spacing = AppTheme.Spacing.Xxs,
        };
        if (isRenaming)
        {
            infoStack.Children.Add(CreateInlineRenameTextBox(
                item.Name,
                onCommit: newName => CommitInlineMediaRename(item.Id, newName),
                onCancel: CancelInlineRename));
        }
        else
        {
            var nameBlock = new TextBlock
            {
                Text = item.Name,
                FontSize = AppTheme.FontSize.SmMd,
                FontWeight = FontWeights.SemiBold,
                Foreground = AppTheme.Text.PrimaryBrush,
                TextTrimming = TextTrimming.CharacterEllipsis,
            };
            ToolTipService.SetToolTip(nameBlock, item.Name);
            infoStack.Children.Add(nameBlock);
        }

        // Subtitle + status badges
        var metaRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = AppTheme.Spacing.Xs };
        if (item.IsOffline)
        {
            metaRow.Children.Add(new Border
            {
                Background = AppTheme.Status.WarningFillBrush,
                BorderBrush = AppTheme.Status.WarningBrush,
                BorderThickness = new Thickness(AppTheme.BorderWidth.Thin),
                CornerRadius = AppTheme.CornerRadius.Xs,
                Padding = AppTheme.Padding.XsXxs,
                Child = new TextBlock
                {
                    Text = "Offline",
                    FontSize = AppTheme.FontSize.Xs,
                    Foreground = AppTheme.Status.WarningBrush,
                },
            });
        }
        if (item.UsageCount > 0)
        {
            var pillSp = new StackPanel { Orientation = Orientation.Horizontal, Spacing = AppTheme.Spacing.Xxs };
            pillSp.Children.Add(new FluentIcon { Width = 10, Height = 10, Icon = Icons.Timeline, Fill = AppTheme.Accent.ReadableBrush });
            pillSp.Children.Add(new TextBlock
            {
                Text = item.UsageCount == 1 ? "In timeline" : $"In timeline \u00d7{item.UsageCount}",
                FontSize = AppTheme.FontSize.Xs,
                Foreground = AppTheme.Accent.ReadableBrush,
            });
            metaRow.Children.Add(new Border
            {
                Background = AppTheme.Accent.SelectedBrush,
                CornerRadius = AppTheme.CornerRadius.Xs,
                Padding = AppTheme.Padding.XsXxs,
                Child = pillSp,
            });
        }

        var metaDesc = item.KindLabel;
        if (!string.IsNullOrEmpty(item.FolderPath) && (_mediaFilter.HasActiveFacetFilters || !string.IsNullOrWhiteSpace(_mediaLiveSearchText) || _mediaViewState.GroupBy != MediaLibraryGroupBy.Folders))
            metaDesc += $" \u00b7 {item.FolderPath}";
        metaRow.Children.Add(new TextBlock
        {
            Text = metaDesc,
            FontSize = AppTheme.FontSize.Xs,
            Foreground = AppTheme.Text.TertiaryBrush,
            TextTrimming = TextTrimming.CharacterEllipsis,
            VerticalAlignment = VerticalAlignment.Center,
        });
        infoStack.Children.Add(metaRow);

        if (item.Tags.Count > 0)
        {
            _mediaMatchedTags.TryGetValue(item.Id, out var matched);
            var matchedSet = matched is { Count: > 0 } ? new HashSet<string>(matched, StringComparer.OrdinalIgnoreCase) : null;
            infoStack.Children.Add(BuildInlineTagStrip(item.Tags.Take(3).ToList(), highlightedSet: matchedSet));
        }

        Grid.SetColumn(infoStack, 2);
        grid.Children.Add(infoStack);

        // Right slot: inline Relink button on offline rows, else monospace duration
        if (item.IsOffline)
        {
            var relinkBtn = new Button
            {
                MinWidth = 0,
                MinHeight = AppTheme.ComponentSize.CompactButtonHeight,
                Padding = AppTheme.Padding.SmMdXs,
                VerticalAlignment = VerticalAlignment.Center,
                Background = AppTheme.Accent.SelectedBrush,
                BorderBrush = AppTheme.Accent.BrandBrush,
                BorderThickness = new Thickness(AppTheme.BorderWidth.Thin),
                CornerRadius = AppTheme.CornerRadius.XsSm,
                Foreground = AppTheme.Accent.ReadableBrush,
                FontSize = AppTheme.FontSize.Xs,
                Content = "Relink",
            };
            AutomationProperties.SetName(relinkBtn, $"Relink {item.Name}");
            relinkBtn.Click += async (_, _) => await OpenRelinkOfflineMediaDialogAsync(item.Id);
            Grid.SetColumn(relinkBtn, 3);
            grid.Children.Add(relinkBtn);
        }
        else
        {
            var dur = new TextBlock
            {
                Text = item.DurationLabel,
                FontFamily = AppTheme.FontFamily.Mono,
                FontSize = AppTheme.FontSize.Xs,
                Foreground = AppTheme.Text.TertiaryBrush,
                VerticalAlignment = VerticalAlignment.Center,
            };
            Grid.SetColumn(dur, 3);
            grid.Children.Add(dur);
        }

        var row = new SelectableMediaBorder
        {
            Padding = AppTheme.Padding.SmXs,
            Background = isSelected ? AppTheme.Accent.SelectedBrush : AppTheme.Background.RaisedBrush,
            BorderBrush = isSelected ? AppTheme.Accent.BrandBrush : AppTheme.Border.SubtleBrush,
            BorderThickness = new Thickness(isSelected ? AppTheme.BorderWidth.Medium : AppTheme.BorderWidth.Thin),
            CornerRadius = AppTheme.CornerRadius.Sm,
            CanDrag = !isRenaming,
            Opacity = _draggingMediaIds.Contains(item.Id) ? 0.45 : 1.0,
            Child = grid,
            InvokeAction = () =>
            {
                SelectMediaItemWithModifiers(item);
                RestoreMediaKeyboardFocusIfTyping();
            },
        };
        _liveMediaElements[item.Id] = row;
        AutomationProperties.SetName(row, item.IsOffline ? $"{item.Name}, offline" : item.Name);

        WireMediaItemInteractions(row, item, isRenaming);
        return row;
    }

    private static StackPanel BuildInlineTagStrip(
        IReadOnlyList<string> tags,
        bool highlighted = false,
        IReadOnlySet<string>? highlightedSet = null)
    {
        var sp = new StackPanel { Orientation = Orientation.Horizontal, Spacing = AppTheme.Spacing.Xxs };
        foreach (var tag in tags)
        {
            var isHit = highlighted || (highlightedSet is not null && highlightedSet.Contains(tag));
            sp.Children.Add(new Border
            {
                Background = isHit ? AppTheme.Accent.SelectedBrush : AppTheme.Background.SurfaceBrush,
                BorderBrush = isHit ? AppTheme.Accent.BrandBrush : AppTheme.Border.SubtleBrush,
                BorderThickness = new Thickness(AppTheme.BorderWidth.Thin),
                CornerRadius = AppTheme.CornerRadius.Xs,
                Padding = AppTheme.Padding.XsXxs,
                Child = new TextBlock
                {
                    Text = tag,
                    FontSize = AppTheme.FontSize.Xs,
                    Foreground = isHit ? AppTheme.Accent.ReadableBrush : AppTheme.Text.TertiaryBrush,
                },
            });
        }
        return sp;
    }

    private void UpdateMediaSelectionVisuals()
    {
        foreach (var (id, el) in _liveMediaElements)
        {
            var isSelected = _selectedMediaIds.Contains(id);
            el.Background = isSelected ? AppTheme.Accent.SelectedBrush : AppTheme.Background.RaisedBrush;
            el.BorderBrush = isSelected ? AppTheme.Accent.BrandBrush : AppTheme.Border.SubtleBrush;
            el.BorderThickness = new Thickness(isSelected ? AppTheme.BorderWidth.Medium : AppTheme.BorderWidth.Thin);
            el.Opacity = _draggingMediaIds.Contains(id) ? 0.45 : 1.0;
        }

        foreach (var (folderId, border) in _liveFolderElements)
        {
            var isSelected = string.Equals(_selectedFolderId, folderId, StringComparison.Ordinal);
            border.Background = isSelected ? AppTheme.Accent.SelectedBrush : AppTheme.Background.RaisedBrush;
            border.BorderBrush = isSelected ? AppTheme.Accent.BrandBrush : AppTheme.Border.SubtleBrush;
            border.Opacity = string.Equals(_draggingFolderId, folderId, StringComparison.Ordinal) ? 0.45 : 1.0;
        }

        SyncMediaSelectionBar();
    }

    private void ClearMediaSelectionForTimeline()
    {
        if (_selectedMediaIds.Count == 0 && _selectedFolderId is null)
            return;
        _selectedMediaIds.Clear();
        _selectedFolderId = null;
        _pendingPlainClickMediaId = null;
        UpdateMediaSelectionVisuals();
    }

    private void ClearTimelineSelectionForMedia()
    {
        if (Timeline.SelectedClipIds.Count == 0 && Timeline.SelectedTransition is null)
            return;
        // Committing a pending numeric Inspector field during ClearSelection can raise ClipEdited -> RefreshAfterEdit.
        // Suppress MediaWorkspaceStack teardown here so the clicked/dragged media card stays live for CanDrag/DoubleTapped.
        _suppressTimelineFocusOnSelectionChange = true;
        _deferMediaWorkspaceRebuild = true;
        try { Timeline.ClearSelection(); }
        finally
        {
            _deferMediaWorkspaceRebuild = false;
            _suppressTimelineFocusOnSelectionChange = false;
        }
    }

    private void RestoreMediaKeyboardFocusIfTyping()
    {
        if (XamlRoot is null) return;
        if (FocusManager.GetFocusedElement(XamlRoot) is DependencyObject focused && IsTypingSurface(focused))
            RestoreEditorKeyboardFocus();
    }

    private static bool IsInsideMediaOrFolderElement(object? originalSource)
    {
        for (var cur = originalSource as DependencyObject; cur is not null; cur = VisualTreeHelper.GetParent(cur))
        {
            if (cur is SelectableMediaBorder) return true;
            if (cur is Border b && Equals(b.Tag, FolderHeaderTag)) return true;
            if (cur is ButtonBase or TextBox or ScrollBar) return true;
        }
        return false;
    }

    private void WireMediaItemInteractions(SelectableMediaBorder element, MediaEntryItem item, bool isRenaming)
    {
        element.PointerPressed += (_, args) =>
        {
            if (isRenaming) return;
            var props = args.GetCurrentPoint(element).Properties;
            if (!props.IsLeftButtonPressed) return;
            // Do NOT set args.Handled = true and NEVER rebuild MediaWorkspaceStack inside PointerPressed:
            // detaching or swallowing PointerPressed kills WinUI CanDrag and DoubleTapped on this element.
            var ctrl = InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Control).HasFlag(CoreVirtualKeyStates.Down);
            var shift = InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Shift).HasFlag(CoreVirtualKeyStates.Down);
            // Preserve multi-selection on plain press of an already-selected card so starting a drag
            // carries the entire selection; collapse to the clicked item on PointerReleased if no drag started.
            if (!ctrl && !shift && _selectedMediaIds.Contains(item.Id) && _selectedMediaIds.Count > 1)
            {
                _pendingPlainClickMediaId = item.Id;
                SetFocusedPanel(ShellPanel.Media);
                return;
            }
            _pendingPlainClickMediaId = null;
            SelectMediaItemWithModifiers(item);
        };

        element.PointerReleased += (_, _) =>
        {
            if (isRenaming) return;
            if (string.Equals(_pendingPlainClickMediaId, item.Id, StringComparison.Ordinal))
            {
                _pendingPlainClickMediaId = null;
                SelectMediaItemWithModifiers(item);
            }
            RestoreMediaKeyboardFocusIfTyping();
        };

        element.PointerCanceled += (_, _) =>
        {
            if (string.Equals(_pendingPlainClickMediaId, item.Id, StringComparison.Ordinal))
                _pendingPlainClickMediaId = null;
        };

        element.PointerCaptureLost += (_, _) =>
        {
            if (string.Equals(_pendingPlainClickMediaId, item.Id, StringComparison.Ordinal))
                _pendingPlainClickMediaId = null;
        };

        element.DoubleTapped += (_, args) =>
        {
            if (isRenaming) return;
            _pendingPlainClickMediaId = null;
            args.Handled = true;
            OpenMediaSourceTab(item);
        };

        element.RightTapped += (_, args) =>
        {
            _pendingPlainClickMediaId = null;
            args.Handled = true;
            SetFocusedPanel(ShellPanel.Media);
            if (!_selectedMediaIds.Contains(item.Id))
            {
                _selectedMediaIds.Clear();
                _selectedMediaIds.Add(item.Id);
                _selectionAnchorMediaId = item.Id;
                _selectedFolderId = null;
            }
            ClearTimelineSelectionForMedia();
            UpdateMediaSelectionVisuals();
            SyncInspectorForMediaSelection();
            BuildMediaContextMenu(item).ShowAt(element, new FlyoutShowOptions { Position = args.GetPosition(element) });
        };

        element.DragStarting += (_, args) =>
        {
            _pendingPlainClickMediaId = null;
            var draggedIds = _selectedMediaIds.Contains(item.Id) && _selectedMediaIds.Count > 1
                ? _selectedMediaIds.ToList()
                : new List<string> { item.Id };
            _draggingMediaIds.Clear();
            foreach (var id in draggedIds) _draggingMediaIds.Add(id);

            // Both properties stay plain WinRT strings (never a managed List<string> in DataPackagePropertySet).
            args.Data.Properties[TimelineControl.MediaRefDragKey] = item.Id;
            args.Data.Properties[MediaIdsDragKey] = MediaLibraryScope.EncodeDragIds(draggedIds);
            args.Data.RequestedOperation = DataPackageOperation.Copy | DataPackageOperation.Move;
            UpdateMediaSelectionVisuals();
        };

        element.DropCompleted += (_, _) =>
        {
            _pendingPlainClickMediaId = null;
            _draggingMediaIds.Clear();
            UpdateMediaSelectionVisuals();
        };
    }

    private void SelectMediaItemWithModifiers(MediaEntryItem item)
    {
        var ctrl = InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Control).HasFlag(CoreVirtualKeyStates.Down);
        var shift = InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Shift).HasFlag(CoreVirtualKeyStates.Down);

        _selectedFolderId = null;
        if (shift && _selectionAnchorMediaId is not null)
        {
            var anchorIdx = _visibleOrderedMedia.FindIndex(m => m.Id == _selectionAnchorMediaId);
            var targetIdx = _visibleOrderedMedia.FindIndex(m => m.Id == item.Id);
            if (anchorIdx >= 0 && targetIdx >= 0)
            {
                if (!ctrl) _selectedMediaIds.Clear();
                var lo = Math.Min(anchorIdx, targetIdx);
                var hi = Math.Max(anchorIdx, targetIdx);
                for (var i = lo; i <= hi; i++)
                    _selectedMediaIds.Add(_visibleOrderedMedia[i].Id);
            }
            else
            {
                _selectedMediaIds.Add(item.Id);
            }
        }
        else if (ctrl)
        {
            if (!_selectedMediaIds.Add(item.Id))
                _selectedMediaIds.Remove(item.Id);
            _selectionAnchorMediaId = item.Id;
        }
        else
        {
            _selectedMediaIds.Clear();
            _selectedMediaIds.Add(item.Id);
            _selectionAnchorMediaId = item.Id;
        }

        ClearTimelineSelectionForMedia();
        SetFocusedPanel(ShellPanel.Media);
        UpdateMediaSelectionVisuals();
        SyncInspectorForMediaSelection();

        if (_selectedMediaIds.Count == 1)
        {
            StatusText.Text = item.IsOffline
                ? $"Selected \u00b7 {item.Name} (offline)"
                : $"Selected \u00b7 {item.Name}";
        }
        else if (_selectedMediaIds.Count > 1)
        {
            StatusText.Text = $"{_selectedMediaIds.Count} media items selected";
        }
    }

    private void MediaWorkspaceScroll_PointerPressed(object sender, PointerRoutedEventArgs e)
    {
        if (e.Handled || IsInsideMediaOrFolderElement(e.OriginalSource)) return;
        _pendingPlainClickMediaId = null;
        SetFocusedPanel(ShellPanel.Media);
        if (_selectedMediaIds.Count > 0 || _selectedFolderId is not null)
        {
            _selectedMediaIds.Clear();
            _selectedFolderId = null;
            UpdateMediaSelectionVisuals();
            SyncInspectorForMediaSelection();
        }
        RestoreMediaKeyboardFocusIfTyping();
    }

    // --- Drag-and-drop target helper for folder headers & breadcrumbs ---

    private void WireDropTarget(
        UIElement target,
        string? destinationFolderId,
        string destinationLabel,
        Action onEnter,
        Action onLeave)
    {
        target.DragOver += (_, args) =>
        {
            var hasMedia = args.DataView.Properties.ContainsKey(MediaIdsDragKey);
            var hasFolder = args.DataView.Properties.ContainsKey(MediaFolderDragKey);
            if (!hasMedia && !hasFolder)
                return; // Let external Explorer StorageItems drags bubble up to MediaPanel_DragOver.

            var session = AppSession.Current.Session;
            if (session is null)
            {
                args.AcceptedOperation = DataPackageOperation.None;
                args.Handled = true;
                return;
            }

            if (hasMedia)
            {
                var raw = args.DataView.Properties[MediaIdsDragKey];
                var candidateIds = raw is string enc
                    ? MediaLibraryScope.DecodeDragIds(enc)
                    : raw as IReadOnlyList<string> ?? [];
                if (candidateIds.Count == 0 && _draggingMediaIds.Count > 0)
                    candidateIds = _draggingMediaIds.ToList();
                var destNorm = MediaLibraryScope.NormalizeFolderId(destinationFolderId);
                var anyMoves = candidateIds.Any(id =>
                {
                    var entry = session.Manifest.Entries.FirstOrDefault(e => e.Id == id);
                    return entry is not null && !string.Equals(MediaLibraryScope.NormalizeFolderId(entry.FolderId), destNorm, StringComparison.Ordinal);
                });
                if (!anyMoves)
                {
                    args.AcceptedOperation = DataPackageOperation.None;
                    args.Handled = true;
                    return;
                }
            }

            if (hasFolder)
            {
                var draggedFolderId = args.DataView.Properties[MediaFolderDragKey] as string;
                if (!MediaLibraryScope.CanDropFolderInto(session.Manifest.Folders, draggedFolderId, destinationFolderId))
                {
                    args.AcceptedOperation = DataPackageOperation.None;
                    args.Handled = true;
                    return;
                }
            }

            args.AcceptedOperation = DataPackageOperation.Move;
            args.Handled = true;
            if (args.DragUIOverride is not null)
            {
                args.DragUIOverride.Caption = $"Move to {destinationLabel}";
                args.DragUIOverride.IsCaptionVisible = true;
                args.DragUIOverride.IsGlyphVisible = true;
            }
            onEnter();
        };

        target.DragLeave += (_, _) => onLeave();

        target.Drop += (_, args) =>
        {
            onLeave();
            var session = AppSession.Current.Session;
            if (session is null) return;

            if (args.DataView.Properties.TryGetValue(MediaIdsDragKey, out var rawMedia))
            {
                var ids = rawMedia is string encoded
                    ? MediaLibraryScope.DecodeDragIds(encoded)
                    : rawMedia as IReadOnlyList<string> ?? [];
                if (ids.Count == 0 && _draggingMediaIds.Count > 0)
                    ids = _draggingMediaIds.ToList();
                var destNorm = MediaLibraryScope.NormalizeFolderId(destinationFolderId);
                var movableIds = ids.Where(id =>
                {
                    var entry = session.Manifest.Entries.FirstOrDefault(e => e.Id == id);
                    return entry is not null && !string.Equals(MediaLibraryScope.NormalizeFolderId(entry.FolderId), destNorm, StringComparison.Ordinal);
                }).ToList();
                args.Handled = true;
                if (movableIds.Count == 0) return;

                var res = MediaLibraryCommands.MoveAssets(session, movableIds, destinationFolderId);
                if (!res.Ok)
                {
                    StatusText.Text = res.Error ?? "Could not move media";
                    return;
                }
                _draggingMediaIds.Clear();
                RefreshAfterEdit();
                StatusText.Text = movableIds.Count == 1
                    ? $"Moved 1 item \u2192 {destinationLabel}"
                    : $"Moved {movableIds.Count} items \u2192 {destinationLabel}";
                return;
            }

            if (args.DataView.Properties.TryGetValue(MediaFolderDragKey, out var rawFolder) && rawFolder is string folderId)
            {
                args.Handled = true;
                var res = MediaLibraryCommands.MoveFolders(session, [folderId], destinationFolderId);
                if (!res.Ok)
                {
                    StatusText.Text = res.Error ?? "Could not move folder";
                    return;
                }
                _draggingFolderId = null;
                RefreshAfterEdit();
                StatusText.Text = $"Moved folder \u2192 {destinationLabel}";
            }
        };
    }

    // --- Context menus (Figma 04c) ---

    private MenuFlyout BuildMediaContextMenu(MediaEntryItem item)
    {
        var session = AppSession.Current.Session;
        var multi = _selectedMediaIds.Count > 1;
        var targetIds = multi ? _selectedMediaIds.ToList() : new List<string> { item.Id };

        var menu = new MenuFlyout { ShouldConstrainToRootBounds = true };
        WindowPopout.SetConstrainContextMenu(menu, true);

        if (!multi)
        {
            var openSrc = new MenuFlyoutItem { Text = "Open in Source monitor" };
            openSrc.Click += (_, _) => OpenMediaSourceTab(item);
            menu.Items.Add(openSrc);

            var addTl = new MenuFlyoutItem { Text = "Add to timeline at playhead" };
            addTl.Click += (_, _) => InsertMediaItemAtPlayhead(item);
            menu.Items.Add(addTl);

            var propsItem = new MenuFlyoutItem { Text = "Properties" };
            propsItem.Click += (_, _) => OpenInspectorPanel();
            menu.Items.Add(propsItem);

            if (item.UsageCount > 0)
            {
                var revealTl = new MenuFlyoutItem { Text = "Reveal in Timeline" };
                revealTl.Click += (_, _) => RevealClipInTimeline(item.Usages[0]);
                menu.Items.Add(revealTl);
            }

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

            menu.Items.Add(new MenuFlyoutSeparator());

            var relink = new MenuFlyoutItem { Text = item.IsOffline ? "Relink offline media\u2026" : "Relink\u2026" };
            relink.Click += async (_, _) => await RelinkMediaAsync(item.Id, item.Name);
            menu.Items.Add(relink);

            var rename = new MenuFlyoutItem { Text = "Rename", KeyboardAcceleratorTextOverride = "F2" };
            rename.Click += (_, _) => DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () => StartInlineMediaRename(item.Id));
            menu.Items.Add(rename);
        }

        // Cascading Color Label submenu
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
        newFolderFromSel.Click += (_, _) => DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () => CreateFolderFromMediaIds(targetIds));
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
        rename.Click += (_, _) => DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () => StartInlineFolderRename(folder.Id));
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

    // --- Inline F2 Rename (Media & Folders) ---

    private TextBox CreateInlineRenameTextBox(string initialText, Action<string> onCommit, Action onCancel)
    {
        var committed = false;
        var focusedOnce = false;
        var box = new TextBox
        {
            Text = initialText,
            MinHeight = AppTheme.ComponentSize.CompactButtonHeight,
            Padding = AppTheme.Padding.SmXxs,
            FontSize = AppTheme.FontSize.SmMd,
            VerticalAlignment = VerticalAlignment.Center,
        };
        box.GotFocus += (_, _) => focusedOnce = true;
        box.Loaded += (_, _) =>
        {
            DispatcherQueue.TryEnqueue(() =>
            {
                if (committed || !box.IsLoaded) return;
                box.Focus(FocusState.Programmatic);
                box.SelectAll();
            });
        };
        box.KeyDown += (_, args) =>
        {
            if (args.Key == VirtualKey.Enter)
            {
                args.Handled = true;
                if (committed) return;
                committed = true;
                onCommit(box.Text ?? "");
            }
            else if (args.Key == VirtualKey.Escape)
            {
                args.Handled = true;
                if (committed) return;
                committed = true;
                onCancel();
            }
        };
        box.LostFocus += (_, _) =>
        {
            if (committed || !focusedOnce) return;
            committed = true;
            onCommit(box.Text ?? "");
        };
        return box;
    }

    private void StartInlineMediaRename(string mediaId)
    {
        _renamingFolderId = null;
        _renamingMediaId = mediaId;
        RefreshMediaWorkspace();
    }

    private void StartInlineFolderRename(string folderId)
    {
        _renamingMediaId = null;
        _renamingFolderId = folderId;
        RefreshMediaWorkspace();
    }

    private void CancelInlineRename()
    {
        _renamingMediaId = null;
        _renamingFolderId = null;
        RefreshMediaWorkspace();
    }

    private void CommitInlineMediaRename(string mediaId, string rawName)
    {
        _renamingMediaId = null;
        var session = AppSession.Current.Session;
        var trimmed = rawName.Trim();
        if (session is null || trimmed.Length == 0)
        {
            RefreshMediaWorkspace();
            return;
        }
        var current = session.Manifest.Entries.FirstOrDefault(e => e.Id == mediaId);
        if (current is null || string.Equals(current.Name, trimmed, StringComparison.Ordinal))
        {
            RefreshMediaWorkspace();
            return;
        }

        var result = EditCommands.RenameMediaEntry(session, mediaId, trimmed);
        if (!result.Ok)
        {
            StatusText.Text = result.Error ?? "Rename failed";
            RefreshMediaWorkspace();
            return;
        }
        RefreshAfterEdit();
        StatusText.Text = $"Renamed \u00b7 {trimmed}";
    }

    private void CommitInlineFolderRename(string folderId, string rawName)
    {
        _renamingFolderId = null;
        var session = AppSession.Current.Session;
        var trimmed = rawName.Trim();
        if (session is null || trimmed.Length == 0)
        {
            RefreshMediaWorkspace();
            return;
        }
        var current = session.Manifest.Folders.FirstOrDefault(f => f.Id == folderId);
        if (current is null || string.Equals(current.Name, trimmed, StringComparison.Ordinal))
        {
            RefreshMediaWorkspace();
            return;
        }

        var result = MediaLibraryCommands.RenameFolder(session, folderId, trimmed);
        if (!result.Ok)
        {
            StatusText.Text = result.Error ?? "Rename folder failed";
            RefreshMediaWorkspace();
            return;
        }
        RefreshAfterEdit();
        StatusText.Text = $"Renamed folder \u00b7 {trimmed}";
    }

    // --- Keyboard shortcut entry points from EditorPage.Keyboard.cs ---

    private bool TryStartMediaInlineRename()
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

    private void SelectAllVisibleMedia()
    {
        _selectedFolderId = null;
        _selectedMediaIds.Clear();
        foreach (var item in _visibleOrderedMedia)
            _selectedMediaIds.Add(item.Id);
        _selectionAnchorMediaId = _visibleOrderedMedia.FirstOrDefault()?.Id;
        UpdateMediaSelectionVisuals();
        SyncInspectorForMediaSelection();
        StatusText.Text = _selectedMediaIds.Count == 1
            ? "1 media item selected"
            : $"{_selectedMediaIds.Count} media items selected";
    }

    private bool TryNavigateMediaUp()
    {
        var session = AppSession.Current.Session;
        if (session is null || _currentMediaFolderId is null) return false;
        var current = session.Manifest.Folders.FirstOrDefault(f => f.Id == _currentMediaFolderId);
        NavigateToMediaFolder(current?.ParentFolderId);
        return true;
    }

    private bool TryDeleteSelectedMediaOrFolder()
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

    // --- Selection bar handlers ---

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
        SyncInspectorForMediaSelection();
    }

    // --- Library mutations ---

    private void SetColorLabelForMedia(IReadOnlyList<string> mediaIds, string? colorLabel)
    {
        var session = AppSession.Current.Session;
        if (session is null || mediaIds.Count == 0) return;
        var res = MediaLibraryCommands.SetMediaLabel(session, mediaIds, colorLabel);
        if (!res.Ok)
        {
            StatusText.Text = res.Error ?? "Could not set color label";
            return;
        }
        RefreshAfterEdit();
        StatusText.Text = colorLabel is null
            ? $"Cleared color label on {mediaIds.Count} item{(mediaIds.Count == 1 ? "" : "s")}"
            : $"Labeled {mediaIds.Count} item{(mediaIds.Count == 1 ? "" : "s")} \u00b7 {MediaLabelPalette.DisplayNameFor(colorLabel)}";
    }

    private void SetColorLabelForFolder(string folderId, string? colorLabel)
    {
        var session = AppSession.Current.Session;
        if (session is null) return;
        var res = MediaLibraryCommands.SetFolderLabel(session, [folderId], colorLabel);
        if (!res.Ok)
        {
            StatusText.Text = res.Error ?? "Could not set folder label";
            return;
        }
        RefreshAfterEdit();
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
            StatusText.Text = res.Error ?? "Could not update tags";
            return;
        }
        RefreshAfterEdit();
        StatusText.Text = "Updated tags";
    }

    private void CreateFolderFromMediaIds(IReadOnlyList<string> mediaIds)
    {
        var session = AppSession.Current.Session;
        if (session is null || mediaIds.Count == 0) return;

        var res = MediaLibraryCommands.CreateFolderFromSelection(session, "New Folder", _currentMediaFolderId, mediaIds, out var folderId);
        if (!res.Ok || folderId is null)
        {
            StatusText.Text = res.Error ?? "Could not create folder from selection";
            return;
        }
        _selectedMediaIds.Clear();
        _selectedFolderId = folderId;
        _renamingFolderId = folderId;
        RefreshAfterEdit();
        StatusText.Text = $"Created folder with {mediaIds.Count} item{(mediaIds.Count == 1 ? "" : "s")}";
    }

    private void RemoveMediaIds(IReadOnlyList<string> mediaIds)
    {
        var session = AppSession.Current.Session;
        if (session is null || mediaIds.Count == 0) return;

        var res = MediaLibraryCommands.RemoveMediaEntries(session, mediaIds);
        if (!res.Ok)
        {
            StatusText.Text = res.Error ?? "Remove failed";
            return;
        }
        foreach (var id in mediaIds) _selectedMediaIds.Remove(id);
        RefreshAfterEdit();
        StatusText.Text = mediaIds.Count == 1 ? "Removed 1 item" : $"Removed {mediaIds.Count} items";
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
            StatusText.Text = result.Error ?? "Could not move media";
            return;
        }
        RefreshAfterEdit();
        StatusText.Text = $"Moved {mediaIds.Count} item{(mediaIds.Count == 1 ? "" : "s")} \u2192 {destination.Label}";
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
            StatusText.Text = result.Error ?? "Could not move folder";
            return;
        }
        RefreshAfterEdit();
        StatusText.Text = $"Moved folder \u00b7 {folder.Name} \u2192 {destination.Label}";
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
            StatusText.Text = res.Error ?? "Could not delete folder";
            return;
        }
        _selectedFolderId = null;
        _expandedFolderIds.Remove(folder.Id);
        RefreshAfterEdit();
        StatusText.Text = deleteContents
            ? $"Deleted folder \u00b7 {folder.Name} ({outcome.AssetsDeleted} item{(outcome.AssetsDeleted == 1 ? "" : "s")} removed)"
            : $"Deleted folder \u00b7 {folder.Name} ({outcome.AssetsMoved} item{(outcome.AssetsMoved == 1 ? "" : "s")} moved to parent)";
    }

    private void SelectUnusedMediaAction()
    {
        var session = AppSession.Current.Session;
        if (session is null) return;

        var unusedIds = MediaLibraryCommands.SelectUnusedMedia(session);
        if (unusedIds.Count == 0)
        {
            StatusText.Text = "All media items are currently used on a timeline.";
            return;
        }

        // Apply unused filter + select all matching unused items so the user can inspect or remove them cleanly
        _mediaFilter = _mediaFilter with { UnusedOnly = true, InTimelineOnly = false };
        _selectedMediaIds.Clear();
        foreach (var id in unusedIds) _selectedMediaIds.Add(id);
        _selectionAnchorMediaId = unusedIds[0];
        SetFocusedPanel(ShellPanel.Media);
        SyncMediaViewOptions();
        RefreshMediaWorkspace();
        SyncInspectorForMediaSelection();
        StatusText.Text = $"Selected {unusedIds.Count} unused media item{(unusedIds.Count == 1 ? "" : "s")}";
    }

    private void StartOrganizeWithAgent(bool scopedToSelection)
    {
        var session = AppSession.Current.Session;
        if (session is null) return;

        var prompt = scopedToSelection && _selectedMediaIds.Count > 0
            ? $"Organize these {_selectedMediaIds.Count} selected media items in my library into clean, logical folders using organize_media: " +
              string.Join(", ", _selectedMediaIds.Take(12).Select(id => MediaName(id))) +
              (_selectedMediaIds.Count > 12 ? $" (and {_selectedMediaIds.Count - 12} more)." : ".")
            : "Inspect my media library with get_media and organize all unfiled assets into clean, logical folders (for example Footage, Audio, Images, Graphics) using organize_media. Propose the folder plan before moving anything if it's ambiguous.";

        _vm.AgentVisible = true;
        ApplyPanelVisibility();
        Agent.StartNewChatWithDraft(prompt);
        SetFocusedPanel(ShellPanel.Agent);
        StatusText.Text = "Drafted organization prompt in Agent";
    }

    private void NewFolder_Click(object sender, RoutedEventArgs e)
    {
        var session = AppSession.Current.Session;
        if (session is null) return;

        // Pick a unique default name ("New Folder", "New Folder 2", …) and enter inline F2 rename immediately!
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
            StatusText.Text = result.Error ?? "Could not create folder";
            return;
        }
        // Ensure Folders grouping is active when creating a folder so the user sees it right away
        if (_mediaViewState.GroupBy != MediaLibraryGroupBy.Folders)
        {
            _mediaViewState = _mediaViewState.WithGroupBy(MediaLibraryGroupBy.Folders);
            MediaLibraryViewStore.Save(_mediaViewState);
        }
        _selectedMediaIds.Clear();
        _selectedFolderId = folderId;
        _renamingFolderId = folderId;
        RefreshAfterEdit();
        StatusText.Text = $"Created folder \u00b7 {candidate}";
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
            StatusText.Text = result.Error ?? "Could not create matte";
            return;
        }
        RefreshAfterEdit();
        StatusText.Text = $"Created matte \u00b7 {entry.Name}";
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

    // --- WP-459: Relink Offline Media Dialog & Cache Invalidation ---

    private async Task<bool> OpenRelinkOfflineMediaDialogAsync(string? focusMediaId)
    {
        var session = AppSession.Current.Session;
        if (session is null) return false;

        var offline = MediaRelinkPlanner.FindOfflineEntries(session, focusMediaId);
        if (offline.Count == 0)
        {
            StatusText.Text = "All project media files are online.";
            return false;
        }

        var requests = await RelinkMediaDialog.ShowAsync(XamlRoot, MainWindowHandle(), session, focusMediaId);
        if (requests is null || requests.Count == 0)
            return false;

        // Pre-probe relink targets off the UI thread so ffprobe never blocks the dispatcher.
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
            StatusText.Text = result.Error ?? "Relink failed";
            ShowMediaError("Relink failed", result.Error ?? "Could not relink the selected files.");
            return false;
        }

        var relinkedIds = requests.Select(r => r.MediaRef).ToList();
        InvalidateRelinkedCaches(relinkedIds);
        RefreshAfterEdit();
        StatusText.Text = relinkedIds.Count == 1
            ? $"Relinked \u00b7 {MediaName(relinkedIds[0])}"
            : $"Relinked {relinkedIds.Count} offline files";
        return true;
    }

    private void InvalidateRelinkedCaches(IReadOnlyCollection<string> mediaRefs)
    {
        if (mediaRefs.Count == 0) return;
        var idSet = new HashSet<string>(mediaRefs, StringComparer.Ordinal);
        foreach (var key in _mediaThumbCache.Keys.Where(k => idSet.Contains(k.Id)).ToList())
            _mediaThumbCache.Remove(key);
        foreach (var item in _vm.MediaItems)
        {
            if (idSet.Contains(item.Id))
                item.Thumbnail = null;
        }
        Timeline.InvalidateMediaCaches(idSet);
        Preview.InvalidateRelinkedMedia(idSet);
    }

    // --- Inspector integration handlers ---

    private async void Inspector_RelinkRequested(object? sender, string? focusMediaId)
        => await OpenRelinkOfflineMediaDialogAsync(focusMediaId);

    private void Inspector_ShowOfflineInMediaRequested(object? sender, EventArgs e)
    {
        _vm.MediaVisible = true;
        ApplyPanelVisibility();
        SetMediaRailTab("Media");
        _mediaFilter = MediaLibraryFilter.Empty with { OfflineOnly = true };
        SyncMediaViewOptions();
        RefreshMediaWorkspace();
        SetFocusedPanel(ShellPanel.Media);
    }

    private void Inspector_RevealClipInTimelineRequested(object? sender, MediaClipUsage usage)
        => RevealClipInTimeline(usage);

    private void RevealClipInTimeline(MediaClipUsage usage)
    {
        var session = AppSession.Current.Session;
        if (session is null) return;

        if (!string.Equals(session.ProjectFile.ActiveTimelineId, usage.TimelineId, StringComparison.Ordinal))
        {
            TimelineCommands.SetActiveTimeline(session, usage.TimelineId);
            RefreshAfterEdit();
        }
        Timeline.SetSelectedClip(usage.ClipId);
        _syncingPlayhead = true;
        try
        {
            Timeline.PlayheadFrame = usage.StartFrame;
            Preview.ActivateTimelineTab(usage.StartFrame);
            Inspector.PlayheadFrame = usage.StartFrame;
            TranscriptIndex.SetPlayheadFrame(usage.StartFrame);
        }
        finally
        {
            _syncingPlayhead = false;
        }
        ShowInspectorForTimelineSelection();
        SetFocusedPanel(ShellPanel.Timeline);
        StatusText.Text = $"Revealed clip at frame {usage.StartFrame}";
    }

    // --- Thumbnails & Source Monitor ---

    private async Task LoadMediaThumbnailsAsync(IReadOnlyList<MediaEntryItem> items)
    {
        var generation = ++_thumbnailGeneration;
        var height = _mediaViewState.Layout == MediaLibraryLayout.Grid
            ? _mediaViewState.ThumbnailSize.ToGridPixels()
            : _mediaViewState.ThumbnailSize.ToPixels();

        foreach (var item in items)
        {
            if (generation != _thumbnailGeneration) return;
            if (!item.IsVisual || item.HasThumbnail || item.IsOffline || string.IsNullOrEmpty(item.SourcePath) || !File.Exists(item.SourcePath))
                continue;
            var seconds = MediaPosterTimes.Primary(item.DurationSeconds);
            try
            {
                var thumbPath = await _thumbnailCache.GetOrCreateAsync(item.SourcePath!, seconds, height);
                if (generation != _thumbnailGeneration) return;
                if (item.DurationSeconds > 0.5 && File.Exists(thumbPath))
                {
                    var lum = await MeanJpegLuminanceAsync(thumbPath);
                    if (lum < NearBlackLuminance)
                    {
                        foreach (var alt in MediaPosterTimes.Fallbacks(item.DurationSeconds, seconds))
                        {
                            if (generation != _thumbnailGeneration) return;
                            var altPath = await _thumbnailCache.GetOrCreateAsync(item.SourcePath!, alt, height);
                            if (generation != _thumbnailGeneration) return;
                            if (File.Exists(altPath) && await MeanJpegLuminanceAsync(altPath) >= NearBlackLuminance)
                            {
                                thumbPath = altPath;
                                break;
                            }
                        }
                    }
                }
                if (File.Exists(thumbPath))
                {
                    var bmp = new BitmapImage
                    {
                        CreateOptions = BitmapCreateOptions.IgnoreImageCache,
                        UriSource = new Uri(thumbPath),
                    };
                    item.Thumbnail = bmp;
                    _mediaThumbCache[(item.Id, item.SourcePath!, height)] = bmp;
                }
            }
            catch
            {
                // Undecodable/offline media keeps the type glyph.
            }
        }
    }

    private const double NearBlackLuminance = 16;

    private static async Task<double> MeanJpegLuminanceAsync(string path)
    {
        var file = await StorageFile.GetFileFromPathAsync(path);
        using var stream = await file.OpenReadAsync();
        var decoder = await BitmapDecoder.CreateAsync(stream);
        var transform = new BitmapTransform
        {
            ScaledWidth = 16,
            ScaledHeight = 16,
            InterpolationMode = BitmapInterpolationMode.Fant,
        };
        var pixels = await decoder.GetPixelDataAsync(
            BitmapPixelFormat.Rgba8,
            BitmapAlphaMode.Ignore,
            transform,
            ExifOrientationMode.IgnoreExifOrientation,
            ColorManagementMode.DoNotColorManage);
        var bytes = pixels.DetachPixelData();
        double sum = 0;
        var n = bytes.Length / 4;
        for (var i = 0; i < bytes.Length; i += 4)
            sum += 0.299 * bytes[i] + 0.587 * bytes[i + 1] + 0.114 * bytes[i + 2];
        return n == 0 ? 0 : sum / n;
    }

    private void InsertMediaItemAtPlayhead(MediaEntryItem item)
    {
        _vm.AgentVisible = false;
        _vm.InspectorVisible = true;
        ApplyPanelVisibility();
        if (!Timeline.InsertLibraryMediaAtPlayhead(item.Id))
        {
            StatusText.Text = "Could not add this media to the timeline.";
            return;
        }
        Preview.ActivateTimelineTab();
        _focusedPanel = ShellPanel.Timeline;
        RootGrid.Focus(FocusState.Programmatic);
        StatusText.Text = "Added " + item.Name + " at playhead";
    }

    private void OpenMediaSourceTab(MediaEntryItem item)
    {
        var type = ParseMediaKind(item);
        Preview.OpenSourceTab(item.Id, item.Name, type, item.DurationSeconds);
        SetFocusedPanel(ShellPanel.Preview);
        StatusText.Text = item.IsOffline
            ? $"Source \u00b7 {item.Name} (offline)"
            : $"Source \u00b7 {item.Name}";
    }

    private static ClipType ParseMediaKind(MediaEntryItem item)
    {
        if (Enum.TryParse(item.Kind, ignoreCase: true, out ClipType type))
            return type;
        return item.IsVisual ? ClipType.video : ClipType.audio;
    }

    // --- Search (Live Name/Tag Filter + Enter for Spoken/Visual search_media) ---

    private void MediaSearch_TextChanged(AutoSuggestBox sender, AutoSuggestBoxTextChangedEventArgs args)
    {
        if (args.Reason != AutoSuggestionBoxTextChangeReason.UserInput) return;
        _mediaLiveSearchText = (sender.Text ?? "").Trim();
        if (_mediaDeepSearchRefs is not null)
        {
            _mediaDeepSearchRefs = null;
            _mediaDeepSearchQuery = null;
            _mediaSearchGeneration++;
        }
        RefreshMediaWorkspace();
        _ = LoadMediaThumbnailsAsync(_visibleOrderedMedia);
    }

    private void MediaSearch_QuerySubmitted(AutoSuggestBox sender, AutoSuggestBoxQuerySubmittedEventArgs args)
    {
        var query = (args.QueryText ?? sender.Text ?? string.Empty).Trim();
        if (query.Length == 0)
        {
            ResetMediaSearch();
            return;
        }
        _ = RunMediaSearchAsync(query);
    }

    private void MediaSpokenSearchHint_Click(object sender, RoutedEventArgs e)
    {
        var q = _mediaLiveSearchText.Trim();
        if (q.Length > 0)
            _ = RunMediaSearchAsync(q);
    }

    private void ResetMediaSearch()
    {
        _mediaSearchGeneration++;
        _mediaLiveSearchText = "";
        _mediaDeepSearchRefs = null;
        _mediaDeepSearchQuery = null;
        if (MediaSearchBox is not null) MediaSearchBox.Text = string.Empty;
        RefreshMediaWorkspace();
        _ = LoadMediaThumbnailsAsync(_visibleOrderedMedia);
    }

    private void SetMediaEmptyCopy(MediaLibraryEmptyReason reason)
    {
        if (MediaEmptyTitle is null || MediaEmptyBody is null) return;
        _mediaEmptyOffersLibraryRoot = reason == MediaLibraryEmptyReason.NothingInThisFolder;

        if (reason == MediaLibraryEmptyReason.NoFilterMatches)
        {
            MediaEmptyTitle.Text = "No matching media";
            MediaEmptyBody.Text = "Nothing matches your current filters or search. Clear filters to see the library.";
            if (MediaEmptyAction is not null)
            {
                MediaEmptyAction.Content = "Clear filters";
                AutomationProperties.SetName(MediaEmptyAction, "Clear filters and search");
                ToolTipService.SetToolTip(MediaEmptyAction, "Clear all active filters and search");
            }
            return;
        }

        if (reason == MediaLibraryEmptyReason.NothingInThisFolder)
        {
            var elsewhere = _vm.MediaItems.Count;
            MediaEmptyTitle.Text = "Nothing here";
            MediaEmptyBody.Text = elsewhere == 1
                ? "This folder is empty. 1 item is elsewhere in the library."
                : $"This folder is empty. {elsewhere} items are elsewhere in the library.";
            if (MediaEmptyAction is not null)
            {
                MediaEmptyAction.Content = "Back to Library";
                AutomationProperties.SetName(MediaEmptyAction, "Back to library root");
                ToolTipService.SetToolTip(MediaEmptyAction, "Show the whole library");
            }
            return;
        }

        MediaEmptyTitle.Text = "No media yet";
        MediaEmptyBody.Text = "Import video, image, or audio to use on the timeline.";
        if (MediaEmptyAction is not null)
        {
            MediaEmptyAction.Content = "Import";
            AutomationProperties.SetName(MediaEmptyAction, "Import media");
            ToolTipService.SetToolTip(MediaEmptyAction, "Import video, image, or audio files");
        }
    }

    private void SetMediaEmptySearchMissCopy(string query)
    {
        MediaEmptyTitle.Text = "No media matched";
        MediaEmptyBody.Text = $"Nothing in this project matches \u201c{query}\u201d. Clear search to see the library.";
        if (MediaEmptyAction is not null)
        {
            MediaEmptyAction.Content = "Clear search";
            AutomationProperties.SetName(MediaEmptyAction, "Clear media search");
            ToolTipService.SetToolTip(MediaEmptyAction, "Clear search and show the library");
        }
    }

    private void MediaEmptyAction_Click(object sender, RoutedEventArgs e)
    {
        if (_mediaFilter.HasActiveFacetFilters || !string.IsNullOrWhiteSpace(_mediaLiveSearchText) || _mediaDeepSearchRefs is not null)
            ClearAllMediaFiltersAndSearch();
        else if (_mediaEmptyOffersLibraryRoot)
            NavigateToMediaFolder(null);
        else
            ImportMedia_Click(sender, e);
    }

    private void Timeline_EmptyImportRequested(object? sender, EventArgs e)
        => ImportMedia_Click(this, new RoutedEventArgs());

    private void AudioEmptyImport_Click(object sender, RoutedEventArgs e)
        => ImportMedia_Click(sender, e);

    private async Task RunMediaSearchAsync(string query)
    {
        if (AppSession.Current.Session is null) return;

        var generation = ++_mediaSearchGeneration;
        MediaSearchStatus.Text = "Searching locally\u2026";
        BeginMediaBusy("Searching\u2026", () =>
        {
            _mediaSearchGeneration++;
            EndMediaBusy();
            ResetMediaSearch();
        });

        var args = new JsonObject
        {
            ["query"] = query,
            ["scope"] = "both",
            ["limit"] = 200,
        };

        MediaSearchResult outcome;
        try
        {
            var result = await Task.Run(() => ToolExecutor.Execute("search_media", args)).ConfigureAwait(true);
            outcome = ParseMediaSearchResult(result);
        }
        catch (Exception ex)
        {
            outcome = MediaSearchResult.Failure(ex.Message);
        }

        if (generation != _mediaSearchGeneration) return;

        EndMediaBusy();
        if (!outcome.Ok)
        {
            _mediaDeepSearchRefs = null;
            _mediaDeepSearchQuery = null;
            RefreshMediaWorkspace();
            MediaSearchStatus.Text = outcome.Message;
            ShowMediaError("Search failed", outcome.Message + " Check the query grammar, then try again.");
            return;
        }

        _mediaDeepSearchRefs = outcome.OrderedMediaRefs;
        _mediaDeepSearchQuery = query;
        RefreshMediaWorkspace();
        _ = LoadMediaThumbnailsAsync(_visibleOrderedMedia);
    }

    private static MediaSearchResult ParseMediaSearchResult(ToolCallResult result)
    {
        var body = string.Join("\n", result.Content.Select(c => c.Text));
        if (result.IsError)
            return MediaSearchResult.Failure(body.StartsWith("Error: ") ? body[7..] : body);

        if (JsonNode.Parse(body) is not JsonObject obj)
            return MediaSearchResult.Failure("Search returned an unexpected response.");

        var status = obj["status"]?.GetValue<string>() ?? "";
        var message = obj["message"]?.GetValue<string>() ?? "";

        if (status is "unsupported_query" or "unsupported" or "model_not_installed")
            return MediaSearchResult.Failure(string.IsNullOrWhiteSpace(message)
                ? $"Unsupported query. {VisualSearchQueryParser.SupportedGrammar}"
                : message);

        var orderedRefs = new List<string>();
        void AddRefs(JsonArray? arr)
        {
            if (arr is null) return;
            foreach (var hit in arr)
            {
                if (hit?["mediaRef"]?.GetValue<string>() is { Length: > 0 } mediaRef && !orderedRefs.Contains(mediaRef))
                    orderedRefs.Add(mediaRef);
            }
        }
        AddRefs(obj["results"] as JsonArray);
        AddRefs(obj["moments"] as JsonArray);
        AddRefs(obj["spoken"] as JsonArray);

        return MediaSearchResult.Success(
            orderedRefs,
            string.IsNullOrWhiteSpace(message) ? "No matches." : message);
    }

    private sealed record MediaSearchResult(
        bool Ok,
        IReadOnlyList<string> OrderedMediaRefs,
        string Message)
    {
        public static MediaSearchResult Success(IReadOnlyList<string> refs, string message)
            => new(true, refs, message);
        public static MediaSearchResult Failure(string message) => new(false, [], message);
    }

    // --- Flyout UI micro-helpers ---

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

    // --- WP-73/WP-131 media panel rail (Media / Index / Captions / Audio) ---

    private void MediaRail_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement fe || fe.Tag is not string tab) return;
        SetMediaRailTab(tab);
    }

    private void SetMediaRailTab(string tab)
    {
        _mediaRailTab = tab switch
        {
            "Index" => "Index",
            "Captions" => "Captions",
            "Audio" => "Audio",
            _ => "Media",
        };

        RailMediaBtn.IsChecked = _mediaRailTab == "Media";
        RailIndexBtn.IsChecked = _mediaRailTab == "Index";
        RailCaptionsBtn.IsChecked = _mediaRailTab == "Captions";
        RailAudioBtn.IsChecked = _mediaRailTab == "Audio";

        RailMediaIndicator.Visibility = _mediaRailTab == "Media" ? Visibility.Visible : Visibility.Collapsed;
        RailIndexIndicator.Visibility = _mediaRailTab == "Index" ? Visibility.Visible : Visibility.Collapsed;
        RailCaptionsIndicator.Visibility = _mediaRailTab == "Captions" ? Visibility.Visible : Visibility.Collapsed;
        RailAudioIndicator.Visibility = _mediaRailTab == "Audio" ? Visibility.Visible : Visibility.Collapsed;

        MediaTabPane.Visibility = _mediaRailTab == "Media" ? Visibility.Visible : Visibility.Collapsed;
        IndexTabPane.Visibility = _mediaRailTab == "Index" ? Visibility.Visible : Visibility.Collapsed;
        CaptionsTabPane.Visibility = _mediaRailTab == "Captions" ? Visibility.Visible : Visibility.Collapsed;
        AudioTabPane.Visibility = _mediaRailTab == "Audio" ? Visibility.Visible : Visibility.Collapsed;

        TranscriptIndex.SetActive(_mediaRailTab == "Index");

        if (_mediaRailTab == "Captions")
        {
            EnsureCaptionForm();
            RefreshCaptionsSourceLabel();
        }
    }

    private void TranscriptIndex_SeekRequested(object? sender, int frame)
    {
        _syncingPlayhead = true;
        Timeline.PlayheadFrame = frame;
        Preview.ActivateTimelineTab(frame);
        Inspector.PlayheadFrame = frame;
        TranscriptIndex.SetPlayheadFrame(frame);
        _syncingPlayhead = false;
    }

    private void TranscriptIndex_TimelineEdited(object? sender, EventArgs e)
        => RefreshAfterEdit();

    private void TranscriptIndex_OpenCaptionsRequested(object? sender, EventArgs e)
        => SetMediaRailTab("Captions");

    /// <summary>
    /// WP-459: lightweight Grid subclass exposing UIA InvokePattern so media cards and list rows
    /// remain selectable by assistive tech without interfering with WinUI CanDrag.
    /// </summary>
    private sealed class SelectableMediaBorder : Grid
    {
        public UIElement? Child
        {
            set
            {
                Children.Clear();
                if (value is not null) Children.Add(value);
            }
        }

        public Action? InvokeAction { get; set; }

        protected override AutomationPeer OnCreateAutomationPeer() => new SelectableMediaBorderPeer(this);

        private sealed class SelectableMediaBorderPeer(SelectableMediaBorder owner)
            : FrameworkElementAutomationPeer(owner), IInvokeProvider
        {
            protected override AutomationControlType GetAutomationControlTypeCore() => AutomationControlType.ListItem;

            protected override object GetPatternCore(PatternInterface patternInterface)
                => patternInterface == PatternInterface.Invoke ? this : base.GetPatternCore(patternInterface);

            public void Invoke() => owner.InvokeAction?.Invoke();
        }
    }
}
