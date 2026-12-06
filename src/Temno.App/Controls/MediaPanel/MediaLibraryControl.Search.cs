using System.Text.Json.Nodes;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Temno.App.Services;
using Temno.Core.Ui;
using Temno.Mcp;
using Temno.Media.Search;

namespace Temno.App.Controls.MediaPanel;

public sealed partial class MediaLibraryControl
{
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
}
