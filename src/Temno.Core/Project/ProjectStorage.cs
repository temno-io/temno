using Temno.Core.IO;
using Temno.Core.Models;
using static Temno.Core.Project.ProjectPackageOperations;

namespace Temno.Core.Project;

public readonly record struct ProjectSize(long PackageBytes, long LinkedBytes, bool IsIncomplete)
{
    public long TotalBytes => PackageBytes + LinkedBytes;
    public string Label => (IsIncomplete ? "≥ " : "") + FormatStorageSize(TotalBytes);
    public string Details =>
        $"Project files   {FormatStorageSize(PackageBytes)}\nLinked media   {FormatStorageSize(LinkedBytes)}" +
        (IsIncomplete ? "\nSome files are unavailable or need permission." : "");
}

/// <summary>Home measures approved source files once, independently of their clip count.
/// Only the package itself is moved to the Recycle Bin.</summary>
public sealed class ProjectStorage
{
    private static StringComparer Comparer => ExternalMediaGrants.PathComparer;
    private readonly Dictionary<string, long> _links = new(Comparer);
    private readonly string _folder;

    private ProjectStorage(string folder) => _folder = folder;

    public ProjectSize Size { get; private set; }

    public static ProjectStorage Measure(string package, CancellationToken ct = default)
    {
        var bytes = MeasurePackage(package, out var incomplete, ct);
        var result = new ProjectStorage(Path.TrimEndingDirectorySeparator(Path.GetFullPath(package)));
        try
        {
            if ((File.GetAttributes(package) & FileAttributes.ReparsePoint) == 0)
                incomplete |= result.MeasureLinks(ct);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            incomplete = true;
        }

        result.Size = new ProjectSize(bytes, result._links.Values.Sum(), incomplete);
        return result;
    }

    private bool MeasureLinks(CancellationToken ct)
    {
        var manifestPath = Path.Combine(_folder, ProjectConstants.ManifestFilename);
        if (!File.Exists(manifestPath))
            return false;
        if ((File.GetAttributes(manifestPath) & FileAttributes.ReparsePoint) != 0)
            return true;

        MediaManifest manifest;
        try
        {
            manifest = MediaManifest.Decode(File.ReadAllBytes(manifestPath));
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Home must still show other projects if a manifest is damaged or mid-save.
            return true;
        }

        var incomplete = false;
        var requested = new HashSet<string>(Comparer);
        foreach (var entry in manifest.Entries)
        {
            ct.ThrowIfCancellationRequested();
            if (entry?.Source is not MediaSource.ExternalSource source)
                continue;
            if (ExternalMediaAccess.Normalize(source.AbsolutePath) is { } path)
                requested.Add(path);
            else
                incomplete = true;
        }
        if (requested.Count == 0) return incomplete;

        // Never stat an unapproved path or establish a new target for a previously offline grant.
        var access = ExternalMediaAccess.Restricted(() => _folder,
            ExternalMediaGrants.For(_folder).Where(g => !string.IsNullOrEmpty(g.Target)));
        foreach (var grant in access.Grants)
        {
            ct.ThrowIfCancellationRequested();
            if (!requested.Remove(grant.Path))
                continue;
            if (access.StateForTransfer(grant.Path) != ExternalMediaState.Allowed)
            {
                incomplete = true;
                continue;
            }
            try
            {
                var target = grant.Target;
                if (!_links.ContainsKey(target) && !PathContainment.IsLexicalChild(_folder, target))
                    _links.Add(target, new FileInfo(target).Length);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
            {
                incomplete = true;
            }
        }
        return incomplete || requested.Count != 0;
    }

    /// <summary>Combine the visible or selected projects without re-reading the file system.</summary>
    public static ProjectSize? CombinedSize(IEnumerable<ProjectStorage?> projects)
    {
        var measured = projects.OfType<ProjectStorage>().DistinctBy(p => p._folder, Comparer).ToList();
        if (measured.Count == 0) return null;
        if (measured.Count == 1) return measured[0].Size;

        var folders = measured.Select(p => p._folder).ToHashSet(Comparer);
        var seen = new HashSet<string>(Comparer);
        long linked = 0;
        foreach (var (path, bytes) in measured.SelectMany(p => p._links))
        {
            if (!seen.Add(path)) continue;
            var parent = Path.GetDirectoryName(path);
            while (parent is not null && !folders.Contains(parent))
                parent = Path.GetDirectoryName(parent);
            if (parent is null)
                linked += bytes;
        }

        return new ProjectSize(measured.Sum(p => p.Size.PackageBytes), linked, measured.Any(p => p.Size.IsIncomplete));
    }
}
