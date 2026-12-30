using System.ComponentModel;
using System.Text.Json;
using Temno.Core.Export;
using Temno.Core.IO;
using Temno.Core.Models;
using Temno.Core.Session;

namespace Temno.Media.Export;

/// <summary>Shared UI and MCP preparation for the two pure XML writers.</summary>
public static class InterchangeMediaExporter
{
    public static async Task<(InterchangeExportReport Report, IReadOnlyList<string> CompanionFiles)> ExportAsync(
        ProjectSession session, string timelineId, string outputPath, bool fcpxml, bool overwrite,
        FcpXmlTarget target = FcpXmlTarget.Resolve, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        // Capture a single revision before reading files. Replacing the animation must never
        // change the editor, its undo history or another export running in the same session.
        var snapshot = ProjectHub.RunSerialized(() =>
        {
            var resolve = SessionTimelineLookup.For(session);
            var root = resolve(timelineId) ?? throw new InvalidOperationException("The timeline no longer exists.");
            var timelines = root.GetReachableTimelines(resolve, fcpxml ? 8 : int.MaxValue, t => t.TotalFrames > 0);
            timelines.Insert(0, root);
            var ids = timelines.SelectMany(t => t.Tracks).SelectMany(t => t.Clips)
                .Select(c => c.MediaRef).ToHashSet(StringComparer.Ordinal);
            return (Timelines: JsonSerializer.SerializeToUtf8Bytes(timelines, JsonOptions.ForProject),
                Entries: JsonSerializer.SerializeToUtf8Bytes(session.Manifest.Entries.Where(e => ids.Contains(e.Id)), JsonOptions.ForProject),
                session.PackagePath);
        });
        var stories = JsonSerializer.Deserialize<List<Timeline>>(snapshot.Timelines, JsonOptions.ForProject)!;
        var byId = stories.ToDictionary(t => t.Id);
        var manifest = new MediaManifest
        {
            Entries = JsonSerializer.Deserialize<List<MediaManifestEntry>>(snapshot.Entries, JsonOptions.ForProject)!,
        };
        var resolver = new MediaResolver(() => manifest, () => snapshot.PackagePath, session.ExternalMedia).ForTransfer();
        var clocks = new Dictionary<string, SourceTimecode>();
        var probed = new Dictionary<string, SourceTimecode?>(OperatingSystem.IsWindows()
            ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        var companions = new List<string>();
        var staging = TimelineExporter.StagingPath(outputPath);
        var directory = Path.GetDirectoryName(staging)!;
        Directory.CreateDirectory(directory);
        try
        {
            foreach (var story in stories)
            foreach (var clip in story.Tracks.SelectMany(t => t.Clips))
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (clip.DurationFrames <= 0 || clip.SourceClipType == ClipType.sequence
                    || clip.MediaType is not (ClipType.video or ClipType.audio or ClipType.lottie)
                    || resolver.ResolvePath(clip.MediaRef) is not { } path)
                    continue;

                if (clip.MediaType == ClipType.lottie)
                {
                    // Unavailable animations stay Lottie so both writers explicitly report the omission.
                    if (!File.Exists(path)) continue;
                    var id = $"animation-{Guid.NewGuid():N}";
                    var movie = Path.Combine(directory, id + ".mov");
                    var (width, height) = await InterchangeLottieBaker.BakeAsync(
                        path, movie, clip, story, cancellationToken).ConfigureAwait(false);
                    companions.Add(movie);
                    manifest.Entries.Add(new MediaManifestEntry
                    {
                        Id = id, Name = Path.GetFileName(movie), Type = ClipType.video, Source = MediaSource.External(movie),
                        SourceWidth = width, SourceHeight = height, SourceFps = story.Rate.FramesPerSecond,
                        Duration = story.Rate.SecondsForFrames(clip.DurationFrames), HasAudio = false,
                    });
                    clip.MediaRef = id;
                    clip.MediaType = ClipType.video;
                    clip.SourceClipType = ClipType.lottie;
                    clip.TrimStartFrame = clip.TrimEndFrame = 0;
                    clip.Speed = 1;
                    continue;
                }

                if (!probed.TryGetValue(path, out var tc))
                    probed[path] = tc = await ProbeAsync(path, cancellationToken).ConfigureAwait(false);
                if (tc is { } source) clocks[clip.MediaRef] = source;
            }

            var report = fcpxml
                ? FcpXmlExporter.Export(stories[0], resolver, staging, byId.GetValueOrDefault, target: target, startTimecodes: clocks)
                : XmemlExporter.Export(stories[0], resolver, staging, byId.GetValueOrDefault, clocks);
            cancellationToken.ThrowIfCancellationRequested();
            File.Move(staging, outputPath, overwrite);
            return (report, companions);
        }
        catch
        {
            foreach (var movie in companions) TimelineExporter.DeleteIfExists(movie);
            throw;
        }
        finally
        {
            TimelineExporter.DeleteIfExists(staging);
        }
    }

    private static async Task<SourceTimecode?> ProbeAsync(string path, CancellationToken cancellationToken)
    {
        // A failed optional metadata read must not prevent a reference-only offline edit.
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        try
        {
            return await FfmpegSourceTimecodeReader.ReadAsync(path, timeout.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested) { return null; }
        catch (Exception e) when (e is Win32Exception or IOException or UnauthorizedAccessException) { return null; }
    }
}
