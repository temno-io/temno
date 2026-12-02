using Temno.Core.Editing;
using Temno.Core.Models;
using Temno.Core.Ui;

namespace Temno.Core.Session;

public readonly record struct RelinkMediaRequest(
    string MediaRef,
    string TargetPath,
    bool UpdateDisplayName = false);

public readonly record struct RelinkFolderOutcome(
    int RelinkedCount,
    int TotalOfflineCount,
    IReadOnlyList<string> RelinkedMediaRefs);

public static partial class EditCommands
{
    public static EditResult RenameMediaEntry(ProjectSession session, string mediaRef, string newName)
    {
        if (string.IsNullOrWhiteSpace(mediaRef))
            return EditResult.Fail("mediaRef is required");
        if (string.IsNullOrWhiteSpace(newName))
            return EditResult.Fail("newName is required");

        var entry = session.Manifest.Entries.FirstOrDefault(e => e.Id == mediaRef);
        if (entry is null)
            return EditResult.Fail($"media not found: {mediaRef}");
        if (string.Equals(entry.Name, newName, StringComparison.Ordinal))
            return EditResult.Success();

        return ExecuteWithUndo(session, () =>
        {
            var target = session.Manifest.Entries.FirstOrDefault(e => e.Id == mediaRef);
            if (target is null)
                return EditResult.Fail($"media not found: {mediaRef}");
            target.Name = newName.Trim();
            session.MarkDirty();
            return EditResult.Success();
        });
    }

    /// <summary>
    /// Removes a media entry from the manifest. Fails when any clip still references it
    /// unless <paramref name="force"/> is true (then referencing clips are left dangling).
    /// </summary>
    public static EditResult RemoveMediaEntry(ProjectSession session, string mediaRef, bool force = false)
    {
        if (string.IsNullOrWhiteSpace(mediaRef))
            return EditResult.Fail("mediaRef is required");
        if (session.Manifest.Entries.All(e => e.Id != mediaRef))
            return EditResult.Fail($"media not found: {mediaRef}");

        if (!force)
        {
            var inUse = session.ProjectFile.Timelines
                .SelectMany(t => t.Tracks)
                .SelectMany(tr => tr.Clips)
                .Any(c => string.Equals(c.MediaRef, mediaRef, StringComparison.Ordinal));
            if (inUse)
                return EditResult.Fail("media is used by one or more clips; remove those clips first or pass force");
        }

        return ExecuteWithUndo(session, () =>
        {
            session.Manifest.Entries.RemoveAll(e => e.Id == mediaRef);
            session.MarkDirty();
            return EditResult.Success();
        });
    }

    /// <summary>
    /// Points a media entry at a replacement file path (offline relink).
    /// WP-459: files strictly inside <c>&lt;package&gt;/media/</c> (verified by
    /// <see cref="IO.MediaResolver.ResolveProjectPath"/>, no reparse escape) stay portable as
    /// <see cref="MediaSource.Project"/> without needing a WP-399 external grant; files outside
    /// stay <see cref="MediaSource.External"/> with a WP-399 grant.
    /// </summary>
    public static EditResult RelinkMediaEntry(
        ProjectSession session,
        string mediaRef,
        string absolutePath,
        bool updateDisplayName = false,
        Action<MediaManifestEntry, string>? probeEntry = null)
        => RelinkMediaEntries(
            session,
            [new RelinkMediaRequest(mediaRef, absolutePath, updateDisplayName)],
            probeEntry);

    /// <summary>Relinks one or more media entries in a single undoable step (WP-459).</summary>
    public static EditResult RelinkMediaEntries(
        ProjectSession session,
        IReadOnlyList<RelinkMediaRequest> requests,
        Action<MediaManifestEntry, string>? probeEntry = null)
    {
        if (requests is null || requests.Count == 0)
            return EditResult.Fail("at least one relink request is required");

        var validated = new List<(string MediaRef, string TargetPath, string? ProjectRelativePath, bool UpdateDisplayName)>(requests.Count);
        foreach (var req in requests)
        {
            if (string.IsNullOrWhiteSpace(req.MediaRef))
                return EditResult.Fail("mediaRef is required");
            if (string.IsNullOrWhiteSpace(req.TargetPath))
                return EditResult.Fail("absolutePath is required");

            var entry = session.Manifest.Entries.FirstOrDefault(e => e.Id == req.MediaRef);
            if (entry is null)
                return EditResult.Fail($"media not found: {req.MediaRef}");
            if (MediaLibraryCommands.TryGetTypeFromExtension(Path.GetExtension(req.TargetPath), out var candidateType)
                && candidateType != entry.Type)
            {
                return EditResult.Fail($"cannot relink {entry.Type} media to {candidateType} media");
            }

            string normalizedPath;
            try
            {
                normalizedPath = Path.GetFullPath(req.TargetPath);
            }
            catch
            {
                normalizedPath = req.TargetPath;
            }

            string? projectRel = MediaRelinkPlanner.TryGetPackageMediaRelativePath(
                session.PackagePath, normalizedPath, out var rel)
                ? rel
                : null;

            validated.Add((req.MediaRef, projectRel is not null ? normalizedPath : req.TargetPath, projectRel, req.UpdateDisplayName));
        }

        return ExecuteWithUndo(session, () =>
        {
            foreach (var (mediaRef, targetPath, projectRel, updateDisplayName) in validated)
            {
                var target = session.Manifest.Entries.FirstOrDefault(e => e.Id == mediaRef);
                if (target is null)
                    return EditResult.Fail($"media not found: {mediaRef}");

                if (projectRel is not null)
                {
                    target.Source = MediaSource.Project(projectRel);
                }
                else
                {
                    // WP-399: the user picked this external file, so the project may use it.
                    session.ExternalMedia.Allow(targetPath);
                    target.Source = MediaSource.External(targetPath);
                }

                if (updateDisplayName)
                {
                    var stem = Path.GetFileNameWithoutExtension(targetPath);
                    if (!string.IsNullOrWhiteSpace(stem))
                        target.Name = stem;
                }
                else if (string.IsNullOrWhiteSpace(target.Name) || target.Name == mediaRef)
                {
                    target.Name = Path.GetFileName(targetPath);
                }

                if (probeEntry is not null && File.Exists(targetPath))
                    probeEntry(target, targetPath);
            }

            session.MarkDirty();
            return EditResult.Success();
        });
    }

    /// <summary>
    /// Recursively matches every currently offline asset by filename under <paramref name="folderPath"/>
    /// and relinks all compatible matches in one undoable step (WP-459 / Mac EditorViewModel+Relink).
    /// </summary>
    public static EditResult RelinkOfflineMediaFromFolder(
        ProjectSession session,
        string folderPath,
        Action<MediaManifestEntry, string>? probeEntry,
        out RelinkFolderOutcome outcome)
    {
        outcome = new RelinkFolderOutcome(0, 0, []);
        if (string.IsNullOrWhiteSpace(folderPath) || !Directory.Exists(folderPath))
            return EditResult.Fail($"folder not found: {folderPath}");

        var offline = MediaRelinkPlanner.FindOfflineEntries(session);
        if (offline.Count == 0)
            return EditResult.Success();

        var planned = MediaRelinkPlanner.PlanFolderRelink(session.PackagePath, offline, folderPath);
        if (planned.Count == 0)
        {
            outcome = new RelinkFolderOutcome(0, offline.Count, []);
            return EditResult.Success();
        }

        var requests = planned
            .Select(kv => new RelinkMediaRequest(kv.Key, kv.Value.FullPath, UpdateDisplayName: false))
            .ToList();
        var result = RelinkMediaEntries(session, requests, probeEntry);
        if (!result.Ok)
            return result;

        outcome = new RelinkFolderOutcome(requests.Count, offline.Count, requests.Select(r => r.MediaRef).ToList());
        return EditResult.Success();
    }

    public static EditResult SetProjectSettings(
        ProjectSession session,
        int? fps,
        int? width,
        int? height,
        string? aspectRatio,
        string? quality,
        FrameRate? frameRate = null,
        bool? dropFrame = null)
    {
        return ExecuteWithUndo(session, () =>
        {
            var timeline = session.ActiveTimeline;
            if (fps is < 1 or > 120)
                return EditResult.Fail("Frame rate must be between 1 and 120 fps.");
            var requestedRate = frameRate ?? (fps.HasValue ? new FrameRate(fps.Value) : (FrameRate?)null);
            if (dropFrame == true && session.ProjectFile.Timelines.Any(t => !(requestedRate ?? t.Rate).SupportsDropFrame))
                return EditResult.Fail("Drop-frame timecode requires 29.97 or 59.94 fps.");
            var newWidth = timeline.Width;
            var newHeight = timeline.Height;

            if (aspectRatio != null)
            {
                switch (aspectRatio)
                {
                    case "16:9": newWidth = 1920; newHeight = 1080; break;
                    case "9:14": newWidth = 1080; newHeight = 1680; break;
                    case "9:16": newWidth = 1080; newHeight = 1920; break;
                    case "1:1": newWidth = 1080; newHeight = 1080; break;
                    case "4:3": newWidth = 1440; newHeight = 1080; break;
                    case "2.4:1": newWidth = 2560; newHeight = 1080; break;
                }
            }

            if (quality != null)
            {
                int shortEdge = quality switch
                {
                    "720p" => 720,
                    "1080p" => 1080,
                    "2K" => 1440,
                    "4K" => 2160,
                    _ => 1080
                };
                static int RoundEven(double v) => Math.Max(2, (int)Math.Round(v / 2.0) * 2);
                if (newWidth <= newHeight)
                {
                    newHeight = RoundEven((double)shortEdge * newHeight / Math.Max(1, newWidth));
                    newWidth = shortEdge;
                }
                else
                {
                    newWidth = RoundEven((double)shortEdge * newWidth / Math.Max(1, newHeight));
                    newHeight = shortEdge;
                }
            }
            else
            {
                newWidth = width ?? newWidth;
                newHeight = height ?? newHeight;
            }
            if (newWidth < 2 || newHeight < 2)
                return EditResult.Fail("Canvas width and height must be at least 2 px.");

            // WP-405 + project-wide canvas settings: canvas resolution and frame rate apply across
            // every timeline in the project. Refit all timelines before mutating dimensions so
            // nested sequence lookups read consistent pre-change source dimensions.
            var timelines = session.ProjectFile.Timelines;
            foreach (var tl in timelines)
            {
                if (tl.Width != newWidth || tl.Height != newHeight)
                {
                    ClipRefit.ForCanvasChange(tl, newWidth, newHeight,
                        clip => ClipRefit.SourceSize(session.Manifest, timelines, clip));
                }
            }

            foreach (var tl in timelines)
            {
                if (requestedRate is { } rate) tl.Rate = rate;
                if (dropFrame.HasValue) tl.DropFrame = tl.Rate.SupportsDropFrame && !dropFrame.Value ? false : null;
                tl.Width = newWidth;
                tl.Height = newHeight;
                tl.SettingsConfigured = true;
            }

            session.MarkDirty();
            return EditResult.Success();
        });
    }
}
