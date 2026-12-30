using System.Runtime.InteropServices.WindowsRuntime;
using System.Text.Json.Nodes;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Temno.App.Controls.Shared;
using Temno.App.Services;
using Temno.App.Theme;
using Temno.App.ViewModels;
using Temno.Core.Models;
using Temno.Core.Ui;
using Temno.Mcp;
using Temno.Media;
using Temno.Media.Search;
using Temno.Media.Text;
using Windows.ApplicationModel.DataTransfer;

namespace Temno.App.Controls.MediaPanel;

public sealed record MediaSourceSeekRequest(MediaEntryItem Item, double SourceSeconds);
public sealed record MediaSegmentInsertRequest(MediaEntryItem Item, double StartSeconds, double EndSeconds);

internal sealed record VisualMomentSearchHit(
    string MediaRef,
    string Name,
    double TimestampSeconds,
    double StartSeconds,
    double EndSeconds,
    double Score);

internal sealed record SpokenSearchHit(
    string MediaRef,
    string Name,
    double StartSeconds,
    double EndSeconds,
    string Text);

public sealed partial class MediaLibraryControl
{
    private const int MomentThumbMaxDimension = 240;

    // --- Search (Live Name/Tag Filter + Enter for Timestamped Moments & Spoken search_media) ---

    private void MediaSearch_TextChanged(AutoSuggestBox sender, AutoSuggestBoxTextChangedEventArgs args)
    {
        if (args.Reason != AutoSuggestionBoxTextChangeReason.UserInput) return;
        _mediaLiveSearchText = (sender.Text ?? "").Trim();
        if (_mediaDeepSearchRefs is not null)
        {
            ClearDeepSearchState();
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
        ClearDeepSearchState();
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
            var elsewhere = _allMediaItems.Count;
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
            _ = ImportMediaAsync();
    }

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
            ["limit"] = 40,
        };

        var knownIds = _allMediaItems.Select(m => m.Id).ToHashSet(StringComparer.Ordinal);
        if (AppSession.Current.Session is { } session)
        {
            foreach (var entry in session.Manifest.Entries)
                knownIds.Add(entry.Id);
        }

        MediaSearchResult outcome;
        try
        {
            var result = await Task.Run(() => ToolExecutor.Execute("search_media", args)).ConfigureAwait(true);
            outcome = ParseMediaSearchResult(result, knownIds);
        }
        catch (Exception ex)
        {
            outcome = MediaSearchResult.Failure(ex.Message);
        }

        if (generation != _mediaSearchGeneration) return;

        EndMediaBusy();
        if (!outcome.Ok)
        {
            ClearDeepSearchState();
            RefreshMediaWorkspace();
            MediaSearchStatus.Text = outcome.Message;
            ShowMediaError("Search failed", outcome.Message + " Check the query, then try again.");
            return;
        }

        _mediaDeepSearchRefs = outcome.OrderedMediaRefs;
        _mediaDeepMomentHits = outcome.Moments;
        _mediaDeepSpokenHits = outcome.Spoken;
        _mediaDeepSearchIndexMode = outcome.IndexMode;
        _mediaDeepSearchQuery = query;
        RefreshMediaWorkspace();
        _ = LoadMediaThumbnailsAsync(_visibleOrderedMedia);
    }

    private static MediaSearchResult ParseMediaSearchResult(ToolCallResult result, IReadOnlySet<string> knownIds)
    {
        var body = string.Join("\n", result.Content.Select(c => c.Text));
        if (result.IsError)
            return MediaSearchResult.Failure(body.StartsWith("Error: ") ? body[7..] : body);

        if (JsonNode.Parse(body) is not JsonObject obj)
            return MediaSearchResult.Failure("Search returned an unexpected response.");

        var status = obj["status"]?.GetValue<string>() ?? "";
        var message = obj["message"]?.GetValue<string>() ?? "";
        var indexMode = obj["index"]?["mode"]?.GetValue<string>();

        string ResolveMediaRef(string rawRef)
        {
            if (knownIds.Count == 0 || knownIds.Contains(rawRef))
                return rawRef;
            try { return ToolIdShortener.ExpandOne(rawRef, knownIds); }
            catch { return rawRef; }
        }

        var moments = new List<VisualMomentSearchHit>();
        if (obj["moments"] is JsonArray momentsArr)
        {
            foreach (var node in momentsArr)
            {
                if (node is not JsonObject item) continue;
                var rawRef = item["mediaRef"]?.GetValue<string>();
                if (string.IsNullOrWhiteSpace(rawRef)) continue;
                var mediaRef = ResolveMediaRef(rawRef);
                var name = item["name"]?.GetValue<string>() ?? mediaRef;
                var ts = ReadDouble(item["timestampSeconds"], 0);
                var start = ReadDouble(item["startSeconds"], ts);
                var end = ReadDouble(item["endSeconds"], start);
                var score = ReadDouble(item["score"], 0);
                moments.Add(new VisualMomentSearchHit(mediaRef, name, ts, start, Math.Max(end, start), score));
            }
        }

        var spoken = new List<SpokenSearchHit>();
        if (obj["spoken"] is JsonArray spokenArr)
        {
            foreach (var node in spokenArr)
            {
                if (node is not JsonObject item) continue;
                var rawRef = item["mediaRef"]?.GetValue<string>();
                if (string.IsNullOrWhiteSpace(rawRef)) continue;
                var mediaRef = ResolveMediaRef(rawRef);
                var name = item["name"]?.GetValue<string>() ?? mediaRef;
                var start = ReadDouble(item["startSeconds"], 0);
                var end = ReadDouble(item["endSeconds"], start);
                var text = item["text"]?.GetValue<string>() ?? "";
                spoken.Add(new SpokenSearchHit(mediaRef, name, start, Math.Max(end, start), text));
            }
        }

        var orderedRefs = new List<string>();
        void AddRefs(JsonArray? arr)
        {
            if (arr is null) return;
            foreach (var hit in arr)
            {
                if (hit?["mediaRef"]?.GetValue<string>() is { Length: > 0 } rawRef)
                {
                    var mediaRef = ResolveMediaRef(rawRef);
                    if (!orderedRefs.Contains(mediaRef))
                        orderedRefs.Add(mediaRef);
                }
            }
        }
        AddRefs(obj["results"] as JsonArray);
        AddRefs(obj["moments"] as JsonArray);
        AddRefs(obj["spoken"] as JsonArray);

        if (status is "unsupported_query" or "unsupported" or "model_not_installed")
        {
            // Keep filename matches and show the calm Settings upgrade prompt rather than a red error banner.
            return MediaSearchResult.Success(
                orderedRefs,
                moments,
                spoken,
                indexMode ?? "fallback",
                string.IsNullOrWhiteSpace(message) ? "No matches." : message);
        }

        return MediaSearchResult.Success(
            orderedRefs,
            moments,
            spoken,
            indexMode,
            string.IsNullOrWhiteSpace(message) ? "No matches." : message);
    }

    private static double ReadDouble(JsonNode? node, double fallback)
    {
        if (node is null) return fallback;
        try { return node.GetValue<double>(); }
        catch { return fallback; }
    }

    /// <summary>
    /// Renders Mac-aligned collapsible timestamped search sections (Moments, Spoken, Files).
    /// Clicking a moment or spoken hit opens Source at that exact timestamp; dragging drops a
    /// trimmed subclip onto the timeline.
    /// </summary>
    private int RenderDeepSearchResults(
        IReadOnlyDictionary<string, MediaEntryItem> byId,
        HashSet<string>? facetAllowedIds,
        IReadOnlyList<MediaEntryItem> nameMatches)
    {
        var moments = _mediaDeepMomentHits
            .Where(h => byId.ContainsKey(h.MediaRef) && (facetAllowedIds is null || facetAllowedIds.Contains(h.MediaRef)))
            .ToList();
        var spoken = _mediaDeepSpokenHits
            .Where(h => byId.ContainsKey(h.MediaRef) && (facetAllowedIds is null || facetAllowedIds.Contains(h.MediaRef)))
            .ToList();
        var files = nameMatches
            .Where(m => facetAllowedIds is null || facetAllowedIds.Contains(m.Id))
            .ToList();

        var thumbGen = ++_momentThumbGeneration;
        var pendingThumbs = new List<(Image Target, MediaEntryItem Item, double Seconds)>();

        if (string.Equals(_mediaDeepSearchIndexMode, "fallback", StringComparison.OrdinalIgnoreCase)
            && !SiglipModelStore.IsTextSearchReady)
        {
            MediaWorkspaceStack.Children.Add(BuildBasicSearchUpgradeBanner());
        }

        if (moments.Count > 0)
        {
            MediaWorkspaceStack.Children.Add(BuildSearchSectionHeader("Moments", Icons.Sparkle, moments.Count));
            if (!_collapsedSearchSections.Contains("Moments"))
                MediaWorkspaceStack.Children.Add(BuildMomentsGrid(moments, byId, pendingThumbs));
        }

        if (spoken.Count > 0)
        {
            MediaWorkspaceStack.Children.Add(BuildSearchSectionHeader("Spoken", Icons.Speaker2, spoken.Count));
            if (!_collapsedSearchSections.Contains("Spoken"))
            {
                var list = new StackPanel { Spacing = AppTheme.Spacing.Xs };
                foreach (var hit in spoken)
                {
                    if (byId.TryGetValue(hit.MediaRef, out var item))
                        list.Children.Add(BuildSpokenRow(hit, item, pendingThumbs));
                }
                MediaWorkspaceStack.Children.Add(list);
            }
        }

        if (files.Count > 0)
        {
            MediaWorkspaceStack.Children.Add(BuildSearchSectionHeader("Files", Icons.Document, files.Count));
            if (!_collapsedSearchSections.Contains("Files"))
            {
                _visibleOrderedMedia.AddRange(files);
                MediaWorkspaceStack.Children.Add(_mediaViewState.Layout == MediaLibraryLayout.Grid
                    ? BuildMediaGridPanel(files)
                    : BuildMediaListRows(files, includeHeader: false));
            }
        }

        if (pendingThumbs.Count > 0)
            _ = LoadMomentThumbnailsAsync(pendingThumbs, thumbGen);

        return moments.Count + spoken.Count + files.Count;
    }

    private Border BuildBasicSearchUpgradeBanner()
    {
        var grid = new Grid { ColumnSpacing = AppTheme.Spacing.Sm };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var text = new TextBlock
        {
            Text = "Basic color and speech search. Download the visual search model in Settings for scene descriptions.",
            FontSize = AppTheme.FontSize.Xs,
            Foreground = AppTheme.Text.TertiaryBrush,
            TextWrapping = TextWrapping.WrapWholeWords,
            VerticalAlignment = VerticalAlignment.Center,
        };
        var action = new Button
        {
            Content = "Search settings",
            FontSize = AppTheme.FontSize.Xs,
            MinHeight = 0,
            Padding = AppTheme.Padding.SmXxs,
            VerticalAlignment = VerticalAlignment.Center,
        };
        AutomationProperties.SetName(action, "Open Search settings to download visual search model");
        action.Click += (_, _) => OpenSearchSettingsRequested?.Invoke(this, EventArgs.Empty);

        Grid.SetColumn(text, 0);
        Grid.SetColumn(action, 1);
        grid.Children.Add(text);
        grid.Children.Add(action);

        return new Border
        {
            Margin = AppTheme.Padding.BottomXs,
            Padding = AppTheme.Padding.SmMdSm,
            Background = AppTheme.Background.RaisedBrush,
            BorderBrush = AppTheme.Border.SubtleBrush,
            BorderThickness = new Thickness(AppTheme.BorderWidth.Thin),
            CornerRadius = AppTheme.CornerRadius.Sm,
            Child = grid,
        };
    }

    private Button BuildSearchSectionHeader(string title, IconDefinition icon, int count)
    {
        var collapsed = _collapsedSearchSections.Contains(title);
        var row = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = AppTheme.Spacing.Xs,
            VerticalAlignment = VerticalAlignment.Center,
        };
        row.Children.Add(new FluentIcon
        {
            Width = AppTheme.IconSize.Xxs,
            Height = AppTheme.IconSize.Xxs,
            Icon = collapsed ? Icons.ChevronRight : Icons.ChevronDown,
            Fill = AppTheme.Text.TertiaryBrush,
            VerticalAlignment = VerticalAlignment.Center,
        });
        row.Children.Add(new FluentIcon
        {
            Width = AppTheme.IconSize.Xs,
            Height = AppTheme.IconSize.Xs,
            Icon = icon,
            Fill = AppTheme.Text.SecondaryBrush,
            VerticalAlignment = VerticalAlignment.Center,
        });
        row.Children.Add(new TextBlock
        {
            Text = title,
            FontSize = AppTheme.FontSize.Sm,
            FontWeight = FontWeights.SemiBold,
            Foreground = AppTheme.Text.SecondaryBrush,
            VerticalAlignment = VerticalAlignment.Center,
        });
        row.Children.Add(new TextBlock
        {
            Text = count.ToString(System.Globalization.CultureInfo.CurrentCulture),
            FontFamily = AppTheme.FontFamily.Mono,
            FontSize = AppTheme.FontSize.Xs,
            Foreground = AppTheme.Text.TertiaryBrush,
            VerticalAlignment = VerticalAlignment.Center,
        });

        var btn = new Button
        {
            Content = row,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Left,
            MinHeight = 0,
            Padding = AppTheme.Padding.VXs,
            Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent),
            BorderThickness = new Thickness(0),
            CornerRadius = AppTheme.CornerRadius.Xs,
        };
        AutomationProperties.SetName(btn, $"{title}, {count} results");
        btn.Click += (_, _) =>
        {
            if (!_collapsedSearchSections.Add(title))
                _collapsedSearchSections.Remove(title);
            RefreshMediaWorkspace();
            _ = LoadMediaThumbnailsAsync(_visibleOrderedMedia);
        };
        return btn;
    }

    private Grid BuildMomentsGrid(
        IReadOnlyList<VisualMomentSearchHit> hits,
        IReadOnlyDictionary<string, MediaEntryItem> byId,
        List<(Image Target, MediaEntryItem Item, double Seconds)> pendingThumbs)
    {
        var grid = new Grid
        {
            ColumnSpacing = AppTheme.Spacing.Sm,
            RowSpacing = AppTheme.Spacing.Sm,
            Margin = AppTheme.Padding.BottomSm,
        };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        var rowCount = (hits.Count + 1) / 2;
        for (var r = 0; r < rowCount; r++)
            grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        for (var i = 0; i < hits.Count; i++)
        {
            var hit = hits[i];
            if (!byId.TryGetValue(hit.MediaRef, out var item)) continue;
            var card = BuildMomentCard(hit, item, pendingThumbs);
            Grid.SetRow(card, i / 2);
            Grid.SetColumn(card, i % 2);
            grid.Children.Add(card);
        }

        return grid;
    }

    private SelectableMediaBorder BuildMomentCard(
        VisualMomentSearchHit hit,
        MediaEntryItem item,
        List<(Image Target, MediaEntryItem Item, double Seconds)> pendingThumbs)
    {
        var isImage = string.Equals(item.Kind, nameof(ClipType.image), StringComparison.OrdinalIgnoreCase);
        var segStart = Math.Max(0, hit.StartSeconds);
        var segEnd = isImage
            ? segStart
            : Math.Max(hit.EndSeconds, segStart + 2.0);
        if (!isImage && item.DurationSeconds > 0)
            segEnd = Math.Min(item.DurationSeconds, segEnd);

        var thumbImage = new Image { Stretch = Stretch.UniformToFill };
        var thumbHost = new Grid
        {
            Height = 76,
            Background = AppTheme.Background.BaseBrush,
            CornerRadius = AppTheme.CornerRadius.XsSm,
        };
        thumbHost.Children.Add(thumbImage);

        if (item.HasThumbnail && isImage)
        {
            thumbImage.Source = item.Thumbnail;
        }
        else if (TryGetCachedMomentThumb(item, hit.TimestampSeconds, out var cached))
        {
            thumbImage.Source = cached;
        }
        else
        {
            if (item.HasThumbnail)
                thumbImage.Source = item.Thumbnail;
            pendingThumbs.Add((thumbImage, item, hit.TimestampSeconds));
        }

        if (!isImage)
        {
            var badge = new Border
            {
                HorizontalAlignment = HorizontalAlignment.Right,
                VerticalAlignment = VerticalAlignment.Bottom,
                Margin = AppTheme.Padding.Xs,
                Padding = AppTheme.Padding.XsXxs,
                Background = AppTheme.Background.OverlayPillBrush,
                CornerRadius = AppTheme.CornerRadius.Xs,
                Child = new TextBlock
                {
                    Text = FormatCompactRange(segStart, segEnd),
                    FontFamily = AppTheme.FontFamily.Mono,
                    FontSize = AppTheme.FontSize.Xs,
                    Foreground = AppTheme.Text.PrimaryBrush,
                },
            };
            thumbHost.Children.Add(badge);
        }

        var nameText = new TextBlock
        {
            Text = item.Name,
            FontSize = AppTheme.FontSize.Xs,
            Foreground = AppTheme.Text.SecondaryBrush,
            TextTrimming = TextTrimming.CharacterEllipsis,
            MaxLines = 1,
        };

        var stack = new StackPanel { Spacing = AppTheme.Spacing.Xxs };
        stack.Children.Add(thumbHost);
        stack.Children.Add(nameText);

        var card = new SelectableMediaBorder
        {
            Padding = AppTheme.Padding.Xs,
            Background = AppTheme.Background.RaisedBrush,
            BorderBrush = AppTheme.Border.SubtleBrush,
            BorderThickness = new Thickness(AppTheme.BorderWidth.Thin),
            CornerRadius = AppTheme.CornerRadius.Sm,
            BackgroundTransition = new BrushTransition { Duration = Motion.Effective(Motion.Hover) },
            CanDrag = true,
            Child = stack,
        };
        card.PointerEntered += (_, _) => card.Background = AppTheme.Background.ProminentBrush;
        card.PointerExited += (_, _) => card.Background = AppTheme.Background.RaisedBrush;
        card.PointerCanceled += (_, _) => card.Background = AppTheme.Background.RaisedBrush;
        AutomationProperties.SetName(card, isImage
            ? $"Visual match {item.Name}"
            : $"Visual match {item.Name} at {FormatCompactTime(segStart)}");
        ToolTipService.SetToolTip(card, isImage
            ? $"{item.Name}\nClick to preview. Drag to timeline."
            : $"{item.Name} · {FormatCompactRange(segStart, segEnd)}\nClick to preview in Source. Double-click or drag to add this segment.");

        WireMomentHitInteractions(card, item, hit.TimestampSeconds, segStart, segEnd, isImage);
        return card;
    }

    private SelectableMediaBorder BuildSpokenRow(
        SpokenSearchHit hit,
        MediaEntryItem item,
        List<(Image Target, MediaEntryItem Item, double Seconds)> pendingThumbs)
    {
        var segStart = Math.Max(0, hit.StartSeconds);
        var segEnd = Math.Max(hit.EndSeconds, segStart + 1.5);
        if (item.DurationSeconds > 0)
            segEnd = Math.Min(item.DurationSeconds, segEnd);

        var grid = new Grid { ColumnSpacing = AppTheme.Spacing.Sm };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        var thumbHost = new Grid
        {
            Width = 76,
            Height = 44,
            Background = AppTheme.Background.BaseBrush,
            CornerRadius = AppTheme.CornerRadius.Xs,
            VerticalAlignment = VerticalAlignment.Top,
        };

        if (item.IsVisual)
        {
            var img = new Image { Stretch = Stretch.UniformToFill };
            thumbHost.Children.Add(img);
            if (TryGetCachedMomentThumb(item, segStart, out var cached))
                img.Source = cached;
            else
            {
                if (item.HasThumbnail) img.Source = item.Thumbnail;
                pendingThumbs.Add((img, item, segStart));
            }
        }
        else
        {
            thumbHost.Children.Add(new FluentIcon
            {
                Width = AppTheme.IconSize.SmMd,
                Height = AppTheme.IconSize.SmMd,
                Icon = Icons.Speaker2,
                Fill = AppTheme.Text.TertiaryBrush,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
            });
        }

        var copy = new StackPanel { Spacing = AppTheme.Spacing.Xxs, VerticalAlignment = VerticalAlignment.Center };
        copy.Children.Add(new TextBlock
        {
            Text = hit.Text,
            FontSize = AppTheme.FontSize.Sm,
            Foreground = AppTheme.Text.PrimaryBrush,
            TextWrapping = TextWrapping.WrapWholeWords,
            MaxLines = 3,
            TextTrimming = TextTrimming.CharacterEllipsis,
        });
        copy.Children.Add(new TextBlock
        {
            Text = $"{item.Name} \u00b7 {FormatCompactTime(segStart)}",
            FontSize = AppTheme.FontSize.Xs,
            Foreground = AppTheme.Text.TertiaryBrush,
            TextTrimming = TextTrimming.CharacterEllipsis,
            MaxLines = 1,
        });

        Grid.SetColumn(thumbHost, 0);
        Grid.SetColumn(copy, 1);
        grid.Children.Add(thumbHost);
        grid.Children.Add(copy);

        var row = new SelectableMediaBorder
        {
            Padding = AppTheme.Padding.SmMdSm,
            Background = AppTheme.Background.RaisedBrush,
            BorderBrush = AppTheme.Border.SubtleBrush,
            BorderThickness = new Thickness(AppTheme.BorderWidth.Thin),
            CornerRadius = AppTheme.CornerRadius.Sm,
            BackgroundTransition = new BrushTransition { Duration = Motion.Effective(Motion.Hover) },
            CanDrag = true,
            Child = grid,
        };
        row.PointerEntered += (_, _) => row.Background = AppTheme.Background.ProminentBrush;
        row.PointerExited += (_, _) => row.Background = AppTheme.Background.RaisedBrush;
        row.PointerCanceled += (_, _) => row.Background = AppTheme.Background.RaisedBrush;
        AutomationProperties.SetName(row, $"Spoken match in {item.Name} at {FormatCompactTime(segStart)}: {hit.Text}");
        ToolTipService.SetToolTip(row, $"{item.Name} · {FormatCompactRange(segStart, segEnd)}\nClick to preview in Source. Double-click or drag to add this segment.");

        WireMomentHitInteractions(row, item, segStart, segStart, segEnd, isImage: false);
        return row;
    }

    private void WireMomentHitInteractions(
        SelectableMediaBorder element,
        MediaEntryItem item,
        double previewSeconds,
        double segStart,
        double segEnd,
        bool isImage)
    {
        element.InvokeAction = () => OpenSourceAtSecondsRequested?.Invoke(this, new MediaSourceSeekRequest(item, previewSeconds));

        element.Tapped += (_, args) =>
        {
            args.Handled = true;
            OpenSourceAtSecondsRequested?.Invoke(this, new MediaSourceSeekRequest(item, previewSeconds));
        };

        element.DoubleTapped += (_, args) =>
        {
            args.Handled = true;
            if (isImage)
                InsertAtPlayheadRequested?.Invoke(this, item);
            else
                InsertSegmentAtPlayheadRequested?.Invoke(this, new MediaSegmentInsertRequest(item, segStart, segEnd));
        };

        element.DragStarting += (_, args) =>
        {
            args.Data.Properties[MediaRefDragKey] = item.Id;
            if (!isImage && segEnd > segStart)
            {
                args.Data.Properties[MediaSegmentStartDragKey] = segStart;
                args.Data.Properties[MediaSegmentEndDragKey] = segEnd;
            }
            args.Data.RequestedOperation = DataPackageOperation.Copy;
        };

        element.RightTapped += (_, args) =>
        {
            args.Handled = true;
            var menu = new MenuFlyout { ShouldConstrainToRootBounds = true };
            WindowPopout.SetConstrainContextMenu(menu, true);

            var openSrc = new MenuFlyoutItem
            {
                Text = isImage ? "Open in Source monitor" : $"Open in Source at {FormatCompactTime(previewSeconds)}",
            };
            openSrc.Click += (_, _) => OpenSourceAtSecondsRequested?.Invoke(this, new MediaSourceSeekRequest(item, previewSeconds));
            menu.Items.Add(openSrc);

            var insertSeg = new MenuFlyoutItem
            {
                Text = isImage ? "Add to timeline at playhead" : $"Insert segment ({FormatCompactRange(segStart, segEnd)}) at playhead",
            };
            insertSeg.Click += (_, _) =>
            {
                if (isImage) InsertAtPlayheadRequested?.Invoke(this, item);
                else InsertSegmentAtPlayheadRequested?.Invoke(this, new MediaSegmentInsertRequest(item, segStart, segEnd));
            };
            menu.Items.Add(insertSeg);

            if (IsVideoMedia(item) && !item.IsOffline && !item.IsBlocked)
            {
                menu.Items.Add(new MenuFlyoutSeparator());
                var matchSimilar = new MenuFlyoutItem { Text = "Find frames like this\u2026" };
                matchSimilar.Click += (_, _) => _ = RunMediaMomentDetectionAtTimestampAsync(item, previewSeconds);
                menu.Items.Add(matchSimilar);
            }

            WindowPopout.ShowContextMenuAt(menu, element, args.GetPosition(element));
        };
    }

    private bool TryGetCachedMomentThumb(MediaEntryItem item, double seconds, out ImageSource? image)
    {
        image = null;
        if (string.IsNullOrEmpty(item.SourcePath)) return false;
        var key = (item.Id, item.SourcePath, (int)Math.Round(Math.Max(0, seconds) * 10.0));
        return _momentThumbCache.TryGetValue(key, out image);
    }

    private async Task LoadMomentThumbnailsAsync(
        IReadOnlyList<(Image Target, MediaEntryItem Item, double Seconds)> requests,
        int generation)
    {
        var decoder = new FfmpegFrameSource();
        foreach (var (target, item, seconds) in requests)
        {
            if (generation != _momentThumbGeneration) return;
            if (string.IsNullOrEmpty(item.SourcePath) || !File.Exists(item.SourcePath)) continue;
            var key = (item.Id, item.SourcePath, (int)Math.Round(Math.Max(0, seconds) * 10.0));
            if (_momentThumbCache.TryGetValue(key, out var existing))
            {
                target.Source = existing;
                continue;
            }

            try
            {
                var frame = await Task.Run(
                    () => decoder.GetPreviewFrameAsync(item.SourcePath, Math.Max(0, seconds), MomentThumbMaxDimension))
                    .ConfigureAwait(true);
                using (frame)
                {
                    if (generation != _momentThumbGeneration) return;
                    var bgra = new byte[checked(frame.Width * frame.Height * 4)];
                    var written = CaptionPreview.ToPremultipliedBgra(frame, bgra);
                    var bitmap = new WriteableBitmap(frame.Width, frame.Height);
                    using (var stream = bitmap.PixelBuffer.AsStream())
                        stream.Write(bgra, 0, Math.Min(written, (int)bitmap.PixelBuffer.Capacity));
                    bitmap.Invalidate();
                    _momentThumbCache[key] = bitmap;
                    target.Source = bitmap;
                }
            }
            catch
            {
                // Leave fallback clip thumbnail in place.
            }
        }
    }

    private static string FormatCompactTime(double seconds)
    {
        var total = Math.Max(0, (int)Math.Round(seconds));
        return total >= 3600
            ? $"{total / 3600}:{total % 3600 / 60:00}:{total % 60:00}"
            : $"{total / 60}:{total % 60:00}";
    }

    private static string FormatCompactRange(double startSeconds, double endSeconds)
    {
        var start = FormatCompactTime(startSeconds);
        var end = FormatCompactTime(Math.Max(endSeconds, startSeconds));
        return string.Equals(start, end, StringComparison.Ordinal) ? start : $"{start}\u2013{end}";
    }

    private void UpdateMediaStatusLineForIndexing()
    {
        if (MediaSearchStatus is null || _mediaDeepSearchRefs is not null || _mediaFilter.HasAnyFilter || !string.IsNullOrWhiteSpace(_mediaLiveSearchText))
            return;

        var baseCount = MediaLibraryScope.CountLabel(_visibleSubfolders.Count, _workspaceMediaItems.Count);
        MediaSearchStatus.Text = _backgroundIndexing.State switch
        {
            LibraryIndexingState.Indexing when _backgroundIndexing.TotalAssets > 0 =>
                $"{baseCount} \u00b7 Indexing {_backgroundIndexing.CompletedAssets + 1}/{_backgroundIndexing.TotalAssets}\u2026",
            LibraryIndexingState.Paused when _backgroundIndexing.TotalAssets > 0 =>
                $"{baseCount} \u00b7 Indexing paused",
            _ => baseCount,
        };
    }

    private sealed record MediaSearchResult(
        bool Ok,
        IReadOnlyList<string> OrderedMediaRefs,
        IReadOnlyList<VisualMomentSearchHit> Moments,
        IReadOnlyList<SpokenSearchHit> Spoken,
        string? IndexMode,
        string Message)
    {
        public static MediaSearchResult Success(
            IReadOnlyList<string> refs,
            IReadOnlyList<VisualMomentSearchHit> moments,
            IReadOnlyList<SpokenSearchHit> spoken,
            string? indexMode,
            string message)
            => new(true, refs, moments, spoken, indexMode, message);

        public static MediaSearchResult Failure(string message) => new(false, [], [], [], null, message);
    }
}
