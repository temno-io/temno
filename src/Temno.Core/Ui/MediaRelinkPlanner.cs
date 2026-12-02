using Temno.Core.IO;
using Temno.Core.Models;
using Temno.Core.Project;
using Temno.Core.Session;

namespace Temno.Core.Ui;

/// <summary>Candidate target file for relinking an offline media entry (WP-459 D-4).</summary>
public sealed record RelinkCandidate(
    string FullPath,
    string? ProjectRelativePath,
    bool IsPortable,
    long FileSizeBytes,
    int? Width,
    int? Height,
    string SourceKind,
    string Reason,
    string SuggestedDisplayName);

/// <summary>One offline manifest entry shown in the Relink Offline Media dialog.</summary>
public sealed record OfflineMediaEntry(
    string MediaRef,
    string Name,
    ClipType Type,
    string MissingDisplayPath,
    string ExpectedFileName,
    bool IsProjectSource,
    bool IsBlocked,
    int TimelineClipCount,
    int? SourceWidth,
    int? SourceHeight,
    RelinkCandidate? SuggestedMatch);

/// <summary>
/// WinUI-free offline media discovery, portable package-media candidate matching, recursive folder
/// matching, and sibling auto-matching (WP-459 D-3/D-4).
/// </summary>
public static class MediaRelinkPlanner
{
    public delegate (int? Width, int? Height) DimensionProbe(string filePath, ClipType type);

    /// <summary>
    /// Strict check for whether <paramref name="absolutePath"/> resides inside
    /// <c>&lt;packagePath&gt;/media/</c> with no traversal or reparse-point escape.
    /// </summary>
    public static bool TryGetPackageMediaRelativePath(
        string? packagePath,
        string absolutePath,
        out string relativePath)
    {
        relativePath = "";
        if (string.IsNullOrWhiteSpace(packagePath) || string.IsNullOrWhiteSpace(absolutePath))
            return false;

        try
        {
            var packageRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(packagePath));
            var mediaRoot = Path.Combine(packageRoot, ProjectConstants.MediaDirectoryName);
            var fullTarget = Path.GetFullPath(absolutePath);
            var comparison = OperatingSystem.IsWindows()
                ? StringComparison.OrdinalIgnoreCase
                : StringComparison.Ordinal;

            var mediaPrefix = mediaRoot + Path.DirectorySeparatorChar;
            if (!fullTarget.StartsWith(mediaPrefix, comparison))
                return false;

            var rel = Path.GetRelativePath(packageRoot, fullTarget).Replace('\\', '/');
            var resolved = MediaResolver.ResolveProjectPath(packageRoot, rel);
            if (resolved is null || !string.Equals(resolved, fullTarget, comparison))
                return false;

            relativePath = rel;
            return true;
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException
                                     or IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>
    /// Lists every provably offline entry in <paramref name="session"/>, putting
    /// <paramref name="focusMediaRef"/> first when present, and attaching unreferenced compatible
    /// package-media suggestions for user confirmation.
    /// </summary>
    public static IReadOnlyList<OfflineMediaEntry> FindOfflineEntries(
        ProjectSession session,
        string? focusMediaRef = null,
        DimensionProbe? dimensionProbe = null)
    {
        ArgumentNullException.ThrowIfNull(session);
        var usages = MediaLibraryQuery.BuildTimelineUsageMap(session);
        var rawOffline = new List<(MediaManifestEntry Entry, bool IsBlocked)>();

        foreach (var entry in session.Manifest.Entries)
        {
            if (!MediaLibraryQuery.IsEntryOffline(session, entry, out _, out var isBlocked))
                continue;
            rawOffline.Add((entry, isBlocked));
        }

        if (rawOffline.Count == 0)
            return [];

        if (!string.IsNullOrWhiteSpace(focusMediaRef))
        {
            var idx = rawOffline.FindIndex(x => string.Equals(x.Entry.Id, focusMediaRef, StringComparison.Ordinal));
            if (idx > 0)
            {
                var focused = rawOffline[idx];
                rawOffline.RemoveAt(idx);
                rawOffline.Insert(0, focused);
            }
        }

        var suggestions = SuggestPackageMatches(session, rawOffline.Select(x => x.Entry).ToList(), dimensionProbe);
        var results = new List<OfflineMediaEntry>(rawOffline.Count);
        foreach (var (entry, isBlocked) in rawOffline)
        {
            var clipCount = usages.TryGetValue(entry.Id, out var list) ? list.Count : 0;
            var (missingDisplay, expectedFileName, isProjectSource) = DescribeMissingSource(entry);
            suggestions.TryGetValue(entry.Id, out var suggested);
            results.Add(new OfflineMediaEntry(
                entry.Id,
                string.IsNullOrWhiteSpace(entry.Name) ? entry.Id : entry.Name,
                entry.Type,
                missingDisplay,
                expectedFileName,
                isProjectSource,
                isBlocked,
                clipCount,
                entry.SourceWidth,
                entry.SourceHeight,
                suggested));
        }

        return results;
    }

    /// <summary>
    /// Suggests unreferenced compatible files inside <c>&lt;package&gt;/media/</c> for offline
    /// entries (e.g. a package file renamed on disk like <c>media/gen-9FEA3B16.png</c> →
    /// <c>media/keroro-upscaled.png</c>). Never mutates the session; requires user confirmation.
    /// </summary>
    public static Dictionary<string, RelinkCandidate> SuggestPackageMatches(
        ProjectSession session,
        IReadOnlyList<MediaManifestEntry> offlineEntries,
        DimensionProbe? dimensionProbe = null)
    {
        var result = new Dictionary<string, RelinkCandidate>(StringComparer.Ordinal);
        if (offlineEntries.Count == 0 || string.IsNullOrWhiteSpace(session.PackagePath))
            return result;

        var unreferenced = EnumerateUnreferencedPackageMedia(session);
        if (unreferenced.Count == 0)
            return result;

        var usedCandidates = new HashSet<string>(
            OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);

        // Score every compatible (offline entry, unreferenced file) pair and assign best unique pairs.
        var scoredPairs = new List<(int Score, MediaManifestEntry Entry, PackageMediaFile File, int? W, int? H, string Reason)>();
        var probedDims = new Dictionary<string, (int? W, int? H)>(
            OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);

        foreach (var entry in offlineEntries)
        {
            var expectedExt = Path.GetExtension(ExpectedFileNameFor(entry));
            var compatibleCount = 0;
            foreach (var file in unreferenced)
            {
                if (file.Type == entry.Type) compatibleCount++;
            }

            foreach (var file in unreferenced)
            {
                if (file.Type != entry.Type)
                    continue;

                var score = 10;
                var reasons = new List<string>();

                var extMatches = !string.IsNullOrEmpty(expectedExt)
                    && string.Equals(file.Extension, expectedExt, StringComparison.OrdinalIgnoreCase);
                if (extMatches)
                    score += 20;

                if (entry.Source is MediaSource.ProjectSource)
                    score += 15;

                int? w = null;
                int? h = null;
                if (dimensionProbe is not null && entry.Type is ClipType.image or ClipType.video)
                {
                    if (!probedDims.TryGetValue(file.FullPath, out var dims))
                    {
                        try { dims = dimensionProbe(file.FullPath, file.Type); }
                        catch { dims = (null, null); }
                        probedDims[file.FullPath] = dims;
                    }
                    (w, h) = dims;
                }

                var sizeMatch = w.HasValue && h.HasValue
                    && entry.SourceWidth == w && entry.SourceHeight == h;
                if (sizeMatch)
                {
                    score += 40;
                    reasons.Add("same type and size as the missing file");
                }
                else if (compatibleCount == 1)
                {
                    score += 25;
                    reasons.Add("unreferenced file of the same type in the project folder");
                }
                else if (extMatches)
                {
                    reasons.Add($"same {file.Extension.TrimStart('.').ToUpperInvariant()} type in the project folder");
                }
                else
                {
                    reasons.Add("unreferenced compatible file in the project folder");
                }

                // Exact filename match inside package/media/ always wins.
                if (string.Equals(Path.GetFileName(file.FullPath), ExpectedFileNameFor(entry), StringComparison.OrdinalIgnoreCase))
                {
                    score += 100;
                    reasons.Insert(0, "same file name in the project folder");
                }

                scoredPairs.Add((score, entry, file, w, h, reasons[0]));
            }
        }

        scoredPairs.Sort((a, b) =>
        {
            var scoreCmp = b.Score.CompareTo(a.Score);
            if (scoreCmp != 0) return scoreCmp;
            return StringComparer.OrdinalIgnoreCase.Compare(a.File.RelativePath, b.File.RelativePath);
        });

        foreach (var (_, entry, file, w, h, reason) in scoredPairs)
        {
            if (result.ContainsKey(entry.Id) || !usedCandidates.Add(file.FullPath))
                continue;
            result[entry.Id] = BuildCandidate(
                session.PackagePath,
                file.FullPath,
                file.Type,
                sourceKind: "suggested",
                reason: reason,
                width: w,
                height: h);
        }

        return result;
    }

    /// <summary>
    /// Recursively indexes regular files under <paramref name="folderPath"/> (skipping reparse-point
    /// directories) and matches missing entries by case-insensitive filename and compatible <see cref="ClipType"/>.
    /// </summary>
    public static Dictionary<string, RelinkCandidate> PlanFolderRelink(
        string? packagePath,
        IReadOnlyList<OfflineMediaEntry> offlineEntries,
        string folderPath,
        DimensionProbe? dimensionProbe = null)
    {
        var matches = new Dictionary<string, RelinkCandidate>(StringComparer.Ordinal);
        if (offlineEntries.Count == 0 || string.IsNullOrWhiteSpace(folderPath) || !Directory.Exists(folderPath))
            return matches;

        var fileIndex = BuildRecursiveFileIndex(folderPath);
        foreach (var entry in offlineEntries)
        {
            if (string.IsNullOrWhiteSpace(entry.ExpectedFileName))
                continue;
            if (!fileIndex.TryGetValue(entry.ExpectedFileName, out var foundPath))
                continue;
            if (!IsCompatibleFile(foundPath, entry.Type))
                continue;

            int? w = null;
            int? h = null;
            if (dimensionProbe is not null && entry.Type is ClipType.image or ClipType.video)
            {
                try { (w, h) = dimensionProbe(foundPath, entry.Type); }
                catch { }
            }

            matches[entry.MediaRef] = BuildCandidate(
                packagePath,
                foundPath,
                entry.Type,
                sourceKind: "folder",
                reason: "matched by name in selected folder",
                width: w,
                height: h);
        }

        return matches;
    }

    /// <summary>
    /// Returns true if <paramref name="fullPath"/> or any ancestor directory is a reparse point / symlink
    /// redirecting to a different resolved path (WP-399). Automatic relink matchers skip redirected paths
    /// before probing so unapproved link targets are never read or granted silently.
    /// </summary>
    public static bool IsRedirectedPath(string fullPath, out string? resolvedTarget)
    {
        resolvedTarget = null;
        if (string.IsNullOrWhiteSpace(fullPath))
            return true;
        try
        {
            var normalized = Path.TrimEndingDirectorySeparator(Path.GetFullPath(fullPath));
            if ((File.GetAttributes(normalized) & FileAttributes.ReparsePoint) != 0)
            {
                try { resolvedTarget = PathContainment.Resolve(normalized); }
                catch { }
                return true;
            }

            var resolved = Path.TrimEndingDirectorySeparator(PathContainment.Resolve(normalized));
            if (!ExternalMediaGrants.PathComparer.Equals(normalized, resolved))
            {
                resolvedTarget = resolved;
                return true;
            }
            return false;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return true;
        }
    }

    /// <summary>
    /// After the user locates one file manually, checks its sibling directory for other still-missing
    /// offline entries matching by filename and compatible <see cref="ClipType"/>.
    /// Skips redirected directories and reparse-point files before probing (WP-399).
    /// </summary>
    public static Dictionary<string, RelinkCandidate> MatchSiblings(
        string? packagePath,
        IReadOnlyList<OfflineMediaEntry> stillMissing,
        string locatedFilePath,
        DimensionProbe? dimensionProbe = null)
    {
        var matches = new Dictionary<string, RelinkCandidate>(StringComparer.Ordinal);
        var dir = Path.GetDirectoryName(locatedFilePath);
        if (stillMissing.Count == 0 || string.IsNullOrWhiteSpace(dir) || !Directory.Exists(dir))
            return matches;
        if (IsRedirectedPath(dir, out _))
            return matches;

        var siblings = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            foreach (var file in Directory.EnumerateFiles(dir))
            {
                if (IsRedirectedPath(file, out _))
                    continue;
                var name = Path.GetFileName(file);
                if (!siblings.ContainsKey(name))
                    siblings[name] = file;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return matches;
        }

        foreach (var entry in stillMissing)
        {
            if (string.IsNullOrWhiteSpace(entry.ExpectedFileName))
                continue;
            if (!siblings.TryGetValue(entry.ExpectedFileName, out var siblingPath))
                continue;
            if (!IsCompatibleFile(siblingPath, entry.Type))
                continue;

            int? w = null;
            int? h = null;
            if (dimensionProbe is not null && entry.Type is ClipType.image or ClipType.video)
            {
                try { (w, h) = dimensionProbe(siblingPath, entry.Type); }
                catch { }
            }

            matches[entry.MediaRef] = BuildCandidate(
                packagePath,
                siblingPath,
                entry.Type,
                sourceKind: "sibling",
                reason: "found beside located file",
                width: w,
                height: h);
        }

        return matches;
    }

    public static RelinkCandidate BuildCandidate(
        string? packagePath,
        string fullPath,
        ClipType type,
        string sourceKind,
        string reason,
        int? width = null,
        int? height = null)
    {
        var normalized = Path.GetFullPath(fullPath);
        var isPortable = TryGetPackageMediaRelativePath(packagePath, normalized, out var relativePath);
        long size = 0;
        try
        {
            if (File.Exists(normalized))
                size = new FileInfo(normalized).Length;
        }
        catch
        {
        }

        var stem = Path.GetFileNameWithoutExtension(normalized);
        if (string.IsNullOrWhiteSpace(stem))
            stem = Path.GetFileName(normalized);

        return new RelinkCandidate(
            normalized,
            isPortable ? relativePath : null,
            isPortable,
            size,
            width,
            height,
            sourceKind,
            reason,
            stem);
    }

    public static bool IsCompatibleFile(string filePath, ClipType expectedType)
    {
        var ext = Path.GetExtension(filePath);
        return MediaLibraryCommands.TryGetTypeFromExtension(ext, out var actualType)
            && actualType == expectedType;
    }

    public static string FormatFileSize(long bytes)
    {
        if (bytes < 1024) return $"{bytes} B";
        if (bytes < 1024 * 1024) return $"{bytes / 1024.0:0.#} KB";
        if (bytes < 1024L * 1024 * 1024) return $"{bytes / (1024.0 * 1024.0):0.#} MB";
        return $"{bytes / (1024.0 * 1024.0 * 1024.0):0.##} GB";
    }

    public static string FormatShortDisplayPath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return "—";
        var normalized = path.Replace('/', Path.DirectorySeparatorChar).Replace('\\', Path.DirectorySeparatorChar);
        var file = Path.GetFileName(normalized);
        var dir = Path.GetDirectoryName(normalized);
        var parent = string.IsNullOrEmpty(dir) ? "" : Path.GetFileName(dir.TrimEnd(Path.DirectorySeparatorChar));
        if (string.IsNullOrEmpty(parent)) return file;
        return $"{parent}{Path.DirectorySeparatorChar}{file}";
    }

    private sealed record PackageMediaFile(string FullPath, string RelativePath, string Extension, ClipType Type);

    private static List<PackageMediaFile> EnumerateUnreferencedPackageMedia(ProjectSession session)
    {
        var results = new List<PackageMediaFile>();
        if (string.IsNullOrWhiteSpace(session.PackagePath))
            return results;

        var packageRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(session.PackagePath));
        var mediaDir = Path.Combine(packageRoot, ProjectConstants.MediaDirectoryName);
        if (!Directory.Exists(mediaDir))
            return results;

        try
        {
            if ((File.GetAttributes(mediaDir) & FileAttributes.ReparsePoint) != 0)
                return results;
        }
        catch
        {
            return results;
        }

        var comparison = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
        var referencedPaths = new HashSet<string>(comparison);
        foreach (var entry in session.Manifest.Entries)
        {
            if (entry.Source is MediaSource.ProjectSource proj)
            {
                var resolved = MediaResolver.ResolveProjectPath(packageRoot, proj.RelativePath);
                if (resolved is not null)
                    referencedPaths.Add(resolved);
            }
            else if (entry.Source is MediaSource.ExternalSource ext && !string.IsNullOrWhiteSpace(ext.AbsolutePath))
            {
                try { referencedPaths.Add(Path.GetFullPath(ext.AbsolutePath)); }
                catch { }
            }
        }

        var pendingDirs = new Queue<string>();
        pendingDirs.Enqueue(mediaDir);
        while (pendingDirs.Count > 0)
        {
            var dir = pendingDirs.Dequeue();
            IEnumerable<string> files;
            try { files = Directory.EnumerateFiles(dir); }
            catch { continue; }

            foreach (var file in files)
            {
                if (Path.GetFileName(file).StartsWith('.'))
                    continue;
                if (IsRedirectedPath(file, out _))
                    continue;
                if (!TryGetPackageMediaRelativePath(packageRoot, file, out var rel))
                    continue;
                if (referencedPaths.Contains(Path.GetFullPath(file)))
                    continue;
                var ext = Path.GetExtension(file).ToLowerInvariant();
                if (!MediaLibraryCommands.TryGetTypeFromExtension(ext, out var type))
                    continue;
                results.Add(new PackageMediaFile(Path.GetFullPath(file), rel, ext, type));
            }

            IEnumerable<string> subdirs;
            try { subdirs = Directory.EnumerateDirectories(dir); }
            catch { continue; }
            foreach (var sub in subdirs)
            {
                try
                {
                    if ((File.GetAttributes(sub) & FileAttributes.ReparsePoint) == 0)
                        pendingDirs.Enqueue(sub);
                }
                catch { }
            }
        }

        return results;
    }

    private static Dictionary<string, string> BuildRecursiveFileIndex(string rootFolder)
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var fullRoot = Path.GetFullPath(rootFolder);
        if (IsRedirectedPath(fullRoot, out _))
            return map;
        var queue = new Queue<string>();
        queue.Enqueue(fullRoot);

        while (queue.Count > 0)
        {
            var dir = queue.Dequeue();
            IEnumerable<string> files;
            try { files = Directory.EnumerateFiles(dir); }
            catch { continue; }
            foreach (var file in files)
            {
                if (IsRedirectedPath(file, out _))
                    continue;
                var name = Path.GetFileName(file);
                if (!map.ContainsKey(name))
                    map[name] = Path.GetFullPath(file);
            }

            IEnumerable<string> subdirs;
            try { subdirs = Directory.EnumerateDirectories(dir); }
            catch { continue; }
            foreach (var sub in subdirs)
            {
                try
                {
                    if ((File.GetAttributes(sub) & FileAttributes.ReparsePoint) == 0)
                        queue.Enqueue(sub);
                }
                catch { }
            }
        }

        return map;
    }

    private static (string Display, string ExpectedFileName, bool IsProjectSource) DescribeMissingSource(MediaManifestEntry entry)
    {
        return entry.Source switch
        {
            MediaSource.ProjectSource p => (
                p.RelativePath,
                Path.GetFileName(p.RelativePath.Replace('/', Path.DirectorySeparatorChar)),
                true),
            MediaSource.ExternalSource e => (
                $"{FormatShortDisplayPath(e.AbsolutePath)} · linked file",
                Path.GetFileName(e.AbsolutePath.Replace('/', Path.DirectorySeparatorChar)),
                false),
            _ => ("—", "", false),
        };
    }

    private static string ExpectedFileNameFor(MediaManifestEntry entry) => entry.Source switch
    {
        MediaSource.ProjectSource p => Path.GetFileName(p.RelativePath.Replace('/', Path.DirectorySeparatorChar)),
        MediaSource.ExternalSource e => Path.GetFileName(e.AbsolutePath.Replace('/', Path.DirectorySeparatorChar)),
        _ => "",
    };
}
