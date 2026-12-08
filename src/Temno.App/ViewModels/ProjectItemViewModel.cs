using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Text.Json;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Temno.App.Services;
using Temno.App.Theme;
using Temno.Core.Models;
using Temno.Core.Project;
using Windows.Storage.Streams;

namespace Temno.App.ViewModels;

public sealed class ProjectItemViewModel : INotifyPropertyChanged
{
    private ImageSource? _thumbnail;
    private long? _sizeBytes;
    private bool _isSelected;
    private bool _isSelectionMode;
    private bool _isPointerOver;

    public ProjectItemViewModel(ProjectEntry entry)
    {
        Entry = entry;
        Path = AppSession.PathFromEntry(entry);
        Name = string.IsNullOrWhiteSpace(entry.Name)
            ? System.IO.Path.GetFileNameWithoutExtension(Path.TrimEnd(System.IO.Path.DirectorySeparatorChar, System.IO.Path.AltDirectorySeparatorChar))
            : entry.Name;
        LastOpenedLabel = FormatRelative(entry.LastOpenedDate);
        LastOpened = entry.LastOpenedDate;
        IsAccessible = entry.IsAccessible;
        Subtitle = IsAccessible ? Path : "Missing — " + Path;
        FolderLabel = IsAccessible ? ResolveParentFolderLabel(Path) : "Missing from disk";
        CardOpacity = IsAccessible ? 1.0 : AppTheme.Opacity.Strong;
        (MetadataLabel, DurationSeconds) = IsAccessible ? ReadMetadata(Path) : ("Missing from disk", 0);
        FallbackLabel = IsAccessible ? "No preview yet" : "Missing";
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    /// <summary>Canvas, frame rate and duration, e.g. "1920 × 1080 · 30 fps · 1:23"; empty when unknown.</summary>
    public string MetadataLabel { get; }

    /// <summary>The poster fallback line under the glyph.</summary>
    public string FallbackLabel { get; }

    /// <summary>Quiet parent folder name for list view (full path stays in tooltip per DESIGN §2).</summary>
    public string FolderLabel { get; }

    public string AutomationName
    {
        get
        {
            var status = IsAccessible
                ? (SizeBytes is { } b ? $", {ProjectPackageOperations.FormatByteSize(b)}" : "")
                : ", missing from disk";
            var selected = IsSelected ? ", selected" : "";
            return $"{Name}{status}{selected}";
        }
    }

    public string SelectCheckboxAutomationName => IsSelected ? $"Deselect {Name}" : $"Select {Name}";

    /// <summary>The glyph-and-line fallback shows only when there is no poster.</summary>
    public Visibility FallbackVisibility => Thumbnail is null ? Visibility.Visible : Visibility.Collapsed;

    public ProjectEntry Entry { get; }
    public string Name { get; }
    public string Path { get; }
    public string LastOpenedLabel { get; }

    /// <summary>Sort key for the "Last opened" order (the registry timestamp, not the label).</summary>
    public DateTimeOffset LastOpened { get; }

    /// <summary>Sort key for the "Duration" order — longest timeline end in seconds, 0 when unknown.</summary>
    public double DurationSeconds { get; }

    public string Subtitle { get; }
    public bool IsAccessible { get; }
    public double CardOpacity { get; }

    public ImageSource? Thumbnail
    {
        get => _thumbnail;
        private set
        {
            if (ReferenceEquals(_thumbnail, value))
                return;
            _thumbnail = value;
            Notify(nameof(Thumbnail));
            Notify(nameof(FallbackVisibility));
        }
    }

    /// <summary>Package size on disk in bytes; null until calculated or when missing.</summary>
    public long? SizeBytes
    {
        get => _sizeBytes;
        private set
        {
            if (_sizeBytes == value)
                return;
            _sizeBytes = value;
            Notify(nameof(SizeBytes));
            Notify(nameof(SizeLabel));
            Notify(nameof(LastOpenedAndSizeLabel));
            Notify(nameof(AutomationName));
        }
    }

    public string SizeLabel => !IsAccessible
        ? "—"
        : SizeBytes is { } bytes
            ? ProjectPackageOperations.FormatByteSize(bytes)
            : "…";

    public string LastOpenedAndSizeLabel => !IsAccessible
        ? LastOpenedLabel
        : SizeBytes is { } bytes
            ? $"{LastOpenedLabel} · {ProjectPackageOperations.FormatByteSize(bytes)}"
            : LastOpenedLabel;

    public bool IsSelected
    {
        get => _isSelected;
        set
        {
            if (_isSelected == value)
                return;
            _isSelected = value;
            NotifySelectionVisuals();
        }
    }

    public bool IsSelectionMode
    {
        get => _isSelectionMode;
        set
        {
            if (_isSelectionMode == value)
                return;
            _isSelectionMode = value;
            NotifySelectionVisuals();
        }
    }

    public bool IsPointerOver
    {
        get => _isPointerOver;
        set
        {
            if (_isPointerOver == value)
                return;
            _isPointerOver = value;
            NotifySelectionVisuals();
        }
    }

    public Brush CardBorderBrush => IsSelected
        ? AppTheme.Accent.BrandBrush
        : IsPointerOver
            ? AppTheme.Border.PrimaryBrush
            : AppTheme.Border.SubtleBrush;

    public Brush CardFooterBrush => IsSelected
        ? AppTheme.Accent.SelectedBrush
        : AppTheme.Background.SurfaceBrush;

    public Brush ListRowBackgroundBrush => IsSelected
        ? AppTheme.Accent.SelectedBrush
        : IsPointerOver
            ? AppTheme.Background.ProminentBrush
            : AppTheme.Background.RaisedBrush;

    public Brush SelectionBadgeBackground => IsSelected
        ? AppTheme.Accent.BrandBrush
        : AppTheme.Background.OverlayPillBrush;

    public Brush SelectionBadgeBorderBrush => IsSelected
        ? AppTheme.Accent.BrandBrush
        : AppTheme.Border.PrimaryBrush;

    public Visibility SelectionCheckVisibility => IsSelected ? Visibility.Visible : Visibility.Collapsed;

    public Visibility CardOverlayActionsVisibility =>
        (IsSelected || IsSelectionMode || IsPointerOver) ? Visibility.Visible : Visibility.Collapsed;

    public Visibility ListCheckboxVisibility =>
        (IsSelected || IsSelectionMode) ? Visibility.Visible : Visibility.Collapsed;

    public void SetSizeBytes(long bytes) => SizeBytes = bytes;

    /// <summary>
    /// Loads <c>thumbnail.jpg</c> via an in-memory buffer so WinUI never holds an OS file
    /// handle open on the project directory (which would block Rename and Recycle Bin deletion).
    /// </summary>
    public async Task LoadThumbnailAsync(CancellationToken ct = default)
    {
        if (!IsAccessible)
            return;
        var thumbnailPath = System.IO.Path.Combine(Path, ProjectConstants.ThumbnailFilename);
        if (!File.Exists(thumbnailPath))
            return;

        byte[] bytes;
        try
        {
            bytes = await File.ReadAllBytesAsync(thumbnailPath, ct).ConfigureAwait(true);
        }
        catch
        {
            return;
        }

        if (ct.IsCancellationRequested || bytes.Length == 0)
            return;

        try
        {
            using var stream = new InMemoryRandomAccessStream();
            await stream.WriteAsync(bytes.AsBuffer()).AsTask(ct);
            stream.Seek(0);
            var bitmap = new BitmapImage
            {
                DecodePixelWidth = (int)(AppTheme.ComponentSize.ProjectCardWidth * 2),
                DecodePixelType = DecodePixelType.Logical,
            };
            await bitmap.SetSourceAsync(stream).AsTask(ct);
            if (!ct.IsCancellationRequested)
                Thumbnail = bitmap;
        }
        catch
        {
            // Keep poster fallback if thumbnail image is unreadable.
        }
    }

    private void NotifySelectionVisuals()
    {
        Notify(nameof(IsSelected));
        Notify(nameof(IsSelectionMode));
        Notify(nameof(IsPointerOver));
        Notify(nameof(CardBorderBrush));
        Notify(nameof(CardFooterBrush));
        Notify(nameof(ListRowBackgroundBrush));
        Notify(nameof(SelectionBadgeBackground));
        Notify(nameof(SelectionBadgeBorderBrush));
        Notify(nameof(SelectionCheckVisibility));
        Notify(nameof(CardOverlayActionsVisibility));
        Notify(nameof(ListCheckboxVisibility));
        Notify(nameof(AutomationName));
        Notify(nameof(SelectCheckboxAutomationName));
    }

    private void Notify([CallerMemberName] string? propertyName = null)
        => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));

    private static string ResolveParentFolderLabel(string packagePath)
    {
        try
        {
            var parent = System.IO.Path.GetDirectoryName(
                packagePath.TrimEnd(System.IO.Path.DirectorySeparatorChar, System.IO.Path.AltDirectorySeparatorChar));
            if (string.IsNullOrWhiteSpace(parent))
                return "";
            var leaf = System.IO.Path.GetFileName(parent);
            return string.IsNullOrWhiteSpace(leaf) ? parent : leaf;
        }
        catch
        {
            return "";
        }
    }

    /// <summary>
    /// Reads canvas, frame rate and the last clip end from project.json once per card. The
    /// registry format is untouched. Anything odd (legacy shape, huge file, bad JSON) yields "".
    /// Also returns the duration in seconds as the sort key (0 when unknown).
    /// </summary>
    private static (string Label, double Seconds) ReadMetadata(string packagePath)
    {
        try
        {
            var file = System.IO.Path.Combine(packagePath, ProjectConstants.TimelineFilename);
            var info = new FileInfo(file);
            if (!info.Exists || info.Length > 16L * 1024 * 1024)
                return ("", 0);

            using var doc = JsonDocument.Parse(JsonOptions.StripUtf8BomMemory(File.ReadAllBytes(file)));
            var root = doc.RootElement;
            var timeline = root;
            if (root.ValueKind == JsonValueKind.Object
                && root.TryGetProperty("timelines", out var timelines)
                && timelines.ValueKind == JsonValueKind.Array
                && timelines.GetArrayLength() > 0)
            {
                timeline = timelines[0];
                if (root.TryGetProperty("activeTimelineId", out var active) && active.ValueKind == JsonValueKind.String)
                {
                    foreach (var candidate in timelines.EnumerateArray())
                    {
                        if (candidate.TryGetProperty("id", out var id)
                            && id.ValueKind == JsonValueKind.String
                            && id.GetString() == active.GetString())
                        {
                            timeline = candidate;
                            break;
                        }
                    }
                }
            }

            var fps = ReadInt(timeline, "fps");
            var width = ReadInt(timeline, "width");
            var height = ReadInt(timeline, "height");
            long endFrame = 0;
            if (timeline.TryGetProperty("tracks", out var tracks) && tracks.ValueKind == JsonValueKind.Array)
            {
                foreach (var track in tracks.EnumerateArray())
                {
                    if (!track.TryGetProperty("clips", out var clips) || clips.ValueKind != JsonValueKind.Array)
                        continue;
                    foreach (var clip in clips.EnumerateArray())
                        endFrame = Math.Max(endFrame, ReadLong(clip, "startFrame") + ReadLong(clip, "durationFrames"));
                }
            }

            var parts = new List<string>(3);
            var seconds = 0d;
            if (width > 0 && height > 0) parts.Add($"{width} × {height}");
            var rate = FrameRate.FromStored(fps, ReadInt(timeline, "fpsNumerator"), ReadInt(timeline, "fpsDenominator"));
            if (fps > 0) parts.Add($"{rate.Label} fps");
            if (fps > 0 && endFrame > 0)
            {
                seconds = rate.SecondsForFrames(endFrame);
                parts.Add(FormatDuration(seconds));
            }
            return (string.Join(" · ", parts), seconds);
        }
        catch
        {
            return ("", 0);
        }
    }

    private static int ReadInt(JsonElement element, string name)
        => element.ValueKind == JsonValueKind.Object
           && element.TryGetProperty(name, out var value)
           && value.ValueKind == JsonValueKind.Number
           && value.TryGetInt32(out var parsed)
            ? parsed
            : 0;

    private static long ReadLong(JsonElement element, string name)
        => element.ValueKind == JsonValueKind.Object
           && element.TryGetProperty(name, out var value)
           && value.ValueKind == JsonValueKind.Number
           && value.TryGetInt64(out var parsed)
            ? parsed
            : 0;

    private static string FormatDuration(double seconds)
    {
        var span = TimeSpan.FromSeconds(Math.Max(0, seconds));
        return span.TotalHours >= 1
            ? $"{(int)span.TotalHours}:{span.Minutes:00}:{span.Seconds:00}"
            : $"{span.Minutes}:{span.Seconds:00}";
    }

    public static string FormatRelative(DateTimeOffset when)
    {
        var local = when.ToLocalTime();
        var span = DateTimeOffset.Now - local;
        if (span.TotalMinutes < 1) return "Just now";
        if (span.TotalHours < 1) return $"{(int)span.TotalMinutes}m ago";
        if (span.TotalDays < 1) return $"{(int)span.TotalHours}h ago";
        if (span.TotalDays < 7) return $"{(int)span.TotalDays}d ago";
        return local.ToString("MMM d, yyyy");
    }
}
