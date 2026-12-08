using System.Diagnostics;
using System.Runtime.InteropServices;
using Temno.Core.IO;
using Temno.Core.Models;
using Temno.Core.Project;
using Temno.Core.Session;

namespace Temno.App.Services;

/// <summary>
/// UI-facing project session hub. Wraps Core <see cref="ProjectHub"/> and registry.
/// </summary>
public sealed class AppSession
{
    public static AppSession Current { get; } = new();

    static AppSession()
    {
        ProjectHub.ActiveSessionChanged += (_, _) =>
            Current.SessionChanged?.Invoke(Current, EventArgs.Empty);
    }

    public ProjectSession? Session
    {
        get => ProjectHub.ActiveSession;
        private set => ProjectHub.ActiveSession = value;
    }

    public event EventHandler? SessionChanged;

    public static string ProjectsDirectory
    {
        get
        {
            var env = EnvCompat.Get("TEMNO_PROJECTS_DIR");
            if (!string.IsNullOrWhiteSpace(env))
                return env;

            return Path.Combine(
                UserDataRoots.DocumentsRoot,
                "Projects");
        }
    }

    public static string StorageDirectory =>
        UserDataRoots.DocumentsRoot;

    public IReadOnlyList<ProjectEntry> LoadRecentProjects()
    {
        return ProjectRegistry.Load()
            .OrderByDescending(e => e.LastOpenedDate)
            .ToList();
    }

    public ProjectSession Open(string packagePath)
    {
        var full = Path.GetFullPath(packagePath);
        if (!Directory.Exists(full))
            throw new DirectoryNotFoundException($"No project package at {full}");

        var timeline = Path.Combine(full, ProjectConstants.TimelineFilename);
        if (!File.Exists(timeline))
            throw new FileNotFoundException($"Not a Temno project (missing {ProjectConstants.TimelineFilename})", timeline);

        if (Session is not null)
            throw new InvalidOperationException("Close the current project before opening another.");

        Session = ProjectSession.Open(full);
        ProjectRegistry.Register(full);
        return Session;
    }

    public ProjectSession CreateNew(string name, FrameRate? fps = null, int width = 1920, int height = 1080)
    {
        name = SanitizeProjectName(name);
        if (string.IsNullOrWhiteSpace(name))
            name = ProjectConstants.DefaultProjectName;

        if (Session is not null)
            throw new InvalidOperationException("Close the current project before creating another.");

        Directory.CreateDirectory(ProjectsDirectory);
        var packagePath = AllocateUniquePackagePath(ProjectsDirectory, name);

        Directory.CreateDirectory(packagePath);
        Directory.CreateDirectory(Path.Combine(packagePath, ProjectConstants.MediaDirectoryName));

        var session = ProjectSession.CreateNew(name: "Timeline 1", width: width, height: height, frameRate: fps);
        session.Save(packagePath);

        Session = session;
        ProjectRegistry.Register(packagePath);
        return session;
    }

    public void Close(bool save = true)
    {
        if (Session is null) return;
        if (save && Session.PackagePath is not null)
            Session.Save();

        Session = null;
    }

    public void RemoveFromRegistry(string packagePath)
    {
        ProjectRegistry.Remove(packagePath);
    }

    public int RemoveManyFromRegistry(IEnumerable<string> packagePaths)
        => ProjectRegistry.RemoveMany(packagePaths);

    public int RemoveMissingFromRegistry()
        => ProjectRegistry.RemoveMissing();

    public int RegisterManyProjects(IEnumerable<string> packagePaths)
        => ProjectRegistry.RegisterMany(packagePaths);

    public DeleteProjectResult DeleteProjectToRecycleBin(string packagePath)
        => ProjectPackageOperations.DeleteToRecycleBin(
            packagePath,
            SendDirectoryToRecycleBin,
            Session?.PackagePath);

    public BatchDeleteResult DeleteProjectsToRecycleBin(
        IEnumerable<string> packagePaths,
        bool removeFromRegistry = true,
        CancellationToken ct = default)
        => ProjectPackageOperations.DeleteManyToRecycleBin(
            packagePaths,
            SendDirectoryToRecycleBin,
            Session?.PackagePath,
            removeFromRegistry,
            ct);

    public string RenameProject(string packagePath, string newDisplayName)
        => ProjectPackageOperations.RenameProject(packagePath, newDisplayName, Session?.PackagePath);

    public string DuplicateProject(string packagePath, CancellationToken ct = default)
        => ProjectPackageOperations.DuplicateProject(packagePath, ct);

    public IReadOnlyList<DiscoveredProject> DiscoverUnmanagedProjects(CancellationToken ct = default)
        => ProjectPackageOperations.DiscoverUnmanagedProjects(ProjectsDirectory, ProjectRegistry.Load(), ct);

    public static void OpenProjectsFolder()
    {
        Directory.CreateDirectory(ProjectsDirectory);
        Process.Start(new ProcessStartInfo
        {
            FileName = "explorer.exe",
            Arguments = $"\"{ProjectsDirectory}\"",
            UseShellExecute = true,
        });
    }

    private static void SendDirectoryToRecycleBin(string folder)
    {
        var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder));
        if (full.StartsWith(@"\\", StringComparison.Ordinal))
        {
            throw new IOException(
                "Projects on a network share cannot be moved to the Windows Recycle Bin. Use Remove from list or delete the folder in Explorer.");
        }

        var root = Path.GetPathRoot(full);
        if (!string.IsNullOrEmpty(root))
        {
            var drive = new DriveInfo(root);
            if (drive.DriveType != DriveType.Fixed)
            {
                throw new IOException(
                    "Projects on removable or non-local drives may not support the Windows Recycle Bin. Use Remove from list or delete the folder in Explorer.");
            }
        }

        const uint FoDelete = 0x0003;
        const ushort FofSilent = 0x0004;
        const ushort FofNoConfirmation = 0x0010;
        const ushort FofAllowUndo = 0x0040;
        const ushort FofWantNukeWarning = 0x4000;
        // FOF_WANTNUKEWARNING overrides FOF_NOCONFIRMATION if Windows would permanently destroy instead of recycling.
        const ushort Flags = FofSilent | FofNoConfirmation | FofAllowUndo | FofWantNukeWarning;

        var from = full + "\0\0";
        int rc;
        bool aborted;
        if (IntPtr.Size == 4)
        {
            var op32 = new ShFileOpStruct32 { wFunc = FoDelete, pFrom = from, fFlags = Flags };
            rc = SHFileOperation32(ref op32);
            aborted = op32.fAnyOperationsAborted;
        }
        else
        {
            var op64 = new ShFileOpStruct64 { wFunc = FoDelete, pFrom = from, fFlags = Flags };
            rc = SHFileOperation64(ref op64);
            aborted = op64.fAnyOperationsAborted;
        }

        if (aborted)
            throw new OperationCanceledException("Moving the project to the Recycle Bin was canceled.");
        if (rc != 0)
            throw new IOException($"Windows could not move the project to the Recycle Bin (shell error 0x{rc:X}).");
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode, Pack = 1)]
    private struct ShFileOpStruct32
    {
        public IntPtr hwnd;
        public uint wFunc;
        public string pFrom;
        public string? pTo;
        public ushort fFlags;
        [MarshalAs(UnmanagedType.Bool)]
        public bool fAnyOperationsAborted;
        public IntPtr hNameMappings;
        public string? lpszProgressTitle;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct ShFileOpStruct64
    {
        public IntPtr hwnd;
        public uint wFunc;
        public string pFrom;
        public string? pTo;
        public ushort fFlags;
        [MarshalAs(UnmanagedType.Bool)]
        public bool fAnyOperationsAborted;
        public IntPtr hNameMappings;
        public string? lpszProgressTitle;
    }

    [DllImport("shell32.dll", EntryPoint = "SHFileOperationW", CharSet = CharSet.Unicode)]
    private static extern int SHFileOperation32(ref ShFileOpStruct32 fileOp);

    [DllImport("shell32.dll", EntryPoint = "SHFileOperationW", CharSet = CharSet.Unicode)]
    private static extern int SHFileOperation64(ref ShFileOpStruct64 fileOp);

    public static void RevealInExplorer(string packagePath)
    {
        var full = Path.GetFullPath(packagePath);
        if (Directory.Exists(full) || File.Exists(full))
        {
            Process.Start(new ProcessStartInfo
            {
                FileName = "explorer.exe",
                Arguments = $"/select,\"{full}\"",
                UseShellExecute = true,
            });
        }
        else
        {
            var parent = Path.GetDirectoryName(full);
            if (!string.IsNullOrEmpty(parent) && Directory.Exists(parent))
            {
                Process.Start(new ProcessStartInfo
                {
                    FileName = "explorer.exe",
                    Arguments = $"\"{parent}\"",
                    UseShellExecute = true,
                });
            }
        }
    }

    public static string PathFromEntry(ProjectEntry entry)
    {
        var url = entry.Url;
        if (url.StartsWith("file:", StringComparison.OrdinalIgnoreCase))
            return new Uri(url).LocalPath;
        return url;
    }

    public static string SanitizeProjectName(string name)
    {
        name = name.Trim();
        foreach (var c in Path.GetInvalidFileNameChars())
            name = name.Replace(c, '_');
        return name.Trim();
    }

    public static string AllocateUniquePackagePath(string parentDir, string name)
        => ProjectConstants.AllocateUniquePackagePath(parentDir, name);
}
