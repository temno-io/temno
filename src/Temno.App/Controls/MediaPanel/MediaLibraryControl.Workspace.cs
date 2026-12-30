using Microsoft.UI.Input;
using Microsoft.UI.Text;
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
using Temno.App.Controls.Shared;
using Temno.App.Services;
using Temno.App.Theme;
using Temno.App.ViewModels;
using Temno.Core.Editing;
using Temno.Core.IO;
using Temno.Core.Models;
using Temno.Core.Session;
using Temno.Core.Ui;
using Windows.ApplicationModel.DataTransfer;
using Windows.Graphics.Imaging;
using Windows.Storage;
using Windows.System;
using Windows.UI.Core;

namespace Temno.App.Controls.MediaPanel;

public sealed partial class MediaLibraryControl
{
    private const double NearBlackLuminance = 16;

    // --- Core workspace refresh & rendering ---

    private void RefreshMediaWorkspace()
    {
        if (MediaWorkspaceStack is null) return;
        if (_deferMediaWorkspaceRebuild)
        {
            UpdateMediaSelectionVisuals();
            return;
        }
        StopAllGeneratingOverlays();
        MediaWorkspaceStack.Children.Clear();
        _liveMediaElements.Clear();
        _liveFolderElements.Clear();
        _flushInlineRename = null;

        var activeGenIds = _allMediaItems
            .Where(m => m.IsGenerating)
            .Select(m => m.Id)
            .ToHashSet(StringComparer.Ordinal);
        GeneratingOverlayControl.PruneAnchors(activeGenIds);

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

        var byId = _allMediaItems.ToDictionary(m => m.Id, StringComparer.Ordinal);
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
        var nameMatches = new List<MediaEntryItem>(queryResult.Items.Count);
        foreach (var r in queryResult.Items)
        {
            if (!byId.TryGetValue(r.Entry.Id, out var item)) continue;
            nameMatches.Add(item);
            if (r.MatchedTags.Count > 0)
                matchedTags[item.Id] = r.MatchedTags;
        }

        HashSet<string>? facetAllowedIds = null;
        if (_mediaDeepSearchRefs is not null)
        {
            items = [];
            facetAllowedIds = _mediaFilter.HasActiveFacetFilters
                ? MediaLibraryQuery.Execute(session, _currentMediaFolderId, _mediaViewState, _mediaFilter with { SearchText = "" }).Items
                    .Select(x => x.Entry.Id).ToHashSet(StringComparer.Ordinal)
                : null;
            foreach (var refId in _mediaDeepSearchRefs)
            {
                if (facetAllowedIds is not null && !facetAllowedIds.Contains(refId)) continue;
                if (byId.TryGetValue(refId, out var item) && !items.Contains(item))
                    items.Add(item);
            }
            foreach (var nameItem in nameMatches)
            {
                if (facetAllowedIds is not null && !facetAllowedIds.Contains(nameItem.Id)) continue;
                if (!items.Contains(nameItem))
                    items.Add(nameItem);
            }
        }
        else
        {
            items = nameMatches;
        }
        _mediaMatchedTags = matchedTags;

        // Restore cached thumbnails on matching MediaEntryItems
        var thumbHeight = _mediaViewState.Layout == MediaLibraryLayout.Grid
            ? _mediaViewState.ThumbnailSize.ToGridPixels()
            : _mediaViewState.ThumbnailSize.ToPixels();
        foreach (var item in _allMediaItems)
        {
            if (item.IsVisual && !item.HasThumbnail && !item.IsGenerating && !item.IsGenerationFailed
                && !string.IsNullOrEmpty(item.SourcePath)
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

        var deepResultCount = 0;
        if (_mediaDeepSearchRefs is not null)
        {
            deepResultCount = RenderDeepSearchResults(byId, facetAllowedIds, nameMatches);
        }
        else if (items.Count > 0)
        {
            if (_mediaViewState.GroupBy == MediaLibraryGroupBy.Type)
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

        var reason = MediaLibraryScope.EmptyReason(
            _allMediaItems.Count,
            _mediaDeepSearchRefs is not null ? deepResultCount : items.Count,
            _visibleSubfolders.Count,
            hasActiveFilters: filteringOrSearching);
        if (_mediaDeepSearchRefs is not null && deepResultCount == 0 && !string.IsNullOrEmpty(_mediaDeepSearchQuery))
        {
            SetMediaEmptySearchMissCopy(_mediaDeepSearchQuery);
            MediaEmpty.Visibility = Visibility.Visible;
        }
        else
        {
            SetMediaEmptyCopy(reason);
            MediaEmpty.Visibility = reason == MediaLibraryEmptyReason.None ? Visibility.Collapsed : Visibility.Visible;
        }

        if (_mediaDeepSearchRefs is not null)
        {
            var label = deepResultCount == 1 ? "1 match" : $"{deepResultCount} matches";
            MediaSearchStatus.Text = label;
            MediaScopeBadgeText.Text = label;
            MediaScopeBadge.Visibility = Visibility.Visible;
        }
        else if (filteringOrSearching)
        {
            MediaSearchStatus.Text = $"{items.Count} of {_allMediaItems.Count} items";
            MediaScopeBadgeText.Text = $"{items.Count} of {_allMediaItems.Count}";
            MediaScopeBadge.Visibility = Visibility.Visible;
        }
        else
        {
            UpdateMediaStatusLineForIndexing();
            MediaScopeBadge.Visibility = Visibility.Collapsed;
        }

        RebuildMediaBreadcrumb();
        RebuildActiveFilterChips();
        UpdateSpokenSearchHint();

        var visibleIds = _visibleOrderedMedia.Select(m => m.Id).ToHashSet(StringComparer.Ordinal);
        if (_selectedMediaIds.RemoveWhere(id => !visibleIds.Contains(id)) > 0)
            MediaSelectionChanged?.Invoke(this, EventArgs.Empty);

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

    // --- Breadcrumbs ---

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
            ClearDeepSearchState();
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
            RequestClearTimelineSelection();
            MediaFocusRequested?.Invoke(this, EventArgs.Empty);
            _selectedFolderId = folder.Id;
            _selectedMediaIds.Clear();
            UpdateMediaSelectionVisuals();
            MediaSelectionChanged?.Invoke(this, EventArgs.Empty);
        };
        border.PointerReleased += (_, _) =>
        {
            if (!isRenaming)
                RestoreKeyboardFocusIfTypingRequested?.Invoke(this, EventArgs.Empty);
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
            RequestClearTimelineSelection();
            MediaFocusRequested?.Invoke(this, EventArgs.Empty);
            _selectedFolderId = folder.Id;
            _selectedMediaIds.Clear();
            UpdateMediaSelectionVisuals();
            MediaSelectionChanged?.Invoke(this, EventArgs.Empty);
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

    // --- Grid Layout ---

    private UIElement BuildMediaGridPanel(IReadOnlyList<MediaEntryItem> items, double indentWidth = 0)
    {
        var fallbackWidth = ActualWidth > 40 ? ActualWidth : EditorLayoutPreferences.DefaultMediaWidth;
        var availableWidth = Math.Max(220, (MediaWorkspaceScroll?.ActualWidth > 40 ? MediaWorkspaceScroll.ActualWidth : fallbackWidth) - 24 - indentWidth);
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

        var thumbWell = new Grid { Height = thumbH, Background = AppTheme.Background.BaseBrush };

        if (item.IsGenerating)
        {
            var genOverlay = new GeneratingOverlayControl
            {
                Density = GeneratingOverlayDensity.GridTile,
                Label = item.GeneratingLabel ?? "Generating…",
                StartedAt = GeneratingOverlayControl.ResolveAnchor(item.Id, item.GenerationStartedAt),
                OverlayCornerRadius = new CornerRadius(AppTheme.Radius.Sm, AppTheme.Radius.Sm, 0, 0),
            };
            _activeGeneratingOverlays.Add(genOverlay);
            AttachBlurredReferenceBackdrop(genOverlay, item.ReferenceImageAssetIds);
            thumbWell.Children.Add(genOverlay);
        }
        else if (item.IsGenerationFailed)
        {
            var failedContent = new StackPanel
            {
                Spacing = AppTheme.Spacing.Xs,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                Padding = AppTheme.Padding.Sm,
            };
            failedContent.Children.Add(new FluentIcon
            {
                Width = AppTheme.IconSize.Sm,
                Height = AppTheme.IconSize.Sm,
                Icon = Icons.Warning,
                Fill = AppTheme.Status.ErrorBrush,
                HorizontalAlignment = HorizontalAlignment.Center,
            });
            if (thumbH >= 48)
            {
                failedContent.Children.Add(new TextBlock
                {
                    Text = "Failed",
                    FontSize = AppTheme.FontSize.Sm,
                    FontWeight = FontWeights.SemiBold,
                    Foreground = AppTheme.Status.ErrorBrush,
                    HorizontalAlignment = HorizontalAlignment.Center,
                });
            }
            var failedWell = new Border
            {
                Background = AppTheme.Status.ErrorFillBrush,
                BorderBrush = AppTheme.Status.ErrorBrush,
                BorderThickness = new Thickness(0, 0, 0, AppTheme.BorderWidth.Thin),
                CornerRadius = new CornerRadius(AppTheme.Radius.Sm, AppTheme.Radius.Sm, 0, 0),
                Child = failedContent,
            };
            ToolTipService.SetToolTip(failedWell, BuildFailedTooltip(item));
            thumbWell.Children.Add(failedWell);
        }
        else if (item.IsAdjustmentLayer)
        {
            thumbWell.Children.Add(AdjustmentThumbnail(AppTheme.IconSize.Display));
        }
        else if (item.IsOffline)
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
        else if (item.IsAiGenerated && !item.IsGenerating && !item.IsGenerationFailed)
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

        var metaStack = new StackPanel { Padding = AppTheme.Padding.SmXs, Spacing = AppTheme.Spacing.Xxs };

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
            Foreground = item.IsGenerationFailed
                ? AppTheme.Status.ErrorBrush
                : item.IsGenerating
                    ? AppTheme.Accent.ReadableBrush
                    : item.IsOffline
                        ? AppTheme.Status.WarningBrush
                        : AppTheme.Text.TertiaryBrush,
            TextTrimming = TextTrimming.CharacterEllipsis,
        });

        if (_mediaMatchedTags.TryGetValue(item.Id, out var matchedTags) && matchedTags.Count > 0)
            metaStack.Children.Add(BuildInlineTagStrip(matchedTags, highlighted: true));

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
                RestoreKeyboardFocusIfTypingRequested?.Invoke(this, EventArgs.Empty);
            },
        };
        _liveMediaElements[item.Id] = card;
        AutomationProperties.SetName(card, BuildMediaAutomationName(item));
        if (item.IsGenerationFailed)
            ToolTipService.SetToolTip(card, BuildFailedTooltip(item));

        WireMediaItemInteractions(card, item, isRenaming);
        return card;
    }

    // --- List Layout ---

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
        var grid = new Grid { Padding = AppTheme.Padding.SmXxs, ColumnSpacing = AppTheme.Spacing.Sm };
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

        var grid = new Grid { MinHeight = minHeight, ColumnSpacing = AppTheme.Spacing.SmMd };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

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

        FrameworkElement thumbEl;
        if (item.IsGenerating)
        {
            var genOverlay = new GeneratingOverlayControl
            {
                Density = GeneratingOverlayDensity.CompactListThumb,
                Label = item.GeneratingLabel ?? "Generating…",
                StartedAt = GeneratingOverlayControl.ResolveAnchor(item.Id, item.GenerationStartedAt),
                OverlayCornerRadius = AppTheme.CornerRadius.Xs,
            };
            _activeGeneratingOverlays.Add(genOverlay);
            AttachBlurredReferenceBackdrop(genOverlay, item.ReferenceImageAssetIds);
            thumbEl = new Border
            {
                Width = thumbW,
                Height = thumbH,
                Background = AppTheme.Background.BaseBrush,
                CornerRadius = AppTheme.CornerRadius.Xs,
                VerticalAlignment = VerticalAlignment.Center,
                Child = genOverlay,
            };
        }
        else if (item.IsGenerationFailed)
        {
            var failedThumb = new Border
            {
                Width = thumbW,
                Height = thumbH,
                Background = AppTheme.Status.ErrorFillBrush,
                BorderBrush = AppTheme.Status.ErrorBrush,
                BorderThickness = new Thickness(AppTheme.BorderWidth.Thin),
                CornerRadius = AppTheme.CornerRadius.Xs,
                VerticalAlignment = VerticalAlignment.Center,
                Child = new FluentIcon
                {
                    Width = AppTheme.IconSize.Xs,
                    Height = AppTheme.IconSize.Xs,
                    Icon = Icons.Warning,
                    Fill = AppTheme.Status.ErrorBrush,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center,
                },
            };
            ToolTipService.SetToolTip(failedThumb, BuildFailedTooltip(item));
            thumbEl = failedThumb;
        }
        else if (item.IsAdjustmentLayer)
        {
            thumbEl = AdjustmentThumbnail(AppTheme.IconSize.SmMd);
            thumbEl.Width = thumbW;
            thumbEl.Height = thumbH;
        }
        else if (item.IsOffline)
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

        var infoStack = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Spacing = AppTheme.Spacing.Xxs };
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
        else if (item.IsGenerationFailed)
        {
            metaRow.Children.Add(new Border
            {
                Background = AppTheme.Status.ErrorFillBrush,
                BorderBrush = AppTheme.Status.ErrorBrush,
                BorderThickness = new Thickness(AppTheme.BorderWidth.Thin),
                CornerRadius = AppTheme.CornerRadius.Xs,
                Padding = AppTheme.Padding.XsXxs,
                Child = new TextBlock
                {
                    Text = "Failed",
                    FontSize = AppTheme.FontSize.Xs,
                    Foreground = AppTheme.Status.ErrorBrush,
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

        var metaDesc = item.IsGenerationFailed
            ? (item.GenerationError ?? "Generation failed")
            : item.KindLabel;
        if (!string.IsNullOrEmpty(item.FolderPath) && (_mediaFilter.HasActiveFacetFilters || !string.IsNullOrWhiteSpace(_mediaLiveSearchText) || _mediaViewState.GroupBy != MediaLibraryGroupBy.Folders))
            metaDesc += $" \u00b7 {item.FolderPath}";
        metaRow.Children.Add(new TextBlock
        {
            Text = metaDesc,
            FontSize = AppTheme.FontSize.Xs,
            Foreground = item.IsGenerationFailed
                ? AppTheme.Status.ErrorBrush
                : item.IsGenerating
                    ? AppTheme.Accent.ReadableBrush
                    : AppTheme.Text.TertiaryBrush,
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
                RestoreKeyboardFocusIfTypingRequested?.Invoke(this, EventArgs.Empty);
            },
        };
        _liveMediaElements[item.Id] = row;
        AutomationProperties.SetName(row, BuildMediaAutomationName(item));
        if (item.IsGenerationFailed)
            ToolTipService.SetToolTip(row, BuildFailedTooltip(item));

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

    public void ClearSelectionForTimeline()
    {
        if (_selectedMediaIds.Count == 0 && _selectedFolderId is null)
            return;
        _selectedMediaIds.Clear();
        _selectedFolderId = null;
        _pendingPlainClickMediaId = null;
        UpdateMediaSelectionVisuals();
    }

    private void RequestClearTimelineSelection()
    {
        // Committing a pending numeric Inspector field during ClearSelection can raise ClipEdited -> RefreshAfterEdit.
        // Suppress MediaWorkspaceStack teardown here so the clicked/dragged media card stays live for CanDrag/DoubleTapped.
        _deferMediaWorkspaceRebuild = true;
        try
        {
            ClearTimelineSelectionRequested?.Invoke(this, EventArgs.Empty);
        }
        finally
        {
            _deferMediaWorkspaceRebuild = false;
        }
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
            var ctrl = InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Control).HasFlag(CoreVirtualKeyStates.Down);
            var shift = InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Shift).HasFlag(CoreVirtualKeyStates.Down);
            if (!ctrl && !shift && _selectedMediaIds.Contains(item.Id) && _selectedMediaIds.Count > 1)
            {
                _pendingPlainClickMediaId = item.Id;
                MediaFocusRequested?.Invoke(this, EventArgs.Empty);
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
            RestoreKeyboardFocusIfTypingRequested?.Invoke(this, EventArgs.Empty);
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
            if (item.IsAdjustmentLayer) InsertAtPlayheadRequested?.Invoke(this, item);
            else OpenSourceTabRequested?.Invoke(this, item);
        };

        element.RightTapped += (_, args) =>
        {
            _pendingPlainClickMediaId = null;
            args.Handled = true;
            MediaFocusRequested?.Invoke(this, EventArgs.Empty);
            if (!_selectedMediaIds.Contains(item.Id))
            {
                _selectedMediaIds.Clear();
                _selectedMediaIds.Add(item.Id);
                _selectionAnchorMediaId = item.Id;
                _selectedFolderId = null;
            }
            RequestClearTimelineSelection();
            UpdateMediaSelectionVisuals();
            MediaSelectionChanged?.Invoke(this, EventArgs.Empty);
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

            args.Data.Properties[MediaRefDragKey] = item.Id;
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

        RequestClearTimelineSelection();
        MediaFocusRequested?.Invoke(this, EventArgs.Empty);
        UpdateMediaSelectionVisuals();
        MediaSelectionChanged?.Invoke(this, EventArgs.Empty);

        if (_selectedMediaIds.Count == 1)
        {
            var statusSuffix = item.IsGenerating
                ? $" ({item.GeneratingLabel ?? "Generating…"})"
                : item.IsGenerationFailed
                    ? " (failed)"
                    : item.IsOffline
                        ? " (offline)"
                        : "";
            ReportStatus($"Selected \u00b7 {item.Name}{statusSuffix}");
        }
        else if (_selectedMediaIds.Count > 1)
        {
            ReportStatus($"{_selectedMediaIds.Count} media items selected");
        }
    }

    private void MediaWorkspaceScroll_PointerPressed(object sender, PointerRoutedEventArgs e)
    {
        if (e.Handled || IsInsideMediaOrFolderElement(e.OriginalSource)) return;
        _pendingPlainClickMediaId = null;
        MediaFocusRequested?.Invoke(this, EventArgs.Empty);
        if (_selectedMediaIds.Count > 0 || _selectedFolderId is not null)
        {
            _selectedMediaIds.Clear();
            _selectedFolderId = null;
            UpdateMediaSelectionVisuals();
            MediaSelectionChanged?.Invoke(this, EventArgs.Empty);
        }
        RestoreKeyboardFocusIfTypingRequested?.Invoke(this, EventArgs.Empty);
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
                return;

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
                    ReportStatus(res.Error ?? "Could not move media");
                    return;
                }
                _draggingMediaIds.Clear();
                SessionMutated?.Invoke(this, EventArgs.Empty);
                ReportStatus(movableIds.Count == 1
                    ? $"Moved 1 item \u2192 {destinationLabel}"
                    : $"Moved {movableIds.Count} items \u2192 {destinationLabel}");
                return;
            }

            if (args.DataView.Properties.TryGetValue(MediaFolderDragKey, out var rawFolder) && rawFolder is string folderId)
            {
                args.Handled = true;
                var res = MediaLibraryCommands.MoveFolders(session, [folderId], destinationFolderId);
                if (!res.Ok)
                {
                    ReportStatus(res.Error ?? "Could not move folder");
                    return;
                }
                _draggingFolderId = null;
                SessionMutated?.Invoke(this, EventArgs.Empty);
                ReportStatus($"Moved folder \u2192 {destinationLabel}");
            }
        };
    }

    // --- Inline F2 Rename ---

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
        void CommitNow()
        {
            if (committed) return;
            committed = true;
            _flushInlineRename = null;
            onCommit(box.Text ?? "");
        }
        _flushInlineRename = CommitNow;
        box.GotFocus += (_, _) => focusedOnce = true;
        box.Loaded += (_, _) =>
        {
            DispatcherQueue?.TryEnqueue(() =>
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
                CommitNow();
            }
            else if (args.Key == VirtualKey.Escape)
            {
                args.Handled = true;
                if (committed) return;
                committed = true;
                _flushInlineRename = null;
                onCancel();
            }
        };
        box.LostFocus += (_, _) =>
        {
            if (committed || !focusedOnce) return;
            CommitNow();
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
        _flushInlineRename = null;
        RefreshMediaWorkspace();
    }

    private void CommitInlineMediaRename(string mediaId, string rawName)
    {
        _renamingMediaId = null;
        _flushInlineRename = null;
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
            ReportStatus(result.Error ?? "Rename failed");
            RefreshMediaWorkspace();
            return;
        }
        SessionMutated?.Invoke(this, EventArgs.Empty);
        ReportStatus($"Renamed \u00b7 {trimmed}");
    }

    private void CommitInlineFolderRename(string folderId, string rawName)
    {
        _renamingFolderId = null;
        _flushInlineRename = null;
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
            ReportStatus(result.Error ?? "Rename folder failed");
            RefreshMediaWorkspace();
            return;
        }
        SessionMutated?.Invoke(this, EventArgs.Empty);
        ReportStatus($"Renamed folder \u00b7 {trimmed}");
    }

    // --- Thumbnails ---

    private static Border AdjustmentThumbnail(double iconSize) => new()
    {
        Background = AppTheme.Accent.SelectedBrush,
        CornerRadius = AppTheme.CornerRadius.Xs,
        Child = new FluentIcon
        {
            Width = iconSize,
            Height = iconSize,
            Icon = Icons.LayerDiagonal,
            Fill = AppTheme.Accent.ReadableBrush,
        },
    };

    private async Task LoadMediaThumbnailsAsync(IReadOnlyList<MediaEntryItem> items)
    {
        var generation = ++_thumbnailGeneration;
        var height = _mediaViewState.Layout == MediaLibraryLayout.Grid
            ? _mediaViewState.ThumbnailSize.ToGridPixels()
            : _mediaViewState.ThumbnailSize.ToPixels();

        foreach (var item in items)
        {
            if (generation != _thumbnailGeneration) return;
            if (item.IsAdjustmentLayer || !item.IsVisual || item.HasThumbnail || item.IsOffline || item.IsGenerating || item.IsGenerationFailed
                || string.IsNullOrEmpty(item.SourcePath) || !File.Exists(item.SourcePath))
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

    private void StopAllGeneratingOverlays()
    {
        foreach (var overlay in _activeGeneratingOverlays)
            overlay.Stop();
        _activeGeneratingOverlays.Clear();
    }

    private static string BuildMediaAutomationName(MediaEntryItem item)
    {
        if (item.IsGenerating)
            return $"{item.Name}, {item.GeneratingLabel ?? "Generating…"}";
        if (item.IsGenerationFailed)
            return $"{item.Name}, failed: {item.GenerationError ?? "Generation failed"}";
        if (item.IsOffline)
            return $"{item.Name}, offline";
        return item.Name;
    }

    private static string BuildFailedTooltip(MediaEntryItem item)
        => string.IsNullOrWhiteSpace(item.GenerationError)
            ? "Generation failed"
            : $"Generation failed: {item.GenerationError}";

    private void AttachBlurredReferenceBackdrop(GeneratingOverlayControl overlay, IReadOnlyList<string> refAssetIds)
    {
        var path = ResolveReferenceImagePath(AppSession.Current.Session, refAssetIds);
        if (path is null) return;

        if (GeneratingOverlayControl.TryGetCachedBlurredBackdrop(path) is { } cached)
        {
            overlay.ReferenceBackdrop = cached;
            return;
        }

        _ = LoadReferenceBackdropIntoOverlayAsync(overlay, path, _thumbnailGeneration);
    }

    private async Task LoadReferenceBackdropIntoOverlayAsync(GeneratingOverlayControl overlay, string path, int generation)
    {
        var backdrop = await GeneratingOverlayControl.LoadBlurredBackdropAsync(path).ConfigureAwait(true);
        if (backdrop is null || generation != _thumbnailGeneration || !overlay.IsActive)
            return;
        if (!_activeGeneratingOverlays.Contains(overlay))
            return;
        overlay.ReferenceBackdrop = backdrop;
    }

    private static string? ResolveReferenceImagePath(ProjectSession? session, IReadOnlyList<string> refAssetIds)
    {
        if (session is null || refAssetIds.Count == 0) return null;
        foreach (var refId in refAssetIds)
        {
            var refEntry = session.Resolver.Entry(refId);
            if (refEntry is null || refEntry.Type != ClipType.image) continue;
            if (MediaGenerationPresentation.IsFileNotExpectedYet(refEntry.GenerationStatus)) continue;
            if (session.Resolver.IsBlocked(refEntry)) continue;
            var path = session.Resolver.ResolvePath(refEntry);
            if (string.IsNullOrEmpty(path) || MediaLibraryQuery.IsNetworkPath(path)) continue;
            if (File.Exists(path))
                return path;
        }
        return null;
    }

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

    /// <summary>
    /// Lightweight Grid subclass exposing UIA InvokePattern so media cards and list rows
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
