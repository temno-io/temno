using System.Text.Json;
using System.Text.Json.Nodes;
using Temno.Core.Editing;
using Temno.Core.Generation;
using Temno.Core.IO;
using Temno.Core.Models;
using Temno.Core.Preview;
using Temno.Core.Session;
using Temno.Core.Ui;
using Temno.Mcp;
using Xunit;

namespace Temno.Core.Tests;

[Collection("EnvRegistry")]
public sealed class MediaLibraryAndRelinkTests : IDisposable
{
    private readonly string _tempRoot = Path.Combine(Path.GetTempPath(), "temno-media-relink-" + Guid.NewGuid().ToString("N"));

    public MediaLibraryAndRelinkTests()
    {
        Directory.CreateDirectory(_tempRoot);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempRoot))
                Directory.Delete(_tempRoot, recursive: true);
        }
        catch { }
    }

    private string CreatePackageDir(string name = "Proj.temno")
    {
        var dir = Path.Combine(_tempRoot, name);
        Directory.CreateDirectory(Path.Combine(dir, "media"));
        return dir;
    }

    private static ProjectSession CreateSession(string? packagePath = null)
    {
        var session = ProjectSession.CreateNew();
        if (packagePath is not null)
        {
            session.Save(packagePath);
            session = ProjectSession.Open(packagePath);
        }
        return session;
    }

    private static MediaManifestEntry AddEntry(
        ProjectSession session,
        string id,
        string name,
        ClipType type = ClipType.video,
        MediaSource? source = null,
        double duration = 10,
        string? folderId = null,
        string? colorLabel = null,
        List<string>? tags = null,
        int? width = 1920,
        int? height = 1080,
        GenerationInput? generationInput = null)
    {
        var entry = new MediaManifestEntry
        {
            Id = id,
            Name = name,
            Type = type,
            Source = source ?? MediaSource.Project($"media/{id}.mp4"),
            Duration = duration,
            FolderId = folderId,
            ColorLabel = colorLabel,
            Tags = tags,
            SourceWidth = width,
            SourceHeight = height,
            GenerationInput = generationInput,
        };
        session.Manifest.Entries.Add(entry);
        return entry;
    }

    private static readonly byte[] MinimalPng =
    [
        0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A,
        0x00, 0x00, 0x00, 0x0D, 0x49, 0x48, 0x44, 0x52,
        0x00, 0x00, 0x00, 0x01, 0x00, 0x00, 0x00, 0x01,
        0x08, 0x02, 0x00, 0x00, 0x00, 0x90, 0x77, 0x53,
        0xDE, 0x00, 0x00, 0x00, 0x0C, 0x49, 0x44, 0x41,
        0x54, 0x08, 0xD7, 0x63, 0xF8, 0xCF, 0xC0, 0x00,
        0x00, 0x03, 0x01, 0x01, 0x00, 0x18, 0xDD, 0x8D,
        0xB0, 0x00, 0x00, 0x00, 0x00, 0x49, 0x45, 0x4E,
        0x44, 0xAE, 0x42, 0x60, 0x82,
    ];

    // --- 1. Manifest additive schema & Mac compatibility ---

    [Fact]
    public void Manifest_ColorLabelAndTags_RoundTripAndOmitWhenEmpty()
    {
        var manifest = new MediaManifest
        {
            Folders =
            [
                new MediaFolder { Id = "F1", Name = "B-Roll", ColorLabel = "GREEN" },
                new MediaFolder { Id = "F2", Name = "Plain", ColorLabel = "  " },
            ],
            Entries =
            [
                new MediaManifestEntry
                {
                    Id = "M1",
                    Name = "Shot 1",
                    Type = ClipType.video,
                    Source = MediaSource.Project("media/shot1.mp4"),
                    ColorLabel = "Blue",
                    Tags = ["  b-roll ", "B-ROLL", "selects", ""],
                },
                new MediaManifestEntry
                {
                    Id = "M2",
                    Name = "Plain Shot",
                    Type = ClipType.image,
                    Source = MediaSource.Project("media/plain.png"),
                    ColorLabel = "",
                    Tags = [],
                },
            ],
        };

        var json = manifest.Encode();
        using var doc = JsonDocument.Parse(json);
        var entries = doc.RootElement.GetProperty("entries");
        Assert.Equal("blue", entries[0].GetProperty("colorLabel").GetString());
        Assert.Equal(
            new[] { "b-roll", "selects" },
            entries[0].GetProperty("tags").EnumerateArray().Select(e => e.GetString()!).ToArray());
        // Mac compatibility: empty colorLabel and tags MUST be omitted from JSON
        Assert.False(entries[1].TryGetProperty("colorLabel", out _));
        Assert.False(entries[1].TryGetProperty("tags", out _));

        var folders = doc.RootElement.GetProperty("folders");
        Assert.Equal("green", folders[0].GetProperty("colorLabel").GetString());
        Assert.False(folders[1].TryGetProperty("colorLabel", out _));

        var decoded = MediaManifest.Decode(json);
        Assert.Equal("blue", decoded.Entries[0].ColorLabel);
        Assert.Equal(["b-roll", "selects"], decoded.Entries[0].Tags);
        Assert.Null(decoded.Entries[1].ColorLabel);
        Assert.Null(decoded.Entries[1].Tags);
        Assert.Equal("green", decoded.Folders[0].ColorLabel);
        Assert.Null(decoded.Folders[1].ColorLabel);
    }

    // --- 2. Folder CRUD, Delete semantics, Labels, Tags, Unused & Undo ---

    [Fact]
    public void FolderCrud_RenameMoveDelete_HonorsContentsChoiceAndSingleStepUndo()
    {
        var session = CreateSession();
        Assert.True(MediaLibraryCommands.CreateFolder(session, "Footage", null, out var rootBin).Ok);
        Assert.True(MediaLibraryCommands.CreateFolder(session, "Raw", rootBin, out var childBin).Ok);
        Assert.True(MediaLibraryCommands.RenameFolder(session, childBin!, "Selects").Ok);
        Assert.Equal("Footage/Selects", MediaLibraryCommands.FolderPathString(session.Manifest, childBin));

        // Cycle rejection
        var cycle = MediaLibraryCommands.MoveFolders(session, [rootBin!], childBin);
        Assert.False(cycle.Ok);

        // Add media + timeline in childBin + clip referencing the media
        var m1 = AddEntry(session, "M1", "Interview", folderId: childBin);
        var tl = session.ActiveTimeline;
        tl.FolderId = childBin;
        tl.Tracks[0].Clips.Add(new Clip { Id = "C1", MediaRef = "M1", MediaType = ClipType.video, StartFrame = 0, DurationFrames = 60 });
        tl.Tracks[0].Clips.Add(new Clip { Id = "C2", MediaRef = "M2", MediaType = ClipType.video, StartFrame = 60, DurationFrames = 60 });
        tl.Transitions.Add(new Transition { Id = "TR1", ClipIdA = "C1", ClipIdB = "C2", Type = TransitionType.CrossDissolve, DurationFrames = 10 });

        // Delete childBin with deleteContents: false -> assets move to rootBin, timelines reparent to root (null)
        var delKeep = MediaLibraryCommands.DeleteFolders(session, [childBin!], deleteContents: false, out var keepOutcome);
        Assert.True(delKeep.Ok);
        Assert.Equal(1, keepOutcome.AssetsMoved);
        Assert.Equal(0, keepOutcome.AssetsDeleted);
        Assert.Equal(rootBin, m1.FolderId);
        Assert.Null(tl.FolderId);
        Assert.Single(tl.Transitions);

        // Undo restores childBin, asset folderId, and timeline folderId in 1 step
        Assert.True(session.CanUndo());
        session.Undo();
        Assert.Contains(session.Manifest.Folders, f => f.Id == childBin);
        Assert.Equal(childBin, session.Manifest.Entries.Single(e => e.Id == "M1").FolderId);
        Assert.Equal(childBin, session.ActiveTimeline.FolderId);

        // Delete rootBin with deleteContents: true -> deletes descendants, M1, C1, and TR1; timeline still reparents to root
        var delAll = MediaLibraryCommands.DeleteFolders(session, [rootBin!], deleteContents: true, out var dropOutcome);
        Assert.True(delAll.Ok);
        Assert.Equal(2, dropOutcome.FoldersRemoved);
        Assert.Equal(1, dropOutcome.AssetsDeleted);
        Assert.Equal(1, dropOutcome.ClipsRemoved);
        Assert.Empty(session.Manifest.Folders);
        Assert.DoesNotContain(session.Manifest.Entries, e => e.Id == "M1");
        Assert.DoesNotContain(session.ActiveTimeline.Tracks[0].Clips, c => c.Id == "C1");
        Assert.Empty(session.ActiveTimeline.Transitions);
        Assert.Null(session.ActiveTimeline.FolderId);

        // Single undo restores all
        Assert.True(session.CanUndo());
        session.Undo();
        Assert.Equal(2, session.Manifest.Folders.Count);
        Assert.Single(session.Manifest.Entries);
        Assert.Equal(2, session.ActiveTimeline.Tracks[0].Clips.Count);
        Assert.Single(session.ActiveTimeline.Transitions);
    }

    [Fact]
    public void CreateFolderFromSelection_LabelsTagsAndSelectUnused_WorkAtomically()
    {
        var session = CreateSession();
        AddEntry(session, "M1", "Used Clip", ClipType.video);
        AddEntry(session, "M2", "Unused Clip", ClipType.image);
        AddEntry(session, "M3", "Unused Audio", ClipType.audio);
        session.ActiveTimeline.Tracks[0].Clips.Add(new Clip { Id = "C1", MediaRef = "M1", MediaType = ClipType.video, StartFrame = 0, DurationFrames = 30 });

        var unused = MediaLibraryCommands.SelectUnusedMedia(session);
        Assert.Equal(["M2", "M3"], unused.OrderBy(x => x).ToArray());

        Assert.True(MediaLibraryCommands.CreateFolderFromSelection(session, "Unused Bin", null, ["M2", "M3"], out var binId).Ok);
        Assert.NotNull(binId);
        Assert.Equal(binId, session.Manifest.Entries.Single(e => e.Id == "M2").FolderId);
        Assert.Equal(binId, session.Manifest.Entries.Single(e => e.Id == "M3").FolderId);

        Assert.True(MediaLibraryCommands.SetMediaLabel(session, ["M2", "M3"], "violet").Ok);
        Assert.All(session.Manifest.Entries.Where(e => e.Id is "M2" or "M3"), e => Assert.Equal("violet", e.ColorLabel));
        Assert.False(MediaLibraryCommands.SetMediaLabel(session, ["M2"], "chartreuse").Ok);

        Assert.True(MediaLibraryCommands.AddMediaTags(session, ["M2", "M3"], ["b-roll", " selects "]).Ok);
        Assert.True(MediaLibraryCommands.RemoveMediaTag(session, ["M2"], "SELECTS").Ok);
        Assert.Equal(["b-roll"], session.Manifest.Entries.Single(e => e.Id == "M2").Tags);
        Assert.Equal(["b-roll", "selects"], session.Manifest.Entries.Single(e => e.Id == "M3").Tags);
    }

    // --- 3. Query, Sort, Filter, Live Search & Source Tab Rename Sync ---

    [Fact]
    public void MediaLibraryQuery_FiltersSortsSearchesNameAndTagsAcrossProject()
    {
        var pkg = CreatePackageDir("QueryProj.temno");
        var onlinePath = Path.Combine(pkg, "media", "a.png");
        File.WriteAllBytes(onlinePath, MinimalPng);

        var session = CreateSession(pkg);
        MediaLibraryCommands.CreateFolder(session, "Nested", null, out var nestedId);

        AddEntry(session, "M1", "Alpha Video", ClipType.video, MediaSource.Project("media/missing.mp4"),
            duration: 30, folderId: nestedId, colorLabel: "green", tags: ["hero", "outdoor"]);
        AddEntry(session, "M2", "Beta Still", ClipType.image, MediaSource.Project("media/a.png"),
            duration: 0, folderId: null, colorLabel: "blue", tags: ["studio"],
            generationInput: new GenerationInput { Prompt = "sunset", Model = "imagen" });
        AddEntry(session, "M3", "Gamma Audio", ClipType.audio, MediaSource.Project("media/a.png"),
            duration: 12, folderId: nestedId, colorLabel: null, tags: ["music"]);

        session.ActiveTimeline.Tracks[0].Clips.Add(new Clip { Id = "C1", MediaRef = "M2", MediaType = ClipType.image, StartFrame = 0, DurationFrames = 60 });
        session.ActiveTimeline.Tracks[0].Clips.Add(new Clip { Id = "C2", MediaRef = "M2", MediaType = ClipType.image, StartFrame = 60, DurationFrames = 60 });

        var usages = MediaLibraryQuery.BuildTimelineUsageMap(session);
        Assert.Equal(2, usages["M2"].Count);
        Assert.All(usages["M2"], u => Assert.Equal("V2", u.TrackLabel));

        var foldersState = MediaLibraryViewState.Default;

        // Live search searches across project (even nested folder!) and highlights matched tags
        var tagSearch = MediaLibraryQuery.Execute(
            session, currentFolderId: null, foldersState,
            MediaLibraryFilter.Empty with { SearchText = "outdoor" });
        Assert.Single(tagSearch.Items);
        Assert.Equal("M1", tagSearch.Items[0].Entry.Id);
        Assert.Equal(["outdoor"], tagSearch.Items[0].MatchedTags);

        // Filter: OfflineOnly finds M1 even from root
        var offline = MediaLibraryQuery.Execute(
            session, null, foldersState,
            MediaLibraryFilter.Empty with { OfflineOnly = true });
        Assert.Equal(["M1"], offline.Items.Select(x => x.Entry.Id).ToArray());

        // Filter: AiGeneratedOnly finds M2
        var aiOnly = MediaLibraryQuery.Execute(
            session, null, foldersState,
            MediaLibraryFilter.Empty with { AiGeneratedOnly = true });
        Assert.Equal(["M2"], aiOnly.Items.Select(x => x.Entry.Id).ToArray());

        // Filter: Unlabeled ("none") finds M3
        var unlabeled = MediaLibraryQuery.Execute(
            session, null, foldersState,
            MediaLibraryFilter.Empty with { ColorLabel = MediaLabelPalette.NoneFilterToken });
        Assert.Equal(["M3"], unlabeled.Items.Select(x => x.Entry.Id).ToArray());

        // Sort: Duration descending across flat project -> M1 (30s), M3 (12s), M2 (0s)
        var byDur = MediaLibraryQuery.Execute(
            session, null,
            foldersState.WithGroupBy(MediaLibraryGroupBy.None) with { SortField = MediaLibrarySortField.Duration, SortAscending = false },
            MediaLibraryFilter.Empty);
        Assert.Equal(["M1", "M3", "M2"], byDur.Items.Select(x => x.Entry.Id).ToArray());

        // Sort: InTimeline descending -> M2 (2 clips) first
        var byUsage = MediaLibraryQuery.Execute(
            session, null,
            foldersState.WithGroupBy(MediaLibraryGroupBy.None) with { SortField = MediaLibrarySortField.InTimeline, SortAscending = false },
            MediaLibraryFilter.Empty);
        Assert.Equal("M2", byUsage.Items[0].Entry.Id);

        // PreviewTabController rename sync
        var tabs = new PreviewTabController();
        tabs.OpenMedia("M2", "Beta Still", ClipType.image);
        Assert.True(EditCommands.RenameMediaEntry(session, "M2", "Hero Poster").Ok);
        Assert.True(tabs.SyncMediaNames(session.Manifest.Entries.ToDictionary(e => e.Id, e => e.Name)));
        Assert.Equal("Hero Poster", tabs.Active.Title);

        // InspectorProjectSummary attention title/body
        var summary = InspectorProjectSummary.FromSession(session);
        Assert.Equal(1, summary.ReportableProblemCount);
        Assert.Equal("1 media file is offline", summary.AttentionTitle);
        Assert.Contains("can’t be found on disk", summary.AttentionBody);
    }

    // --- 4. Portable In-Package Relink vs External Relink, Suggestions & Batch ---

    [Fact]
    public void Relink_InPackageMediaStaysPortable_ExternalUsesGrant_SuggestionsMatchRenamedFile()
    {
        var pkg = CreatePackageDir("Repro.temno");
        var upscaledPath = Path.Combine(pkg, "media", "sample-upscaled.png");
        File.WriteAllBytes(upscaledPath, MinimalPng);

        var externalDir = Path.Combine(_tempRoot, "ExternalMedia");
        Directory.CreateDirectory(externalDir);
        var externalPng = Path.Combine(externalDir, "outside.png");
        File.WriteAllBytes(externalPng, MinimalPng);
        var wrongVideo = Path.Combine(externalDir, "clip.mp4");
        File.WriteAllBytes(wrongVideo, [0, 0, 0, 0]);

        var session = CreateSession(pkg);
        // Missing media/gen-repro.png while unreferenced media/sample-upscaled.png sits in media/
        var mRepro = AddEntry(session, "REPRO-1", "Upscaled still",
            ClipType.image, MediaSource.Project("media/gen-repro.png"), duration: 0, width: 1, height: 1);
        var mExt = AddEntry(session, "EXT-1", "External Image",
            ClipType.image, MediaSource.External(Path.Combine(externalDir, "missing-outside.png")), duration: 0);

        // FindOfflineEntries attaches unreferenced sample-upscaled.png as portable in-package suggestion
        var offline = MediaRelinkPlanner.FindOfflineEntries(session, focusMediaRef: mRepro.Id);
        Assert.Equal(mRepro.Id, offline[0].MediaRef);
        var cand = offline[0].SuggestedMatch;
        Assert.NotNull(cand);
        Assert.True(cand.IsPortable);
        Assert.Equal("media/sample-upscaled.png", cand.ProjectRelativePath);
        Assert.Equal("suggested", cand.SourceKind);

        // Reject incompatible ClipType (.mp4 for image entry)
        var bad = EditCommands.RelinkMediaEntry(session, mRepro.Id, wrongVideo);
        Assert.False(bad.Ok);

        // Batch relink BOTH in a single undo step: mRepro -> portable project source (no external grant!), mExt -> external source (with grant)
        var batch = EditCommands.RelinkMediaEntries(
            session,
            [
                new RelinkMediaRequest(mRepro.Id, upscaledPath, UpdateDisplayName: false),
                new RelinkMediaRequest(mExt.Id, externalPng, UpdateDisplayName: true),
            ]);
        Assert.True(batch.Ok);

        var reproAfter = session.Manifest.Entries.Single(e => e.Id == mRepro.Id);
        var projSrc = Assert.IsType<MediaSource.ProjectSource>(reproAfter.Source);
        Assert.Equal("media/sample-upscaled.png", projSrc.RelativePath);
        Assert.Equal("Upscaled still", reproAfter.Name); // display name preserved when UpdateDisplayName=false
        Assert.False(MediaLibraryQuery.IsEntryOffline(session, reproAfter, out _, out _));

        var extAfter = session.Manifest.Entries.Single(e => e.Id == mExt.Id);
        var extSrc = Assert.IsType<MediaSource.ExternalSource>(extAfter.Source);
        Assert.Equal(Path.GetFullPath(externalPng), extSrc.AbsolutePath);
        Assert.Equal("outside", extAfter.Name); // display name updated when UpdateDisplayName=true
        Assert.False(MediaLibraryQuery.IsEntryOffline(session, extAfter, out _, out _));
        Assert.False(session.Resolver.IsBlocked(extAfter)); // Grant recorded

        // Single undo reverts BOTH relinks together
        Assert.True(session.CanUndo());
        session.Undo();
        Assert.Equal("media/gen-repro.png", Assert.IsType<MediaSource.ProjectSource>(session.Manifest.Entries.Single(e => e.Id == mRepro.Id).Source).RelativePath);
        Assert.Equal("External Image", session.Manifest.Entries.Single(e => e.Id == mExt.Id).Name);
    }

    [Fact]
    public void RelinkFromFolder_AndMatchSiblings_ResolveNestedAndSiblingFiles()
    {
        var pkg = CreatePackageDir("FolderRelink.temno");
        var searchRoot = Path.Combine(_tempRoot, "RecoveredDrive");
        var subDir = Path.Combine(searchRoot, "Day2");
        Directory.CreateDirectory(subDir);
        var f1 = Path.Combine(searchRoot, "shotA.png");
        var f2 = Path.Combine(subDir, "shotB.png");
        File.WriteAllBytes(f1, MinimalPng);
        File.WriteAllBytes(f2, MinimalPng);

        var session = CreateSession(pkg);
        AddEntry(session, "M1", "Shot A", ClipType.image, MediaSource.External(@"Z:\old\shotA.png"), duration: 0);
        AddEntry(session, "M2", "Shot B", ClipType.image, MediaSource.External(@"Z:\old\shotB.png"), duration: 0);
        AddEntry(session, "M3", "Shot C", ClipType.image, MediaSource.External(@"Z:\old\shotC.png"), duration: 0);

        // MatchSiblings from f1 finds sibling files in the same folder
        var sib2 = Path.Combine(searchRoot, "shotC.png");
        File.WriteAllBytes(sib2, MinimalPng);
        var offlineBefore = MediaRelinkPlanner.FindOfflineEntries(session);
        var siblings = MediaRelinkPlanner.MatchSiblings(session.PackagePath, offlineBefore.Where(e => e.MediaRef != "M1").ToList(), f1);
        Assert.True(siblings.ContainsKey("M3"));
        Assert.Equal("sibling", siblings["M3"].SourceKind);

        // Recursive folder relink recovers all 3 in one undo step
        var res = EditCommands.RelinkOfflineMediaFromFolder(session, searchRoot, probeEntry: null, out var outcome);
        Assert.True(res.Ok);
        Assert.Equal(3, outcome.RelinkedCount);
        Assert.Equal(3, outcome.TotalOfflineCount);
        Assert.Equal(3, outcome.RelinkedMediaRefs.Count);
        Assert.All(session.Manifest.Entries, e => Assert.False(MediaLibraryQuery.IsEntryOffline(session, e, out _, out _)));
    }

    // --- 5. MCP Parity: get_media, organize_media, import_media (directory), relink_media ---

    [Fact]
    public void Mcp_GetMedia_OrganizeMedia_ImportDirectory_AndPortableRelink()
    {
        var pkg = CreatePackageDir("McpProj.temno");
        var importDir = Path.Combine(_tempRoot, "DropFolder");
        var nestedDir = Path.Combine(importDir, "Stills", "Hero");
        Directory.CreateDirectory(nestedDir);
        File.WriteAllBytes(Path.Combine(importDir, "root.png"), MinimalPng);
        File.WriteAllBytes(Path.Combine(nestedDir, "poster.png"), MinimalPng);
        File.WriteAllText(Path.Combine(importDir, "notes.txt"), "ignored");

        var session = CreateSession(pkg);
        ProjectHub.ActiveSession = session;
        try
        {
            // 1. import_media directory mirroring in one undo step
            var impRes = ToolExecutor.Execute("import_media", new JsonObject
            {
                ["source"] = new JsonObject { ["path"] = importDir },
            });
            Assert.False(impRes.IsError, string.Join(" ", impRes.Content.Select(c => c.Text)));
            var impJson = JsonNode.Parse(impRes.Content[0].Text!)!.AsObject();
            Assert.Equal("ready", impJson["status"]?.GetValue<string>());
            Assert.Equal(2, impJson["imported"]?.GetValue<int>());
            Assert.Equal(2, session.Manifest.Entries.Count);
            Assert.True(session.Manifest.Folders.Count >= 3); // DropFolder, DropFolder/Stills, DropFolder/Stills/Hero

            // Empty directory refused cleanly
            var emptyDir = Path.Combine(_tempRoot, "EmptyDrop");
            Directory.CreateDirectory(emptyDir);
            var emptyRes = ToolExecutor.Execute("import_media", new JsonObject
            {
                ["source"] = new JsonObject { ["path"] = emptyDir },
            });
            Assert.True(emptyRes.IsError);

            // 2. organize_media nested paths + moves + renames + cycle check
            var orgRes = ToolExecutor.Execute("organize_media", new JsonObject
            {
                ["createFolders"] = new JsonArray("Footage/Selects"),
                ["moves"] = new JsonArray(new JsonObject
                {
                    ["items"] = new JsonArray(session.Manifest.Entries[0].Id),
                    ["into"] = "Footage/Selects",
                }),
                ["renames"] = new JsonArray(new JsonObject
                {
                    ["item"] = session.Manifest.Entries[0].Id,
                    ["name"] = "Hero Root Still",
                }),
            });
            Assert.False(orgRes.IsError, string.Join(" ", orgRes.Content.Select(c => c.Text)));
            Assert.Equal("Hero Root Still", session.Manifest.Entries[0].Name);
            Assert.Equal("Footage/Selects", MediaLibraryCommands.FolderPathString(session.Manifest, session.Manifest.Entries[0].FolderId));

            // Cycle via organize_media rejected before mutating
            var cycleRes = ToolExecutor.Execute("organize_media", new JsonObject
            {
                ["moves"] = new JsonArray(new JsonObject
                {
                    ["items"] = new JsonArray("Footage"),
                    ["into"] = "Footage/Selects",
                }),
            });
            Assert.True(cycleRes.IsError);

            // 3. get_media with folder filter (includes descendants) + unfiltered folders list
            var scopedRes = ToolExecutor.Execute("get_media", new JsonObject { ["folder"] = "Footage" });
            Assert.False(scopedRes.IsError, string.Join(" ", scopedRes.Content.Select(c => c.Text)));
            var scopedJson = JsonNode.Parse(scopedRes.Content[0].Text!)!.AsObject();
            var scopedMedia = scopedJson["assets"]!.AsArray();
            Assert.Single(scopedMedia);
            Assert.Equal("Hero Root Still", scopedMedia[0]!["name"]?.GetValue<string>());
            Assert.Equal("Footage/Selects", scopedMedia[0]!["folder"]?.GetValue<string>());

            // Unknown folder path returns clear error
            var unknownFolderRes = ToolExecutor.Execute("get_media", new JsonObject { ["folder"] = "Does/Not/Exist" });
            Assert.True(unknownFolderRes.IsError);

            // Unfiltered get_media returns folders[]
            var allRes = ToolExecutor.Execute("get_media", new JsonObject());
            Assert.False(allRes.IsError);
            var allJson = JsonNode.Parse(allRes.Content[0].Text!)!.AsObject();
            Assert.NotNull(allJson["folders"]);
            Assert.True(allJson["folders"]!.AsArray().Count >= 4);

            // 4. relink_media to a file inside <package>/media/ stays portable!
            var pkgStill = Path.Combine(pkg, "media", "fresh-portable.png");
            File.WriteAllBytes(pkgStill, MinimalPng);
            var relinkRes = ToolExecutor.Execute("relink_media", new JsonObject
            {
                ["mediaRef"] = session.Manifest.Entries[0].Id,
                ["path"] = pkgStill,
            });
            Assert.False(relinkRes.IsError, string.Join(" ", relinkRes.Content.Select(c => c.Text)));
            var relinkJson = JsonNode.Parse(relinkRes.Content[0].Text!)!.AsObject();
            Assert.True(relinkJson["portable"]?.GetValue<bool>());
            Assert.IsType<MediaSource.ProjectSource>(session.Manifest.Entries[0].Source);
        }
        finally
        {
            ProjectHub.ActiveSession = null;
        }
    }

    [Fact]
    public void Mcp_ImportDirectory_IntoNewNamedFolder_IsSingleUndo_AndFailureCreatesNoFolder()
    {
        var pkg = CreatePackageDir("McpDirUndo.temno");
        var importDir = Path.Combine(_tempRoot, "DayOne");
        Directory.CreateDirectory(Path.Combine(importDir, "Cards"));
        File.WriteAllBytes(Path.Combine(importDir, "Cards", "a.png"), MinimalPng);

        var emptyDir = Path.Combine(_tempRoot, "EmptyShoot");
        Directory.CreateDirectory(emptyDir);

        var session = CreateSession(pkg);
        ProjectHub.ActiveSession = session;
        try
        {
            // Failed import into a brand-new named destination must NOT leave an orphan folder behind
            var failRes = ToolExecutor.Execute("import_media", new JsonObject
            {
                ["source"] = new JsonObject { ["path"] = emptyDir },
                ["folder"] = "Shoots/ShouldNotExist",
            });
            Assert.True(failRes.IsError);
            Assert.Empty(session.Manifest.Folders);

            // Successful import into a brand-new named destination commits in ONE undo step
            var okRes = ToolExecutor.Execute("import_media", new JsonObject
            {
                ["source"] = new JsonObject { ["path"] = importDir },
                ["folder"] = "Shoots/Day1",
            });
            Assert.False(okRes.IsError, string.Join(" ", okRes.Content.Select(c => c.Text)));
            Assert.Single(session.Manifest.Entries);
            Assert.Equal(
                "Shoots/Day1/DayOne/Cards",
                MediaLibraryCommands.FolderPathString(session.Manifest, session.Manifest.Entries[0].FolderId));

            // One Undo removes both imported assets AND the newly created destination folder chain
            Assert.True(session.CanUndo());
            session.Undo();
            Assert.Empty(session.Manifest.Entries);
            Assert.Empty(session.Manifest.Folders);
        }
        finally
        {
            ProjectHub.ActiveSession = null;
        }
    }

    [Fact]
    public void MediaRelinkPlanner_SkipsRedirectedPathsWithoutProbing()
    {
        var pkg = CreatePackageDir("RelinkRedirect.temno");
        var outsideDir = Path.Combine(_tempRoot, "OutsideTarget");
        var searchDir = Path.Combine(_tempRoot, "SearchRoot");
        Directory.CreateDirectory(outsideDir);
        Directory.CreateDirectory(searchDir);

        var secretTarget = Path.Combine(outsideDir, "missing.png");
        File.WriteAllBytes(secretTarget, MinimalPng);

        var junctionDir = Path.Combine(searchDir, "LinkedSub");
        bool createdJunction = false;
        try
        {
            if (OperatingSystem.IsWindows())
            {
                using var proc = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
                {
                    FileName = "cmd.exe",
                    Arguments = $"/c mklink /J \"{junctionDir}\" \"{outsideDir}\"",
                    CreateNoWindow = true,
                    UseShellExecute = false,
                });
                proc?.WaitForExit(5000);
                createdJunction = proc?.ExitCode == 0 && Directory.Exists(junctionDir);
            }
            else
            {
                Directory.CreateSymbolicLink(junctionDir, outsideDir);
                createdJunction = Directory.Exists(junctionDir);
            }
        }
        catch { }

        Assert.True(createdJunction, "Test requires creating a directory junction/symlink.");

        var session = CreateSession(pkg);
        AddEntry(session, "M1", "Missing Still", ClipType.image, MediaSource.Project("media/missing.png"));
        var offline = MediaRelinkPlanner.FindOfflineEntries(session);
        Assert.Single(offline);

        // Both a junction root AND a junction subdir must skip redirected files before calling dimensionProbe!
        var probeCalls = 0;
        (int?, int?) SpyProbe(string path, ClipType type)
        {
            probeCalls++;
            return (100, 100);
        }

        Assert.True(MediaRelinkPlanner.IsRedirectedPath(Path.Combine(junctionDir, "missing.png"), out var resolved));
        Assert.NotNull(resolved);

        var viaSub = MediaRelinkPlanner.PlanFolderRelink(pkg, offline, searchDir, SpyProbe);
        Assert.Empty(viaSub);
        Assert.Equal(0, probeCalls);

        var viaRoot = MediaRelinkPlanner.PlanFolderRelink(pkg, offline, junctionDir, SpyProbe);
        Assert.Empty(viaRoot);
        Assert.Equal(0, probeCalls);

        var viaSibling = MediaRelinkPlanner.MatchSiblings(pkg, offline, Path.Combine(junctionDir, "other.png"), SpyProbe);
        Assert.Empty(viaSibling);
        Assert.Equal(0, probeCalls);
    }

    [Fact]
    public void MediaDragIds_RoundTrip_PlainStringPayload_And_CanDropFolderInto_RejectsCyclesAndNoOps()
    {
        var encoded = MediaLibraryScope.EncodeDragIds(["M1", "M2", "M1", " ", "M3"]);
        Assert.Equal("M1\nM2\nM3", encoded);
        Assert.Equal(["M1", "M2", "M3"], MediaLibraryScope.DecodeDragIds(encoded));
        Assert.Empty(MediaLibraryScope.DecodeDragIds(null));
        Assert.Empty(MediaLibraryScope.DecodeDragIds("   "));

        var folders = new List<MediaFolder>
        {
            new() { Id = "F-ROOT", Name = "RootBin", ParentFolderId = null },
            new() { Id = "F-CHILD", Name = "ChildBin", ParentFolderId = "F-ROOT" },
            new() { Id = "F-GRAND", Name = "GrandBin", ParentFolderId = "F-CHILD" },
            new() { Id = "F-OTHER", Name = "OtherBin", ParentFolderId = null },
        };

        // Self-drop, cycle into descendant, and no-op drop onto existing parent are all rejected.
        Assert.False(MediaLibraryScope.CanDropFolderInto(folders, "F-ROOT", "F-ROOT"));
        Assert.False(MediaLibraryScope.CanDropFolderInto(folders, "F-ROOT", "F-CHILD"));
        Assert.False(MediaLibraryScope.CanDropFolderInto(folders, "F-ROOT", "F-GRAND"));
        Assert.False(MediaLibraryScope.CanDropFolderInto(folders, "F-ROOT", null));
        Assert.False(MediaLibraryScope.CanDropFolderInto(folders, "F-CHILD", "F-ROOT"));

        // Valid moves into sibling, deeper unrelated folder, or up to root are allowed.
        Assert.True(MediaLibraryScope.CanDropFolderInto(folders, "F-ROOT", "F-OTHER"));
        Assert.True(MediaLibraryScope.CanDropFolderInto(folders, "F-CHILD", null));
        Assert.True(MediaLibraryScope.CanDropFolderInto(folders, "F-CHILD", "F-OTHER"));
        Assert.True(MediaLibraryScope.CanDropFolderInto(folders, "F-GRAND", "F-ROOT"));
    }

    [Theory]
    [InlineData("preparing")]
    [InlineData("generating")]
    [InlineData("rendering")]
    [InlineData("recovering")]
    [InlineData("downloading")]
    [InlineData(HostedJobPhases.CantCancelStatus)]
    [InlineData("failed: Insufficient credits.")]
    public void MediaLibraryQuery_ActiveAndFailedHostedJobs_NeverReportOffline(string status)
    {
        var pkg = CreatePackageDir("GenStatusProj.temno");
        var session = CreateSession(pkg);
        var entry = AddEntry(
            session,
            "GEN-1",
            "Hosted Render",
            ClipType.video,
            MediaSource.Project("media/gen-missing.mp4"),
            duration: 5,
            generationInput: new GenerationInput { Prompt = "neon rain", Model = "kling", Operation = "text_to_video" });
        entry.GenerationStatus = status;

        Assert.False(MediaLibraryQuery.IsEntryOffline(session, entry, out _, out _));

        var result = MediaLibraryQuery.Execute(
            session,
            currentFolderId: null,
            MediaLibraryViewState.Default,
            MediaLibraryFilter.Empty);
        var item = Assert.Single(result.Items);
        Assert.False(item.IsOffline);
        Assert.True(item.IsPendingGeneration);
        Assert.Equal(0, result.Counts.Offline);

        // Must agree with InspectorProjectSummary (DESIGN.md §8)
        var summary = InspectorProjectSummary.FromSession(session);
        Assert.Equal(0, summary.MissingMediaCount);
        Assert.Equal(0, summary.ReportableProblemCount);
        Assert.Equal(1, summary.PendingGenerationCount);
        Assert.Null(summary.AttentionTitle);
    }

    [Fact]
    public void LegacyListViewState_MigratesToFolders_AndMovedMediaLeavesRoot()
    {
        // Pre- JSON had Mode=1 (List) and no Layout field -> migrate to Folders + List layout
        var legacyViewState = MediaLibraryViewState.FromJson("""{"Mode":1,"ThumbnailSize":2}""");
        Assert.Equal(MediaLibraryViewMode.Folders, legacyViewState.Mode);
        Assert.Equal(MediaLibraryGroupBy.Folders, legacyViewState.GroupBy);
        Assert.Equal(MediaLibraryLayout.List, legacyViewState.Layout);
        Assert.Equal(MediaThumbnailSize.Large, legacyViewState.ThumbnailSize);

        // Post- stuck JSON had Mode=1 alongside explicit Layout=0 (Grid) -> preserve Grid, fix Mode
        var migratedFolderState = MediaLibraryViewState.FromJson(
            """{"Mode":1,"ThumbnailSize":0,"Layout":0,"SortField":0,"SortAscending":true,"GroupBy":0}""");
        Assert.Equal(MediaLibraryViewMode.Folders, migratedFolderState.Mode);
        Assert.Equal(MediaLibraryGroupBy.Folders, migratedFolderState.GroupBy);
        Assert.Equal(MediaLibraryLayout.Grid, migratedFolderState.Layout);
        Assert.Equal(MediaThumbnailSize.Small, migratedFolderState.ThumbnailSize);

        // Persisting a legacy Mode=1 state clamps it to Mode=0 on disk
        var storePath = Path.Combine(_tempRoot, "media-library-view.json");
        MediaLibraryViewStore.Save(new MediaLibraryViewState(Mode: MediaLibraryViewMode.List, Layout: MediaLibraryLayout.Grid), storePath);
        using (var saved = JsonDocument.Parse(File.ReadAllText(storePath)))
        {
            Assert.Equal((int)MediaLibraryViewMode.Folders, saved.RootElement.GetProperty("Mode").GetInt32());
            Assert.Equal((int)MediaLibraryLayout.Grid, saved.RootElement.GetProperty("Layout").GetInt32());
            Assert.False(saved.RootElement.TryGetProperty("GroupBy", out _));
        }

        // Moving media into a folder removes it from root even if an in-memory state still carries Mode=List
        var session = CreateSession();
        Assert.True(MediaLibraryCommands.CreateFolder(session, "Footage", null, out var folderId).Ok);
        AddEntry(session, "M1", "Loose Clip", folderId: null);
        AddEntry(session, "M2", "Moved Clip", folderId: null);
        Assert.True(MediaLibraryCommands.MoveAssets(session, ["M2"], folderId).Ok);

        var legacyInMemory = new MediaLibraryViewState(Mode: MediaLibraryViewMode.List, Layout: MediaLibraryLayout.Grid);
        var rootResult = MediaLibraryQuery.Execute(session, currentFolderId: null, legacyInMemory, MediaLibraryFilter.Empty);
        Assert.Equal(["M1"], rootResult.Items.Select(x => x.Entry.Id).ToArray());

        var folderResult = MediaLibraryQuery.Execute(session, currentFolderId: folderId, legacyInMemory, MediaLibraryFilter.Empty);
        Assert.Equal(["M2"], folderResult.Items.Select(x => x.Entry.Id).ToArray());

        // Flat and Type groupings still show every item across folders
        var flatResult = MediaLibraryQuery.Execute(
            session, currentFolderId: null, migratedFolderState.WithGroupBy(MediaLibraryGroupBy.None), MediaLibraryFilter.Empty);
        Assert.Equal(["M1", "M2"], flatResult.Items.Select(x => x.Entry.Id).OrderBy(x => x).ToArray());

        var typeResult = MediaLibraryQuery.Execute(
            session, currentFolderId: null, migratedFolderState.WithGroupBy(MediaLibraryGroupBy.Type), MediaLibraryFilter.Empty);
        Assert.Equal(["M1", "M2"], typeResult.Items.Select(x => x.Entry.Id).OrderBy(x => x).ToArray());
    }
}
