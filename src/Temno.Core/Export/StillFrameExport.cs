using System.Text;
using Temno.Core.Editing;
using Temno.Core.IO;
using Temno.Core.Models;

namespace Temno.Core.Export;

/// <summary>Supported still-frame image formats for Export Frame (WP-282).</summary>
public enum StillImageFormat
{
    Png,
    Jpeg,
}

/// <summary>
/// Pure naming, format parsing, and raster-sizing rules for still-frame exports (WP-282).
/// </summary>
public static class StillFrameExport
{
    public const int ThumbnailPresetWidth = 1280;
    public const int ThumbnailPresetHeight = 720;

    public static string ExtensionFor(StillImageFormat format) => format switch
    {
        StillImageFormat.Jpeg => ".jpg",
        _ => ".png",
    };

    public static string WireFormat(StillImageFormat format) => format switch
    {
        StillImageFormat.Jpeg => "jpeg",
        _ => "png",
    };

    public static bool TryParseFormat(string? raw, out StillImageFormat format)
    {
        switch (raw?.Trim().ToLowerInvariant())
        {
            case "png":
                format = StillImageFormat.Png;
                return true;
            case "jpg" or "jpeg":
                format = StillImageFormat.Jpeg;
                return true;
            default:
                format = StillImageFormat.Png;
                return false;
        }
    }

    public static StillImageFormat ParseFormat(string? raw, StillImageFormat defaultValue = StillImageFormat.Png)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return defaultValue;
        if (TryParseFormat(raw, out var format))
            return format;
        throw new InvalidOperationException($"Unknown image format '{raw}'. Use png or jpeg.");
    }

    public static StillImageFormat? FormatFromPath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return null;
        return Path.GetExtension(path).ToLowerInvariant() switch
        {
            ".png" => StillImageFormat.Png,
            ".jpg" or ".jpeg" => StillImageFormat.Jpeg,
            _ => null,
        };
    }

    /// <summary>
    /// Ensures <paramref name="path"/> carries an extension matching <paramref name="format"/>
    /// (preserving <c>.jpeg</c> when already chosen for JPEG).
    /// </summary>
    public static string EnsureExtension(string path, StillImageFormat format)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        var ext = Path.GetExtension(path);
        if (format == StillImageFormat.Jpeg && ext.Equals(".jpeg", StringComparison.OrdinalIgnoreCase))
            return path;
        return Path.ChangeExtension(path, ExtensionFor(format));
    }

    /// <summary>
    /// Formats a file-system-safe default still filename: <c>&lt;project&gt;_&lt;timecode&gt;.&lt;ext&gt;</c>
    /// with colons/semicolons replaced by hyphens so the name is valid on Windows, macOS, and Linux.
    /// </summary>
    public static string DefaultFileName(
        string? projectName,
        int frame,
        int fps,
        bool dropFrame,
        StillImageFormat format)
    {
        var safeProject = SanitizeFileSegment(projectName);
        var timecode = TimelineGeometry.FormatTimecodeFull(Math.Max(0, frame), fps, dropFrame)
            .Replace(':', '-')
            .Replace(';', '-');
        return $"{safeProject}_{timecode}{ExtensionFor(format)}";
    }

    public static bool TryResolveSize(
        Timeline timeline,
        int? customWidth,
        int? customHeight,
        out ExportOutputSize.FittedExport fitted,
        out string? error)
    {
        ArgumentNullException.ThrowIfNull(timeline);
        fitted = default;
        error = null;

        if (timeline.Width < 1 || timeline.Height < 1)
        {
            error = "The timeline has no picture size.";
            return false;
        }

        if (customWidth is null && customHeight is null)
        {
            fitted = ExportOutputSize.FittedExport.Exact(timeline.Width, timeline.Height);
            return true;
        }

        if (customWidth is null || customHeight is null)
        {
            error = "Specify both width and height for a custom still size.";
            return false;
        }

        var w = customWidth.Value;
        var h = customHeight.Value;
        if (!ExportOutputSize.TryValidateCustom(
                w, h, timeline.Width, timeline.Height,
                allowUpscale: true, requireEven: false, out error))
        {
            return false;
        }

        fitted = ExportOutputSize.FitInside(timeline.Width, timeline.Height, w, h);
        return true;
    }

    public static ExportOutputSize.FittedExport ResolveSize(Timeline timeline, int? customWidth, int? customHeight)
    {
        if (!TryResolveSize(timeline, customWidth, customHeight, out var fitted, out var error))
            throw new ArgumentException(error ?? "Invalid still export size.");
        return fitted;
    }

    /// <summary>
    /// WP-282 / WP-398: rejects export file destinations inside a <c>.temno</c> / <c>.palmier</c> package,
    /// inside the open project package, over an existing folder, or through a symbolic link.
    /// Returns <see langword="null"/> when the path is safe to publish to.
    /// </summary>
    public static string? ValidateFileDestination(string destination, string? openPackagePath = null)
    {
        if (string.IsNullOrWhiteSpace(destination))
            return "Choose a destination file path.";

        string full;
        try
        {
            full = Path.GetFullPath(destination);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return $"Invalid destination path: {ex.Message}";
        }

        if (ExportDestination.EnclosingPackageFolder(full) is { } packageFolder)
            return $"Exports cannot be written inside a project package folder ({packageFolder}). Choose a folder outside the package.";

        if (!string.IsNullOrEmpty(openPackagePath)
            && Path.GetDirectoryName(full) is { Length: > 0 } parent
            && ExportDestination.IsWithin(openPackagePath, parent))
        {
            return $"Exports cannot be written inside the open project package ({openPackagePath}). Choose a folder outside the package.";
        }

        var kind = ExportDestination.Inspect(full);
        if (kind is ExportDestinationKind.Folder or ExportDestinationKind.Package or ExportDestinationKind.FolderLink)
            return $"Destination is a folder, not a file: {full}";
        if (kind is ExportDestinationKind.FileLink)
            return $"Destination is a symbolic link, which Temno never writes through: {full}";

        return null;
    }

    private static string SanitizeFileSegment(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return "Untitled Project";

        var invalid = Path.GetInvalidFileNameChars();
        var sb = new StringBuilder(raw.Length);
        foreach (var ch in raw.Trim())
        {
            if (Array.IndexOf(invalid, ch) >= 0)
                sb.Append('_');
            else
                sb.Append(ch);
        }

        var result = sb.ToString().Trim().TrimEnd('.');
        return string.IsNullOrWhiteSpace(result) ? "Untitled Project" : result;
    }
}
