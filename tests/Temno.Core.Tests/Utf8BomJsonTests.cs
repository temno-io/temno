using System.Text;
using System.Text.Json;
using Temno.Core.Agent;
using Temno.Core.IO;
using Temno.Core.Models;
using Temno.Core.Project;
using Xunit;

namespace Temno.Core.Tests;

[Collection("EnvRegistry")]
public sealed class Utf8BomJsonTests : IDisposable
{
    private static readonly byte[] Utf8Bom = [0xEF, 0xBB, 0xBF];
    private readonly string _root = Path.Combine(Path.GetTempPath(), "temno_utf8_bom_" + Guid.NewGuid().ToString("N"));
    private readonly string? _priorRegistryPath;

    public Utf8BomJsonTests()
    {
        Directory.CreateDirectory(_root);
        _priorRegistryPath = Environment.GetEnvironmentVariable("TEMNO_REGISTRY_PATH");
    }

    public void Dispose()
    {
        Environment.SetEnvironmentVariable("TEMNO_REGISTRY_PATH", _priorRegistryPath);
        ExternalMediaGrants.SetPathForTests(null);
        HostedTurnOrigins.SetPathForTests(null);
        if (Directory.Exists(_root))
            Directory.Delete(_root, recursive: true);
    }

    private static byte[] WithBom(string text) => [.. Utf8Bom, .. Encoding.UTF8.GetBytes(text)];

    [Fact]
    public void StripUtf8Bom_StripsOnlyLeadingThreeByteBom()
    {
        Assert.Equal("{\"a\":1}"u8.ToArray(), JsonOptions.StripUtf8Bom(WithBom("{\"a\":1}")).ToArray());
        Assert.Equal("{\"a\":1}"u8.ToArray(), JsonOptions.StripUtf8Bom("{\"a\":1}"u8).ToArray());
        Assert.Empty(JsonOptions.StripUtf8Bom(ReadOnlySpan<byte>.Empty).ToArray());
        Assert.Equal(new byte[] { 0xEF, 0xBB }, JsonOptions.StripUtf8Bom(new byte[] { 0xEF, 0xBB }).ToArray());
        Assert.Equal(new byte[] { 0xEF, 0xBB, 0x00 }, JsonOptions.StripUtf8Bom(new byte[] { 0xEF, 0xBB, 0x00 }).ToArray());

        var bomArray = WithBom("[1,2]");
        using var doc = JsonDocument.Parse(JsonOptions.StripUtf8BomMemory(bomArray));
        Assert.Equal(2, doc.RootElement.GetArrayLength());
    }

    [Fact]
    public void ProjectRegistry_LoadsUtf8BomPrefixedJson_AndSavesWithoutBom()
    {
        var registryPath = Path.Combine(_root, "project-registry.json");
        var packagePath = Path.Combine(_root, "Demo.temno");
        Directory.CreateDirectory(packagePath);
        var url = new Uri(Path.GetFullPath(packagePath)).AbsoluteUri;
        var id = Guid.NewGuid();

        File.WriteAllBytes(registryPath, WithBom($$"""
            [
              {
                "id": "{{id}}",
                "url": "{{url}}",
                "createdDate": "2026-12-01T00:00:00+00:00",
                "lastOpenedDate": "2026-12-01T01:00:00+00:00"
              }
            ]
            """));

        Environment.SetEnvironmentVariable("TEMNO_REGISTRY_PATH", registryPath);

        var loaded = ProjectRegistry.Load();
        Assert.Single(loaded);
        Assert.Equal(id, loaded[0].Id);
        Assert.Equal("Demo", loaded[0].Name);

        ProjectRegistry.Save(loaded);
        var saved = File.ReadAllBytes(registryPath);
        Assert.False(saved.AsSpan().StartsWith(Utf8Bom));
    }

    [Fact]
    public void ProjectPackage_ReadsBomPrefixedProjectAndManifest()
    {
        var pkg = Path.Combine(_root, "BomPkg.temno");
        Directory.CreateDirectory(pkg);

        var timeline = new Timeline { Width = 1920, Height = 1080, Fps = 30 };
        var projectFile = new ProjectFile
        {
            Timelines = [timeline],
            ActiveTimelineId = timeline.Id,
            OpenTimelineIds = [timeline.Id],
        };
        var manifest = new MediaManifest
        {
            Entries = [new MediaManifestEntry { Id = "clip-1", Name = "Intro.mp4", Type = ClipType.video }],
        };

        File.WriteAllBytes(
            Path.Combine(pkg, ProjectConstants.TimelineFilename),
            [.. Utf8Bom, .. projectFile.Encode()]);
        File.WriteAllBytes(
            Path.Combine(pkg, ProjectConstants.ManifestFilename),
            [.. Utf8Bom, .. manifest.Encode()]);

        var contents = ProjectPackage.Read(pkg);
        Assert.Single(contents.ProjectFile.Timelines);
        Assert.Equal(timeline.Id, contents.ProjectFile.ActiveTimelineId);
        Assert.False(contents.ManifestUnreadable);
        Assert.NotNull(contents.Manifest);
        Assert.Single(contents.Manifest!.Entries);
        Assert.Equal("Intro.mp4", contents.Manifest.Entries[0].Name);

        // Legacy bare Timeline root with UTF-8 BOM
        var legacyJson = JsonSerializer.Serialize(timeline, JsonOptions.ForProject);
        var decodedLegacy = ProjectFile.Decode(WithBom(legacyJson));
        Assert.Single(decodedLegacy.Timelines);
        Assert.Equal(timeline.Id, decodedLegacy.ActiveTimelineId);
    }

    [Fact]
    public void ChatSessionStore_LoadsBomPrefixedSession()
    {
        var pkg = Path.Combine(_root, "ChatPkg.temno");
        var session = new ChatSession { Title = "BOM Chat" };
        var chatDir = ChatSessionStore.DirectoryPath(pkg);
        Directory.CreateDirectory(chatDir);
        File.WriteAllBytes(
            Path.Combine(chatDir, ChatSessionStore.FileName(session)),
            [.. Utf8Bom, .. ChatSessionStore.Encode(session)]);

        var sessions = ChatSessionStore.Load(pkg);
        Assert.Single(sessions);
        Assert.Equal("BOM Chat", sessions[0].Title);
    }

    [Fact]
    public void ExternalMediaGrants_And_HostedTurnOrigins_ReadBomPrefixedFiles()
    {
        var grantsFile = Path.Combine(_root, "external-media-grants.json");
        var pkgPath = Path.Combine(_root, "GrantPkg.temno");
        var mediaPath = Path.Combine(_root, "clip.mp4");
        Directory.CreateDirectory(pkgPath);
        File.WriteAllText(mediaPath, "x");

        ExternalMediaGrants.SetPathForTests(grantsFile);
        ExternalMediaGrants.Add(pkgPath, [new ExternalMediaGrant(mediaPath, mediaPath)]);
        File.WriteAllBytes(grantsFile, [.. Utf8Bom, .. File.ReadAllBytes(grantsFile)]);
        ExternalMediaGrants.SetPathForTests(grantsFile);

        var loadedGrants = ExternalMediaGrants.For(pkgPath);
        Assert.Single(loadedGrants);
        Assert.Equal(mediaPath, loadedGrants[0].Path);

        var originsFile = Path.Combine(_root, "hosted-turn-origins.json");
        var key = Guid.NewGuid().ToString();
        HostedTurnOrigins.SetPathForTests(originsFile);
        HostedTurnOrigins.Record(key, "acct-1", "sub-1");
        File.WriteAllBytes(originsFile, [.. Utf8Bom, .. File.ReadAllBytes(originsFile)]);
        HostedTurnOrigins.SetPathForTests(originsFile);

        Assert.True(HostedTurnOrigins.Matches(key, "acct-1", "sub-1", null));
    }
}
