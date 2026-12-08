using System;
using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using Temno.Core.IO;

namespace Temno.Core.Ui;

/// <summary>
/// How the media library presents its contents.
/// </summary>
/// <remarks>
/// The owner asked for "Folders, List, Flat, or Grouped". That list mixes two axes — hierarchy
/// (do folders exist?) and presentation (rows or groups?) — so the reading below is a decision,
/// not a transcription, and the owner should correct it if it is wrong:
/// <list type="bullet">
/// <item><b>Folders</b> — folder tiles plus the current folder's items. Today's behaviour.</item>
/// <item><b>List</b> — the current folder's items only, no folder tiles. "Show me the media here."</item>
/// <item><b>Flat</b> — every item in the project, folders ignored. "Show me everything."</item>
/// <item><b>Grouped</b> — every item, grouped by media type with headers.</item>
/// </list>
/// <b>Grouped groups by media type</b> (video / audio / image), not by folder. Folders mode already
/// answers "what is in this folder"; grouping a flat view by folder would answer the same question
/// twice. Type is the axis none of the other three modes exposes — it is what makes
/// "find every audio file in this project" a single glance instead of a search.
/// </remarks>
public enum MediaLibraryViewMode
{
    Folders = 0,
    List = 1,
    Flat = 2,
    Grouped = 3,
}

/// <summary>Card grid vs compact list rows.</summary>
public enum MediaLibraryLayout
{
    Grid = 0,
    List = 1,
}

/// <summary>Grouping axis in the Sort and Group flyout.</summary>
public enum MediaLibraryGroupBy
{
    Folders = 0,
    Type = 1,
    None = 2,
}

/// <summary>Sort keys for media items.</summary>
public enum MediaLibrarySortField
{
    Name = 0,
    DateAdded = 1,
    Duration = 2,
    Type = 3,
    InTimeline = 4,
}

/// <summary>Thumbnail edge in pixels. <see cref="Medium"/> is the pre- fixed value.</summary>
public enum MediaThumbnailSize
{
    Small = 0,
    Medium = 1,
    Large = 2,
    ExtraLarge = 3,
}

public static class MediaThumbnailSizes
{
    /// <summary>Decoded pixel height requested from the thumbnail cache.</summary>
    public static int ToPixels(this MediaThumbnailSize size) => size switch
    {
        MediaThumbnailSize.Small => 36,
        MediaThumbnailSize.Large => 84,
        MediaThumbnailSize.ExtraLarge => 128,
        _ => 54, // Medium — what every thumbnail was in legacy builds.
    };

    /// <summary>Decoded pixel height for Grid cards so large/XL tiles render crisp.</summary>
    public static int ToGridPixels(this MediaThumbnailSize size) => size switch
    {
        MediaThumbnailSize.Small => 64,
        MediaThumbnailSize.Large => 128,
        MediaThumbnailSize.ExtraLarge => 180,
        _ => 96,
    };

    /// <summary>Row height that keeps a 16:9 thumbnail plus its two text lines legible.</summary>
    public static double ToRowHeight(this MediaThumbnailSize size) => size switch
    {
        MediaThumbnailSize.Small => 36,
        MediaThumbnailSize.Large => 84,
        MediaThumbnailSize.ExtraLarge => 128,
        _ => 54,
    };

    /// <summary>Target Grid card width in DIPs (M = 148 DIP for 2 columns in the 344 DIP panel).</summary>
    public static double ToGridCardWidth(this MediaThumbnailSize size) => size switch
    {
        MediaThumbnailSize.Small => 98,
        MediaThumbnailSize.Large => 204,
        MediaThumbnailSize.ExtraLarge => 308,
        _ => 148,
    };
}

/// <summary>User-local media library view state. Persisted beside the editor layout.</summary>
public sealed record MediaLibraryViewState(
    MediaLibraryViewMode Mode = MediaLibraryViewMode.Folders,
    MediaThumbnailSize ThumbnailSize = MediaThumbnailSize.Medium,
    MediaLibraryLayout Layout = MediaLibraryLayout.Grid,
    MediaLibrarySortField SortField = MediaLibrarySortField.Name,
    bool SortAscending = true)
{
    public static MediaLibraryViewState Default { get; } = new();

    /// <summary>Maps legacy 4-mode enum to the Sort &amp; Group axis.</summary>
    [JsonIgnore]
    public MediaLibraryGroupBy GroupBy => Mode switch
    {
        MediaLibraryViewMode.Grouped => MediaLibraryGroupBy.Type,
        MediaLibraryViewMode.Flat => MediaLibraryGroupBy.None,
        _ => MediaLibraryGroupBy.Folders,
    };

    /// <summary>
    /// Scope mode aligned with <see cref="GroupBy"/> so folder rows and root-item queries never
    /// disagree when an in-memory state still carries legacy <see cref="MediaLibraryViewMode.List"/>.
    /// </summary>
    [JsonIgnore]
    public MediaLibraryViewMode EffectiveScopeMode => GroupBy switch
    {
        MediaLibraryGroupBy.Type => MediaLibraryViewMode.Grouped,
        MediaLibraryGroupBy.None => MediaLibraryViewMode.Flat,
        _ => MediaLibraryViewMode.Folders,
    };

    public MediaLibraryViewState WithGroupBy(MediaLibraryGroupBy groupBy) => this with
    {
        Mode = groupBy switch
        {
            MediaLibraryGroupBy.Type => MediaLibraryViewMode.Grouped,
            MediaLibraryGroupBy.None => MediaLibraryViewMode.Flat,
            _ => MediaLibraryViewMode.Folders,
        },
    };

    public string ToJson() => JsonSerializer.Serialize(this);

    public static MediaLibraryViewState FromJson(string json)
    {
        try
        {
            if (JsonSerializer.Deserialize<MediaLibraryViewState>(json) is not { } parsed)
                return Default;
            if (parsed.Mode == MediaLibraryViewMode.List)
            {
                // Pre- files stored List layout as Mode=1 with no Layout field; post-
                // files already carry Layout and only kept Mode=1 stuck from before the migration.
                parsed = HasExplicitLayoutProperty(json)
                    ? parsed with { Mode = MediaLibraryViewMode.Folders }
                    : parsed with { Mode = MediaLibraryViewMode.Folders, Layout = MediaLibraryLayout.List };
            }
            return Clamp(parsed);
        }
        catch
        {
            return Default;
        }
    }

    private static bool HasExplicitLayoutProperty(string json)
    {
        using var doc = JsonDocument.Parse(json);
        if (doc.RootElement.ValueKind != JsonValueKind.Object)
            return false;
        foreach (var prop in doc.RootElement.EnumerateObject())
        {
            if (string.Equals(prop.Name, nameof(Layout), StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    /// <summary>An out-of-range or retired legacy List mode falls back to Folders, never throws.</summary>
    public static MediaLibraryViewState Clamp(MediaLibraryViewState state) => new(
        Enum.IsDefined(state.Mode) && state.Mode != MediaLibraryViewMode.List
            ? state.Mode
            : MediaLibraryViewMode.Folders,
        Enum.IsDefined(state.ThumbnailSize) ? state.ThumbnailSize : MediaThumbnailSize.Medium,
        Enum.IsDefined(state.Layout) ? state.Layout : MediaLibraryLayout.Grid,
        Enum.IsDefined(state.SortField) ? state.SortField : MediaLibrarySortField.Name,
        state.SortAscending);
}

/// <summary>
/// User-local persistence for <see cref="MediaLibraryViewState"/>.
/// Path: %LocalAppData%\Temno\media-library-view.json — same shape as EditorLayoutStore.
/// </summary>
public static class MediaLibraryViewStore
{
    public static string DefaultPath =>
        Path.Combine(
            UserDataRoots.LocalAppDataRoot,
            "media-library-view.json");

    public static MediaLibraryViewState Load(string? path = null)
    {
        var file = path ?? DefaultPath;
        try
        {
            return File.Exists(file)
                ? MediaLibraryViewState.FromJson(File.ReadAllText(file))
                : MediaLibraryViewState.Default;
        }
        catch
        {
            return MediaLibraryViewState.Default;
        }
    }

    public static void Save(MediaLibraryViewState state, string? path = null)
    {
        ArgumentNullException.ThrowIfNull(state);
        var file = path ?? DefaultPath;
        try
        {
            var dir = Path.GetDirectoryName(file);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            var tmp = file + ".tmp";
            File.WriteAllText(tmp, MediaLibraryViewState.Clamp(state).ToJson());
            File.Move(tmp, file, overwrite: true);
        }
        catch
        {
            // View state is a convenience; failing to persist it must never break the editor.
        }
    }
}
