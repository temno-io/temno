using System.ComponentModel;
using System.Runtime.CompilerServices;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;
using Temno.App.Services;
using Temno.Core.Models;
using Temno.Core.Session;
using Temno.Core.Ui;
using Windows.UI;
using Windows.UI.Text;

namespace Temno.App.ViewModels;

/// <summary>Shell state for the editor layout (panel visibility, session snapshot for bindings).</summary>
public sealed class EditorShellViewModel : INotifyPropertyChanged
{
    private bool _agentVisible;
    private bool _mediaVisible = true;
    private bool _inspectorVisible = true;
    private string _projectName = "Project";
    private string _projectPath = "";
    private bool _isDirty;
    private string _timelineSummary = "";
    private string _statusText = "";

    public event PropertyChangedEventHandler? PropertyChanged;

    public ProjectSession? Session => AppSession.Current.Session;

    public bool AgentVisible
    {
        get => _agentVisible;
        set => Set(ref _agentVisible, value);
    }

    public bool MediaVisible
    {
        get => _mediaVisible;
        set => Set(ref _mediaVisible, value);
    }

    public bool InspectorVisible
    {
        get => _inspectorVisible;
        set => Set(ref _inspectorVisible, value);
    }

    public string ProjectName
    {
        get => _projectName;
        private set => Set(ref _projectName, value);
    }

    public string ProjectPath
    {
        get => _projectPath;
        private set => Set(ref _projectPath, value);
    }

    public bool IsDirty
    {
        get => _isDirty;
        private set
        {
            if (Set(ref _isDirty, value))
                OnPropertyChanged(nameof(TitleBarLabel));
        }
    }

    public string TitleBarLabel => IsDirty ? $"{ProjectName} •" : ProjectName;

    public string TimelineSummary
    {
        get => _timelineSummary;
        private set => Set(ref _timelineSummary, value);
    }

    public string StatusText
    {
        get => _statusText;
        private set => Set(ref _statusText, value);
    }

    public IReadOnlyList<MediaEntryItem> MediaItems { get; private set; } = [];
    public IReadOnlyList<TrackRowItem> TrackRows { get; private set; } = [];
    public IReadOnlyList<TimelineTabItem> TimelineTabs { get; private set; } = [];

    public void RefreshFromSession()
    {
        var session = Session;
        if (session is null)
        {
            ProjectName = "No project";
            ProjectPath = "";
            IsDirty = false;
            TimelineSummary = "";
            MediaItems = [];
            TrackRows = [];
            TimelineTabs = [];
            NotifyLists();
            return;
        }

        var path = session.PackagePath ?? "";
        ProjectPath = path;
        ProjectName = string.IsNullOrEmpty(path)
            ? "Untitled Project"
            : Path.GetFileNameWithoutExtension(path.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
        IsDirty = session.IsDirty;

        var active = session.ActiveTimeline;
        TimelineSummary = $"{active.Name}  ·  {active.Width}×{active.Height}  ·  {active.Rate.Label} fps  ·  {active.TotalFrames} frames";

        TimelineCommands.EnsureOpenTimelineIds(session);
        var openIds = session.ProjectFile.OpenTimelineIds ?? session.ProjectFile.Timelines.Select(t => t.Id).ToList();
        var openCount = openIds.Count;
        TimelineTabs = openIds
            .Select(id => session.ProjectFile.Timelines.FirstOrDefault(t => t.Id == id))
            .Where(t => t is not null)
            .Select(t => new TimelineTabItem(
                t!.Id,
                t.Name,
                t.Id == session.ProjectFile.ActiveTimelineId,
                showClose: openCount > 1))
            .ToList<TimelineTabItem>();

        var usageMap = MediaLibraryQuery.BuildTimelineUsageMap(session);
        MediaItems = session.Manifest.Entries
            .Select(e =>
            {
                var isOffline = MediaLibraryQuery.IsEntryOffline(session, e, out var resolved, out var isBlocked);
                var usages = usageMap.TryGetValue(e.Id, out var list) ? list : (IReadOnlyList<MediaClipUsage>)[];
                var folderPath = MediaLibraryCommands.FolderPathString(session.Manifest, e.FolderId);
                var dateAdded = MediaLibraryQuery.DeriveDateAdded(e, resolved);
                var hasGenerationContext = MediaGenerationPresentation.HasGenerationOrImportContext(e);
                var generationStartedAt = MediaGenerationPresentation.AnchorTimestamp(e);
                var referenceImageAssetIds = MediaGenerationPresentation.ReferenceImageAssetIds(e);
                return new MediaEntryItem(
                    e.Id,
                    string.IsNullOrWhiteSpace(e.Name) ? e.Id : e.Name,
                    e.Type.ToString(),
                    FormatDuration(e),
                    resolved,
                    e.Type is ClipType.video or ClipType.image or ClipType.lottie,
                    e.Duration,
                    e.FolderId,
                    e.Source is MediaSource.ExternalSource,
                    e.ImportInput is not null ? "import_media" : e.GenerationInput?.Operation,
                    e.GenerationStatus,
                    isBlocked: isBlocked,
                    isOffline: isOffline,
                    colorLabel: e.ColorLabel,
                    tags: e.Tags is { Count: > 0 } ? e.Tags.ToArray() : [],
                    usages: usages,
                    folderPath: folderPath,
                    dateAdded: dateAdded,
                    sourceWidth: e.SourceWidth,
                    sourceHeight: e.SourceHeight,
                    isAiGenerated: e.GenerationInput is not null,
                    referencePath: session.Resolver.ReferencePath(e),
                    hasGenerationContext: hasGenerationContext,
                    generationStartedAt: generationStartedAt,
                    referenceImageAssetIds: referenceImageAssetIds);
            })
            .ToList();

        TrackRows = active.Tracks
            .Select((t, i) => new TrackRowItem(
                Index: i,
                Label: $"{t.Type} {i + 1}",
                TypeName: t.Type.ToString(),
                ClipCount: t.Clips.Count,
                Muted: t.Muted,
                Hidden: t.Hidden))
            .ToList();

        StatusText = $"{MediaItems.Count} media  ·  {TrackRows.Count} tracks  ·  {active.TotalFrames} frames";
        NotifyLists();
    }

    private void NotifyLists()
    {
        OnPropertyChanged(nameof(MediaItems));
        OnPropertyChanged(nameof(TrackRows));
        OnPropertyChanged(nameof(TimelineTabs));
        OnPropertyChanged(nameof(TitleBarLabel));
    }

    private static string FormatDuration(MediaManifestEntry e)
    {
        if (e.Duration <= 0) return "—";
        var ts = TimeSpan.FromSeconds(e.Duration);
        return ts.TotalHours >= 1
            ? ts.ToString(@"h\:mm\:ss")
            : ts.ToString(@"m\:ss");
    }

    private bool Set<T>(ref T field, T value, [CallerMemberName] string? name = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return false;
        field = value;
        OnPropertyChanged(name);
        return true;
    }

    private void OnPropertyChanged([CallerMemberName] string? name = null)
        => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}

public sealed class MediaEntryItem : INotifyPropertyChanged
{
    public MediaEntryItem(
        string id,
        string name,
        string kind,
        string durationLabel,
        string? sourcePath,
        bool isVisual,
        double durationSeconds,
        string? folderId,
        bool isLinked = false,
        string? generationOperation = null,
        string? generationStatus = null,
        bool isBlocked = false,
        bool isOffline = false,
        string? colorLabel = null,
        IReadOnlyList<string>? tags = null,
        IReadOnlyList<MediaClipUsage>? usages = null,
        string? folderPath = null,
        DateTimeOffset? dateAdded = null,
        int? sourceWidth = null,
        int? sourceHeight = null,
        bool isAiGenerated = false,
        string? referencePath = null,
        bool hasGenerationContext = false,
        DateTimeOffset? generationStartedAt = null,
        IReadOnlyList<string>? referenceImageAssetIds = null)
    {
        IsLinked = isLinked;
        IsBlocked = isBlocked;
        IsOffline = isOffline;
        Id = id;
        Name = name;
        Kind = kind;
        DurationLabel = durationLabel;
        SourcePath = sourcePath;
        ReferencePath = referencePath ?? sourcePath;
        IsVisual = isVisual;
        DurationSeconds = durationSeconds;
        FolderId = folderId;
        FolderPath = folderPath ?? "";
        _generationOperation = generationOperation;
        _generationStatus = generationStatus;
        HasGenerationContext = hasGenerationContext || isAiGenerated || !string.IsNullOrWhiteSpace(generationOperation);
        var genState = MediaGenerationPresentation.ClassifyStatus(generationStatus, HasGenerationContext);
        IsGenerating = genState == MediaGenerationState.Generating;
        IsGenerationFailed = genState == MediaGenerationState.Failed;
        GeneratingLabel = IsGenerating ? MediaGenerationPresentation.PhaseLabel(generationStatus) : null;
        GenerationError = IsGenerationFailed ? MediaGenerationPresentation.FailureReason(generationStatus) : null;
        GenerationStartedAt = generationStartedAt;
        ReferenceImageAssetIds = referenceImageAssetIds ?? [];
        ColorLabel = MediaLabelPalette.Find(colorLabel)?.Id;
        ColorLabelHex = MediaLabelPalette.HexFor(ColorLabel);
        ColorLabelBrush = MediaLabelBrushHelper.BrushFor(ColorLabel);
        Tags = tags ?? [];
        Usages = usages ?? [];
        DateAdded = dateAdded;
        SourceWidth = sourceWidth;
        SourceHeight = sourceHeight;
        IsAiGenerated = isAiGenerated;
    }

    public string Id { get; }
    public string Name { get; }
    public string Kind { get; }
    public string DurationLabel { get; }
    public string? SourcePath { get; }
    public string? ReferencePath { get; }
    public bool IsVisual { get; }
    public double DurationSeconds { get; }
    public string? FolderId { get; }
    public string FolderPath { get; }

    /// <summary>
    /// True when the manifest points at the file where it already lives
    /// (<c>external.absolutePath</c>) rather than at a copy inside the package.
    /// </summary>
    public bool IsLinked { get; }
    public bool IsProjectSource => !IsLinked;

    /// <summary>
    /// A linked file outside the project that the user has not allowed this project to use.
    /// </summary>
    public bool IsBlocked { get; }

    /// <summary>True when the backing file is missing on disk or blocked.</summary>
    public bool IsOffline { get; }
    public bool IsAiGenerated { get; }
    public bool HasGenerationContext { get; }
    public bool IsGenerating { get; }
    public bool IsGenerationFailed { get; }
    public string? GeneratingLabel { get; }
    public string? GenerationError { get; }
    public DateTimeOffset? GenerationStartedAt { get; }
    public IReadOnlyList<string> ReferenceImageAssetIds { get; }
    public string? ColorLabel { get; }
    public string? ColorLabelHex { get; }
    public SolidColorBrush? ColorLabelBrush { get; }
    public IReadOnlyList<string> Tags { get; }
    public IReadOnlyList<MediaClipUsage> Usages { get; }
    public int UsageCount => Usages.Count;
    public bool IsInTimeline => Usages.Count > 0;
    public DateTimeOffset? DateAdded { get; }
    public int? SourceWidth { get; }
    public int? SourceHeight { get; }
    public string? ResolutionLabel => SourceWidth is > 0 && SourceHeight is > 0 ? $"{SourceWidth} × {SourceHeight}" : null;

    /// <summary>The kind line under the name, plus the link/offline marker when there is one.</summary>
    private readonly string? _generationOperation;
    private readonly string? _generationStatus;
    public string? GenerationStatus => _generationStatus;
    public bool IsAdjustmentLayer => Kind == "image" && Clip.IsAdjustmentReference(Id);
    public string KindLabel => IsAdjustmentLayer ? "Drag to timeline" : Temno.Core.Ui.ImageGenerationStatusLabel.Format(
        Kind, IsLinked, _generationOperation, _generationStatus, IsBlocked, IsOffline, HasGenerationContext);

    /// <summary>Segoe MDL2 glyph for the media kind, shown until (or when no) thumbnail loads.</summary>
    public string TypeGlyph => Kind?.ToLowerInvariant() switch
    {
        "video" => "\uE714",
        "audio" => "\uE8D6",
        "image" => "\uEB9F",
        _ => "\uE8B9",
    };

    public Uri TypeIconUri => new Uri(Kind?.ToLowerInvariant() switch
    {
        "video" => "ms-appx:///Assets/icons/video.svg",
        "audio" => "ms-appx:///Assets/icons/audio.svg",
        "image" => "ms-appx:///Assets/icons/image.svg",
        _ => "ms-appx:///Assets/icons/file-generic.svg",
    });

    public Temno.App.Controls.Shared.IconDefinition TypeIcon => IsAdjustmentLayer
        ? Temno.App.Controls.Shared.Icons.LayerDiagonal : Kind?.ToLowerInvariant() switch
    {
        "video" => Temno.App.Controls.Shared.Icons.Video,
        "audio" => Temno.App.Controls.Shared.Icons.MusicNote2,
        "image" => Temno.App.Controls.Shared.Icons.Image,
        _ => Temno.App.Controls.Shared.Icons.Document,
    };

    private Microsoft.UI.Xaml.Media.ImageSource? _thumbnail;
    public Microsoft.UI.Xaml.Media.ImageSource? Thumbnail
    {
        get => _thumbnail;
        set
        {
            if (ReferenceEquals(_thumbnail, value)) return;
            _thumbnail = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Thumbnail)));
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(HasThumbnail)));
        }
    }

    public bool HasThumbnail => _thumbnail is not null;

    public event PropertyChangedEventHandler? PropertyChanged;
}

public sealed record MediaFolderItem(
    string Id,
    string Name,
    string? ParentFolderId = null,
    string? ColorLabel = null,
    int ChildCount = 0,
    string FullPath = "")
{
    public SolidColorBrush? ColorLabelBrush => MediaLabelBrushHelper.BrushFor(ColorLabel);
}

public static class MediaLabelBrushHelper
{
    private static readonly Dictionary<string, SolidColorBrush> Cache = new(StringComparer.OrdinalIgnoreCase);

    public static SolidColorBrush? BrushFor(string? label)
    {
        var key = MediaLabelPalette.Find(label)?.Id;
        if (key is null) return null;
        if (Cache.TryGetValue(key, out var cached)) return cached;
        var hex = MediaLabelPalette.HexFor(key);
        if (hex is null || hex.Length != 7 || hex[0] != '#') return null;
        var r = Convert.ToByte(hex.Substring(1, 2), 16);
        var g = Convert.ToByte(hex.Substring(3, 2), 16);
        var b = Convert.ToByte(hex.Substring(5, 2), 16);
        var brush = new SolidColorBrush(Color.FromArgb(255, r, g, b));
        Cache[key] = brush;
        return brush;
    }
}

public sealed record MediaFolderDestination(string? Id, string Label)
{
    public override string ToString() => Label;
}

public sealed record TrackRowItem(int Index, string Label, string TypeName, int ClipCount, bool Muted, bool Hidden);

public sealed class TimelineTabItem
{
    private static readonly Microsoft.UI.Xaml.Media.SolidColorBrush TransparentBrush =
        new(Microsoft.UI.Colors.Transparent);

    public TimelineTabItem(string id, string name, bool isActive, bool showClose = false, string details = "")
    {
        Id = id;
        Name = name;
        IsActive = isActive;
        ShowClose = showClose;
        Details = details;
    }

    public string Id { get; }
    public string Name { get; }
    public bool IsActive { get; }
    public string Details { get; }
    /// <summary>Mac: × when open tab count &gt; 1 (on every open tab).</summary>
    public bool ShowClose { get; }
    public double ActiveOpacity => IsActive ? 1.0 : 0.72;
    public FontWeight ActiveWeight => IsActive ? FontWeights.SemiBold : FontWeights.Normal;
    public Microsoft.UI.Xaml.Media.Brush ActiveBackground => IsActive ? Temno.App.Theme.AppTheme.Background.ProminentBrush : TransparentBrush;
    public Microsoft.UI.Xaml.Media.Brush ActiveForeground => IsActive ? Temno.App.Theme.AppTheme.Text.PrimaryBrush : Temno.App.Theme.AppTheme.Text.SecondaryBrush;
    public Visibility ActiveIndicatorVisibility => IsActive ? Visibility.Visible : Visibility.Collapsed;
    public Visibility CloseVisibility => ShowClose ? Visibility.Visible : Visibility.Collapsed;
    public string TabToolTip => $"{Name}\nClick to switch · double-click to rename";
    public string CloseAutomationName => $"Close {Name}";
}
