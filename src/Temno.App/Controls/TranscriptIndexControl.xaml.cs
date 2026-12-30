using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using Temno.App.Controls.Editor;
using Temno.App.Controls.Shared;
using Temno.App.Services;
using Temno.App.Theme;
using Temno.App.Views.Editor;
using Temno.Core.Editing;
using Temno.Core.Models;
using Temno.Core.Session;
using Temno.Core.Transcription;
using Temno.Core.Ui;
using System.Globalization;
using Windows.Foundation;
using Windows.System;
using Windows.UI;

namespace Temno.App.Controls;

/// <summary>
/// Mac Index tab: Transcript | Markers. Cache-first word browser, playhead highlight, click-to-seek,
/// search, and Cut via the same <see cref="WordCutPlan"/> as <c>remove_words</c>.
/// </summary>
public sealed partial class TranscriptIndexControl : UserControl
{
    public event EventHandler<int>? SeekRequested;
    public event EventHandler? TimelineEdited;
    public event EventHandler? OpenCaptionsRequested;
    public event EventHandler<EditorCommand>? DetectCommandRequested;
    public event EventHandler<int>? SplitAtFrameRequested;
    public event EventHandler<string>? AskAgentRequested;

    private readonly Dictionary<int, WordChip> _chips = [];
    private readonly Dictionary<int, FrameworkElement> _rowElements = [];
    private readonly SolidColorBrush _selectedFill;
    private readonly MarkerFilterStrip _markerFilterStrip = new();
    private readonly MenuFlyout _markerDetectMenu = new();
    private readonly MenuFlyout _markerClearMenu = new();
    private readonly Dictionary<string, MarkerCard> _markerCards = new(StringComparer.Ordinal);
    private string? _currentMarkerId;
    private string _transcriptSearchText = "";
    private string _markerSearchText = "";
    private bool _syncingSearchBox;

    private TranscriptIndexViewModel? _vm;
    private ProjectSession? _lastMarkersSession;
    private string? _lastMarkersTimelineId;
    private bool _active;
    private bool _dirty = true;
    private bool _transcriptMode = true;
    private bool _filterSubscribed;
    private int _loadGeneration;
    private int _playheadFrame;
    private int? _anchorWord;
    private int? _extentWord;
    private bool _dragActive;
    private bool _dragMoved;
    private int? _dragAnchor;
    private bool _suppressNextWordClick;
    private bool _clearingTranscript;
    private Microsoft.UI.Dispatching.DispatcherQueueTimer? _busyTimer;

    public TranscriptIndexControl()
    {
        var accent = AppTheme.Accent.Brand;
        _selectedFill = new SolidColorBrush(Color.FromArgb(
            (byte)Math.Clamp((int)Math.Round(255 * AppTheme.Opacity.Medium), 0, 255),
            accent.R, accent.G, accent.B));

        InitializeComponent();
        MarkerFilterChipsSlot.Child = _markerFilterStrip;
        _markerDetectMenu.Opening += MarkerDetectMenu_Opening;
        MarkerDetectBtn.Flyout = _markerDetectMenu;
        WindowPopout.AttachMenu(_markerDetectMenu, MarkerDetectBtn, PopoutSide.Bottom, PopoutAlignment.Right);
        _markerClearMenu.Opening += MarkerClearMenu_Opening;
        MarkerClearBtn.Flyout = _markerClearMenu;
        WindowPopout.AttachMenu(_markerClearMenu, MarkerClearBtn, PopoutSide.Bottom, PopoutAlignment.Right);

        TranscriptHost.AddHandler(PointerPressedEvent, new PointerEventHandler(TranscriptHost_PointerPressed), handledEventsToo: true);
        TranscriptHost.AddHandler(PointerMovedEvent, new PointerEventHandler(TranscriptHost_PointerMoved), handledEventsToo: true);
        TranscriptHost.AddHandler(PointerReleasedEvent, new PointerEventHandler(TranscriptHost_PointerReleased), handledEventsToo: true);
        TranscriptHost.AddHandler(PointerCanceledEvent, new PointerEventHandler(TranscriptHost_PointerCanceled), handledEventsToo: true);

        Loaded += (_, _) =>
        {
            if (!_filterSubscribed)
            {
                MarkerPalette.FilterChanged += OnMarkerFilterChanged;
                _filterSubscribed = true;
            }
            if (_active)
                _ = ReloadAsync();
        };
        Unloaded += (_, _) =>
        {
            DismissMarkerClearFlyout();
            if (_filterSubscribed)
            {
                MarkerPalette.FilterChanged -= OnMarkerFilterChanged;
                _filterSubscribed = false;
            }
        };
    }

    private void OnMarkerFilterChanged(object? sender, EventArgs e)
    {
        DispatcherQueue?.TryEnqueue(() =>
        {
            if (!_transcriptMode)
            {
                RenderMarkers(AppSession.Current.Session);
                ApplySurface();
            }
        });
    }

    public void SetActive(bool active)
    {
        _active = active;
        if (!active)
        {
            DismissMarkerClearFlyout();
            return;
        }
        _ = ReloadAsync();
    }

    public void NotifySessionChanged()
    {
        var session = AppSession.Current.Session;
        var timelineId = session?.ActiveTimeline.Id;
        if (!ReferenceEquals(session, _lastMarkersSession)
            || !string.Equals(timelineId, _lastMarkersTimelineId, StringComparison.Ordinal))
        {
            DismissMarkerClearFlyout();
        }
        _dirty = true;
        if (_active)
            _ = ReloadAsync();
    }

    private void DismissMarkerClearFlyout()
    {
        MarkerDetectBtn.Flyout?.Hide();
        _markerDetectMenu.Hide();
        MarkerClearBtn.Flyout?.Hide();
        _markerClearMenu.Hide();
    }

    public void SetPlayheadFrame(int frame)
    {
        if (_playheadFrame == frame)
            return;
        _playheadFrame = frame;
        if (!_active)
            return;
        if (_vm is not null)
            ApplyWordChrome();
        if (!_transcriptMode)
            ApplyCurrentMarker();
    }

    private async Task ReloadAsync()
    {
        var session = AppSession.Current.Session;
        if (session is null)
        {
            _vm = null;
            RenderAll(session: null);
            return;
        }

        if (!_dirty && _vm is not null)
        {
            RenderMarkers(session);
            ApplySurface();
            ApplyWordChrome();
            return;
        }

        var gen = ++_loadGeneration;
        ScheduleBusy();
        try
        {
            var availability = TranscriptIndexViewModel.Classify(session);
            TranscriptIndexViewModel? vm = null;
            if (availability == TranscriptIndexAvailability.Cached)
            {
                vm = await TranscriptIndexViewModel
                    .LoadCachedAsync(session)
                    .ConfigureAwait(true);
            }

            if (gen != _loadGeneration)
                return;

            _vm = vm;
            _dirty = false;
            if (vm is not null && !string.IsNullOrWhiteSpace(_transcriptSearchText))
                vm.SetSearchQuery(_transcriptSearchText);
            if (vm is null
                || (_anchorWord is int a && vm.Words.All(w => w.Index != a))
                || (_extentWord is int b && vm.Words.All(w => w.Index != b)))
            {
                _anchorWord = null;
                _extentWord = null;
            }

            RenderAll(session);
        }
        catch (Exception ex)
        {
            if (gen != _loadGeneration)
                return;
            _vm = null;
            _dirty = true;
            RenderAll(session);
            ErrorBar.Message = ex.Message;
            ErrorBar.IsOpen = true;
        }
        finally
        {
            if (gen == _loadGeneration)
                HideBusy();
        }
    }

    private void ScheduleBusy()
    {
        _busyTimer?.Stop();
        _busyTimer = DispatcherQueue.CreateTimer();
        _busyTimer.Interval = TimeSpan.FromMilliseconds(200);
        _busyTimer.IsRepeating = false;
        var gen = _loadGeneration;
        _busyTimer.Tick += (_, _) =>
        {
            if (gen == _loadGeneration)
                ShowBusy();
        };
        _busyTimer.Start();
    }

    private void ShowBusy()
    {
        BusyOverlay.Visibility = Visibility.Visible;
        BusyRing.IsActive = true;
    }

    private void HideBusy()
    {
        _busyTimer?.Stop();
        BusyOverlay.Visibility = Visibility.Collapsed;
        BusyRing.IsActive = false;
    }

    private void Mode_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement fe || fe.Tag is not string tag)
            return;
        var nextTranscript = tag != "Markers";
        if (nextTranscript == _transcriptMode)
            return;
        _transcriptMode = nextTranscript;
        if (_transcriptMode)
            DismissMarkerClearFlyout();
        TranscriptModeBtn.IsChecked = _transcriptMode;
        MarkersModeBtn.IsChecked = !_transcriptMode;
        SyncSearchBoxForMode();
        if (!_transcriptMode)
            RenderMarkers(AppSession.Current.Session);
        ApplySurface();
        UpdateSelectionChrome();
    }

    private void SyncSearchBoxForMode()
    {
        _syncingSearchBox = true;
        try
        {
            SearchBox.Text = _transcriptMode ? _transcriptSearchText : _markerSearchText;
            SearchBox.PlaceholderText = _transcriptMode ? "Search transcript" : "Filter markers";
            AutomationProperties.SetName(SearchBox, _transcriptMode ? "Search transcript" : "Filter markers");
            ToolTipService.SetToolTip(
                SearchBox,
                _transcriptMode
                    ? "Filter sentences. Enter jumps to the next match."
                    : "Filter markers by name, kind, note, or timecode. Enter jumps to the next match.");
        }
        finally
        {
            _syncingSearchBox = false;
        }
    }

    private void SearchBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (_syncingSearchBox)
            return;
        var text = SearchBox.Text ?? "";
        if (!_transcriptMode)
        {
            _markerSearchText = text;
            RenderMarkers(AppSession.Current.Session);
            ApplySurface();
            return;
        }
        _transcriptSearchText = text;
        if (_vm is null)
            return;
        _vm.SetSearchQuery(text);
        RenderTranscript();
        ApplySurface();
        ApplyWordChrome();
        UpdateSelectionChrome();
    }

    private void SearchBox_KeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == VirtualKey.Escape && !string.IsNullOrEmpty(SearchBox.Text))
        {
            e.Handled = true;
            SearchBox.Text = "";
            return;
        }
        if (e.Key != VirtualKey.Enter)
            return;
        e.Handled = true;
        if (!_transcriptMode)
        {
            TryJumpAdjacentMarker(forward: true, out _, wrap: true);
            return;
        }
        if (_vm is null)
            return;
        var row = _vm.MoveToNextSearchResult();
        if (row is null)
            return;
        if (_rowElements.TryGetValue(row.FirstWordIndex, out var element))
            element.StartBringIntoView();
        SeekRequested?.Invoke(this, row.StartFrame);
    }

    /// <summary>
    /// Jumps the timeline playhead to the next or previous marker matching the active kind and text
    /// filters. Used by both <c>Shift+M</c> / <c>Ctrl+Shift+M</c> and Enter inside the marker filter box.
    /// </summary>
    public bool TryJumpAdjacentMarker(bool forward, out Marker? landed, bool wrap = false)
    {
        landed = null;
        var session = AppSession.Current.Session;
        if (session is null)
            return false;

        var timeline = session.ActiveTimeline;
        var fps = timeline.Fps;
        var dropFrame = timeline.UsesDropFrame;
        bool Predicate(Marker m) => MatchesActiveMarkerFilters(m, fps, dropFrame);

        var target = EditCommands.FindAdjacentMarker(timeline, _playheadFrame, forward, Predicate);
        if (target is null && wrap)
        {
            var ordered = timeline.Markers.Where(Predicate).OrderBy(m => m.Frame).ToList();
            target = ordered.Count == 0 ? null : (forward ? ordered[0] : ordered[^1]);
        }

        if (target is null)
            return false;

        landed = target;
        if (!_transcriptMode && _markerCards.TryGetValue(target.Id, out var card))
            card.Root.StartBringIntoView();
        SeekRequested?.Invoke(this, target.Frame);
        return true;
    }

    private bool MatchesActiveMarkerFilters(Marker marker, int fps, bool dropFrame)
        => MarkerPalette.MatchesActiveFilter(marker)
           && MatchesMarkerSearch(marker, fps, dropFrame, _markerSearchText);

    private static bool MatchesMarkerSearch(Marker marker, int fps, bool dropFrame, string? query)
    {
        if (string.IsNullOrWhiteSpace(query))
            return true;

        var needle = query.Trim();
        if (!string.IsNullOrEmpty(marker.Name) && marker.Name.Contains(needle, StringComparison.OrdinalIgnoreCase))
            return true;
        if (!string.IsNullOrEmpty(marker.Note) && marker.Note.Contains(needle, StringComparison.OrdinalIgnoreCase))
            return true;
        var kindName = MarkerPalette.KindDisplayName(marker.Kind);
        if (!string.IsNullOrEmpty(kindName) && kindName.Contains(needle, StringComparison.OrdinalIgnoreCase))
            return true;
        var timecode = TimelineGeometry.FormatTimecodeFull(marker.Frame, fps, dropFrame);
        if (timecode.Contains(needle, StringComparison.OrdinalIgnoreCase))
            return true;
        if (marker.EndFrame is int ef && ef > marker.Frame)
        {
            var endTimecode = TimelineGeometry.FormatTimecodeFull(ef, fps, dropFrame);
            if (endTimecode.Contains(needle, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    private void Root_KeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (!_transcriptMode || _vm is null || _vm.IsEmpty)
            return;
        if (XamlRoot is not null && FocusManager.GetFocusedElement(XamlRoot) is TextBox)
            return;

        if (e.Key == VirtualKey.Escape && _anchorWord is not null)
        {
            e.Handled = true;
            ClearSelection();
            return;
        }

        if (e.Key == VirtualKey.A
            && Microsoft.UI.Input.InputKeyboardSource
                .GetKeyStateForCurrentThread(VirtualKey.Control)
                .HasFlag(Windows.UI.Core.CoreVirtualKeyStates.Down))
        {
            e.Handled = true;
            SelectAllWords();
            return;
        }

        if ((e.Key == VirtualKey.Delete || e.Key == VirtualKey.Back)
            && _anchorWord is not null && _extentWord is not null)
        {
            e.Handled = true;
            ApplyCut();
        }
    }

    private void TranscriptScroll_PointerPressed(object sender, PointerRoutedEventArgs e)
    {
        if (!_transcriptMode || _anchorWord is null)
            return;
        if (e.Pointer.PointerDeviceType == Microsoft.UI.Input.PointerDeviceType.Mouse
            && !e.GetCurrentPoint(TranscriptScroll).Properties.IsLeftButtonPressed)
            return;
        if (e.OriginalSource is DependencyObject origin && FindAncestor<Button>(origin) is not null)
            return;
        ClearSelection();
    }

    private void TranscriptHost_PointerPressed(object sender, PointerRoutedEventArgs e)
    {
        _suppressNextWordClick = false;
        if (!_transcriptMode || _vm is null)
            return;
        if (e.Pointer.PointerDeviceType == Microsoft.UI.Input.PointerDeviceType.Mouse
            && !e.GetCurrentPoint(TranscriptHost).Properties.IsLeftButtonPressed)
            return;
        var word = FindWordFromSource(e.OriginalSource);
        if (word is null)
            return;

        var shift = Microsoft.UI.Input.InputKeyboardSource
            .GetKeyStateForCurrentThread(VirtualKey.Shift)
            .HasFlag(Windows.UI.Core.CoreVirtualKeyStates.Down);
        if (shift)
            return;

        _dragActive = true;
        _dragMoved = false;
        _dragAnchor = word.Index;
    }

    private void TranscriptHost_PointerMoved(object sender, PointerRoutedEventArgs e)
    {
        if (!_dragActive || _dragAnchor is not int anchor)
            return;
        if (e.Pointer.PointerDeviceType == Microsoft.UI.Input.PointerDeviceType.Mouse
            && !e.GetCurrentPoint(TranscriptHost).Properties.IsLeftButtonPressed)
        {
            _dragActive = false;
            return;
        }

        var word = FindWordAtHostPoint(e.GetCurrentPoint(null).Position);
        if (word is null)
            return;
        if (!_dragMoved && word.Index == anchor)
            return;

        _dragMoved = true;
        if (_anchorWord != anchor || _extentWord != word.Index)
        {
            _anchorWord = anchor;
            _extentWord = word.Index;
            ApplyWordChrome();
            UpdateSelectionChrome();
        }
    }

    private void TranscriptHost_PointerReleased(object sender, PointerRoutedEventArgs e)
    {
        if (!_dragActive)
            return;
        if (_dragMoved)
            _suppressNextWordClick = true;
        _dragActive = false;
        _dragMoved = false;
        _dragAnchor = null;
    }

    private void TranscriptHost_PointerCanceled(object sender, PointerRoutedEventArgs e)
    {
        _dragActive = false;
        _dragMoved = false;
        _dragAnchor = null;
    }

    private static TimelineWord? FindWordFromSource(object? originalSource)
    {
        if (originalSource is not DependencyObject origin)
            return null;
        return FindAncestor<Button>(origin)?.Tag as TimelineWord;
    }

    private TimelineWord? FindWordAtHostPoint(Point rootPoint)
    {
        foreach (var element in VisualTreeHelper.FindElementsInHostCoordinates(rootPoint, TranscriptHost))
        {
            if (element is Button { Tag: TimelineWord word })
                return word;
        }
        return null;
    }

    private void SelectAll_Click(object sender, RoutedEventArgs e)
        => SelectAllWords();

    private void Deselect_Click(object sender, RoutedEventArgs e)
        => ClearSelection();

    private void SelectAllWords()
    {
        if (_vm is null || _vm.IsEmpty || !string.IsNullOrWhiteSpace(SearchBox.Text))
            return;
        var range = _vm.SelectableRangeForTrack(_anchorWord);
        if (range is not var (first, last))
            return;
        _anchorWord = first;
        _extentWord = last;
        ApplyWordChrome();
        UpdateSelectionChrome();
    }

    private void ClearSelection()
    {
        if (_anchorWord is null && _extentWord is null)
            return;
        _anchorWord = null;
        _extentWord = null;
        ApplyWordChrome();
        UpdateSelectionChrome();
    }

    private async void TranscriptClear_Click(object sender, RoutedEventArgs e)
    {
        if (_clearingTranscript)
            return;
        var session = AppSession.Current.Session;
        if (session is null || XamlRoot is null)
            return;
        if (TranscriptIndexViewModel.Classify(session) != TranscriptIndexAvailability.Cached)
            return;

        _clearingTranscript = true;
        try
        {
            var dialog = new ContentDialog
            {
                XamlRoot = XamlRoot,
                Title = "Clear transcript?",
                Content = "This clears the cached transcript for media on this timeline without changing your clips. Generate from Captions to transcribe again.",
                PrimaryButtonText = "Clear",
                CloseButtonText = "Cancel",
                DefaultButton = ContentDialogButton.Primary,
            };
            var result = await dialog.ShowAsync();
            if (result != ContentDialogResult.Primary)
                return;

            TranscriptIndexViewModel.ClearCachedForTimeline(session);
            _vm = null;
            _anchorWord = null;
            _extentWord = null;
            _dirty = false;
            ErrorBar.IsOpen = false;
            SearchBox.Text = "";
            RenderAll(session);
        }
        catch (Exception ex)
        {
            ErrorBar.Message = ex.Message;
            ErrorBar.IsOpen = true;
        }
        finally
        {
            _clearingTranscript = false;
        }
    }

    private void EmptyAction_Click(object sender, RoutedEventArgs e)
    {
        if (!_transcriptMode)
        {
            var hadTextFilter = !string.IsNullOrWhiteSpace(_markerSearchText);
            var hadKindFilter = MarkerPalette.ActiveFilter != MarkerKindFilter.All;
            if (hadTextFilter || hadKindFilter)
            {
                if (hadTextFilter)
                {
                    _markerSearchText = "";
                    SyncSearchBoxForMode();
                }
                if (hadKindFilter)
                    MarkerPalette.ActiveFilter = MarkerKindFilter.All;
                RenderMarkers(AppSession.Current.Session);
                ApplySurface();
                return;
            }
            AddMarkerAtPlayhead();
            return;
        }
        OpenCaptionsRequested?.Invoke(this, EventArgs.Empty);
    }

    private void EmptySecondaryAction_Click(object sender, RoutedEventArgs e)
    {
        if (_transcriptMode || AppSession.Current.Session is null)
            return;
        WindowPopout.ShowMenuAt(_markerDetectMenu, EmptySecondaryActionBtn, PopoutSide.Bottom, PopoutAlignment.Center);
    }

    private void MarkerDetectMenu_Opening(object? sender, object e)
    {
        _markerDetectMenu.Items.Clear();
        var session = AppSession.Current.Session;
        var timeline = session?.ActiveTimeline;
        var hasSession = session is not null;
        var allMarkers = timeline?.Markers ?? [];
        var counts = MarkerPalette.CountByKind(allMarkers);
        var fps = timeline?.Fps ?? 30;
        var dropFrame = timeline?.UsesDropFrame == true;
        var visible = allMarkers
            .Where(m => MatchesActiveMarkerFilters(m, fps, dropFrame))
            .OrderBy(m => m.Frame)
            .ToList();

        void AddCmd(string label, EditorCommand command, bool enabled = true)
        {
            var item = new MenuFlyoutItem { Text = label, IsEnabled = hasSession && enabled };
            item.Click += (_, _) => DetectCommandRequested?.Invoke(this, command);
            _markerDetectMenu.Items.Add(item);
        }

        AddCmd("Shot cuts", EditorCommand.DetectShotCuts);
        AddCmd("Audio moments", EditorCommand.DetectAudioMoments);
        AddCmd("Find similar frames\u2026", EditorCommand.FindSimilarFrames);
        _markerDetectMenu.Items.Add(new MenuFlyoutSeparator());
        AddCmd(
            counts.ShotCut > 0 ? $"Split clips at shot cuts ({counts.ShotCut})" : "Split clips at shot cuts",
            EditorCommand.SplitAtShotCuts,
            enabled: counts.ShotCut > 0);

        var askAgent = new MenuFlyoutItem
        {
            Text = visible.Count > 0
                ? $"Ask Agent about visible markers ({visible.Count})\u2026"
                : "Ask Agent about visible markers\u2026",
            IsEnabled = hasSession && visible.Count > 0,
        };
        askAgent.Click += (_, _) => RaiseAskAgentForMarkers(visible, fps, dropFrame);
        _markerDetectMenu.Items.Add(askAgent);
    }

    private void RaiseAskAgentForMarkers(IReadOnlyList<Marker> visible, int fps, bool dropFrame)
    {
        if (visible.Count == 0)
            return;
        var filterParts = new List<string>();
        if (MarkerPalette.ActiveFilter != MarkerKindFilter.All)
            filterParts.Add(MarkerPalette.FilterFullName(MarkerPalette.ActiveFilter).ToLowerInvariant());
        if (!string.IsNullOrWhiteSpace(_markerSearchText))
            filterParts.Add($"matching \"{_markerSearchText.Trim()}\"");
        var scopeText = filterParts.Count > 0
            ? $"{visible.Count} {string.Join(" ", filterParts)} markers"
            : $"{visible.Count} markers";

        var samples = visible.Take(15).Select(m =>
        {
            var start = TimelineGeometry.FormatTimecodeFull(m.Frame, fps, dropFrame);
            var range = m.EndFrame is int ef && ef > m.Frame
                ? $"{start}\u2013{TimelineGeometry.FormatTimecodeFull(ef, fps, dropFrame)}"
                : start;
            var label = string.IsNullOrWhiteSpace(m.Name) ? "Marker" : m.Name.Trim();
            return $"{range} ({label})";
        });
        var suffix = visible.Count > 15 ? $", and {visible.Count - 15} more" : "";
        var prompt = $"Review these {scopeText} on the active timeline and suggest edits: {string.Join("; ", samples)}{suffix}.";
        AskAgentRequested?.Invoke(this, prompt);
    }

    /// <summary>The empty Markers view's primary action, the same command as M.</summary>
    private void AddMarkerAtPlayhead()
    {
        var session = AppSession.Current.Session;
        if (session is null)
            return;
        var (ok, status) = EditorTimelineOperations.AddMarkerAtPlayhead(session, _playheadFrame);
        if (!ok)
        {
            ErrorBar.Message = status;
            ErrorBar.IsOpen = true;
            return;
        }
        ErrorBar.IsOpen = false;
        TimelineEdited?.Invoke(this, EventArgs.Empty);
    }

    private void MarkerClearMenu_Opening(object? sender, object e)
    {
        _markerClearMenu.Items.Clear();
        var session = AppSession.Current.Session;
        _lastMarkersSession = session;
        _lastMarkersTimelineId = session?.ActiveTimeline.Id;
        var counts = MarkerPalette.CountByKind(session?.ActiveTimeline.Markers ?? []);

        void AddClearItem(string label, int count, Action action)
        {
            var item = new MenuFlyoutItem
            {
                Text = count > 0 ? $"{label} ({count})" : label,
                IsEnabled = session is not null && count > 0,
            };
            item.Click += (_, _) => action();
            _markerClearMenu.Items.Add(item);
        }

        AddClearItem("Clear shot cuts", counts.ShotCut, () => ClearMarkersByKind(MarkerKinds.ShotCut));
        AddClearItem("Clear audio moments", counts.AudioMoment, () => ClearMarkersByKind(MarkerKinds.AudioMoment));
        AddClearItem("Clear visual matches", counts.VisualMatch, () => ClearMarkersByKind(MarkerKinds.VisualMatch));
        _markerClearMenu.Items.Add(new MenuFlyoutSeparator());
        AddClearItem("Clear all detected", counts.Detected, ClearAllDetectedMarkers);
        AddClearItem("Clear manual markers", counts.Manual, () => ClearMarkersByKind(null));
    }

    private void ClearMarkersByKind(string? kind)
    {
        var session = AppSession.Current.Session;
        if (session is null)
            return;
        var result = EditCommands.ClearMarkersByKind(session, kind, out var removed);
        if (!result.Ok)
        {
            ErrorBar.Message = result.Error ?? "Could not clear markers.";
            ErrorBar.IsOpen = true;
            return;
        }
        ErrorBar.IsOpen = false;
        if (removed > 0)
            TimelineEdited?.Invoke(this, EventArgs.Empty);
    }

    private void ClearAllDetectedMarkers()
    {
        var session = AppSession.Current.Session;
        if (session is null)
            return;
        var totalRemoved = 0;
        foreach (var kind in new[] { MarkerKinds.ShotCut, MarkerKinds.AudioMoment, MarkerKinds.VisualMatch })
        {
            var result = EditCommands.ClearMarkersByKind(session, kind, out var removed);
            if (!result.Ok)
            {
                ErrorBar.Message = result.Error ?? "Could not clear detected markers.";
                ErrorBar.IsOpen = true;
                return;
            }
            totalRemoved += removed;
        }
        ErrorBar.IsOpen = false;
        if (totalRemoved > 0)
            TimelineEdited?.Invoke(this, EventArgs.Empty);
    }

    private void Cut_Click(object sender, RoutedEventArgs e)
        => ApplyCut();

    private void ApplyCut()
    {
        var session = AppSession.Current.Session;
        if (session is null || _vm is null || _anchorWord is not int anchor || _extentWord is not int extent)
            return;

        try
        {
            var plan = _vm.CreateCutPlan(anchor, extent);
            var result = plan.ApplyTo(session);
            if (!result.Ok)
            {
                ErrorBar.Message = result.Error ?? "Cut failed.";
                ErrorBar.IsOpen = true;
                return;
            }

            ErrorBar.IsOpen = false;
            _anchorWord = null;
            _extentWord = null;
            _dirty = true;
            TimelineEdited?.Invoke(this, EventArgs.Empty);
        }
        catch (Exception ex)
        {
            ErrorBar.Message = ex.Message;
            ErrorBar.IsOpen = true;
        }
    }

    private void RenderAll(ProjectSession? session)
    {
        RenderTranscript();
        RenderMarkers(session);
        ApplySurface();
        ApplyWordChrome();
        UpdateSelectionChrome();
    }

    private void RenderTranscript()
    {
        TranscriptHost.Children.Clear();
        _chips.Clear();
        _rowElements.Clear();
        if (_vm is null || _vm.IsEmpty)
            return;

        foreach (var row in _vm.VisibleRows)
        {
            var capturedRow = row;
            var hasSpeaker = !string.IsNullOrWhiteSpace(row.Speaker);
            var timecode = TimelineGeometry.FormatTimecodeFull(row.StartFrame, _vm.Fps, _vm.DropFrame);
            var stamp = new Button
            {
                Content = new TextBlock
                {
                    Text = timecode,
                    FontFamily = AppTheme.FontFamily.Mono,
                    FontSize = AppTheme.FontSize.Xs,
                    Foreground = AppTheme.Text.TertiaryBrush,
                },
                MinWidth = 0,
                MinHeight = 0,
                Padding = AppTheme.Padding.Xxs,
                Margin = hasSpeaker ? AppTheme.Padding.None : AppTheme.Padding.TopXxs,
                Background = TransparentBrush,
                BorderThickness = new Thickness(0),
                CornerRadius = AppTheme.CornerRadius.Xs,
                VerticalAlignment = VerticalAlignment.Top,
                AllowFocusOnInteraction = false,
            };
            AutomationProperties.SetName(stamp, "Select sentence at " + timecode);
            ToolTipService.SetToolTip(stamp, "Select this sentence. Shift-click to extend the selection.");
            stamp.Click += (_, _) =>
            {
                var shift = Microsoft.UI.Input.InputKeyboardSource
                    .GetKeyStateForCurrentThread(VirtualKey.Shift)
                    .HasFlag(Windows.UI.Core.CoreVirtualKeyStates.Down);
                OnRowSelect(capturedRow, shift);
            };

            var words = new WordWrapPanel();
            foreach (var word in row.Words)
            {
                var chip = new WordChip(word, OnWordClick);
                _chips[word.Index] = chip;
                words.Children.Add(chip.Root);
            }

            var body = new StackPanel { Spacing = AppTheme.Spacing.None };
            if (hasSpeaker)
            {
                body.Children.Add(new TextBlock
                {
                    Text = row.Speaker,
                    FontSize = AppTheme.FontSize.Xs,
                    Foreground = AppTheme.Text.TertiaryBrush,
                    Margin = AppTheme.Padding.LeftXxs,
                    Padding = AppTheme.Padding.TopXxs,
                });
            }
            body.Children.Add(words);

            var rowGrid = new Grid { ColumnSpacing = AppTheme.Spacing.SmMd };
            rowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            rowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            Grid.SetColumn(stamp, 0);
            Grid.SetColumn(body, 1);
            rowGrid.Children.Add(stamp);
            rowGrid.Children.Add(body);
            AutomationProperties.SetName(rowGrid, row.Text);

            TranscriptHost.Children.Add(rowGrid);
            _rowElements[row.FirstWordIndex] = rowGrid;
        }
    }

    private void RenderMarkers(ProjectSession? session)
    {
        var timelineId = session?.ActiveTimeline.Id;
        var timelineChanged = !ReferenceEquals(session, _lastMarkersSession)
            || !string.Equals(timelineId, _lastMarkersTimelineId, StringComparison.Ordinal);
        _lastMarkersSession = session;
        _lastMarkersTimelineId = timelineId;

        MarkersHost.Children.Clear();
        _markerCards.Clear();
        _currentMarkerId = null;
        var allMarkers = session?.ActiveTimeline.Markers ?? [];
        var counts = MarkerPalette.CountByKind(allMarkers);
        if (timelineChanged || counts.Total == 0)
            DismissMarkerClearFlyout();
        RenderMarkerFilterChips(counts);
        MarkerClearBtn.IsEnabled = session is not null && counts.Total > 0;
        // DESIGN.md section 4: a control with nothing to act on stays visible, at Opacity.Strong.
        MarkerClearBtn.Opacity = MarkerClearBtn.IsEnabled ? AppTheme.Opacity.Opaque : AppTheme.Opacity.Strong;

        var fps = session?.ActiveTimeline.Fps ?? 30;
        var dropFrame = session?.ActiveTimeline.UsesDropFrame == true;
        var visibleMarkers = allMarkers
            .Where(m => MatchesActiveMarkerFilters(m, fps, dropFrame))
            .OrderBy(m => m.Frame)
            .ToList();
        foreach (var marker in visibleMarkers)
        {
            MarkersHost.Children.Add(BuildMarkerRow(marker, fps, dropFrame));
        }
        ApplyCurrentMarker();
    }

    /// <summary>
    /// The card under the playhead (inside a range marker's span, or on a point marker's frame)
    /// takes the selected tint, so a click that seeks shows which marker it landed on and playback shows
    /// which moment is playing. Only the two cards whose state changes are repainted.
    /// </summary>
    private void ApplyCurrentMarker()
    {
        string? current = null;
        var bestFrame = int.MinValue;
        var markers = AppSession.Current.Session?.ActiveTimeline.Markers;
        if (markers is not null && _markerCards.Count > 0)
        {
            foreach (var m in markers)
            {
                if (!_markerCards.ContainsKey(m.Id))
                    continue;
                var end = m.EndFrame is int e && e > m.Frame ? e : m.Frame + 1;
                if (_playheadFrame >= m.Frame && _playheadFrame < end && m.Frame > bestFrame)
                {
                    bestFrame = m.Frame;
                    current = m.Id;
                }
            }
        }

        if (string.Equals(current, _currentMarkerId, StringComparison.Ordinal))
            return;
        if (_currentMarkerId is not null && _markerCards.TryGetValue(_currentMarkerId, out var previous))
            previous.SetCurrent(false);
        _currentMarkerId = current;
        if (current is not null && _markerCards.TryGetValue(current, out var card))
            card.SetCurrent(true);
    }

    private void RenderMarkerFilterChips(MarkerKindCounts counts)
    {
        // One segmented row inside a framed track (MarkerFilterChipsSlot), equal segments, never
        // a second row. A kind with no markers has nothing to filter to, so its segment is left out
        // unless it is the active filter (then it stays, so it can be seen and turned off).
        _markerFilterStrip.Reset();
        var active = MarkerPalette.ActiveFilter;
        foreach (var filter in MarkerPalette.AllFilters)
        {
            var captured = filter;
            var count = counts.CountFor(filter);
            var selected = active == filter;
            if (filter != MarkerKindFilter.All && count == 0 && !selected)
                continue;

            var content = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = AppTheme.Spacing.Xs,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
            };
            if (filter != MarkerKindFilter.All)
            {
                content.Children.Add(new Ellipse
                {
                    Width = AppTheme.Menu.BulletSize,
                    Height = AppTheme.Menu.BulletSize,
                    Fill = MarkerPalette.SemanticBrushForFilter(filter),
                    VerticalAlignment = VerticalAlignment.Center,
                    IsHitTestVisible = false,
                });
            }
            var label = new TextBlock
            {
                Text = MarkerPalette.FilterChipLabel(filter),
                FontSize = AppTheme.FontSize.Sm,
                Foreground = selected ? AppTheme.Accent.ReadableBrush : AppTheme.Text.SecondaryBrush,
                VerticalAlignment = VerticalAlignment.Center,
            };
            content.Children.Add(label);
            content.Children.Add(new TextBlock
            {
                Text = count.ToString(CultureInfo.CurrentCulture),
                FontSize = AppTheme.FontSize.Sm,
                Foreground = selected ? AppTheme.Accent.ReadableBrush : AppTheme.Text.TertiaryBrush,
                VerticalAlignment = VerticalAlignment.Center,
            });

            var chip = new Microsoft.UI.Xaml.Controls.Primitives.ToggleButton
            {
                Content = content,
                IsChecked = selected,
                MinWidth = 0,
                MinHeight = AppTheme.Menu.RowDenseHeight,
                HorizontalAlignment = HorizontalAlignment.Stretch,
                VerticalAlignment = VerticalAlignment.Stretch,
                HorizontalContentAlignment = HorizontalAlignment.Center,
                Padding = AppTheme.Padding.SmXxs,
                CornerRadius = AppTheme.CornerRadius.XsSm,
                // At rest a segment is part of the track; hover and the checked state come from the
                // app's ToggleButton theme (Accent.Selected fill, Accent.Brand edge, Accent.Readable text).
                Background = TransparentBrush,
                BorderBrush = TransparentBrush,
                BorderThickness = new Thickness(AppTheme.BorderWidth.Thin),
            };
            var fullName = MarkerPalette.FilterFullName(filter);
            AutomationProperties.SetName(chip, $"{fullName}, {count}");
            ToolTipService.SetToolTip(chip, $"Show {fullName.ToLowerInvariant()} ({count})");
            chip.Click += (_, _) =>
            {
                chip.IsChecked = true;
                MarkerPalette.ActiveFilter = captured;
            };
            _markerFilterStrip.Add(chip, filter == MarkerKindFilter.All ? null : label);
        }
    }

    private FrameworkElement BuildMarkerRow(Marker marker, int fps, bool dropFrame)
    {
        // (Premiere pass) + +. Two lines, each fact once:
        //   [diamond] Name ................................ 96%   (Edit and Delete replace the score on hover)
        //             00:00:06:20 - 07:03 . Shot cut
        //             what the note adds (media name, track), if anything
        // The kind is said by the diamond's colour and, only when the name does not already say it, in
        // words on the second line; the note loses the parts the name, kind or score already show
        // (MarkerCardText). The swatch matches the ruler diamond.
        var nameText = string.IsNullOrWhiteSpace(marker.Name) ? "Marker" : marker.Name.Trim();
        var detected = MarkerPalette.IsDetectedKind(marker.Kind);
        var glyph = MarkerPalette.BuildGlyph(MarkerPalette.BrushFor(marker), AppTheme.Marker.GlyphSize);

        var name = new TextBlock
        {
            Text = nameText,
            FontSize = AppTheme.FontSize.MdLg,
            Foreground = AppTheme.Text.PrimaryBrush,
            TextTrimming = TextTrimming.CharacterEllipsis,
            MaxLines = 1,
            VerticalAlignment = VerticalAlignment.Center,
        };

        var start = TimelineGeometry.FormatTimecodeFull(marker.Frame, fps, dropFrame);
        var end = marker.EndFrame is int endFrame && endFrame > marker.Frame
            ? TimelineGeometry.FormatTimecodeFull(endFrame, fps, dropFrame)
            : null;
        var timeText = MarkerCardText.FormatRange(start, end);
        var kindLabel = detected ? MarkerCardText.KindLabel(nameText, MarkerPalette.KindDisplayName(marker.Kind)) : null;
        var meta = new TextBlock
        {
            FontSize = AppTheme.FontSize.Xs,
            Foreground = AppTheme.Text.TertiaryBrush,
            TextTrimming = TextTrimming.CharacterEllipsis,
            MaxLines = 1,
        };
        meta.Inlines.Add(new Microsoft.UI.Xaml.Documents.Run { Text = timeText, FontFamily = AppTheme.FontFamily.Mono });
        if (kindLabel is not null)
            meta.Inlines.Add(new Microsoft.UI.Xaml.Documents.Run { Text = MarkerCardText.Separator + kindLabel });

        var noteText = MarkerPalette.DistinctNote(marker);

        var edit = new Button
        {
            Content = "Edit",
            FontSize = AppTheme.FontSize.Xs,
            Padding = AppTheme.Padding.XsXxs,
            Background = null,
            BorderThickness = new Thickness(0),
            VerticalAlignment = VerticalAlignment.Center,
        };
        AutomationProperties.SetName(edit, "Edit " + nameText);
        ToolTipService.SetToolTip(edit, "Edit marker name, color and comments");
        Motion.AttachHoverFill(edit);
        edit.Click += (_, _) => _ = EditMarkerAsync(marker.Id);

        var delete = new Button
        {
            Content = FluentPath.At(Icons.Delete, AppTheme.IconSize.Xs, AppTheme.Text.TertiaryBrush),
            Padding = AppTheme.Padding.Xs,
            Background = null,
            BorderThickness = new Thickness(0),
            VerticalAlignment = VerticalAlignment.Center,
        };
        AutomationProperties.SetName(delete, "Delete " + nameText);
        ToolTipService.SetToolTip(delete, "Delete marker");
        Motion.AttachHoverFill(delete);
        delete.Click += (_, _) => DeleteMarker(marker.Id);

        var actions = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = AppTheme.Spacing.Xxs,
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Center,
            Opacity = 0,
            IsHitTestVisible = false,
            OpacityTransition = Motion.Scalar(Motion.Hover),
        };
        actions.Children.Add(edit);
        actions.Children.Add(delete);

        // The score and the actions share one cell: the score at rest, the actions on hover or focus.
        var trailing = new Grid { VerticalAlignment = VerticalAlignment.Center };
        var score = MarkerPalette.BuildScoreText(marker.Score);
        if (score is not null)
        {
            score.HorizontalAlignment = HorizontalAlignment.Right;
            score.OpacityTransition = Motion.Scalar(Motion.Hover);
            trailing.Children.Add(score);
        }
        trailing.Children.Add(actions);

        var titleRow = new Grid { ColumnSpacing = AppTheme.Spacing.SmMd };
        titleRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        titleRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        Grid.SetColumn(trailing, 1);
        titleRow.Children.Add(name);
        titleRow.Children.Add(trailing);

        var row = new Grid
        {
            ColumnSpacing = AppTheme.Spacing.SmMd,
            RowSpacing = AppTheme.Spacing.Xxs,
        };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        row.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        row.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        Grid.SetColumn(glyph, 0);
        Grid.SetColumn(titleRow, 1);
        Grid.SetColumn(meta, 1);
        Grid.SetRow(meta, 1);
        row.Children.Add(glyph);
        row.Children.Add(titleRow);
        row.Children.Add(meta);
        if (noteText is not null)
        {
            row.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            var note = new TextBlock
            {
                Text = noteText,
                FontSize = AppTheme.FontSize.Xs,
                Foreground = AppTheme.Text.TertiaryBrush,
                TextTrimming = TextTrimming.CharacterEllipsis,
                MaxLines = 1,
            };
            Grid.SetColumn(note, 1);
            Grid.SetRow(note, 2);
            row.Children.Add(note);
        }

        var border = new Border
        {
            Child = row,
            Background = AppTheme.Background.RaisedBrush,
            BorderBrush = TransparentBrush,
            BorderThickness = new Thickness(AppTheme.BorderWidth.Thin),
            CornerRadius = AppTheme.CornerRadius.Sm,
            Padding = AppTheme.Padding.SmMdSm,
            BackgroundTransition = new BrushTransition { Duration = Motion.Effective(Motion.Hover) },
        };
        var card = new MarkerCard(border, actions, score);
        _markerCards[marker.Id] = card;

        var a11yParts = new List<string> { nameText };
        if (detected)
            a11yParts.Add(MarkerPalette.KindDisplayName(marker.Kind));
        if (MarkerPalette.FormatScore(marker.Score) is { } scoreLabel)
            a11yParts.Add(scoreLabel);
        a11yParts.Add("at " + timeText);
        AutomationProperties.SetName(border, string.Join(", ", a11yParts));
        ToolTipService.SetToolTip(border, MarkerPalette.FormatTooltip(marker, fps, dropFrame) + "\nClick to seek. Double-click to edit. Right-click for actions.");
        border.PointerEntered += (_, _) => card.SetHovered(true);
        border.PointerExited += (_, _) => card.SetHovered(false);
        border.PointerCanceled += (_, _) => card.SetHovered(false);
        border.GotFocus += (_, _) => card.SetFocused(true);
        border.LostFocus += (_, _) => card.SetFocused(false);
        border.RightTapped += (_, e) =>
        {
            e.Handled = true;
            ShowMarkerContextMenu(border, e.GetPosition(border), marker);
        };
        border.PointerPressed += (_, e) =>
        {
            if (e.OriginalSource is DependencyObject origin
                && FindAncestor<Button>(origin) is not null)
                return;
            // Only the primary press seeks; a middle or right press on a card left the playhead
            // (and the current card) somewhere the user had not asked for.
            if (e.Pointer.PointerDeviceType == Microsoft.UI.Input.PointerDeviceType.Mouse
                && !e.GetCurrentPoint(border).Properties.IsLeftButtonPressed)
                return;
            SeekRequested?.Invoke(this, marker.Frame);
        };
        // Double-click the row (name or anywhere but the action buttons) edits.
        border.DoubleTapped += (_, e) =>
        {
            if (e.OriginalSource is DependencyObject origin
                && FindAncestor<Button>(origin) is not null)
                return;
            _ = EditMarkerAsync(marker.Id);
            e.Handled = true;
        };
        return border;
    }

    private void ShowMarkerContextMenu(FrameworkElement target, Point position, Marker marker)
    {
        var session = AppSession.Current.Session;
        if (session is null)
            return;

        var flyout = new MenuFlyout();
        if (marker.EndFrame is int endFrame && endFrame > marker.Frame)
        {
            var setRange = new MenuFlyoutItem { Text = "Set In/Out to range" };
            setRange.Click += (_, _) =>
            {
                var res = EditCommands.SetMarks(session, marker.Frame, endFrame);
                if (!res.Ok)
                {
                    ErrorBar.Message = res.Error ?? "Could not set In/Out marks.";
                    ErrorBar.IsOpen = true;
                    return;
                }
                ErrorBar.IsOpen = false;
                TimelineEdited?.Invoke(this, EventArgs.Empty);
                SeekRequested?.Invoke(this, marker.Frame);
            };
            flyout.Items.Add(setRange);
        }

        var split = new MenuFlyoutItem { Text = "Split clips at marker" };
        split.Click += (_, _) => SplitAtFrameRequested?.Invoke(this, marker.Frame);
        flyout.Items.Add(split);

        flyout.Items.Add(new MenuFlyoutSeparator());

        var editItem = new MenuFlyoutItem { Text = "Edit marker\u2026" };
        editItem.Click += (_, _) => _ = EditMarkerAsync(marker.Id);
        flyout.Items.Add(editItem);

        var deleteItem = new MenuFlyoutItem { Text = "Delete marker" };
        deleteItem.Click += (_, _) => DeleteMarker(marker.Id);
        flyout.Items.Add(deleteItem);

        WindowPopout.ShowContextMenuAt(flyout, target, position);
    }

    private void DeleteMarker(string markerId)
    {
        var session = AppSession.Current.Session;
        if (session is null)
            return;
        var result = EditCommands.RemoveMarker(session, markerId);
        if (!result.Ok)
        {
            ErrorBar.Message = result.Error ?? "Could not delete marker.";
            ErrorBar.IsOpen = true;
            return;
        }

        TimelineEdited?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>
    /// (Premiere pass): edit name, colour and comments through the shared Edit Marker
    /// dialog. Cancel (or an empty name) changes nothing; a committed edit is one undo step and
    /// refreshes through <see cref="TimelineEdited"/> so the ruler glyph follows the row.
    /// </summary>
    private async Task EditMarkerAsync(string markerId)
    {
        var session = AppSession.Current.Session;
        if (session is null)
            return;
        var marker = session.ActiveTimeline.Markers.FirstOrDefault(m => m.Id == markerId);
        if (marker is null)
            return;

        var edit = await MarkerPalette.ShowEditDialogAsync(
            XamlRoot,
            marker.Name,
            marker.Color,
            marker.Note,
            marker.Frame,
            session.ActiveTimeline.Fps,
            session.ActiveTimeline.UsesDropFrame,
            marker.Kind,
            marker.Score,
            marker.EndFrame);
        if (edit is null)
            return;

        var result = EditCommands.UpdateMarker(session, markerId, frame: null, edit.Name, edit.ColorHex, edit.Note);
        if (!result.Ok)
        {
            ErrorBar.Message = result.Error ?? "Could not edit marker.";
            ErrorBar.IsOpen = true;
            return;
        }

        TimelineEdited?.Invoke(this, EventArgs.Empty);
    }

    private void ApplySurface()
    {
        var searching = _transcriptMode
            && !string.IsNullOrWhiteSpace(_transcriptSearchText)
            && _vm is not null
            && !_vm.IsEmpty;
        var hasTranscript = _vm is not null && !_vm.IsEmpty && _vm.VisibleRows.Count > 0;
        var session = AppSession.Current.Session;
        var allMarkers = session?.ActiveTimeline.Markers ?? [];
        var fps = session?.ActiveTimeline.Fps ?? 30;
        var dropFrame = session?.ActiveTimeline.UsesDropFrame == true;
        var totalMarkers = allMarkers.Count;
        var visibleMarkers = allMarkers.Count(m => MatchesActiveMarkerFilters(m, fps, dropFrame));
        var hasMarkers = visibleMarkers > 0;
        var availability = session is null
            ? TranscriptIndexAvailability.NoSpeechMedia
            : TranscriptIndexViewModel.Classify(session);

        var hasCached = session is not null && availability == TranscriptIndexAvailability.Cached;

        SearchBox.Visibility = Visibility.Visible;
        TranscriptActions.Visibility = _transcriptMode ? Visibility.Visible : Visibility.Collapsed;
        TranscriptClearBtn.IsEnabled = hasCached;
        TranscriptClearBtn.Opacity = hasCached ? AppTheme.Opacity.Opaque : AppTheme.Opacity.Strong;
        MarkerActions.Visibility = !_transcriptMode ? Visibility.Visible : Visibility.Collapsed;
        MarkerDetectBtn.IsEnabled = session is not null;
        MarkerDetectBtn.Opacity = MarkerDetectBtn.IsEnabled ? AppTheme.Opacity.Opaque : AppTheme.Opacity.Strong;
        MarkerFilterChipsSlot.Visibility = !_transcriptMode && (totalMarkers > 0 || MarkerPalette.ActiveFilter != MarkerKindFilter.All)
            ? Visibility.Visible
            : Visibility.Collapsed;

        if (_transcriptMode)
        {
            EmptySecondaryActionBtn.Visibility = Visibility.Collapsed;
            EmptyIcon.Icon = Icons.DocumentText;
            EmptyActionBtn.Content = "Open Captions";
            AutomationProperties.SetName(EmptyActionBtn, "Open Captions to generate transcript");
            ToolTipService.SetToolTip(EmptyActionBtn, "Switch to Captions and generate a transcript");

            TranscriptScroll.Visibility = hasTranscript ? Visibility.Visible : Visibility.Collapsed;
            MarkersScroll.Visibility = Visibility.Collapsed;
            if (hasTranscript)
            {
                EmptyState.Visibility = Visibility.Collapsed;
                return;
            }

            EmptyState.Visibility = Visibility.Visible;
            if (searching)
            {
                EmptyTitle.Text = "No matching sentences";
                EmptyBody.Text = "Try a different search.";
                EmptyActionBtn.Visibility = Visibility.Collapsed;
            }
            else if (availability == TranscriptIndexAvailability.NoSpeechMedia)
            {
                EmptyTitle.Text = "No speech on the timeline";
                EmptyBody.Text =
                    "Add video or audio with a soundtrack, then generate a transcript from Captions.";
                EmptyActionBtn.Visibility = Visibility.Visible;
            }
            else if (availability == TranscriptIndexAvailability.Cached)
            {
                EmptyTitle.Text = "No spoken words in the current cuts";
                EmptyBody.Text =
                    "A transcript is cached, but none of it maps onto the clips on the timeline.";
                EmptyActionBtn.Visibility = Visibility.Collapsed;
            }
            else
            {
                EmptyTitle.Text = "No transcript yet";
                EmptyBody.Text =
                    "Generate one from the Captions tab. Index reads that transcript; it does not transcribe on its own.";
                EmptyActionBtn.Visibility = Visibility.Visible;
            }
            return;
        }

        TranscriptScroll.Visibility = Visibility.Collapsed;
        MarkersScroll.Visibility = hasMarkers ? Visibility.Visible : Visibility.Collapsed;
        if (hasMarkers)
        {
            EmptyState.Visibility = Visibility.Collapsed;
            EmptySecondaryActionBtn.Visibility = Visibility.Collapsed;
            return;
        }

        EmptyState.Visibility = Visibility.Visible;
        var hasTextFilter = !string.IsNullOrWhiteSpace(_markerSearchText);
        var hasKindFilter = MarkerPalette.ActiveFilter != MarkerKindFilter.All;
        if (totalMarkers > 0 && (hasTextFilter || hasKindFilter))
        {
            EmptySecondaryActionBtn.Visibility = Visibility.Collapsed;
            EmptyIcon.Icon = Icons.Filter;
            EmptyTitle.Text = hasTextFilter
                ? "No matching markers"
                : $"No {MarkerPalette.FilterFullName(MarkerPalette.ActiveFilter).ToLowerInvariant()}";
            EmptyBody.Text = totalMarkers == 1
                ? "The filter hides the 1 marker on this timeline."
                : $"The filter hides all {totalMarkers} markers on this timeline.";
            EmptyActionBtn.Content = hasTextFilter ? "Clear filter" : "Show all markers";
            AutomationProperties.SetName(EmptyActionBtn, hasTextFilter ? "Clear marker filter" : "Show all markers");
            ToolTipService.SetToolTip(EmptyActionBtn, "Reset marker filter to show all markers");
            EmptyActionBtn.Visibility = Visibility.Visible;
            return;
        }

        EmptyIcon.Icon = Icons.Diamond;
        EmptyTitle.Text = "No markers on this timeline";
        EmptyBody.Text = "Mark a moment at the playhead (M), or detect shot cuts, audio peaks, and similar frames.";
        EmptyActionBtn.Content = "Add marker";
        AutomationProperties.SetName(EmptyActionBtn, "Add a marker at the playhead");
        ToolTipService.SetToolTip(EmptyActionBtn, "Add a marker at the playhead (M)");
        EmptyActionBtn.Visibility = session is null ? Visibility.Collapsed : Visibility.Visible;
        EmptySecondaryActionBtn.Visibility = session is null ? Visibility.Collapsed : Visibility.Visible;
    }

    private void OnWordClick(TimelineWord word, bool extend)
    {
        if (_suppressNextWordClick)
        {
            _suppressNextWordClick = false;
            return;
        }

        if (extend && _anchorWord is int anchor)
            _extentWord = word.Index;
        else
        {
            _anchorWord = word.Index;
            _extentWord = word.Index;
        }

        ApplyWordChrome();
        UpdateSelectionChrome();
        if (word.StartFrame >= 0)
            SeekRequested?.Invoke(this, word.StartFrame);
    }

    private void OnRowSelect(TranscriptIndexRow row, bool extend)
    {
        if (extend && _anchorWord is int anchor)
        {
            _extentWord = row.LastWordIndex >= anchor ? row.LastWordIndex : row.FirstWordIndex;
        }
        else
        {
            _anchorWord = row.FirstWordIndex;
            _extentWord = row.LastWordIndex;
        }

        ApplyWordChrome();
        UpdateSelectionChrome();
        if (row.StartFrame >= 0)
            SeekRequested?.Invoke(this, row.StartFrame);
    }

    private void ApplyWordChrome()
    {
        var active = _vm?.ActiveWordAtFrame(_playheadFrame)?.Index;
        int? selFirst = null;
        int? selLast = null;
        if (_anchorWord is int a && _extentWord is int b)
        {
            selFirst = Math.Min(a, b);
            selLast = Math.Max(a, b);
        }

        foreach (var (index, chip) in _chips)
        {
            var selected = selFirst is int first && selLast is int last
                && index >= first && index <= last;
            chip.Apply(index == active, selected, _selectedFill);
        }
    }

    private void UpdateSelectionChrome()
    {
        var selectedCount = 0;
        if (_vm is not null && _anchorWord is int a && _extentWord is int b)
        {
            var first = Math.Min(a, b);
            var last = Math.Max(a, b);
            foreach (var word in _vm.Words)
            {
                if (word.Index >= first && word.Index <= last)
                    selectedCount++;
            }
        }

        CutBtn.IsEnabled = _transcriptMode && selectedCount > 0;
        CutBtn.Opacity = CutBtn.IsEnabled ? AppTheme.Opacity.Opaque : AppTheme.Opacity.Strong;

        var showBar = _transcriptMode && selectedCount > 0;
        SelectionBar.Visibility = showBar ? Visibility.Visible : Visibility.Collapsed;
        if (showBar)
        {
            SelectionCountText.Text = selectedCount == 1
                ? "1 word selected"
                : $"{selectedCount} words selected";
            var canSelectAll = _vm is not null && !_vm.IsEmpty && string.IsNullOrWhiteSpace(SearchBox.Text);
            SelectAllBtn.IsEnabled = canSelectAll;
            SelectAllBtn.Opacity = canSelectAll ? AppTheme.Opacity.Opaque : AppTheme.Opacity.Strong;
        }
    }

    private static T? FindAncestor<T>(DependencyObject start) where T : DependencyObject
    {
        for (var d = start; d is not null; d = VisualTreeHelper.GetParent(d))
        {
            if (d is T match)
                return match;
        }

        return null;
    }


    private static readonly SolidColorBrush TransparentBrush = new(Microsoft.UI.Colors.Transparent);

    /// <summary>
    /// A marker card's three states. Rest is <see cref="AppTheme.Background.Raised"/>; hover is
    /// <see cref="AppTheme.Background.Prominent"/>; the card under the playhead is
    /// <see cref="AppTheme.Accent.Selected"/> with an <see cref="AppTheme.Accent.Brand"/> edge. Edit and
    /// Delete take the score's place on hover and on keyboard focus inside the card.
    /// </summary>
    private sealed class MarkerCard(Border root, UIElement actions, UIElement? score)
    {
        public FrameworkElement Root => root;
        private bool _hovered;
        private bool _focused;
        private bool _current;

        public void SetHovered(bool on) { _hovered = on; Apply(); }
        public void SetFocused(bool on) { _focused = on; Apply(); }
        public void SetCurrent(bool on) { _current = on; Apply(); }

        private void Apply()
        {
            root.Background = _current
                ? AppTheme.Accent.SelectedBrush
                : _hovered ? AppTheme.Background.ProminentBrush : AppTheme.Background.RaisedBrush;
            root.BorderBrush = _current ? AppTheme.Accent.BrandBrush : TransparentBrush;
            var showActions = _hovered || _focused;
            actions.Opacity = showActions ? AppTheme.Opacity.Opaque : 0;
            actions.IsHitTestVisible = showActions;
            if (score is not null)
                score.Opacity = showActions ? 0 : AppTheme.Opacity.Opaque;
        }
    }

    /// <summary>
    /// The kind filter's one row of equal segments. When a segment's full content would not
    /// fit its share of the width (all five kinds at the panel's 280 DIP minimum), every kind segment
    /// drops its name to dot and count; the name stays in the tooltip and the automation name. Full
    /// widths are measured with the names showing and kept while compact, so the decision depends on
    /// the width alone and cannot oscillate.
    /// </summary>
    private sealed class MarkerFilterStrip : Panel
    {
        private readonly List<UIElement?> _labels = [];
        private readonly List<double> _fullWidths = [];
        private bool _compact;

        public void Reset()
        {
            Children.Clear();
            _labels.Clear();
            _fullWidths.Clear();
            _compact = false;
        }

        public void Add(UIElement segment, UIElement? label)
        {
            Children.Add(segment);
            _labels.Add(label);
            _fullWidths.Add(0);
        }

        protected override Size MeasureOverride(Size availableSize)
        {
            var count = Children.Count;
            if (count == 0)
                return new Size(0, 0);
            var gap = AppTheme.Spacing.Xxs;
            if (!_compact)
            {
                for (var i = 0; i < count; i++)
                {
                    Children[i].Measure(new Size(double.PositiveInfinity, availableSize.Height));
                    _fullWidths[i] = Children[i].DesiredSize.Width;
                }
            }

            var width = double.IsInfinity(availableSize.Width)
                ? _fullWidths.Sum() + gap * (count - 1)
                : availableSize.Width;
            var share = Math.Max(0, (width - gap * (count - 1)) / count);
            var compact = _fullWidths.Exists(w => w > share);
            if (compact != _compact)
            {
                _compact = compact;
                foreach (var label in _labels)
                {
                    if (label is not null)
                        label.Visibility = compact ? Visibility.Collapsed : Visibility.Visible;
                }
            }

            double height = 0;
            foreach (var child in Children)
            {
                child.Measure(new Size(share, availableSize.Height));
                height = Math.Max(height, child.DesiredSize.Height);
            }
            return new Size(width, height);
        }

        protected override Size ArrangeOverride(Size finalSize)
        {
            var count = Children.Count;
            if (count == 0)
                return finalSize;
            var gap = AppTheme.Spacing.Xxs;
            var share = Math.Max(0, (finalSize.Width - gap * (count - 1)) / count);
            for (var i = 0; i < count; i++)
                Children[i].Arrange(new Rect(i * (share + gap), 0, share, finalSize.Height));
            return finalSize;
        }
    }

    private sealed class WordChip
    {
        public Button Root { get; }
        private readonly TextBlock _label;

        public WordChip(TimelineWord word, Action<TimelineWord, bool> onClick)
        {
            _label = new TextBlock
            {
                Text = word.Text,
                FontSize = AppTheme.FontSize.Md,
                Foreground = AppTheme.Text.PrimaryBrush,
            };
            Root = new Button
            {
                Content = _label,
                Tag = word,
                MinWidth = 0,
                MinHeight = 0,
                Padding = AppTheme.Padding.Xxs,
                Background = TransparentBrush,
                BorderThickness = new Thickness(0),
                CornerRadius = AppTheme.CornerRadius.Xs,
                AllowFocusOnInteraction = false,
            };
            AutomationProperties.SetName(Root, word.Text);
            ToolTipService.SetToolTip(Root, "Seek to this word. Drag or Shift-click to select a range.");
            Root.Click += (_, _) =>
            {
                var shift = Microsoft.UI.Input.InputKeyboardSource
                    .GetKeyStateForCurrentThread(VirtualKey.Shift)
                    .HasFlag(Windows.UI.Core.CoreVirtualKeyStates.Down);
                onClick(word, shift);
            };
        }

        public void Apply(bool active, bool selected, Brush selectedFill)
        {
            _label.Foreground = active ? AppTheme.Accent.ReadableBrush : AppTheme.Text.PrimaryBrush;
            _label.FontWeight = active
                ? Microsoft.UI.Text.FontWeights.SemiBold
                : Microsoft.UI.Text.FontWeights.Normal;
            Root.Background = selected ? selectedFill : TransparentBrush;
        }
    }

    private sealed class WordWrapPanel : Panel
    {
        protected override Size MeasureOverride(Size availableSize)
        {
            var hGap = AppTheme.Spacing.None;
            var vGap = AppTheme.Spacing.None;
            var maxW = double.IsInfinity(availableSize.Width) ? 10_000 : Math.Max(0, availableSize.Width);
            double x = 0, y = 0, rowH = 0, width = 0;
            foreach (UIElement child in Children)
            {
                child.Measure(new Size(maxW, availableSize.Height));
                var size = child.DesiredSize;
                var childW = Math.Min(size.Width, maxW);
                if (x > 0 && x + childW > maxW)
                {
                    y += rowH + vGap;
                    x = 0;
                    rowH = 0;
                }

                rowH = Math.Max(rowH, size.Height);
                x += childW + hGap;
                width = Math.Max(width, Math.Max(0, x - hGap));
            }

            return new Size(Math.Min(width, maxW), y + rowH);
        }

        protected override Size ArrangeOverride(Size finalSize)
        {
            var hGap = AppTheme.Spacing.None;
            var vGap = AppTheme.Spacing.None;
            var maxW = Math.Max(0, finalSize.Width);
            double x = 0, y = 0, rowH = 0;
            var line = new List<(UIElement Child, double X, double Width, double Height)>();

            void FlushLine()
            {
                foreach (var item in line)
                {
                    var yOffset = Math.Max(0, (rowH - item.Height) / 2.0);
                    item.Child.Arrange(new Rect(item.X, y + yOffset, item.Width, item.Height));
                }
                line.Clear();
            }

            foreach (UIElement child in Children)
            {
                var size = child.DesiredSize;
                var childW = Math.Min(size.Width, maxW);
                if (x > 0 && x + childW > maxW)
                {
                    FlushLine();
                    y += rowH + vGap;
                    x = 0;
                    rowH = 0;
                }

                line.Add((child, x, childW, size.Height));
                rowH = Math.Max(rowH, size.Height);
                x += childW + hGap;
            }

            FlushLine();
            return finalSize;
        }
    }
}
