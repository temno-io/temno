using Temno.Core.Project;
using Xunit;

namespace Temno.Core.Tests;

[Collection("EnvRegistry")]
public sealed class ProjectRegistryTests
{
    [Fact]
    public void Register_Load_Remove_RoundTrip()
    {
        var dir = Path.Combine(Path.GetTempPath(), "temno-registry-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var package = Path.Combine(dir, "Demo.palmier");
        Directory.CreateDirectory(package);
        var registryFile = Path.Combine(dir, "project-registry.json");

        var prev = Environment.GetEnvironmentVariable("TEMNO_REGISTRY_PATH");
        try
        {
            Environment.SetEnvironmentVariable("TEMNO_REGISTRY_PATH", registryFile);

            var entry = ProjectRegistry.Register(package);
            Assert.Equal(package, new Uri(entry.Url).LocalPath, ignoreCase: true);
            Assert.Equal("Demo", entry.Name);
            Assert.True(entry.IsAccessible);

            var loaded = ProjectRegistry.Load();
            Assert.Single(loaded);
            Assert.Equal(entry.Id, loaded[0].Id);

            // Re-register bumps last opened, keeps id
            var again = ProjectRegistry.Register(package);
            Assert.Equal(entry.Id, again.Id);
            Assert.True(again.LastOpenedDate >= entry.LastOpenedDate);

            ProjectRegistry.Remove(package);
            Assert.Empty(ProjectRegistry.Load());
        }
        finally
        {
            Environment.SetEnvironmentVariable("TEMNO_REGISTRY_PATH", prev);
            try { Directory.Delete(dir, recursive: true); } catch { /* ignore */ }
        }
    }

    [Fact]
    public void Load_CorruptRegistry_ReportsInvalidData()
    {
        var dir = Path.Combine(Path.GetTempPath(), "temno-registry-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var registryFile = Path.Combine(dir, "project-registry.json");
        File.WriteAllText(registryFile, "{not-json");
        var previous = Environment.GetEnvironmentVariable("TEMNO_REGISTRY_PATH");
        try
        {
            Environment.SetEnvironmentVariable("TEMNO_REGISTRY_PATH", registryFile);
            Assert.Throws<InvalidDataException>(() => ProjectRegistry.Load());
        }
        finally
        {
            Environment.SetEnvironmentVariable("TEMNO_REGISTRY_PATH", previous);
            try { Directory.Delete(dir, recursive: true); } catch { /* ignore */ }
        }
    }

    [Fact]
    public void Save_UnwritableRegistryPath_ReportsFailure()
    {
        var dir = Path.Combine(Path.GetTempPath(), "temno-registry-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var blockedParent = Path.Combine(dir, "blocked");
        File.WriteAllText(blockedParent, "not a directory");
        var previous = Environment.GetEnvironmentVariable("TEMNO_REGISTRY_PATH");
        try
        {
            Environment.SetEnvironmentVariable("TEMNO_REGISTRY_PATH", Path.Combine(blockedParent, "project-registry.json"));
            Assert.ThrowsAny<IOException>(() => ProjectRegistry.Save([]));
        }
        finally
        {
            Environment.SetEnvironmentVariable("TEMNO_REGISTRY_PATH", previous);
            try { Directory.Delete(dir, recursive: true); } catch { /* ignore */ }
        }
    }

    [Fact]
    public void RemoveMany_RemoveMissing_UpdatePath_And_RegisterMany_WorkAtomically()
    {
        var dir = Path.Combine(Path.GetTempPath(), "temno-registry-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var p1 = Path.Combine(dir, "Alpha.temno");
        var p2 = Path.Combine(dir, "Beta.temno");
        var p3 = Path.Combine(dir, "Missing.temno");
        var p4 = Path.Combine(dir, "Unlisted.temno");
        Directory.CreateDirectory(p1);
        Directory.CreateDirectory(p2);
        Directory.CreateDirectory(p4);
        File.WriteAllText(Path.Combine(p4, ProjectConstants.TimelineFilename), "{}");
        var registryFile = Path.Combine(dir, "project-registry.json");

        var prev = Environment.GetEnvironmentVariable("TEMNO_REGISTRY_PATH");
        try
        {
            Environment.SetEnvironmentVariable("TEMNO_REGISTRY_PATH", registryFile);

            var e1 = ProjectRegistry.Register(p1);
            ProjectRegistry.Register(p2);
            ProjectRegistry.Register(p3); // does not exist on disk

            // RemoveMissing drops only p3.
            Assert.Equal(1, ProjectRegistry.RemoveMissing());
            Assert.Equal(2, ProjectRegistry.Load().Count);
            Assert.Equal(0, ProjectRegistry.RemoveMissing());

            // UpdatePath preserves Id and CreatedDate while updating Url.
            var p1Renamed = Path.Combine(dir, "Alpha Renamed.temno");
            var updated = ProjectRegistry.UpdatePath(p1, p1Renamed);
            Assert.NotNull(updated);
            Assert.Equal(e1.Id, updated!.Id);
            Assert.Equal(e1.CreatedDate, updated.CreatedDate);
            Assert.Equal(p1Renamed, ProjectRegistry.ResolveEntryPath(updated), ignoreCase: true);

            // RegisterMany adds only new paths, skipping duplicates (even with trailing slash).
            var added = ProjectRegistry.RegisterMany([p2 + Path.DirectorySeparatorChar, p4, p4]);
            Assert.Equal(1, added);
            Assert.Equal(3, ProjectRegistry.Load().Count);

            // RemoveMany strips multiple entries in one pass.
            var removed = ProjectRegistry.RemoveMany([p1Renamed, p2]);
            Assert.Equal(2, removed);
            var remaining = ProjectRegistry.Load();
            Assert.Single(remaining);
            Assert.Equal(p4, ProjectRegistry.ResolveEntryPath(remaining[0]), ignoreCase: true);
        }
        finally
        {
            Environment.SetEnvironmentVariable("TEMNO_REGISTRY_PATH", prev);
            try { Directory.Delete(dir, recursive: true); } catch { /* ignore */ }
        }
    }
}
