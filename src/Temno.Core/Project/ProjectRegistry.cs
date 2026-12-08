using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using Temno.Core.IO;
using Temno.Core.Models;

namespace Temno.Core.Project;

public sealed class ProjectEntry
{
    [JsonPropertyName("id")]
    public Guid Id { get; set; }

    [JsonPropertyName("url")]
    public string Url { get; set; } = string.Empty;

    [JsonPropertyName("createdDate")]
    public DateTimeOffset CreatedDate { get; set; }

    [JsonPropertyName("lastOpenedDate")]
    public DateTimeOffset LastOpenedDate { get; set; }

    [JsonIgnore]
    public string Name
    {
        get
        {
            try
            {
                var path = Url.StartsWith("file:") ? new Uri(Url).LocalPath : Url;
                var trimmed = path.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                return Path.GetFileNameWithoutExtension(trimmed);
            }
            catch
            {
                return string.Empty;
            }
        }
    }

    [JsonIgnore]
    public bool IsAccessible
    {
        get
        {
            try
            {
                var path = Url.StartsWith("file:") ? new Uri(Url).LocalPath : Url;
                return Directory.Exists(path);
            }
            catch
            {
                return false;
            }
        }
    }
}

public static class ProjectRegistry
{
    private static string RegistryPath =>
        EnvCompat.Get("TEMNO_REGISTRY_PATH")
        ?? Path.Combine(
            UserDataRoots.DocumentsRoot,
            "project-registry.json"
        );

    public static List<ProjectEntry> Load()
    {
        if (!File.Exists(RegistryPath))
            return [];

        try
        {
            var json = JsonOptions.StripUtf8Bom(File.ReadAllBytes(RegistryPath));
            return JsonSerializer.Deserialize<List<ProjectEntry>>(json)
                ?? throw new InvalidDataException("Project registry must contain a JSON array.");
        }
        catch (JsonException ex)
        {
            throw new InvalidDataException($"Project registry is invalid: {RegistryPath}", ex);
        }
    }

    public static void Save(List<ProjectEntry> entries)
    {
        var path = RegistryPath;
        var dir = Path.GetDirectoryName(path);
        if (dir != null)
            Directory.CreateDirectory(dir);
        var tempPath = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            var json = JsonSerializer.SerializeToUtf8Bytes(entries, new JsonSerializerOptions { WriteIndented = true });
            File.WriteAllBytes(tempPath, json);
            File.Move(tempPath, path, overwrite: true);
        }
        finally
        {
            try { if (File.Exists(tempPath)) File.Delete(tempPath); }
            catch { /* cleanup must not mask the persistence result */ }
        }
    }

    public static ProjectEntry Register(string path)
    {
        var entries = Load();
        var normalizedPath = Path.GetFullPath(path);
        var fileUrl = new Uri(normalizedPath).AbsoluteUri;

        var existing = entries.Find(e => PathEquals(e.Url, fileUrl) || PathEquals(e.Url, normalizedPath));
        if (existing != null)
        {
            existing.LastOpenedDate = DateTimeOffset.UtcNow;
            existing.Url = fileUrl; // ensure file URL format
            Save(entries);
            return existing;
        }
        else
        {
            var entry = new ProjectEntry
            {
                Id = Guid.NewGuid(),
                Url = fileUrl,
                CreatedDate = DateTimeOffset.UtcNow,
                LastOpenedDate = DateTimeOffset.UtcNow
            };
            entries.Add(entry);
            Save(entries);
            return entry;
        }
    }

    public static string ResolveEntryPath(ProjectEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        return ResolvePathString(entry.Url);
    }

    public static void Remove(string path)
    {
        RemoveMany([path]);
    }

    public static int RemoveMany(IEnumerable<string> paths)
    {
        ArgumentNullException.ThrowIfNull(paths);
        var targets = paths
            .Where(p => !string.IsNullOrWhiteSpace(p))
            .Select(NormalizeComparisonPath)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (targets.Count == 0)
            return 0;

        var entries = Load();
        var removed = entries.RemoveAll(e => targets.Contains(NormalizeComparisonPath(e.Url)));
        if (removed > 0)
            Save(entries);
        return removed;
    }

    public static int RemoveMissing()
    {
        var entries = Load();
        var removed = entries.RemoveAll(e => !e.IsAccessible);
        if (removed > 0)
            Save(entries);
        return removed;
    }

    public static ProjectEntry? UpdatePath(string oldPath, string newPath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(oldPath);
        ArgumentException.ThrowIfNullOrWhiteSpace(newPath);

        var entries = Load();
        var normalizedOld = NormalizeComparisonPath(oldPath);
        var normalizedNew = NormalizeComparisonPath(newPath);
        var fileUrl = new Uri(normalizedNew).AbsoluteUri;

        var existing = entries.Find(e => string.Equals(NormalizeComparisonPath(e.Url), normalizedOld, StringComparison.OrdinalIgnoreCase));
        if (existing is null)
            return null;

        // Avoid duplicate rows if the target path already had a stale entry.
        entries.RemoveAll(e =>
            !ReferenceEquals(e, existing)
            && string.Equals(NormalizeComparisonPath(e.Url), normalizedNew, StringComparison.OrdinalIgnoreCase));

        existing.Url = fileUrl;
        Save(entries);
        return existing;
    }

    public static int RegisterMany(IEnumerable<string> paths)
    {
        ArgumentNullException.ThrowIfNull(paths);
        var entries = Load();
        var existing = entries
            .Select(e => NormalizeComparisonPath(e.Url))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        var added = 0;
        var now = DateTimeOffset.UtcNow;
        foreach (var rawPath in paths)
        {
            if (string.IsNullOrWhiteSpace(rawPath))
                continue;
            var normalized = NormalizeComparisonPath(rawPath);
            if (!existing.Add(normalized))
                continue;

            var created = now;
            var lastOpened = now;
            try
            {
                if (Directory.Exists(normalized))
                {
                    var dirCreated = new DateTimeOffset(Directory.GetCreationTimeUtc(normalized), TimeSpan.Zero);
                    var dirWrite = new DateTimeOffset(Directory.GetLastWriteTimeUtc(normalized), TimeSpan.Zero);
                    var timelinePath = Path.Combine(normalized, ProjectConstants.TimelineFilename);
                    var projectWrite = File.Exists(timelinePath)
                        ? new DateTimeOffset(File.GetLastWriteTimeUtc(timelinePath), TimeSpan.Zero)
                        : dirWrite;
                    var latest = projectWrite > dirWrite ? projectWrite : dirWrite;
                    if (dirCreated.Year >= 2000 && dirCreated <= now)
                        created = dirCreated;
                    if (latest.Year >= 2000 && latest <= now)
                        lastOpened = latest;
                }
            }
            catch
            {
                // Fall back to now if filesystem timestamps are unavailable.
            }

            entries.Add(new ProjectEntry
            {
                Id = Guid.NewGuid(),
                Url = new Uri(normalized).AbsoluteUri,
                CreatedDate = created,
                LastOpenedDate = lastOpened,
            });
            added++;
        }

        if (added > 0)
            Save(entries);
        return added;
    }

    private static string ResolvePathString(string urlOrPath)
    {
        try
        {
            return urlOrPath.StartsWith("file:", StringComparison.OrdinalIgnoreCase)
                ? new Uri(urlOrPath).LocalPath
                : urlOrPath;
        }
        catch
        {
            return urlOrPath;
        }
    }

    private static string NormalizeComparisonPath(string urlOrPath)
    {
        var raw = ResolvePathString(urlOrPath);
        try
        {
            return Path.TrimEndingDirectorySeparator(Path.GetFullPath(raw));
        }
        catch
        {
            return raw.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        }
    }

    private static bool PathEquals(string url1, string url2)
        => string.Equals(NormalizeComparisonPath(url1), NormalizeComparisonPath(url2), StringComparison.OrdinalIgnoreCase);
}
