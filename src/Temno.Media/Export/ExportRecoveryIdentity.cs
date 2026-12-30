using System.Security.Cryptography;
using System.Text.Json;
using Temno.Core.Export;
using Temno.Core.IO;
using Temno.Core.Models;

namespace Temno.Media.Export;

internal static class ExportRecoveryIdentity
{
    internal static async Task<string> CaptureAsync(
        Timeline timeline, ExportPreset preset, ExportRange range, MediaResolver? resolver,
        Func<string, Timeline?>? lookup, CancellationToken ct, string? destination = null, bool allowMissing = false)
    {
        ct.ThrowIfCancellationRequested();
        var timelines = new Dictionary<string, Timeline>(StringComparer.Ordinal) { [timeline.Id] = timeline };
        Timeline ResolveSequence(string id)
        {
            if (timelines.TryGetValue(id, out var existing)) return existing;
            var nested = lookup?.Invoke(id);
            if (nested is null || nested.Id != id)
                throw new InvalidOperationException("A nested sequence needed for the export is unavailable.");
            timelines.Add(id, nested);
            return nested;
        }

        // Preflight includes transition handles that reach beyond the selected range.
        // Resolve the collected ids through the export's actual grants, including link targets.
        var plan = ExportMediaPreflight.Collect(timeline, new MediaManifest(), ResolveSequence, range: range);
        var access = resolver?.ForTransfer();
        var media = new Dictionary<string, string>(StringComparer.Ordinal);
        var files = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var item in plan.Candidates)
        {
            ct.ThrowIfCancellationRequested();
            var id = item.Reference;
            var entry = access?.Entry(id);
            var path = entry is not null ? access!.ResolvePath(entry)
                : !item.ReachedByVideo && Path.IsPathFullyQualified(id) && access?.AllowsLooseFile(id) != false ? id : null;
            if (allowMissing && !File.Exists(path))
            {
                // An explicitly accepted offline layer must still be offline on retry.
                media[id] = "";
                continue;
            }
            if (string.IsNullOrEmpty(path))
                throw new InvalidOperationException("Relink or allow the source media before retrying audio.");
            files.Add(media[id] = Path.GetFullPath(path));
        }

        // A colour LUT is an input even on an adjustment layer with no source picture.
        foreach (var track in timelines.Values.SelectMany(t => t.Tracks).Where(t => !t.Hidden && t.Type != ClipType.audio))
        foreach (var clip in track.Clips.Where(c => c.Enabled))
        foreach (var effect in clip.Effects ?? [])
        {
            if (effect is not { Enabled: true, Type: "color.lut" }
                || effect.Params.GetValueOrDefault("path")?.String is not { Length: > 0 } lut) continue;
            if (access?.AllowsLooseFile(lut) == false)
                throw new InvalidOperationException("A colour lookup table needed for the export is unavailable.");
            files.Add(Path.GetFullPath(lut));
        }

        // Freeze the project representation before awaiting disk I/O. Track and clip
        // order matter; dictionary insertion order and preset labels do not.
        var description = JsonSerializer.SerializeToElement(new
        {
            version = 1, root = timeline.Id, timelines, media, files,
            range.StartFrame, range.EndFrame, preset.Codec, preset.Resolution, preset.Quality,
            preset.BitrateMbps, preset.ProResProfile, preset.CustomWidth, preset.CustomHeight, preset.CustomFps,
        }, JsonOptions.ForProject);
        using var json = new MemoryStream();
        using (var writer = new Utf8JsonWriter(json)) WriteCanonical(writer, description);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        hash.AppendData(json.GetBuffer(), 0, checked((int)json.Length));
        // One sequential pass per distinct recording. Length, timestamps and sampled
        // fingerprints all miss an in-place edit elsewhere in a long recording.
        foreach (var path in files)
        {
            ct.ThrowIfCancellationRequested();
            if (destination is not null && ExportDestination.IsWithin(path, destination))
                throw new InvalidOperationException("Choose a destination different from the source media.");
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read,
                1024 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
            hash.AppendData(await SHA256.HashDataAsync(stream, ct).ConfigureAwait(false));
        }
        return Convert.ToHexString(hash.GetHashAndReset());
    }

    private static void WriteCanonical(Utf8JsonWriter writer, JsonElement value)
    {
        switch (value.ValueKind)
        {
            case JsonValueKind.Object:
                writer.WriteStartObject();
                foreach (var field in value.EnumerateObject().OrderBy(p => p.Name, StringComparer.Ordinal))
                {
                    writer.WritePropertyName(field.Name);
                    WriteCanonical(writer, field.Value);
                }
                writer.WriteEndObject();
                break;
            case JsonValueKind.Array:
                writer.WriteStartArray();
                foreach (var item in value.EnumerateArray()) WriteCanonical(writer, item);
                writer.WriteEndArray();
                break;
            default:
                value.WriteTo(writer);
                break;
        }
    }
}
