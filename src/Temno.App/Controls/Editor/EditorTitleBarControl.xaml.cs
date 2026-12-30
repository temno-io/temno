using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Temno.App.Controls.Shared;
using Temno.App.Services;
using Temno.App.Theme;
using Temno.App.Views.Editor;
using Temno.Core.Export;
using Temno.Core.Session;
using Temno.Core.Updates;
using Temno.Mcp;
using Temno.Core.Ui;
using Temno.Media.Export;
using Windows.Foundation;
using Windows.System;

namespace Temno.App.Controls.Editor;

/// <summary>
/// Encapsulated editor title bar: Home button, animated MenuBar disclosure, drag region for
/// <c>MainWindow.UseEditorTitleBar</c>, project title, Agent toggle, Update chip, Export Queue pill,
/// and Account avatar.
/// </summary>
public sealed partial class EditorTitleBarControl : UserControl, IEditorPanelSurface
{
    private const int MomentBusyDelayMs = 200;

    private Storyboard? _menuRevealStoryboard;
    private Microsoft.UI.Dispatching.DispatcherQueueTimer? _momentDelayTimer;
    private Action? _momentCancel;
    private bool _momentActive;
    private bool _menusExpanded;
    private bool _servicesSubscribed;

    public event EventHandler<EditorCommand>? CommandRequested;
    public event EventHandler<bool>? AgentToggled;
    public event EventHandler? AccountSessionChanged;

    public UIElement DragRegion => EditorDragRegion;
    public string ProjectTitle => ProjectTitleText.Text;
    public bool IsLiveGestureActive => false;

    public EditorTitleBarControl()
    {
        InitializeComponent();
        SetMenusExpanded(false, animate: false);
        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        if (!_servicesSubscribed)
        {
            AccountSessionService.Current.Changed += OnAccountSessionChanged;
            ToolExecutor.ExportQueue.JobChanged += OnExportJobChanged;
            AppUpdateService.Current.Changed += OnAppUpdateChanged;
            _servicesSubscribed = true;
        }
        RefreshAccountButton();
        RefreshExportQueueChrome();
        ApplyTitleBarUpdateChrome(AppUpdateService.Current.LastResult);
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        if (_servicesSubscribed)
        {
            AccountSessionService.Current.Changed -= OnAccountSessionChanged;
            ToolExecutor.ExportQueue.JobChanged -= OnExportJobChanged;
            AppUpdateService.Current.Changed -= OnAppUpdateChanged;
            _servicesSubscribed = false;
        }
        _menuRevealStoryboard?.Stop();
        _menuRevealStoryboard = null;
        ResetMomentDetectionChrome();
    }

    public void SetMomentDetectionProgress(bool active, string? label = null, Action? cancel = null)
    {
        if (TitleBarMomentButton is null || TitleBarMomentLabel is null || TitleBarMomentRing is null)
            return;

        if (!active)
        {
            ResetMomentDetectionChrome();
            return;
        }

        _momentActive = true;
        _momentCancel = cancel;
        TitleBarMomentButton.IsEnabled = true;
        var text = string.IsNullOrWhiteSpace(label) ? "Detecting\u2026" : label.Trim();
        ApplyMomentLabel(text);
        ToolTipService.SetToolTip(
            TitleBarMomentButton,
            cancel is null ? text : $"{text} \u2014 click to cancel");

        if (TitleBarMomentButton.Visibility == Visibility.Visible)
            return;

        _momentDelayTimer ??= DispatcherQueue.CreateTimer();
        _momentDelayTimer.Interval = TimeSpan.FromMilliseconds(MomentBusyDelayMs);
        _momentDelayTimer.IsRepeating = false;
        _momentDelayTimer.Tick -= OnMomentDelayTick;
        _momentDelayTimer.Tick += OnMomentDelayTick;
        _momentDelayTimer.Start();
    }

    /// <summary>
    /// "Shot cuts 42%" shows as the verb and "42%" in its fixed cell, so the pill does not change
    /// width as it counts; a label without a percentage hides the cell. The ring keeps spinning: a
    /// determinate ring with no track read as a broken spinner at low percentages (measured in the app).
    /// </summary>
    private void ApplyMomentLabel(string text)
    {
        var match = System.Text.RegularExpressions.Regex.Match(text, @"^(?<verb>.*\S)\s+(?<pct>\d{1,3})%$");
        if (match.Success && int.TryParse(match.Groups["pct"].Value, out var pct))
        {
            pct = Math.Clamp(pct, 0, 100);
            TitleBarMomentLabel.Text = match.Groups["verb"].Value;
            TitleBarMomentPercent.Text = $"{pct}%";
            TitleBarMomentPercentCell.Visibility = Visibility.Visible;
            return;
        }
        TitleBarMomentLabel.Text = text;
        TitleBarMomentPercentCell.Visibility = Visibility.Collapsed;
    }

    private void OnMomentDelayTick(Microsoft.UI.Dispatching.DispatcherQueueTimer sender, object args)
    {
        if (!_momentActive || TitleBarMomentButton is null || TitleBarMomentRing is null)
            return;
        TitleBarMomentButton.Visibility = Visibility.Visible;
        TitleBarMomentRing.IsActive = true;
    }

    private void ResetMomentDetectionChrome()
    {
        _momentActive = false;
        _momentCancel = null;
        if (_momentDelayTimer is not null)
        {
            _momentDelayTimer.Stop();
            _momentDelayTimer.Tick -= OnMomentDelayTick;
            _momentDelayTimer = null;
        }
        if (TitleBarMomentButton is not null)
        {
            TitleBarMomentButton.Visibility = Visibility.Collapsed;
            TitleBarMomentButton.IsEnabled = true;
        }
        if (TitleBarMomentRing is not null)
            TitleBarMomentRing.IsActive = false;
    }

    private void TitleBarMoment_Click(object sender, RoutedEventArgs e)
    {
        if (TitleBarMomentLabel is not null)
        {
            ApplyMomentLabel("Cancelling\u2026");
            // One cancel is enough; the pill stays until the run stops, greyed so it is not pressed twice.
            TitleBarMomentButton.IsEnabled = false;
        }
        _momentCancel?.Invoke();
    }

    public void BindSession(ProjectSession? session)
    {
        RefreshExportQueueChrome();
    }

    public void RefreshFromSession() { }
    public void SetPlayheadFrame(int frame) { }
    public void FlushPendingEdits() { }

    public void UpdateProjectTitle(string title)
    {
        ProjectTitleText.Text = string.IsNullOrWhiteSpace(title) ? "Project" : title;
    }

    public void SetPanelVisibility(bool mediaVisible, bool inspectorVisible, bool agentVisible)
    {
        if (MenuItemMediaPanel is not null)
            MenuItemMediaPanel.IsChecked = mediaVisible;
        if (MenuItemInspectorPanel is not null)
            MenuItemInspectorPanel.IsChecked = !agentVisible && inspectorVisible;
        if (MenuItemAgentPanel is not null)
            MenuItemAgentPanel.IsChecked = agentVisible;
        if (ToggleAgent is not null)
            ToggleAgent.IsChecked = agentVisible;
        UpdateAgentBubbleChrome(agentVisible);
    }

    public void SetToolMode(EditorToolMode mode)
    {
        if (MenuToolSelectItem is not null) MenuToolSelectItem.IsChecked = mode == EditorToolMode.Select;
        if (MenuToolTrimItem is not null) MenuToolTrimItem.IsChecked = mode == EditorToolMode.Trim;
        if (MenuToolBladeItem is not null) MenuToolBladeItem.IsChecked = mode == EditorToolMode.Blade;
    }

    public void OpenMenusForKeyboard()
    {
        SetMenusExpanded(true, animate: false);
        if (EditorMenuBar.Items.Count > 0)
            EditorMenuBar.Items[0].Focus(FocusState.Keyboard);
    }

    public bool HandleMenuKey(KeyRoutedEventArgs e)
    {
        if (e.Key is VirtualKey.Menu or VirtualKey.F10)
        {
            // Expose native access keys before WinUI resolves the Alt key sequence.
            SetMenusExpanded(true, animate: false);
            if (e.Key == VirtualKey.F10)
            {
                if (EditorMenuBar.Items.Count > 0)
                    EditorMenuBar.Items[0].Focus(FocusState.Keyboard);
                e.Handled = true;
            }
            return true;
        }
        if (e.Key == VirtualKey.Escape && _menusExpanded
            && XamlRoot is not null
            && VisualTreeHelper.GetOpenPopupsForXamlRoot(XamlRoot).Count == 0)
        {
            SetMenusExpanded(false);
            MenuDisclosureButton.Focus(FocusState.Keyboard);
            e.Handled = true;
            return true;
        }
        return false;
    }

    public void RefreshExportQueueChrome()
    {
        if (ExportQueueLabel is null || ExportQueueDot is null || ExportQueueButton is null)
            return;

        var jobs = ToolExecutor.ExportQueue.Jobs;
        var pending = jobs.Where(j => j.State.IsPending()).ToList();
        var last = jobs.FirstOrDefault();

        if (pending.Count > 0)
        {
            var active = pending.FirstOrDefault(j => j.State == ExportJobState.Rendering) ?? pending[0];
            var pct = (int)Math.Round(active.Progress * 100);
            ExportQueueLabel.Text = active.State == ExportJobState.Rendering
                ? active.Stage switch
                {
                    "Processing audio" => "Audio…",
                    "Checking saved video" or "Checking sources" => "Checking…",
                    "Video complete" or "Muxing audio" or "Publishing" or "Verifying export" => "Finishing…",
                    _ => $"Export {pct}%",
                }
                : $"Queued {pending.Count}";
            ExportQueueDot.Background = active.State == ExportJobState.Rendering
                ? AppTheme.Status.WarningBrush
                : AppTheme.Accent.TimecodeBrush;
            ToolTipService.SetToolTip(ExportQueueButton,
                $"{pending.Count} active · {active.State.ReportName()} · {Path.GetFileName(active.OutputPath)}");
        }
        else if (last is { State: ExportJobState.Failed })
        {
            ExportQueueLabel.Text = "Failed";
            ExportQueueDot.Background = AppTheme.Status.ErrorBrush;
            ToolTipService.SetToolTip(ExportQueueButton, ExportQueueChrome.FailureMessage(last.Error, last.Recovery != null) ?? "Export failed");
        }
        else if (last is { State: ExportJobState.Completed })
        {
            ExportQueueLabel.Text = "Done";
            ExportQueueDot.Background = AppTheme.Status.SuccessBrush;
            var encoder = string.IsNullOrEmpty(last.EncoderName) ? "" : $" · {last.EncoderName}";
            var note = string.IsNullOrEmpty(last.EncoderNote) ? "" : " — " + last.EncoderNote;
            ToolTipService.SetToolTip(ExportQueueButton, "Last export completed" + encoder + note + " · " + last.OutputPath);
        }
        else if (last is { State: ExportJobState.Cancelled })
        {
            ExportQueueLabel.Text = "Canceled";
            ExportQueueDot.Background = AppTheme.Text.MutedBrush;
            ToolTipService.SetToolTip(ExportQueueButton, "Last export canceled · " + last.OutputPath);
        }
        else
        {
            ExportQueueLabel.Text = "Export";
            ExportQueueDot.Background = AppTheme.Text.MutedBrush;
            ToolTipService.SetToolTip(ExportQueueButton, "Export queue (idle)");
        }
    }

    private void UpdateAgentBubbleChrome(bool agentVisible)
    {
        if (ToggleAgentIcon is null) return;
        ToggleAgentIcon.Opacity = 1;
        ToggleAgentIcon.Fill = agentVisible
            ? AppTheme.Accent.ReadableBrush
            : AppTheme.Text.SecondaryBrush;
    }

    private void OnExportJobChanged(ExportJob _)
        => DispatcherQueue?.TryEnqueue(RefreshExportQueueChrome);

    private void OnAccountSessionChanged(object? sender, EventArgs e)
        => DispatcherQueue?.TryEnqueue(() =>
        {
            RefreshAccountButton();
            AccountSessionChanged?.Invoke(this, EventArgs.Empty);
        });

    private void RefreshAccountButton()
    {
        if (AccountButton is null)
            return;
        var session = AccountSessionService.Current;
        var signedIn = session.IsSignedIn;
        var email = session.Email;
        HeaderAccountAvatar.Update(session.UserId, session.DisplayName, email, session.AvatarUrl);
        var tip = signedIn
            ? (string.IsNullOrWhiteSpace(email) ? "Account (signed in)" : "Account (" + email + ")")
            : "Account (not signed in)";
        ToolTipService.SetToolTip(AccountButton, tip);
        AutomationProperties.SetName(AccountButton, signedIn
            ? "Account, " + (session.DisplayName ?? email ?? "signed in") : "Account");
    }

    private void OnAppUpdateChanged(object? sender, EventArgs e)
        => DispatcherQueue?.TryEnqueue(() => ApplyTitleBarUpdateChrome(AppUpdateService.Current.LastResult));

    private void ApplyTitleBarUpdateChrome(UpdateCheckResult? result)
    {
        if (TitleBarUpdateButton is null) return;
        var available = result?.Kind == UpdateCheckKind.UpdateAvailable;
        TitleBarUpdateButton.Visibility = available ? Visibility.Visible : Visibility.Collapsed;
        if (!available)
            return;

        var tip = !AppUpdateService.InstallsPackages
            ? AppUpdateService.FormatStatus(result!)
            : string.IsNullOrWhiteSpace(result!.Message) ? "A newer build is available" : result.Message;
        ToolTipService.SetToolTip(TitleBarUpdateButton, tip);
        AutomationProperties.SetName(TitleBarUpdateButton, UpdateOffer.Name(result!, AppUpdateService.Delivery));
    }

    private void MenuDisclosure_Click(object sender, RoutedEventArgs e)
        => SetMenusExpanded(MenuDisclosureButton.IsChecked == true);

    private void MenuRevealHost_SizeChanged(object sender, SizeChangedEventArgs e)
        => MenuRevealClip.Rect = new Rect(0, 0, e.NewSize.Width, e.NewSize.Height);

    private void SetMenusExpanded(bool expanded, bool animate = true)
    {
        var width = MenuRevealHost.Width;
        var opacity = EditorMenuBar.Opacity;
        var offset = MenuRevealTransform.TranslateX;
        var angle = MenuChevronTransform.Rotation;
        _menuRevealStoryboard?.Stop();
        _menusExpanded = expanded;
        MenuDisclosureButton.IsChecked = expanded;
        AutomationProperties.SetName(MenuDisclosureButton, expanded ? "Hide application menus" : "Show application menus");
        EditorMenuBar.IsHitTestVisible = expanded;
        foreach (var item in EditorMenuBar.Items) item.IsTabStop = expanded;

        var targetWidth = expanded ? AppTheme.ComponentSize.MenuRevealWidth : AppTheme.BorderWidth.Thin;
        var targetOpacity = expanded ? 1d : 0d;
        var targetOffset = expanded ? 0d : -AppTheme.Spacing.SmMd;
        var targetAngle = expanded ? 180d : 0d;
        MenuRevealHost.Width = targetWidth;
        EditorMenuBar.Opacity = targetOpacity;
        MenuRevealTransform.TranslateX = targetOffset;
        MenuChevronTransform.Rotation = targetAngle;
        if (!animate || Motion.ReduceMotion) return;

        var storyboard = new Storyboard();
        AddMenuTrack(storyboard, MenuRevealHost, "Width", width, targetWidth, dependent: true);
        AddMenuTrack(storyboard, EditorMenuBar, "Opacity", opacity, targetOpacity);
        AddMenuTrack(storyboard, MenuRevealTransform, "TranslateX", offset, targetOffset);
        AddMenuTrack(storyboard, MenuChevronTransform, "Rotation", angle, targetAngle);
        _menuRevealStoryboard = storyboard;
        storyboard.Begin();
    }

    private static void AddMenuTrack(Storyboard storyboard, DependencyObject target, string property,
        double from, double to, bool dependent = false)
    {
        var animation = new DoubleAnimationUsingKeyFrames { EnableDependentAnimation = dependent };
        animation.KeyFrames.Add(new DiscreteDoubleKeyFrame { KeyTime = TimeSpan.Zero, Value = from });
        animation.KeyFrames.Add(new SplineDoubleKeyFrame
        {
            KeyTime = Motion.Transition,
            Value = to,
            KeySpline = new KeySpline { ControlPoint1 = new Point(0, 0), ControlPoint2 = new Point(.58, 1) },
        });
        Storyboard.SetTarget(animation, target);
        Storyboard.SetTargetProperty(animation, property);
        storyboard.Children.Add(animation);
    }

    private void Raise(EditorCommand command) => CommandRequested?.Invoke(this, command);

    private void Home_Click(object sender, RoutedEventArgs e) => Raise(EditorCommand.Home);
    private void ToggleAgent_Click(object sender, RoutedEventArgs e) => AgentToggled?.Invoke(this, ToggleAgent.IsChecked == true);
    private void TitleBarUpdate_Click(object sender, RoutedEventArgs e) => Raise(EditorCommand.InstallUpdate);
    private void ExportQueueButton_Click(object sender, RoutedEventArgs e) => Raise(EditorCommand.Export);
    private void MenuAccount_Click(object sender, RoutedEventArgs e) => Raise(EditorCommand.Account);

    // File
    private void MenuNewProject_Click(object sender, RoutedEventArgs e) => Raise(EditorCommand.NewProject);
    private void MenuNewFolder_Click(object sender, RoutedEventArgs e) => Raise(EditorCommand.NewFolder);
    private void MenuOpenProject_Click(object sender, RoutedEventArgs e) => Raise(EditorCommand.OpenProject);
    private void Save_Click(object sender, RoutedEventArgs e) => Raise(EditorCommand.Save);
    private void SaveAs_Click(object sender, RoutedEventArgs e) => Raise(EditorCommand.SaveAs);
    private void ImportMedia_Click(object sender, RoutedEventArgs e) => Raise(EditorCommand.ImportMedia);
    private void Export_Click(object sender, RoutedEventArgs e) => Raise(EditorCommand.Export);
    private void ExportFrame_Click(object sender, RoutedEventArgs e) => Raise(EditorCommand.ExportFrame);
    private void MenuShareStub_Click(object sender, RoutedEventArgs e) => Raise(EditorCommand.Share);
    private void Reveal_Click(object sender, RoutedEventArgs e) => Raise(EditorCommand.RevealProject);
    private void Close_Click(object sender, RoutedEventArgs e) => Raise(EditorCommand.CloseProject);
    private void MenuSettings_Click(object sender, RoutedEventArgs e) => Raise(EditorCommand.Settings);
    private void MenuQuit_Click(object sender, RoutedEventArgs e) => Raise(EditorCommand.Quit);

    // Edit
    private void MenuUndo_Click(object sender, RoutedEventArgs e) => Raise(EditorCommand.Undo);
    private void MenuRedo_Click(object sender, RoutedEventArgs e) => Raise(EditorCommand.Redo);
    private void MenuSelectForwardTrack_Click(object sender, RoutedEventArgs e) => Raise(EditorCommand.SelectForwardTrack);
    private void MenuSelectForwardAll_Click(object sender, RoutedEventArgs e) => Raise(EditorCommand.SelectForwardAll);
    private void MenuSplit_Click(object sender, RoutedEventArgs e) => Raise(EditorCommand.SplitAtPlayhead);
    private void MenuAddMarker_Click(object sender, RoutedEventArgs e) => Raise(EditorCommand.AddMarker);
    private void MenuNextMarker_Click(object sender, RoutedEventArgs e) => Raise(EditorCommand.NextMarker);
    private void MenuPreviousMarker_Click(object sender, RoutedEventArgs e) => Raise(EditorCommand.PreviousMarker);
    private void MenuDetectShotCuts_Click(object sender, RoutedEventArgs e) => Raise(EditorCommand.DetectShotCuts);
    private void MenuDetectAudioMoments_Click(object sender, RoutedEventArgs e) => Raise(EditorCommand.DetectAudioMoments);
    private void MenuFindSimilarFrames_Click(object sender, RoutedEventArgs e) => Raise(EditorCommand.FindSimilarFrames);
    private void MenuSplitAtShotCuts_Click(object sender, RoutedEventArgs e) => Raise(EditorCommand.SplitAtShotCuts);
    private void MenuClearDetectedMarkers_Click(object sender, RoutedEventArgs e) => Raise(EditorCommand.ClearDetectedMarkers);
    private void MenuMarkIn_Click(object sender, RoutedEventArgs e) => Raise(EditorCommand.MarkIn);
    private void MenuMarkOut_Click(object sender, RoutedEventArgs e) => Raise(EditorCommand.MarkOut);
    private void MenuMarkClip_Click(object sender, RoutedEventArgs e) => Raise(EditorCommand.MarkClip);
    private void MenuClearIn_Click(object sender, RoutedEventArgs e) => Raise(EditorCommand.ClearInMark);
    private void MenuClearOut_Click(object sender, RoutedEventArgs e) => Raise(EditorCommand.ClearOutMark);
    private void MenuClearMarks_Click(object sender, RoutedEventArgs e) => Raise(EditorCommand.ClearMarks);
    private void MenuGoToIn_Click(object sender, RoutedEventArgs e) => Raise(EditorCommand.GoToInMark);
    private void MenuGoToOut_Click(object sender, RoutedEventArgs e) => Raise(EditorCommand.GoToOutMark);
    private void MenuTrimStart_Click(object sender, RoutedEventArgs e) => Raise(EditorCommand.TrimStartToPlayhead);
    private void MenuTrimEnd_Click(object sender, RoutedEventArgs e) => Raise(EditorCommand.TrimEndToPlayhead);
    private void MenuDelete_Click(object sender, RoutedEventArgs e) => Raise(EditorCommand.DeleteSelection);
    private void MenuRippleDelete_Click(object sender, RoutedEventArgs e) => Raise(EditorCommand.RippleDeleteSelection);
    private void MenuToggleClipEnabled_Click(object sender, RoutedEventArgs e) => Raise(EditorCommand.ToggleClipEnabled);
    private void MenuLink_Click(object sender, RoutedEventArgs e) => Raise(EditorCommand.LinkSelection);
    private void MenuUnlink_Click(object sender, RoutedEventArgs e) => Raise(EditorCommand.UnlinkSelection);
    private void MenuRestoreLinkedAudio_Click(object sender, RoutedEventArgs e) => Raise(EditorCommand.RestoreLinkedAudio);
    private void MenuAddVideoTrack_Click(object sender, RoutedEventArgs e) => Raise(EditorCommand.AddVideoTrack);
    private void MenuAddAudioTrack_Click(object sender, RoutedEventArgs e) => Raise(EditorCommand.AddAudioTrack);
    private void MenuToolSelect_Click(object sender, RoutedEventArgs e) => Raise(EditorCommand.ToolSelect);
    private void MenuToolTrim_Click(object sender, RoutedEventArgs e) => Raise(EditorCommand.ToolTrim);
    private void MenuToolBlade_Click(object sender, RoutedEventArgs e) => Raise(EditorCommand.ToolBlade);

    // View
    private void MenuToggleMedia_Click(object sender, RoutedEventArgs e) => Raise(EditorCommand.ToggleMediaPanel);
    private void MenuToggleInspector_Click(object sender, RoutedEventArgs e) => Raise(EditorCommand.ToggleInspectorPanel);
    private void MenuToggleAgent_Click(object sender, RoutedEventArgs e) => Raise(EditorCommand.ToggleAgentPanel);
    private void MenuShowHiddenPanels_Click(object sender, RoutedEventArgs e) => Raise(EditorCommand.ShowHiddenPanels);
    private void MenuMaximize_Click(object sender, RoutedEventArgs e) => Raise(EditorCommand.MaximizeFocusedPanel);
    private void MenuRestoreLayout_Click(object sender, RoutedEventArgs e) => Raise(EditorCommand.RestoreLayout);
    private void MenuLayoutDefault_Click(object sender, RoutedEventArgs e) => Raise(EditorCommand.LayoutDefault);
    private void MenuLayoutMedia_Click(object sender, RoutedEventArgs e) => Raise(EditorCommand.LayoutMedia);
    private void MenuLayoutVertical_Click(object sender, RoutedEventArgs e) => Raise(EditorCommand.LayoutVertical);
    private void MenuLayoutPreview_Click(object sender, RoutedEventArgs e) => Raise(EditorCommand.LayoutPreview);
    private void MenuZoomIn_Click(object sender, RoutedEventArgs e) => Raise(EditorCommand.ZoomIn);
    private void MenuZoomOut_Click(object sender, RoutedEventArgs e) => Raise(EditorCommand.ZoomOut);
    private void MenuFitTimeline_Click(object sender, RoutedEventArgs e) => Raise(EditorCommand.FitTimeline);
    private void MenuFullScreen_Click(object sender, RoutedEventArgs e) => Raise(EditorCommand.ToggleFullScreen);

    // Help
    private void MenuTutorial_Click(object sender, RoutedEventArgs e) => Raise(EditorCommand.Tutorial);
    private void MenuShortcuts_Click(object sender, RoutedEventArgs e) => Raise(EditorCommand.Shortcuts);
    private void MenuMcpInstructions_Click(object sender, RoutedEventArgs e) => Raise(EditorCommand.McpInstructions);
    private void MenuCheckUpdates_Click(object sender, RoutedEventArgs e) => Raise(EditorCommand.CheckUpdates);
    private void MenuAbout_Click(object sender, RoutedEventArgs e) => Raise(EditorCommand.About);
    private void MenuFeedback_Click(object sender, RoutedEventArgs e) => Raise(EditorCommand.Feedback);
}
