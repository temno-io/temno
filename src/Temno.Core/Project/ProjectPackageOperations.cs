using System.Globalization;

namespace Temno.Core.Project;

public sealed record DeleteProjectResult(
    string PackagePath,
    string Name,
    bool DeletedFromDisk,
    bool AlreadyMissing,
    long FreedBytes);

public sealed record DeleteProjectFailure(
    string PackagePath,
    string Name,
    string Reason);

public sealed record BatchDeleteResult(
    IReadOnlyList<DeleteProjectResult> Succeeded,
    IReadOnlyList<DeleteProjectFailure> Failures)
{
    public int DeletedFromDiskCount => Succeeded.Count(r => r.DeletedFromDisk);
    public int RemovedMissingCount => Succeeded.Count(r => r.AlreadyMissing);
    public long TotalFreedBytes => Succeeded.Sum(r => r.FreedBytes);
}

public sealed record DiscoveredProject(
    string Name,
    string Path,
    DateTimeOffset LastModified,
    long SizeBytes);

public sealed record ProjectNameValidation(
    bool IsValid,
    string NormalizedName,
    string? Error);

/// <summary>
/// Safe, testable on-disk lifecycle operations for <c>.temno</c> and <c>.palmier</c> packages:
/// Recycle Bin deletion, rename, duplicate, disk-size inspection, and unmanaged-package discovery.
/// </summary>
public static class ProjectPackageOperations
{
    public const int MaxDisplayNameLength = 120;

    private static readonly StringComparison PathComparison =
        OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    private static readonly StringComparer PathComparer =
        OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

    public static ProjectNameValidation ValidateDisplayName(string? rawName)
    {
        if (string.IsNullOrWhiteSpace(rawName))
            return new(false, "", "Project name is required.");

        var trimmed = rawName.Trim();

        // Strip redundant package extensions idempotently so dialog validation and Core rename agree.
        while (true)
        {
            if (trimmed.EndsWith("." + ProjectConstants.FileExtension, StringComparison.OrdinalIgnoreCase))
                trimmed = trimmed[..^(ProjectConstants.FileExtension.Length + 1)].Trim();
            else if (trimmed.EndsWith("." + ProjectConstants.LegacyFileExtension, StringComparison.OrdinalIgnoreCase))
                trimmed = trimmed[..^(ProjectConstants.LegacyFileExtension.Length + 1)].Trim();
            else
                break;
        }

        if (string.IsNullOrWhiteSpace(trimmed))
            return new(false, "", "Project name is required.");

        if (trimmed.Length > MaxDisplayNameLength)
            return new(false, trimmed, $"Project name must be {MaxDisplayNameLength} characters or fewer.");

        if (trimmed.EndsWith('.'))
            return new(false, trimmed, "Project name cannot end with a period.");

        if (Path.IsPathRooted(trimmed)
            || trimmed.StartsWith(@"\\", StringComparison.Ordinal)
            || trimmed.StartsWith("//", StringComparison.Ordinal)
            || trimmed.IndexOfAny([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar]) >= 0
            || trimmed is "." or "..")
        {
            return new(false, trimmed, "Project name cannot contain folder separators.");
        }

        if (trimmed.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
            return new(false, trimmed, "Project name contains characters that Windows does not allow in file names.");

        if (IsReservedDeviceName(trimmed))
            return new(false, trimmed, $"“{trimmed}” is a reserved Windows device name.");

        return new(true, trimmed, null);
    }

    public static DeleteProjectResult DeleteToRecycleBin(
        string packagePath,
        Action<string> recycleDirectory,
        string? activeSessionPath = null,
        bool removeFromRegistry = true)
    {
        ArgumentNullException.ThrowIfNull(recycleDirectory);
        var (full, exists) = ValidatePackageForMutation(packagePath, activeSessionPath, requireExists: false);
        var name = DisplayNameFromPath(full);

        if (!exists)
        {
            if (removeFromRegistry)
                ProjectRegistry.Remove(full);
            return new DeleteProjectResult(full, name, DeletedFromDisk: false, AlreadyMissing: true, FreedBytes: 0);
        }

        var size = CalculateDirectorySizeBytes(full);
        recycleDirectory(full);

        if (Directory.Exists(full))
            throw new IOException($"“{name}” is still on disk and was not moved to the Recycle Bin.");

        if (removeFromRegistry)
            ProjectRegistry.Remove(full);

        return new DeleteProjectResult(full, name, DeletedFromDisk: true, AlreadyMissing: false, FreedBytes: size);
    }

    public static BatchDeleteResult DeleteManyToRecycleBin(
        IEnumerable<string> packagePaths,
        Action<string> recycleDirectory,
        string? activeSessionPath = null,
        bool removeFromRegistry = true,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(packagePaths);
        ArgumentNullException.ThrowIfNull(recycleDirectory);

        var succeeded = new List<DeleteProjectResult>();
        var failures = new List<DeleteProjectFailure>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        try
        {
            foreach (var rawPath in packagePaths)
            {
                ct.ThrowIfCancellationRequested();
                if (string.IsNullOrWhiteSpace(rawPath))
                    continue;

                var key = TryNormalize(rawPath);
                if (!seen.Add(key))
                    continue;

                try
                {
                    var result = DeleteToRecycleBin(rawPath, recycleDirectory, activeSessionPath, removeFromRegistry: false);
                    succeeded.Add(result);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    throw;
                }
                catch (OperationCanceledException)
                {
                    failures.Add(new DeleteProjectFailure(key, DisplayNameFromPath(key), "Moving to the Recycle Bin was canceled."));
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or NotSupportedException or ArgumentException)
                {
                    failures.Add(new DeleteProjectFailure(key, DisplayNameFromPath(key), ex.Message));
                }
            }
        }
        finally
        {
            if (removeFromRegistry && succeeded.Count > 0)
                ProjectRegistry.RemoveMany(succeeded.Select(s => s.PackagePath));
        }

        return new BatchDeleteResult(succeeded, failures);
    }

    public static string RenameProject(
        string packagePath,
        string newDisplayName,
        string? activeSessionPath = null)
    {
        var (full, _) = ValidatePackageForMutation(packagePath, activeSessionPath, requireExists: true);
        var validation = ValidateDisplayName(newDisplayName);
        if (!validation.IsValid)
            throw new InvalidOperationException(validation.Error ?? "Invalid project name.");

        var parent = Path.GetDirectoryName(full)
            ?? throw new InvalidOperationException("Project package has no parent folder.");
        var extension = Path.GetExtension(full);
        if (!ProjectConstants.IsPackageExtension(extension))
            extension = "." + ProjectConstants.FileExtension;

        var target = Path.TrimEndingDirectorySeparator(
            Path.GetFullPath(Path.Combine(parent, validation.NormalizedName + extension)));

        if (!PathContainment.IsLexicalChild(parent, target))
            throw new InvalidOperationException("Renamed project escapes its parent folder.");

        if (string.Equals(full, target, StringComparison.Ordinal))
            return full;

        var isCaseOnly = OperatingSystem.IsWindows()
            && string.Equals(full, target, StringComparison.OrdinalIgnoreCase);

        if (!isCaseOnly && (Directory.Exists(target) || File.Exists(target)))
            throw new IOException($"A project named “{validation.NormalizedName}” already exists in that folder.");

        if (isCaseOnly)
        {
            var temp = Path.Combine(parent, $".temno-rename-{Guid.NewGuid():N}.tmp");
            Directory.Move(full, temp);
            try
            {
                Directory.Move(temp, target);
            }
            catch
            {
                if (!Directory.Exists(full) && Directory.Exists(temp))
                {
                    try { Directory.Move(temp, full); } catch { /* preserve primary failure */ }
                }
                throw;
            }
        }
        else
        {
            Directory.Move(full, target);
        }

        try
        {
            ProjectRegistry.UpdatePath(full, target);
        }
        catch
        {
            // Roll back directory rename if registry persistence fails.
            try
            {
                if (isCaseOnly)
                {
                    var temp = Path.Combine(parent, $".temno-rename-rb-{Guid.NewGuid():N}.tmp");
                    Directory.Move(target, temp);
                    Directory.Move(temp, full);
                }
                else if (Directory.Exists(target) && !Directory.Exists(full))
                {
                    Directory.Move(target, full);
                }
            }
            catch
            {
                /* keep registry exception */
            }
            throw;
        }

        return target;
    }

    public static string DuplicateProject(string packagePath, CancellationToken ct = default)
    {
        var (full, _) = ValidatePackageForMutation(packagePath, activeSessionPath: null, requireExists: true);
        EnsureNoReparsePointsInside(full, ct);

        var parent = Path.GetDirectoryName(full)
            ?? throw new InvalidOperationException("Project package has no parent folder.");
        var sourceName = DisplayNameFromPath(full);
        var destination = Path.TrimEndingDirectorySeparator(
            Path.GetFullPath(ProjectConstants.AllocateUniquePackagePath(parent, $"{sourceName} Copy")));

        var staging = Path.Combine(parent, $".temno-dup-{Guid.NewGuid():N}.partial");
        Directory.CreateDirectory(staging);

        try
        {
            CopyDirectoryIndependent(full, staging, ct);
            Directory.Move(staging, destination);
        }
        catch
        {
            TryDeleteQuietly(staging);
            throw;
        }

        ProjectRegistry.Register(destination);
        return destination;
    }

    public static IReadOnlyList<DiscoveredProject> DiscoverUnmanagedProjects(
        string projectsDirectory,
        IEnumerable<ProjectEntry> registeredEntries,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(registeredEntries);
        if (string.IsNullOrWhiteSpace(projectsDirectory) || !Directory.Exists(projectsDirectory))
            return [];

        var known = new HashSet<string>(PathComparer);
        foreach (var entry in registeredEntries)
        {
            var resolved = ProjectRegistry.ResolveEntryPath(entry);
            if (string.IsNullOrWhiteSpace(resolved))
                continue;
            var norm = TryNormalize(resolved);
            known.Add(norm);
            known.Add(Path.TrimEndingDirectorySeparator(PathContainment.Resolve(norm)));
        }

        var results = new List<DiscoveredProject>();
        IEnumerable<string> candidates;
        try
        {
            candidates = Directory.EnumerateDirectories(projectsDirectory);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return [];
        }

        foreach (var dir in candidates)
        {
            ct.ThrowIfCancellationRequested();
            var folderName = Path.GetFileName(dir);
            if (string.IsNullOrEmpty(folderName) || folderName.StartsWith(".temno-", StringComparison.OrdinalIgnoreCase))
                continue;
            if (!ProjectConstants.HasPackageExtension(dir))
                continue;

            try
            {
                if ((File.GetAttributes(dir) & FileAttributes.ReparsePoint) != 0)
                    continue;
            }
            catch
            {
                continue;
            }

            var timelinePath = Path.Combine(dir, ProjectConstants.TimelineFilename);
            if (!File.Exists(timelinePath))
                continue;

            var normalized = TryNormalize(dir);
            var finalResolved = Path.TrimEndingDirectorySeparator(PathContainment.Resolve(normalized));
            if (known.Contains(normalized) || known.Contains(finalResolved))
                continue;

            var modified = DateTimeOffset.UtcNow;
            try
            {
                var dirWrite = new DateTimeOffset(Directory.GetLastWriteTimeUtc(normalized), TimeSpan.Zero);
                var projWrite = new DateTimeOffset(File.GetLastWriteTimeUtc(timelinePath), TimeSpan.Zero);
                modified = projWrite > dirWrite ? projWrite : dirWrite;
            }
            catch
            {
                // Keep fallback timestamp.
            }

            var size = CalculateDirectorySizeBytes(normalized, ct);
            results.Add(new DiscoveredProject(DisplayNameFromPath(normalized), normalized, modified, size));
        }

        return results
            .OrderByDescending(r => r.LastModified)
            .ThenBy(r => r.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    public static long CalculateDirectorySizeBytes(string directoryPath, CancellationToken ct = default)
        => MeasurePackage(directoryPath, out _, ct);

    internal static long MeasurePackage(string directoryPath, out bool incomplete, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        incomplete = true;
        if (string.IsNullOrWhiteSpace(directoryPath) || !Directory.Exists(directoryPath))
            return 0;

        try
        {
            if ((File.GetAttributes(directoryPath) & FileAttributes.ReparsePoint) != 0)
                return 0;
        }
        catch
        {
            return 0;
        }

        incomplete = false;
        long total = 0;
        var stack = new Stack<string>();
        stack.Push(directoryPath);

        while (stack.Count > 0)
        {
            ct.ThrowIfCancellationRequested();
            var current = stack.Pop();

            IEnumerable<string> entries;
            try
            {
                entries = Directory.GetFileSystemEntries(current);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                incomplete = true;
                continue;
            }

            foreach (var entry in entries)
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    var attrs = File.GetAttributes(entry);
                    if ((attrs & FileAttributes.ReparsePoint) != 0)
                        continue;

                    if ((attrs & FileAttributes.Directory) != 0)
                        stack.Push(entry);
                    else
                        total += new FileInfo(entry).Length;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    incomplete = true;
                }
            }
        }

        return total;
    }

    public static string FormatByteSize(long bytes) => FormatBytes(bytes, 1024d);

    // Home uses decimal storage units so the displayed MB and GB agree with the byte counts.
    public static string FormatStorageSize(long bytes) => FormatBytes(bytes, 1000d);

    private static string FormatBytes(long bytes, double kb)
    {
        if (bytes < 0)
            return "—";
        if (bytes < kb)
            return $"{bytes.ToString(CultureInfo.InvariantCulture)} B";

        var mb = kb * kb;
        var gb = mb * kb;
        var tb = gb * kb;

        if (bytes < mb)
        {
            var value = bytes / kb;
            return value >= 100
                ? $"{Math.Round(value).ToString("0", CultureInfo.InvariantCulture)} KB"
                : $"{value.ToString("0.#", CultureInfo.InvariantCulture)} KB";
        }

        if (bytes < gb)
        {
            var value = bytes / mb;
            return value >= 100
                ? $"{Math.Round(value).ToString("0", CultureInfo.InvariantCulture)} MB"
                : $"{value.ToString("0.#", CultureInfo.InvariantCulture)} MB";
        }

        if (bytes < tb)
            return $"{(bytes / gb).ToString("0.##", CultureInfo.InvariantCulture)} GB";

        return $"{(bytes / tb).ToString("0.##", CultureInfo.InvariantCulture)} TB";
    }

    public static string DisplayNameFromPath(string packagePath)
    {
        var trimmed = packagePath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var name = Path.GetFileNameWithoutExtension(trimmed);
        return string.IsNullOrWhiteSpace(name) ? Path.GetFileName(trimmed) : name;
    }

    private static (string FullPath, bool Exists) ValidatePackageForMutation(
        string packagePath,
        string? activeSessionPath,
        bool requireExists)
    {
        if (string.IsNullOrWhiteSpace(packagePath))
            throw new ArgumentException("Project package path is required.", nameof(packagePath));

        var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(packagePath));
        var root = Path.GetPathRoot(full);
        if (string.IsNullOrEmpty(root)
            || string.Equals(full, Path.TrimEndingDirectorySeparator(root), PathComparison)
            || Path.GetDirectoryName(full) is null)
        {
            throw new InvalidOperationException("Refusing to modify a drive root or top-level path.");
        }

        if (!string.IsNullOrWhiteSpace(activeSessionPath) && SamePackagePath(full, activeSessionPath))
            throw new InvalidOperationException("Close this project before renaming or deleting it.");

        if (!ProjectConstants.HasPackageExtension(full))
            throw new InvalidOperationException("Only .temno or .palmier project packages can be modified or deleted here.");

        if (!Directory.Exists(full))
        {
            if (requireExists)
                throw new DirectoryNotFoundException($"Project package was not found on disk: {full}");
            return (full, false);
        }

        var attrs = File.GetAttributes(full);
        if ((attrs & FileAttributes.ReparsePoint) != 0)
            throw new NotSupportedException("Refusing to modify or delete a symbolic link or junction package.");

        var timelinePath = Path.Combine(full, ProjectConstants.TimelineFilename);
        if (!File.Exists(timelinePath))
            throw new InvalidOperationException(
                $"This folder is missing {ProjectConstants.TimelineFilename} and is not a valid Temno package. Use Remove from list or inspect it in Explorer.");

        return (full, true);
    }

    private static void EnsureNoReparsePointsInside(string rootDirectory, CancellationToken ct)
    {
        var stack = new Stack<string>();
        stack.Push(rootDirectory);
        while (stack.Count > 0)
        {
            ct.ThrowIfCancellationRequested();
            var current = stack.Pop();
            foreach (var entry in Directory.EnumerateFileSystemEntries(current))
            {
                ct.ThrowIfCancellationRequested();
                var attrs = File.GetAttributes(entry);
                if ((attrs & FileAttributes.ReparsePoint) != 0)
                    throw new NotSupportedException($"Project duplication does not follow symbolic links or junctions: {entry}");
                if ((attrs & FileAttributes.Directory) != 0)
                    stack.Push(entry);
            }
        }
    }

    private static void CopyDirectoryIndependent(string sourceDirectory, string destinationDirectory, CancellationToken ct)
    {
        var stack = new Stack<(string Source, string Destination)>();
        stack.Push((sourceDirectory, destinationDirectory));

        while (stack.Count > 0)
        {
            ct.ThrowIfCancellationRequested();
            var (src, dst) = stack.Pop();
            Directory.CreateDirectory(dst);

            foreach (var entry in Directory.EnumerateFileSystemEntries(src))
            {
                ct.ThrowIfCancellationRequested();
                var name = Path.GetFileName(entry);
                var target = Path.Combine(dst, name);
                var attrs = File.GetAttributes(entry);
                if ((attrs & FileAttributes.ReparsePoint) != 0)
                    throw new NotSupportedException($"Project duplication does not follow symbolic links or junctions: {entry}");

                if ((attrs & FileAttributes.Directory) != 0)
                    stack.Push((entry, target));
                else
                    File.Copy(entry, target, overwrite: false);
            }
        }
    }

    private static void TryDeleteQuietly(string directory)
    {
        try
        {
            if (Directory.Exists(directory))
                Directory.Delete(directory, recursive: true);
        }
        catch
        {
            /* best effort cleanup */
        }
    }

    private static bool SamePackagePath(string left, string right)
    {
        var normLeft = TryNormalize(left);
        var normRight = TryNormalize(right);
        if (string.Equals(normLeft, normRight, PathComparison))
            return true;

        var resolvedLeft = Path.TrimEndingDirectorySeparator(PathContainment.Resolve(normLeft));
        var resolvedRight = Path.TrimEndingDirectorySeparator(PathContainment.Resolve(normRight));
        return string.Equals(resolvedLeft, resolvedRight, PathComparison);
    }

    private static string TryNormalize(string path)
    {
        try
        {
            return Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        }
        catch
        {
            return path.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        }
    }

    private static bool IsReservedDeviceName(string name)
    {
        var head = name.Split('.')[0];
        if (head.Length == 0)
            return true;
        if (head.Equals("CON", StringComparison.OrdinalIgnoreCase)
            || head.Equals("PRN", StringComparison.OrdinalIgnoreCase)
            || head.Equals("AUX", StringComparison.OrdinalIgnoreCase)
            || head.Equals("NUL", StringComparison.OrdinalIgnoreCase)
            || head.Equals("CLOCK$", StringComparison.OrdinalIgnoreCase))
            return true;
        if (head.Length != 4)
            return false;
        if (!head.StartsWith("COM", StringComparison.OrdinalIgnoreCase)
            && !head.StartsWith("LPT", StringComparison.OrdinalIgnoreCase))
            return false;
        return head[3] is >= '0' and <= '9';
    }
}
