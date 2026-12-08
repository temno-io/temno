using Temno.Core.Project;
using Xunit;

namespace Temno.Core.Tests;

[Collection("EnvRegistry")]
public sealed class ProjectPackageOperationsTests : IDisposable
{
    private readonly string _root;
    private readonly string _registryFile;
    private readonly string? _prevRegistry;

    public ProjectPackageOperationsTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "temno-pkgops-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_root);
        _registryFile = Path.Combine(_root, "project-registry.json");
        _prevRegistry = Environment.GetEnvironmentVariable("TEMNO_REGISTRY_PATH");
        Environment.SetEnvironmentVariable("TEMNO_REGISTRY_PATH", _registryFile);
    }

    public void Dispose()
    {
        Environment.SetEnvironmentVariable("TEMNO_REGISTRY_PATH", _prevRegistry);
        try { Directory.Delete(_root, recursive: true); } catch { /* ignore */ }
    }

    private string CreatePackage(string folderName, int payloadBytes = 256)
    {
        var pkg = Path.Combine(_root, folderName);
        Directory.CreateDirectory(pkg);
        Directory.CreateDirectory(Path.Combine(pkg, ProjectConstants.MediaDirectoryName));
        File.WriteAllText(Path.Combine(pkg, ProjectConstants.TimelineFilename), """{"version":1,"timelines":[]}""");
        if (payloadBytes > 0)
            File.WriteAllBytes(Path.Combine(pkg, ProjectConstants.MediaDirectoryName, "clip.bin"), new byte[payloadBytes]);
        return pkg;
    }

    [Fact]
    public void DeleteToRecycleBin_MovesPackageAndRemovesRegistryEntry()
    {
        var pkg = CreatePackage("Film A.temno", payloadBytes: 2048);
        ProjectRegistry.Register(pkg);
        var recycled = new List<string>();

        var result = ProjectPackageOperations.DeleteToRecycleBin(pkg, path =>
        {
            recycled.Add(path);
            Directory.Delete(path, recursive: true);
        });

        Assert.Single(recycled);
        Assert.Equal(pkg, recycled[0], ignoreCase: true);
        Assert.True(result.DeletedFromDisk);
        Assert.False(result.AlreadyMissing);
        Assert.True(result.FreedBytes >= 2048);
        Assert.False(Directory.Exists(pkg));
        Assert.Empty(ProjectRegistry.Load());
    }

    [Fact]
    public void DeleteToRecycleBin_KeepsRegistryEntry_WhenFolderSurvivesRecycleAttempt()
    {
        var pkg = CreatePackage("Cancelled.temno");
        ProjectRegistry.Register(pkg);

        // Simulate user cancelling or silent shell no-op where directory stays on disk.
        Assert.Throws<IOException>(() =>
            ProjectPackageOperations.DeleteToRecycleBin(pkg, _ => { /* no-op */ }));

        Assert.True(Directory.Exists(pkg));
        Assert.Single(ProjectRegistry.Load());
    }

    [Fact]
    public void DeleteToRecycleBin_RefusesActiveSession_NonPackage_And_MissingProjectJson()
    {
        var active = CreatePackage("OpenNow.temno");
        ProjectRegistry.Register(active);
        Assert.Throws<InvalidOperationException>(() =>
            ProjectPackageOperations.DeleteToRecycleBin(active, _ => Directory.Delete(active, true), activeSessionPath: active));
        Assert.True(Directory.Exists(active));

        var arbitrary = Path.Combine(_root, "NotAProject");
        Directory.CreateDirectory(arbitrary);
        Assert.Throws<InvalidOperationException>(() =>
            ProjectPackageOperations.DeleteToRecycleBin(arbitrary, _ => Directory.Delete(arbitrary, true)));
        Assert.True(Directory.Exists(arbitrary));

        var missingJson = Path.Combine(_root, "Broken.temno");
        Directory.CreateDirectory(missingJson);
        File.WriteAllText(Path.Combine(missingJson, "notes.txt"), "keep me");
        Assert.Throws<InvalidOperationException>(() =>
            ProjectPackageOperations.DeleteToRecycleBin(missingJson, _ => Directory.Delete(missingJson, true)));
        Assert.True(Directory.Exists(missingJson));
    }

    [Fact]
    public void DeleteToRecycleBin_RemovesRegistryEntry_WhenPackageAlreadyMissing()
    {
        var missing = Path.Combine(_root, "Ghost.temno");
        ProjectRegistry.Register(missing);
        var recycleCalled = false;

        var result = ProjectPackageOperations.DeleteToRecycleBin(missing, _ => recycleCalled = true);

        Assert.False(recycleCalled);
        Assert.False(result.DeletedFromDisk);
        Assert.True(result.AlreadyMissing);
        Assert.Equal(0, result.FreedBytes);
        Assert.Empty(ProjectRegistry.Load());
    }

    [Fact]
    public void DeleteManyToRecycleBin_ContinuesPastFailureAndReportsBoth()
    {
        var good1 = CreatePackage("Good 1.temno", 1024);
        var locked = CreatePackage("Locked.temno", 512);
        var missing = Path.Combine(_root, "Missing.temno");
        ProjectRegistry.Register(good1);
        ProjectRegistry.Register(locked);
        ProjectRegistry.Register(missing);

        var batch = ProjectPackageOperations.DeleteManyToRecycleBin(
            [good1, locked, missing, good1], // duplicate path deduplicated
            path =>
            {
                if (path.EndsWith("Locked.temno", StringComparison.OrdinalIgnoreCase))
                    throw new IOException("File is in use by another process.");
                Directory.Delete(path, recursive: true);
            });

        Assert.Equal(1, batch.DeletedFromDiskCount);
        Assert.Equal(1, batch.RemovedMissingCount);
        Assert.True(batch.TotalFreedBytes >= 1024);
        Assert.Single(batch.Failures);
        Assert.Equal("Locked", batch.Failures[0].Name);

        var remaining = ProjectRegistry.Load();
        Assert.Single(remaining);
        Assert.Equal(locked, ProjectRegistry.ResolveEntryPath(remaining[0]), ignoreCase: true);
    }

    [Fact]
    public void DeleteManyToRecycleBin_ShellCancellation_RecordsFailureAndRemovesEarlierSucceeded()
    {
        var first = CreatePackage("First.temno", 1024);
        var second = CreatePackage("Second.temno", 1024);
        ProjectRegistry.Register(first);
        ProjectRegistry.Register(second);

        var batch = ProjectPackageOperations.DeleteManyToRecycleBin(
            [first, second],
            path =>
            {
                if (path.EndsWith("Second.temno", StringComparison.OrdinalIgnoreCase))
                    throw new OperationCanceledException("User canceled shell dialog.");
                Directory.Delete(path, recursive: true);
            });

        Assert.Equal(1, batch.DeletedFromDiskCount);
        Assert.Single(batch.Failures);
        Assert.Equal("Second", batch.Failures[0].Name);
        var remaining = ProjectRegistry.Load();
        Assert.Single(remaining);
        Assert.Equal(second, ProjectRegistry.ResolveEntryPath(remaining[0]), ignoreCase: true);
    }

    [Fact]
    public void ValidateDisplayName_IsIdempotentAcrossRepeatedPackageExtensions()
    {
        var check = ProjectPackageOperations.ValidateDisplayName("Cut.temno.temno");
        Assert.True(check.IsValid);
        Assert.Equal("Cut", check.NormalizedName);

        var secondPass = ProjectPackageOperations.ValidateDisplayName(check.NormalizedName);
        Assert.Equal(check, secondPass);
    }

    [Fact]
    public void RenameProject_MovesDirectory_PreservesRegistryMetadata_AndHandlesCaseOnly()
    {
        var pkg = CreatePackage("my cut.temno");
        var entry = ProjectRegistry.Register(pkg);

        // Case-only rename on Windows must succeed.
        var cased = ProjectPackageOperations.RenameProject(pkg, "My Cut");
        Assert.True(Directory.Exists(cased));
        Assert.Equal("My Cut.temno", Path.GetFileName(cased));

        var renamed = ProjectPackageOperations.RenameProject(cased, "Final Cut.temno"); // redundant extension stripped
        Assert.False(Directory.Exists(cased));
        Assert.True(Directory.Exists(renamed));
        Assert.Equal("Final Cut.temno", Path.GetFileName(renamed));

        var loaded = ProjectRegistry.Load();
        Assert.Single(loaded);
        Assert.Equal(entry.Id, loaded[0].Id);
        Assert.Equal(entry.CreatedDate, loaded[0].CreatedDate);
        Assert.Equal(renamed, ProjectRegistry.ResolveEntryPath(loaded[0]), ignoreCase: true);

        // Legacy .palmier extension is preserved on rename.
        var legacy = CreatePackage("Mac Cut.palmier");
        ProjectRegistry.Register(legacy);
        var legacyRenamed = ProjectPackageOperations.RenameProject(legacy, "Mac Cut v2");
        Assert.Equal("Mac Cut v2.palmier", Path.GetFileName(legacyRenamed));
    }

    [Fact]
    public void RenameProject_RefusesCollision_AndInvalidNames()
    {
        var first = CreatePackage("First.temno");
        var second = CreatePackage("Second.temno");
        ProjectRegistry.Register(first);
        ProjectRegistry.Register(second);

        Assert.Throws<IOException>(() => ProjectPackageOperations.RenameProject(first, "Second"));
        Assert.Throws<InvalidOperationException>(() => ProjectPackageOperations.RenameProject(first, "   "));
        Assert.Throws<InvalidOperationException>(() => ProjectPackageOperations.RenameProject(first, "a/b"));
        Assert.Throws<InvalidOperationException>(() => ProjectPackageOperations.RenameProject(first, "CON"));
        Assert.Throws<InvalidOperationException>(() => ProjectPackageOperations.RenameProject(first, "TrailingDot."));
        Assert.Throws<InvalidOperationException>(() => ProjectPackageOperations.RenameProject(first, "Valid", activeSessionPath: first));
    }

    [Fact]
    public void DuplicateProject_CreatesIndependentCopyAndRegistersIt()
    {
        var src = CreatePackage("Trailer.temno", 128);
        ProjectRegistry.Register(src);

        var copy1 = ProjectPackageOperations.DuplicateProject(src);
        var copy2 = ProjectPackageOperations.DuplicateProject(src);

        Assert.Equal("Trailer Copy.temno", Path.GetFileName(copy1));
        Assert.Equal("Trailer Copy 2.temno", Path.GetFileName(copy2));
        Assert.Equal(3, ProjectRegistry.Load().Count);

        // Mutating a file in the duplicate must not mutate the source (no shared hard links).
        var copyClip = Path.Combine(copy1, ProjectConstants.MediaDirectoryName, "clip.bin");
        var srcClip = Path.Combine(src, ProjectConstants.MediaDirectoryName, "clip.bin");
        File.WriteAllText(copyClip, "mutated");
        Assert.Equal(128, new FileInfo(srcClip).Length);
    }

    [Fact]
    public void DiscoverUnmanagedProjects_FindsOnlyUnregisteredValidPackages()
    {
        var projectsDir = Path.Combine(_root, "Projects");
        Directory.CreateDirectory(projectsDir);

        var listed = Path.Combine(projectsDir, "Listed.temno");
        Directory.CreateDirectory(listed);
        File.WriteAllText(Path.Combine(listed, ProjectConstants.TimelineFilename), "{}");
        ProjectRegistry.Register(listed);

        var unlisted = Path.Combine(projectsDir, "RemovedEarlier.temno");
        Directory.CreateDirectory(unlisted);
        File.WriteAllText(Path.Combine(unlisted, ProjectConstants.TimelineFilename), "{}");
        File.WriteAllBytes(Path.Combine(unlisted, "payload.bin"), new byte[4096]);

        var legacyUnlisted = Path.Combine(projectsDir, "FromMac.palmier");
        Directory.CreateDirectory(legacyUnlisted);
        File.WriteAllText(Path.Combine(legacyUnlisted, ProjectConstants.TimelineFilename), "{}");

        // Ignored folders: non-package, missing project.json, temp staging folder.
        Directory.CreateDirectory(Path.Combine(projectsDir, "RandomFolder"));
        Directory.CreateDirectory(Path.Combine(projectsDir, "Incomplete.temno"));
        var tempStaging = Path.Combine(projectsDir, ".temno-dup-123.temno");
        Directory.CreateDirectory(tempStaging);
        File.WriteAllText(Path.Combine(tempStaging, ProjectConstants.TimelineFilename), "{}");

        var found = ProjectPackageOperations.DiscoverUnmanagedProjects(projectsDir, ProjectRegistry.Load());

        Assert.Equal(2, found.Count);
        Assert.Contains(found, d => d.Name == "RemovedEarlier" && d.SizeBytes >= 4096);
        Assert.Contains(found, d => d.Name == "FromMac");
    }

    [Fact]
    public void DeleteToRecycleBin_RefusesSymbolicLinkOrJunctionPackage()
    {
        var realTarget = CreatePackage("RealTarget.temno", 100);
        var linkPath = Path.Combine(_root, "Linked.temno");
        try
        {
            Directory.CreateSymbolicLink(linkPath, realTarget);
        }
        catch (Exception) when (OperatingSystem.IsWindows())
        {
            // Fall back to junction if Developer Mode / symlink privilege differs.
            var psi = new System.Diagnostics.ProcessStartInfo("cmd.exe", $"/c mklink /J \"{linkPath}\" \"{realTarget}\"")
            {
                CreateNoWindow = true,
                UseShellExecute = false,
            };
            using var proc = System.Diagnostics.Process.Start(psi);
            proc?.WaitForExit();
        }

        if (!Directory.Exists(linkPath))
            return;

        Assert.Throws<NotSupportedException>(() =>
            ProjectPackageOperations.DeleteToRecycleBin(linkPath, _ => Directory.Delete(linkPath, true)));
        Assert.True(Directory.Exists(realTarget));
    }

    [Theory]
    [InlineData(-1, "—")]
    [InlineData(0, "0 B")]
    [InlineData(512, "512 B")]
    [InlineData(1024, "1 KB")]
    [InlineData(1536, "1.5 KB")]
    [InlineData(204_800, "200 KB")]
    [InlineData(15_728_640, "15 MB")]
    [InlineData(1_610_612_736, "1.5 GB")]
    public void FormatByteSize_FormatsReadableUnits(long bytes, string expected)
    {
        Assert.Equal(expected, ProjectPackageOperations.FormatByteSize(bytes));
    }
}
