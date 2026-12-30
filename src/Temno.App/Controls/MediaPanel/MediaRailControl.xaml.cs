using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Temno.App.Controls.Shared;
using Temno.App.Services;
using Temno.App.ViewModels;
using Temno.App.Views.Editor;
using Temno.Core.Editing;
using Temno.Core.IO;
using Temno.Core.Models;
using Temno.Core.Session;
using Temno.Core.Ui;
using Temno.Media.Search;

namespace Temno.App.Controls.MediaPanel;

/// <summary>
/// Encapsulated left-rail container hosting the four source tabs (Media | Index | Captions | Audio),
/// the project Timelines list, and the docked <see cref="GenerationComposer"/>.
/// </summary>
public sealed partial class MediaRailControl : UserControl, IEditorPanelSurface
{
    private string _activeTab = "Media";
    private bool _eventsWired;

    public event EventHandler? SessionMutated;
    public event EventHandler<string>? StatusReported;
    public event EventHandler? MediaSelectionChanged;
    public event EventHandler? ClearTimelineSelectionRequested;
    public event EventHandler? MediaFocusRequested;
    public event EventHandler? RestoreKeyboardFocusIfTypingRequested;
    public event EventHandler? ShowMediaPanelRequested;
    public event EventHandler<MediaEntryItem>? OpenSourceTabRequested;
    public event EventHandler<MediaSourceSeekRequest>? OpenSourceAtSecondsRequested;
    public event EventHandler<MediaEntryItem>? InsertAtPlayheadRequested;
    public event EventHandler<MediaSegmentInsertRequest>? InsertSegmentAtPlayheadRequested;
    public event EventHandler? OpenSearchSettingsRequested;
    public event EventHandler<EditorCommand>? EditorCommandRequested;
    public event EventHandler<int>? SplitAtFrameRequested;
    public event EventHandler? OpenPropertiesRequested;
    public event EventHandler<MediaClipUsage>? RevealClipInTimelineRequested;
    public event EventHandler<string>? OrganizeWithAgentRequested;
    public event EventHandler<IReadOnlyCollection<string>>? MediaCachesInvalidated;
    public event EventHandler<int>? SeekPlayheadRequested;
    public event EventHandler<CaptionOverlayPreviewArgs?>? CaptionPreviewChanged;
    public event EventHandler<string>? CaptionAgentRecipeRequested;
    public event EventHandler<TimelineTabActionEventArgs>? TimelineTabActionRequested;

    public string ActiveTab => _activeTab;
    public bool IsMediaTabActive => _activeTab == "Media";
    public IReadOnlySet<string> SelectedMediaIds => MediaLibrary.SelectedMediaIds;
    public IReadOnlyList<MediaEntryItem> WorkspaceMediaItems => MediaLibrary.WorkspaceMediaItems;
    public bool IsLiveGestureActive => MediaLibrary.IsLiveGestureActive || CaptionsTab.IsLiveGestureActive || AudioTab.IsLiveGestureActive;

    public MediaRailControl()
    {
        InitializeComponent();
        WireChildEvents();
        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
    }

    private void WireChildEvents()
    {
        MediaLibrary.SessionMutated += (_, _) => SessionMutated?.Invoke(this, EventArgs.Empty);
        MediaLibrary.StatusReported += (_, msg) => StatusReported?.Invoke(this, msg);
        MediaLibrary.MediaSelectionChanged += (_, _) => MediaSelectionChanged?.Invoke(this, EventArgs.Empty);
        MediaLibrary.ClearTimelineSelectionRequested += (_, _) => ClearTimelineSelectionRequested?.Invoke(this, EventArgs.Empty);
        MediaLibrary.MediaFocusRequested += (_, _) => MediaFocusRequested?.Invoke(this, EventArgs.Empty);
        MediaLibrary.RestoreKeyboardFocusIfTypingRequested += (_, _) => RestoreKeyboardFocusIfTypingRequested?.Invoke(this, EventArgs.Empty);
        MediaLibrary.ToggleGenerationRequested += (_, _) => GenerationPanel.Toggle();
        MediaLibrary.OpenSourceTabRequested += (_, item) => OpenSourceTabRequested?.Invoke(this, item);
        MediaLibrary.OpenSourceAtSecondsRequested += (_, req) => OpenSourceAtSecondsRequested?.Invoke(this, req);
        MediaLibrary.InsertAtPlayheadRequested += (_, item) => InsertAtPlayheadRequested?.Invoke(this, item);
        MediaLibrary.InsertSegmentAtPlayheadRequested += (_, req) => InsertSegmentAtPlayheadRequested?.Invoke(this, req);
        MediaLibrary.FindSimilarFramesRequested += (_, _) => EditorCommandRequested?.Invoke(this, EditorCommand.FindSimilarFrames);
        MediaLibrary.OpenSearchSettingsRequested += (_, _) => OpenSearchSettingsRequested?.Invoke(this, EventArgs.Empty);
        MediaLibrary.OpenPropertiesRequested += (_, _) => OpenPropertiesRequested?.Invoke(this, EventArgs.Empty);
        MediaLibrary.RevealClipInTimelineRequested += (_, usage) => RevealClipInTimelineRequested?.Invoke(this, usage);
        MediaLibrary.OrganizeWithAgentRequested += (_, prompt) => OrganizeWithAgentRequested?.Invoke(this, prompt);
        MediaLibrary.MediaCachesInvalidated += (_, ids) => MediaCachesInvalidated?.Invoke(this, ids);

        CaptionsTab.CaptionPreviewChanged += (_, args) => CaptionPreviewChanged?.Invoke(this, args);
        CaptionsTab.AgentRecipeRequested += (_, prompt) => CaptionAgentRecipeRequested?.Invoke(this, prompt);
        CaptionsTab.SessionMutated += (_, _) => SessionMutated?.Invoke(this, EventArgs.Empty);
        CaptionsTab.StatusReported += (_, msg) => StatusReported?.Invoke(this, msg);

        AudioTab.SessionMutated += (_, _) => SessionMutated?.Invoke(this, EventArgs.Empty);
        AudioTab.StatusReported += (_, msg) => StatusReported?.Invoke(this, msg);
        AudioTab.ImportMediaRequested += async (_, _) => await MediaLibrary.ImportMediaAsync();
        AudioTab.GenerateMusicRequested += (_, _) => OnGenerationPanelRequested(new GenerationPanelRequest(Temno.Generation.GenerationKind.Audio));
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        if (!_eventsWired)
        {
            GenerationPanelRequests.Requested += OnGenerationPanelRequested;
            GenerationPanel.Submitted += GenerationPanel_Submitted;
            _eventsWired = true;
        }
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        if (_eventsWired)
        {
            GenerationPanelRequests.Requested -= OnGenerationPanelRequested;
            GenerationPanel.Submitted -= GenerationPanel_Submitted;
            _eventsWired = false;
        }
    }

    public void ConfigureExternalMediaReview(
        Func<XamlRoot, IReadOnlyList<BlockedExternalMedia>, Task<List<string>>> chooseHandler,
        Func<XamlRoot, IReadOnlyList<(string Path, string? Target)>, Task<bool>> confirmRedirectedHandler)
    {
        MediaLibrary.ChooseExternalMediaHandler = chooseHandler;
        MediaLibrary.ConfirmRedirectedExternalMediaHandler = confirmRedirectedHandler;
    }

    public void UpdateMediaItems(IReadOnlyList<MediaEntryItem> items)
        => MediaLibrary.UpdateMediaItems(items);

    public void SyncGenerationProject(ProjectSession? session)
        => GenerationPanel.SyncProject(session);

    public void BindSession(ProjectSession? session)
    {
        MediaLibrary.BindSession(session);
        RefreshLibraryTimelines();
        TranscriptIndex.NotifySessionChanged();
        CaptionsTab.BindSession(session);
        AudioTab.BindSession(session);
    }

    public void RefreshFromSession()
    {
        MediaLibrary.RefreshFromSession();
        RefreshLibraryTimelines();
        TranscriptIndex.NotifySessionChanged();
        CaptionsTab.RefreshFromSession();
        AudioTab.RefreshFromSession();
    }

    public void SetPlayheadFrame(int frame)
    {
        TranscriptIndex.SetPlayheadFrame(frame);
        MediaLibrary.SetPlayheadFrame(frame);
    }

    public void FlushPendingEdits()
    {
        MediaLibrary.FlushPendingEdits();
        CaptionsTab.FlushPendingEdits();
        AudioTab.FlushPendingEdits();
    }

    public void SetActiveTab(string tab)
    {
        _activeTab = tab switch
        {
            "Index" => "Index",
            "Captions" => "Captions",
            "Audio" => "Audio",
            _ => "Media",
        };

        RailMediaBtn.IsChecked = _activeTab == "Media";
        RailIndexBtn.IsChecked = _activeTab == "Index";
        RailCaptionsBtn.IsChecked = _activeTab == "Captions";
        RailAudioBtn.IsChecked = _activeTab == "Audio";

        RailMediaIndicator.Visibility = _activeTab == "Media" ? Visibility.Visible : Visibility.Collapsed;
        RailIndexIndicator.Visibility = _activeTab == "Index" ? Visibility.Visible : Visibility.Collapsed;
        RailCaptionsIndicator.Visibility = _activeTab == "Captions" ? Visibility.Visible : Visibility.Collapsed;
        RailAudioIndicator.Visibility = _activeTab == "Audio" ? Visibility.Visible : Visibility.Collapsed;

        MediaTabPane.Visibility = _activeTab == "Media" ? Visibility.Visible : Visibility.Collapsed;
        IndexTabPane.Visibility = _activeTab == "Index" ? Visibility.Visible : Visibility.Collapsed;
        CaptionsTabPane.Visibility = _activeTab == "Captions" ? Visibility.Visible : Visibility.Collapsed;
        AudioTabPane.Visibility = _activeTab == "Audio" ? Visibility.Visible : Visibility.Collapsed;

        TranscriptIndex.SetActive(_activeTab == "Index");

        if (_activeTab == "Captions")
            CaptionsTab.ActivateTab();
    }

    public void SetCaptionOverlayPosition(double centerX, double centerY)
        => CaptionsTab.SetOverlayPosition(centerX, centerY);

    public void ClearMediaSelectionForTimeline()
        => MediaLibrary.ClearSelectionForTimeline();

    public void SetBackgroundIndexingStatus(LibraryIndexingSnapshot snapshot)
        => MediaLibrary.SetBackgroundIndexingStatus(snapshot);

    public bool TryJumpAdjacentMarker(bool forward, out Marker? landed)
        => TranscriptIndex.TryJumpAdjacentMarker(forward, out landed);

    public void ShowOfflineMedia()
    {
        SetActiveTab("Media");
        MediaLibrary.ShowOfflineFilter();
    }

    public Task ImportMediaAsync() => MediaLibrary.ImportMediaAsync();
    public Task ImportPathsAsync(IReadOnlyList<string> paths, bool referenceInPlace = false) => MediaLibrary.ImportPathsAsync(paths, referenceInPlace);
    public void CreateNewFolder() => MediaLibrary.CreateNewFolder();
    public Task<int> ReviewExternalMediaAsync() => MediaLibrary.ReviewExternalMediaAsync();
    public Task<bool> RelinkMediaAsync(string mediaRef, string displayName) => MediaLibrary.RelinkMediaAsync(mediaRef, displayName);
    public Task<bool> OpenRelinkOfflineMediaDialogAsync(string? focusMediaId) => MediaLibrary.OpenRelinkOfflineMediaDialogAsync(focusMediaId);
    public bool TryStartMediaInlineRename() => MediaLibrary.TryStartInlineRename();
    public void SelectAllVisibleMedia() => MediaLibrary.SelectAllVisible();
    public bool TryNavigateMediaUp() => MediaLibrary.TryNavigateUp();
    public bool TryDeleteSelectedMediaOrFolder() => MediaLibrary.TryDeleteSelected();

    private void RefreshLibraryTimelines()
    {
        var session = AppSession.Current.Session;
        LibraryTimelinesList.ItemsSource = session?.ProjectFile.Timelines.Select(t =>
            new TimelineTabItem(t.Id, t.Name, t.Id == session.ProjectFile.ActiveTimelineId,
                details: $"{t.Width} × {t.Height} · {t.Rate.Label} fps · {t.Tracks.Count} tracks")).ToList();
    }

    private void MediaRail_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: string tab })
            SetActiveTab(tab);
    }

    private void GenerationPanel_Submitted(object? sender, EventArgs e)
        => SessionMutated?.Invoke(this, EventArgs.Empty);

    private async void OnGenerationPanelRequested(GenerationPanelRequest request)
    {
        ShowMediaPanelRequested?.Invoke(this, EventArgs.Empty);
        SetActiveTab("Media");
        await GenerationPanel.OpenAsync(request);
    }

    private void Root_DragOver(object sender, DragEventArgs e)
        => MediaLibrary.HandleExternalDragOver(e);

    private async void Root_Drop(object sender, DragEventArgs e)
        => await MediaLibrary.HandleExternalDropAsync(e);

    private void AddTimeline_Click(object sender, RoutedEventArgs e)
        => TimelineTabActionRequested?.Invoke(this, new TimelineTabActionEventArgs(TimelineTabAction.Add));

    private void TimelineTab_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: string id })
            TimelineTabActionRequested?.Invoke(this, new TimelineTabActionEventArgs(TimelineTabAction.Activate, id));
    }

    private void TimelineTab_RightTapped(object sender, RightTappedRoutedEventArgs e)
    {
        if (sender is not FrameworkElement { Tag: string id } fe) return;
        e.Handled = true;
        var session = AppSession.Current.Session;
        if (session is null) return;
        TimelineCommands.EnsureOpenTimelineIds(session);
        var openCount = session.ProjectFile.OpenTimelineIds?.Count ?? 1;
        var projectCount = session.ProjectFile.Timelines.Count;

        var flyout = new MenuFlyout();
        var rename = new MenuFlyoutItem { Text = "Rename" };
        rename.Click += (_, _) => TimelineTabActionRequested?.Invoke(this, new TimelineTabActionEventArgs(TimelineTabAction.Rename, id));
        var dup = new MenuFlyoutItem { Text = "Duplicate" };
        dup.Click += (_, _) => TimelineTabActionRequested?.Invoke(this, new TimelineTabActionEventArgs(TimelineTabAction.Duplicate, id));
        var close = new MenuFlyoutItem { Text = "Close Tab", IsEnabled = openCount > 1 };
        close.Click += (_, _) => TimelineTabActionRequested?.Invoke(this, new TimelineTabActionEventArgs(TimelineTabAction.CloseTab, id));
        var closeOthers = new MenuFlyoutItem { Text = "Close Other Tabs", IsEnabled = openCount > 1 };
        closeOthers.Click += (_, _) => TimelineTabActionRequested?.Invoke(this, new TimelineTabActionEventArgs(TimelineTabAction.CloseOtherTabs, id));
        var del = new MenuFlyoutItem { Text = "Delete Timeline", IsEnabled = projectCount > 1 };
        del.Click += (_, _) => TimelineTabActionRequested?.Invoke(this, new TimelineTabActionEventArgs(TimelineTabAction.Delete, id));
        flyout.Items.Add(rename);
        flyout.Items.Add(dup);
        flyout.Items.Add(new MenuFlyoutSeparator());
        flyout.Items.Add(close);
        flyout.Items.Add(closeOthers);
        flyout.Items.Add(new MenuFlyoutSeparator());
        flyout.Items.Add(del);
        WindowPopout.ShowContextMenuAt(flyout, fe, e.GetPosition(fe));
    }

    private void TranscriptIndex_SeekRequested(object? sender, int frame)
        => SeekPlayheadRequested?.Invoke(this, frame);

    private void TranscriptIndex_TimelineEdited(object? sender, EventArgs e)
        => SessionMutated?.Invoke(this, EventArgs.Empty);

    private void TranscriptIndex_OpenCaptionsRequested(object? sender, EventArgs e)
        => SetActiveTab("Captions");

    private void TranscriptIndex_DetectCommandRequested(object? sender, EditorCommand command)
        => EditorCommandRequested?.Invoke(this, command);

    private void TranscriptIndex_SplitAtFrameRequested(object? sender, int frame)
        => SplitAtFrameRequested?.Invoke(this, frame);

    private void TranscriptIndex_AskAgentRequested(object? sender, string prompt)
        => OrganizeWithAgentRequested?.Invoke(this, prompt);
}
