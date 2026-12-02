using Temno.Core.Models;
using Temno.Core.Session;

namespace Temno.Core.Ui;

/// <summary>One clip placement referencing a library asset across any timeline in the project.</summary>
public sealed record MediaClipUsage(
    string TimelineId,
    string TimelineName,
    string TrackId,
    string TrackLabel,
    string ClipId,
    int StartFrame,
    int DurationFrames,
    FrameRate Rate,
    bool DropFrame);

/// <summary>Filter criteria for the Media Library panel (WP-459 D-5).</summary>
public sealed record MediaLibraryFilter(
    IReadOnlySet<ClipType>? Types = null,
    bool AiGeneratedOnly = false,
    bool InTimelineOnly = false,
    bool UnusedOnly = false,
    bool OfflineOnly = false,
    string? ColorLabel = null,
    string SearchText = "")
{
    public static MediaLibraryFilter Empty { get; } = new();

    public bool HasActiveFacetFilters =>
        (Types is { Count: > 0 })
        || AiGeneratedOnly
        || InTimelineOnly
        || UnusedOnly
        || OfflineOnly
        || !string.IsNullOrWhiteSpace(ColorLabel);

    public bool HasSearchText => !string.IsNullOrWhiteSpace(SearchText);

    public bool HasAnyFilter => HasActiveFacetFilters || HasSearchText;
}

/// <summary>Counts for each Filter flyout option, computed against the project inventory.</summary>
public sealed record MediaFilterCounts(
    int Video,
    int Audio,
    int Image,
    int Subtitle,
    int AiGenerated,
    int InTimeline,
    int Unused,
    int Offline);

/// <summary>Evaluated per-entry metadata derived from the live session (never cached across edits).</summary>
public sealed record MediaLibraryItemSnapshot(
    MediaManifestEntry Entry,
    string DisplayName,
    string? FolderPath,
    int ManifestOrder,
    DateTimeOffset? DateAdded,
    bool IsAiGenerated,
    bool IsOffline,
    bool IsBlocked,
    bool IsPendingGeneration,
    string? ResolvedPath,
    IReadOnlyList<MediaClipUsage> Usages,
    IReadOnlyList<string> MatchedTags)
{
    public int UsageCount => Usages.Count;
    public bool IsInTimeline => Usages.Count > 0;
}

/// <summary>Complete deterministic result of querying the project's media library.</summary>
public sealed record MediaLibraryQueryResult(
    IReadOnlyList<MediaLibraryItemSnapshot> Items,
    MediaFilterCounts Counts,
    int TotalProjectMediaCount,
    bool IsFilteredAcrossProject);

/// <summary>
/// WinUI-free query engine for the Media Library panel: timeline usage counts, Date Added
/// derivation, offline status, live filename/tag search, facet filtering, and sorting (WP-459).
/// </summary>
public static class MediaLibraryQuery
{
    public static IReadOnlyDictionary<string, IReadOnlyList<MediaClipUsage>> BuildTimelineUsageMap(ProjectSession session)
    {
        ArgumentNullException.ThrowIfNull(session);
        var map = new Dictionary<string, List<MediaClipUsage>>(StringComparer.Ordinal);
        foreach (var timeline in session.ProjectFile.Timelines)
        {
            var trackTypes = new ClipType[timeline.Tracks.Count];
            for (var i = 0; i < trackTypes.Length; i++)
                trackTypes[i] = timeline.Tracks[i].Type;

            for (var ti = 0; ti < timeline.Tracks.Count; ti++)
            {
                var track = timeline.Tracks[ti];
                var trackLabel = TrackLabels.LabelFor(trackTypes, ti);

                foreach (var clip in track.Clips)
                {
                    if (string.IsNullOrWhiteSpace(clip.MediaRef))
                        continue;
                    if (!map.TryGetValue(clip.MediaRef, out var list))
                    {
                        list = [];
                        map[clip.MediaRef] = list;
                    }
                    list.Add(new MediaClipUsage(
                        timeline.Id,
                        string.IsNullOrWhiteSpace(timeline.Name) ? "Timeline" : timeline.Name,
                        track.Id,
                        trackLabel,
                        clip.Id,
                        clip.StartFrame,
                        clip.DurationFrames,
                        timeline.Rate,
                        timeline.UsesDropFrame));
                }
            }
        }

        foreach (var list in map.Values)
        {
            list.Sort(static (a, b) =>
            {
                var tlCmp = StringComparer.Ordinal.Compare(a.TimelineName, b.TimelineName);
                return tlCmp != 0 ? tlCmp : a.StartFrame.CompareTo(b.StartFrame);
            });
        }

        return map.ToDictionary(kv => kv.Key, kv => (IReadOnlyList<MediaClipUsage>)kv.Value, StringComparer.Ordinal);
    }

    public static bool IsFileNotExpectedYet(string? generationStatus)
    {
        if (string.IsNullOrEmpty(generationStatus)) return false;
        return generationStatus is "preparing" or "generating" or "downloading"
            || generationStatus.StartsWith("failed:", StringComparison.Ordinal);
    }

    public static bool IsNetworkPath(string path)
        => path.StartsWith(@"\\", StringComparison.Ordinal) || path.StartsWith("//", StringComparison.Ordinal);

    /// <summary>
    /// Provably offline under the exact same truth rules as <see cref="InspectorProjectSummary"/>
    /// (DESIGN.md §8: counts and row badges never disagree).
    /// </summary>
    public static bool IsEntryOffline(ProjectSession session, MediaManifestEntry entry, out string? resolvedPath, out bool isBlocked)
    {
        resolvedPath = null;
        isBlocked = session.Resolver.IsBlocked(entry);
        if (IsFileNotExpectedYet(entry.GenerationStatus))
            return false;

        try
        {
            resolvedPath = session.Resolver.ResolvePath(entry);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return !string.IsNullOrEmpty(session.PackagePath);
        }

        if (resolvedPath is null)
            return !string.IsNullOrEmpty(session.PackagePath) || entry.Source is MediaSource.ExternalSource;

        if (IsNetworkPath(resolvedPath))
            return false;

        try
        {
            return !File.Exists(resolvedPath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return !string.IsNullOrEmpty(session.PackagePath);
        }
    }

    /// <summary>
    /// Derives Date Added per WP-459 D-2: <c>GenerationInput.CreatedAt</c> → <c>ImportInput.CreatedAt</c>
    /// → local file mtime → null (falls back to manifest index order when sorting).
    /// </summary>
    public static DateTimeOffset? DeriveDateAdded(MediaManifestEntry entry, string? resolvedPath, bool probeFileMtime = true)
    {
        if (entry.GenerationInput?.CreatedAt is { } genAt)
            return genAt;
        if (entry.ImportInput?.CreatedAt is { } impAt)
            return impAt;
        if (probeFileMtime && !string.IsNullOrEmpty(resolvedPath) && !IsNetworkPath(resolvedPath))
        {
            try
            {
                if (File.Exists(resolvedPath))
                    return new DateTimeOffset(File.GetLastWriteTimeUtc(resolvedPath), TimeSpan.Zero);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
            {
            }
        }
        return null;
    }

    public static MediaLibraryQueryResult Execute(
        ProjectSession session,
        string? currentFolderId,
        MediaLibraryViewState viewState,
        MediaLibraryFilter? filter = null,
        bool probeFileMtime = true)
    {
        ArgumentNullException.ThrowIfNull(session);
        filter ??= MediaLibraryFilter.Empty;

        var usagesByMedia = BuildTimelineUsageMap(session);
        var entries = session.Manifest.Entries;
        var snapshots = new List<MediaLibraryItemSnapshot>(entries.Count);

        var videoCount = 0;
        var audioCount = 0;
        var imageCount = 0;
        var subtitleCount = 0;
        var aiCount = 0;
        var inTimelineCount = 0;
        var unusedCount = 0;
        var offlineCount = 0;

        for (var i = 0; i < entries.Count; i++)
        {
            var entry = entries[i];
            var displayName = string.IsNullOrWhiteSpace(entry.Name) ? entry.Id : entry.Name;
            var folderPath = MediaLibraryCommands.FolderPathString(session.Manifest, entry.FolderId);
            var isAi = entry.GenerationInput is not null;
            var isPending = IsFileNotExpectedYet(entry.GenerationStatus);
            var isOffline = IsEntryOffline(session, entry, out var resolvedPath, out var isBlocked);
            var usages = usagesByMedia.TryGetValue(entry.Id, out var u) ? u : [];
            var dateAdded = DeriveDateAdded(entry, resolvedPath, probeFileMtime);

            switch (entry.Type)
            {
                case ClipType.video: videoCount++; break;
                case ClipType.audio: audioCount++; break;
                case ClipType.image: imageCount++; break;
                case ClipType.subtitle: subtitleCount++; break;
            }
            if (isAi) aiCount++;
            if (usages.Count > 0) inTimelineCount++;
            else unusedCount++;
            if (isOffline) offlineCount++;

            snapshots.Add(new MediaLibraryItemSnapshot(
                entry,
                displayName,
                folderPath,
                i,
                dateAdded,
                isAi,
                isOffline,
                isBlocked,
                isPending,
                resolvedPath,
                usages,
                []));
        }

        var counts = new MediaFilterCounts(
            videoCount, audioCount, imageCount, subtitleCount,
            aiCount, inTimelineCount, unusedCount, offlineCount);

        var filterAcrossProject = filter.HasAnyFilter;
        IReadOnlyCollection<string?>? visibleFolders = null;
        if (!filterAcrossProject)
        {
            visibleFolders = MediaLibraryScope.VisibleFolderIds(
                session.Manifest.Folders, currentFolderId, viewState.Mode);
        }

        var search = (filter.SearchText ?? "").Trim();
        var filtered = new List<MediaLibraryItemSnapshot>(snapshots.Count);

        foreach (var item in snapshots)
        {
            if (!filterAcrossProject && visibleFolders is not null
                && !MediaLibraryScope.ItemIsVisible(item.Entry.FolderId, visibleFolders, viewState.Mode))
            {
                continue;
            }

            if (filter.Types is { Count: > 0 } && !filter.Types.Contains(item.Entry.Type))
                continue;

            if (filter.AiGeneratedOnly && !item.IsAiGenerated)
                continue;

            if (filter.InTimelineOnly && !item.IsInTimeline)
                continue;

            if (filter.UnusedOnly && item.IsInTimeline)
                continue;

            if (filter.OfflineOnly && !item.IsOffline)
                continue;

            if (!string.IsNullOrWhiteSpace(filter.ColorLabel))
            {
                var labelFilter = filter.ColorLabel.Trim();
                if (string.Equals(labelFilter, MediaLabelPalette.NoneFilterToken, StringComparison.OrdinalIgnoreCase))
                {
                    if (!string.IsNullOrWhiteSpace(item.Entry.ColorLabel))
                        continue;
                }
                else
                {
                    var normalizedItem = MediaLabelPalette.Find(item.Entry.ColorLabel)?.Id;
                    var normalizedFilter = MediaLabelPalette.Find(labelFilter)?.Id ?? labelFilter;
                    if (!string.Equals(normalizedItem, normalizedFilter, StringComparison.OrdinalIgnoreCase))
                        continue;
                }
            }

            var matchedTags = Array.Empty<string>();
            if (search.Length > 0)
            {
                var nameMatch = item.DisplayName.Contains(search, StringComparison.CurrentCultureIgnoreCase);
                List<string>? tagMatches = null;
                if (item.Entry.Tags is { Count: > 0 } tags)
                {
                    foreach (var tag in tags)
                    {
                        if (tag.Contains(search, StringComparison.CurrentCultureIgnoreCase))
                        {
                            tagMatches ??= [];
                            tagMatches.Add(tag);
                        }
                    }
                }
                if (!nameMatch && tagMatches is null)
                    continue;
                if (tagMatches is not null)
                    matchedTags = tagMatches.ToArray();
            }

            filtered.Add(matchedTags.Length > 0 ? item with { MatchedTags = matchedTags } : item);
        }

        SortInPlace(filtered, viewState.SortField, viewState.SortAscending);

        return new MediaLibraryQueryResult(
            filtered,
            counts,
            entries.Count,
            filterAcrossProject);
    }

    public static void SortInPlace(
        List<MediaLibraryItemSnapshot> items,
        MediaLibrarySortField field,
        bool ascending)
    {
        var sign = ascending ? 1 : -1;
        items.Sort((a, b) =>
        {
            var cmp = field switch
            {
                MediaLibrarySortField.DateAdded => CompareDateAdded(a, b),
                MediaLibrarySortField.Duration => a.Entry.Duration.CompareTo(b.Entry.Duration),
                MediaLibrarySortField.Type => StringComparer.OrdinalIgnoreCase.Compare(
                    a.Entry.Type.ToString(), b.Entry.Type.ToString()),
                MediaLibrarySortField.InTimeline => a.UsageCount.CompareTo(b.UsageCount),
                _ => StringComparer.CurrentCultureIgnoreCase.Compare(a.DisplayName, b.DisplayName),
            };
            if (cmp != 0)
                return cmp * sign;
            var nameTie = StringComparer.CurrentCultureIgnoreCase.Compare(a.DisplayName, b.DisplayName);
            if (nameTie != 0)
                return nameTie;
            return a.ManifestOrder.CompareTo(b.ManifestOrder);
        });
    }

    private static int CompareDateAdded(MediaLibraryItemSnapshot a, MediaLibraryItemSnapshot b)
    {
        if (a.DateAdded.HasValue && b.DateAdded.HasValue)
        {
            var cmp = a.DateAdded.Value.CompareTo(b.DateAdded.Value);
            if (cmp != 0) return cmp;
        }
        else if (a.DateAdded.HasValue != b.DateAdded.HasValue)
        {
            return a.DateAdded.HasValue ? 1 : -1;
        }
        return a.ManifestOrder.CompareTo(b.ManifestOrder);
    }
}
