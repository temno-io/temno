using System.Security.Cryptography;
using Temno.Core.Models;
using Temno.Core.Project;

namespace Temno.Core.Session;

/// <summary>A verified single RGB fill, optionally with a soft alpha mask.</summary>
public sealed class MatteColor
{
    public string Hex { get; }
    public int Width { get; }
    public int Height { get; }
    private readonly byte[] _hash;
    internal byte[]? Alpha { get; }
    public byte AlphaAt(int x, int y) => Alpha?[y * Width + x] ?? 255;
    public bool HasTransparency => Alpha is not null;

    private MatteColor(int width, int height, string hex, byte[]? alpha, byte[] hash)
        => (Width, Height, Hex, Alpha, _hash) = (width, height, hex, alpha, hash);

    // Old projects store no matte metadata. Inspect all unassociated RGBA pixels, including
    // transparent ones. Refuse multicolour images and fully transparent adjustment layers.
    public static MatteColor? FromPixels(int width, int height, ReadOnlySpan<byte> rgba, ReadOnlySpan<byte> source)
    {
        if (!SupportedSize(width, height) || rgba.Length != width * height * 4) return null;
        bool transparent = false, visible = false;
        for (var i = 0; i < rgba.Length; i += 4)
        {
            if (rgba[i] != rgba[0] || rgba[i + 1] != rgba[1] || rgba[i + 2] != rgba[2]) return null;
            visible |= rgba[i + 3] != 0;
            transparent |= rgba[i + 3] != 255;
        }
        if (!visible) return null;
        byte[]? alpha = null;
        if (transparent)
        {
            alpha = new byte[width * height];
            for (var i = 0; i < alpha.Length; i++) alpha[i] = rgba[i * 4 + 3];
        }
        return new MatteColor(width, height, $"#{rgba[0]:X2}{rgba[1]:X2}{rgba[2]:X2}", alpha, SHA256.HashData(source));
    }

    public static bool SupportedSize(int width, int height) =>
        width is > 0 and <= 16384 && height is > 0 and <= 16384 && (long)width * height <= 67_108_864;

    public const int MaxFileBytes = 4 * 1024 * 1024;

    internal bool Matches(string path)
    {
        try
        {
            using var file = File.OpenRead(path);
            return file.Length <= MaxFileBytes && SHA256.HashData(file).AsSpan().SequenceEqual(_hash);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
    }
}

public static partial class MediaLibraryCommands
{
    public static string? MattePath(ProjectSession session, string mediaRef)
    {
        if (session.ManifestUnreadable || session.Resolver.Entry(mediaRef) is not
            { Type: ClipType.image, Source: MediaSource.ProjectSource source } entry ||
            Clip.IsAdjustmentReference(mediaRef) ||
            !source.RelativePath.EndsWith(".png", StringComparison.OrdinalIgnoreCase)) return null;
        return session.Resolver.ResolvePath(entry);
    }

    public static int MatteUsageCount(ProjectSession session, string mediaRef)
        => session.ProjectFile.Timelines.SelectMany(t => t.Tracks).SelectMany(t => t.Clips)
            .Count(c => c.MediaRef == mediaRef);

    /// <summary>Pass a clip id to isolate that occurrence, or null to edit the shared media.</summary>
    public static EditResult SetMatteColor(ProjectSession session, string mediaRef, string? clipId, MatteColor original, string hex)
    {
        var entry = session.Resolver.Entry(mediaRef);
        if (entry is null || MattePath(session, mediaRef) is not { } path ||
            !original.Matches(path))
            return EditResult.Fail("This color matte is missing or has been replaced.");
        Clip? selected = null;
        if (clipId is not null)
        {
            foreach (var track in session.ActiveTimeline.Tracks)
            {
                selected = track.Clips.FirstOrDefault(c => c.Id == clipId && c.MediaRef == mediaRef);
                if (selected is null) continue;
                if (track.Locked) return EditResult.Fail("Unlock this track to edit the matte.");
                break;
            }
            if (selected is null) return EditResult.Fail("This clip no longer uses the selected matte.");
        }
        var raw = hex.Trim();
        if (raw.StartsWith('#')) raw = raw[1..];
        if (raw.Length != 6 || !raw.All(Uri.IsHexDigit))
            return EditResult.Fail("Enter a color in #RRGGBB format.");
        if (raw.Equals(original.Hex[1..], StringComparison.OrdinalIgnoreCase)) return EditResult.Success();
        if (!SolidMattePng.TryCreate(raw, (original.Width, original.Height), out var png, original.Alpha))
            return EditResult.Fail("Invalid matte color.");
        if (png.Length > MatteColor.MaxFileBytes)
            return EditResult.Fail("This transparency mask is too large for an editable color matte.");

        // Never overwrite a PNG. Undo restores a manifest snapshot, and the decoder
        // and thumbnail caches use the path as part of the source identity.
        var id = Timeline.NewId();
        var filename = $"matte-{id[..8].ToLowerInvariant()}.png";
        var relative = $"{ProjectConstants.MediaDirectoryName}/{filename}";
        var destination = Path.Combine(session.PackagePath!, ProjectConstants.MediaDirectoryName, filename);
        try { WriteAtomically(destination, png); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return EditResult.Fail($"Could not save the matte. {ex.Message}");
        }

        session.RecordBeforeEdit();
        if (selected is not null && MatteUsageCount(session, mediaRef) > 1)
        {
            var copy = CreatePackageEntry(id, $"{entry.Name} · Copy", ClipType.image, relative, entry.FolderId);
            copy.ColorLabel = entry.ColorLabel;
            copy.Tags = entry.Tags?.ToList();
            copy.Duration = entry.Duration;
            session.Manifest.Entries.Add(copy);
            selected.MediaRef = copy.Id;
            entry = copy;
        }
        else
        {
            entry.Source = MediaSource.Project(relative);
        }
        entry.SourceWidth = original.Width;
        entry.SourceHeight = original.Height;
        session.MarkDirty();
        return EditResult.Success();
    }
}
