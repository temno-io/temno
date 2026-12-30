using System.Text.Json.Nodes;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Temno.App.Controls.Shared;
using Temno.App.Services;
using Temno.App.Theme;
using Temno.Core.Account;
using Temno.Core.Agent;
using Temno.Core.Agent.Skills;
using Temno.Core.Ui;
using Temno.Mcp;
using Windows.System;
using Windows.UI.Core;

namespace Temno.App.Controls;

public sealed partial class AgentPanelControl : UserControl
{
    public event EventHandler? CloseRequested;
    private void ClosePanel_Click(object sender, RoutedEventArgs e) => CloseRequested?.Invoke(this, EventArgs.Empty);

    public event EventHandler? OpenInspectorRequested;
    private void OpenInspector_Click(object sender, RoutedEventArgs e) => OpenInspectorRequested?.Invoke(this, EventArgs.Empty);

    /// <summary>
    /// Surfaces a compact contextual Properties banner while Agent covers the shared right dock
    /// so selected media/clips/offline warnings are never silently hidden behind Agent chat.
    /// </summary>
    public void SetInspectorContext(string? title, string? subtitle, bool isWarning = false)
    {
        if (InspectorContextBanner is null) return;
        if (string.IsNullOrWhiteSpace(title))
        {
            InspectorContextBanner.Visibility = Visibility.Collapsed;
            return;
        }
        InspectorContextTitle.Text = title;
        InspectorContextSubtitle.Text = subtitle ?? "Properties in Inspector";
        InspectorContextIcon.Icon = isWarning ? Icons.Warning : Icons.Info;
        InspectorContextIcon.Fill = isWarning ? AppTheme.Status.WarningBrush : AppTheme.Accent.ReadableBrush;
        InspectorContextBanner.Visibility = Visibility.Visible;
    }

    public event EventHandler? ToolsMutated;
    public event EventHandler? OpenSettingsRequested;
    public event EventHandler? OpenAccountRequested;

    private readonly AgentChatController _chat = new();
    // Chat sends, Run and Discard: each bumps the generation, and only the current one settles _chatBusy.
    private int _sendGeneration;
    private bool _chatBusy;
    // The Tools command that owns the console, or 0. Only its own send or Cancel on the Tools tab clears it,
    // and chat activity never reads or writes it, so a chat send, a resume or a tab switch cannot strand it.
    private int _toolSendId;
    private int _lastToolSendId;
    // The composer is shared; each tab keeps its own draft. Neither is written to disk.
    private string _chatDraft = "";
    private string _toolsDraft = "";
    private bool _chatTab = true;
    private bool _syncingHosted;
    private bool _hostedRenderDeferred;
    private Microsoft.UI.Dispatching.DispatcherQueueTimer? _busyDelay;
    private Microsoft.UI.Dispatching.DispatcherQueueTimer? _chatRefresh;
    private int _chatRefreshQueued;
    private bool _loaded;
    private string? _lastLiveBalanceTurnId;
    private bool _lastLiveBalanceTurnActive;
    private const int BusyOverlayDelayMs = 200;

    public AgentPanelControl()
    {
        InitializeComponent();
        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
        // The one image drop target, heard even where the message box or a picker handled the drag first.
        PanelRoot.AddHandler(UIElement.DragOverEvent, new DragEventHandler(Panel_DragOver), handledEventsToo: true);
        PanelRoot.AddHandler(UIElement.DropEvent, new DragEventHandler(Panel_Drop), handledEventsToo: true);
        HostedModelBox.DropDownClosed += (_, _) => OnHostedDropDownClosed();
        HostedEffortBox.DropDownClosed += (_, _) => OnHostedDropDownClosed();
        ByokModelBox.DropDownClosed += (_, _) => OnHostedDropDownClosed();
        ByokEffortBox.DropDownClosed += (_, _) => OnHostedDropDownClosed();
        // The model list has grown to six creators and eleven models. It renders inside the window, is no taller than
        // this panel (it scrolls when the panel is shorter), and slides back inside the panel if it pokes out above or below.
        foreach (var box in new[] { HostedModelBox, HostedEffortBox, ByokModelBox, ByokEffortBox })
            WindowPopout.KeepDropDownWithin(box, this, AppTheme.AgentPanel.DropDownMinHeight);
        // A disabled header button dims (SetActionEnabled); WinUI's grey disabled chip would
        // make it read as pressed.
        foreach (var action in new[] { NewChatButton, HistoryButton })
        {
            action.Resources["ButtonBackgroundDisabled"] = new SolidColorBrush(Microsoft.UI.Colors.Transparent);
            action.Resources["ButtonBorderBrushDisabled"] = new SolidColorBrush(Microsoft.UI.Colors.Transparent);
        }
        AppendToolsSystem(StartupBanner());
        // Exports, files outside the project, downloads and paid generations wait for this dialog.
        _chat.ToolConsent = new DialogConsent(this);
        ApplyTabChrome();
        ApplyChatCapability();
    }

    public bool IsChatConfigured => _chat.IsConfigured;

    /// <summary>Recipes prefill Chat, never Tools, and never send.</summary>
    public void ShowChatTab()
    {
        SelectTab(chat: true);
        ApplyChatCapability();
    }

    private bool ToolsBusy => _toolSendId != 0;

    /// <summary>The busy state of the tab on screen: the composer, Send/Cancel and the overlay follow it.</summary>
    private bool Busy => _chatTab ? _chatBusy : ToolsBusy;

    /// <summary>
    /// The Chat draft wherever it is kept. Restored and withdrawn chat text goes here, never into the Tools
    /// box, even while Tools is on screen.
    /// </summary>
    private string ChatDraft
    {
        get => (_chatTab ? InputBox.Text : _chatDraft) ?? "";
        set
        {
            if (_chatTab)
                InputBox.Text = value;
            else
                _chatDraft = value;
        }
    }

    private void SelectTab(bool chat)
    {
        if (_chatTab != chat)
        {
            if (_chatTab)
                _chatDraft = InputBox.Text ?? "";
            else
                _toolsDraft = InputBox.Text ?? "";
            _chatTab = chat;
            InputBox.Text = chat ? _chatDraft : _toolsDraft;
            InputBox.Select(InputBox.Text.Length, 0);
        }
        ChatErrorBar.IsOpen = false;
        ApplyBusy();
    }

    public void PrefillChat(string text)
    {
        ShowChatTab();
        InputBox.Text = text ?? "";
        InputBox.Focus(FocusState.Programmatic);
        var caret = InputBox.Text.Length;
        InputBox.Select(caret, 0);
    }

    /// <summary>Starts a fresh Agent chat (if current chat has messages) and prefills a prompt draft without auto-sending.</summary>
    public void StartNewChatWithDraft(string text)
    {
        ShowChatTab();
        if (_chat.CanStartNewChat && !_chatBusy && _chat.NewChat())
            AfterChatMoved();
        PrefillChat(text);
    }

    public void FocusUnconfiguredChatCta()
    {
        ShowChatTab();
        OpenChatSettingsBtn.Focus(FocusState.Programmatic);
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        _loaded = true;
        _chat.Attach();
        _chat.SessionUpdated += OnChatSessionUpdated;
        _chat.ToolsMutated += OnChatToolsMutated;
        ApplyChatCapability();
        RenderChat();
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        _loaded = false;
        _chatRefresh?.Stop();
        Interlocked.Exchange(ref _chatRefreshQueued, 0);
        _chat.SessionUpdated -= OnChatSessionUpdated;
        _chat.ToolsMutated -= OnChatToolsMutated;
        _chat.Dispose();
    }

    private void OnChatSessionUpdated(object? sender, EventArgs e)
    {
        if (Interlocked.Exchange(ref _chatRefreshQueued, 1) != 0) return;
        if (!DispatcherQueue.TryEnqueue(() =>
        {
            if (!_loaded)
            {
                Interlocked.Exchange(ref _chatRefreshQueued, 0);
                return;
            }
            if (_chatRefresh is null)
            {
                _chatRefresh = DispatcherQueue.CreateTimer();
                _chatRefresh.Interval = TimeSpan.FromMilliseconds(100);
                _chatRefresh.IsRepeating = false;
                _chatRefresh.Tick += (_, _) =>
                {
                    Interlocked.Exchange(ref _chatRefreshQueued, 0);
                    if (!_loaded) return;
                    var wasBusy = _chatBusy;
                    if (_chatBusy != _chat.IsBusy) SetBusy(_chat.IsBusy);
                    if (_chat.TakeWithdrawnDraft() is { } withdrawn) RestoreDraft(withdrawn);
                    RestoreAttachments(_chat.TakeWithdrawnImages());
                    // Once the reply shows text, lift the waiting scrim so it can be read as it streams.
                    if (_chatTab && _chatBusy && _chat.ReplyStreaming) HideBusyOverlay();
                    ApplyChatCapability();
                    RenderChat();
                    var refreshedForTurn = SyncHostedBalanceForTurnState();
                    if (!refreshedForTurn && wasBusy && !_chatBusy && _chat.UsesHosted)
                        RefreshBalanceAfterTurn();
                };
            }
            _chatRefresh.Start();
        })) Interlocked.Exchange(ref _chatRefreshQueued, 0);
    }

    public void RefreshChatCapability()
    {
        _chat.ReloadCapability();
        ApplyChatCapability();
        RenderChat();
    }

    private void OnChatToolsMutated(object? sender, EventArgs e) =>
        DispatcherQueue.TryEnqueue(() => ToolsMutated?.Invoke(this, EventArgs.Empty));

    private void ChatTab_Click(object sender, RoutedEventArgs e)
    {
        SelectTab(chat: true);
        ApplyChatCapability();
    }

    private void ToolsTab_Click(object sender, RoutedEventArgs e)
    {
        SelectTab(chat: false);
        ApplyChatCapability();
    }

    private void ApplyTabChrome()
    {
        ChatPane.Visibility = _chatTab ? Visibility.Visible : Visibility.Collapsed;
        ToolsPane.Visibility = _chatTab ? Visibility.Collapsed : Visibility.Visible;
        ChatTabButton.Foreground = _chatTab ? AppTheme.Text.PrimaryBrush : AppTheme.Text.TertiaryBrush;
        ToolsTabButton.Foreground = _chatTab ? AppTheme.Text.TertiaryBrush : AppTheme.Text.PrimaryBrush;
        // Structural selected state — the accent bar under the tab plus the automation name.
        ChatTabIndicator.Visibility = _chatTab ? Visibility.Visible : Visibility.Collapsed;
        ToolsTabIndicator.Visibility = _chatTab ? Visibility.Collapsed : Visibility.Visible;
        AutomationProperties.SetName(ChatTabButton, _chatTab ? "Chat tab, selected" : "Chat tab");
        AutomationProperties.SetName(ToolsTabButton, _chatTab ? "Tools tab" : "Tools tab, selected");

        InputBox.PlaceholderText = _chatTab
            ? "Message the editor agent"
            : "Tool: get_timeline | undo | redo | help";
        ToolTipService.SetToolTip(
            InputBox,
            _chatTab ? "Message the editor agent" : "Tool command — not a chat model");
        AutomationProperties.SetName(InputBox, _chatTab ? "Chat message" : "Tools command");
        AutomationProperties.SetName(SendButton, Busy
            ? (_chatTab ? "Cancel chat" : "Cancel tool command")
            : (_chatTab ? "Send chat message" : "Send tool command"));

        ApplyComposerEnabled();
        UpdateEmptyChat();
        ApplyChatActions();
        RenderAttachments();
    }

    private void ApplyChatCapability()
    {
        var configured = _chat.IsConfigured;
        MissingKeyState.Visibility = configured ? Visibility.Collapsed : Visibility.Visible;
        ChatScroll.Visibility = configured ? Visibility.Visible : Visibility.Collapsed;
        if (!configured)
            ChatErrorBar.IsOpen = false;
        ApplyComposerEnabled();
        UpdateEmptyChat();
        RenderHostedBar();
        RenderByokBar();
        RenderPendingTurn();
        ApplyChatActions();
        // Signing in, out, or saving a key changes whether images can be attached.
        RenderAttachments();
    }

    /// <summary>
    /// New chat and Chat history. Both wait while a reply runs or a hosted turn is
    /// unresolved, because that turn is recovered or cancelled in its own chat.
    /// </summary>
    private void ApplyChatActions()
    {
        if (ChatActions is null)
            return;
        ChatActions.Visibility = _chatTab ? Visibility.Visible : Visibility.Collapsed;
        var ready = _chat.IsConfigured && !_chatBusy;
        SetActionEnabled(NewChatButton, ready && _chat.CanStartNewChat);
        SetActionEnabled(HistoryButton, ready && _chat.CanSwitchChat);
    }

    // DESIGN §4: an unavailable control stays visible, greyed at Opacity.Strong.
    private static void SetActionEnabled(Button button, bool enabled)
    {
        button.IsEnabled = enabled;
        button.Opacity = enabled ? AppTheme.Opacity.Opaque : AppTheme.Opacity.Strong;
    }

    private void NewChat_Click(object sender, RoutedEventArgs e)
    {
        if (!_chat.NewChat())
            return;
        AfterChatMoved();
        InputBox.Focus(FocusState.Programmatic);
    }

    private void AfterChatMoved()
    {
        ChatErrorBar.IsOpen = false;
        ApplyChatCapability();
        RenderChat();
    }

    private Flyout? _historyFlyout;
    private Guid? _armedDelete;

    private void History_Click(object sender, RoutedEventArgs e)
    {
        _armedDelete = null;
        var body = new StackPanel();
        // The app's one popover, as a list of rows (TemnoMenu), shared with the generation composer.
        var flyout = TemnoMenu.Popover(body, out var scroll, list: true);
        flyout.Closed += (_, _) =>
        {
            _armedDelete = null;
            if (ReferenceEquals(_historyFlyout, flyout)) _historyFlyout = null;
        };
        _historyFlyout = flyout;
        FillHistory(body);
        TemnoMenu.ShowPopover(flyout, HistoryButton, scroll, PopoutSide.Bottom, PopoutAlignment.Right);
    }

    private void FillHistory(StackPanel body)
    {
        body.Children.Clear();
        body.Children.Add(TemnoMenu.Heading("Chats in this project"));
        Button? focus = null;
        var now = DateTimeOffset.Now;
        foreach (var entry in _chat.History())
            body.Children.Add(HistoryRow(body, entry, now, ref focus));
        focus?.Focus(FocusState.Programmatic);
    }

    private FrameworkElement HistoryRow(StackPanel body, ChatHistoryEntry entry, DateTimeOffset now, ref Button? focus)
    {
        var when = ChatSessionLibrary.RelativeTime(entry.UpdatedAt, now);
        // A pick-list row (TemnoMenu.SelectRow): the open chat carries the tonal selection, the readable accent and
        // a check in every pointer state, as the chosen row of any dropdown does. The title takes the row's colour.
        var open = TemnoMenu.SelectRow(
            new StackPanel
            {
                Spacing = AppTheme.Spacing.Xxs,
                Margin = new Thickness(AppTheme.Spacing.None, AppTheme.Spacing.Sm, AppTheme.Spacing.None, AppTheme.Spacing.Sm),
                Children =
                {
                    new TextBlock
                    {
                        Text = entry.Title,
                        FontSize = AppTheme.FontSize.Md,
                        FontWeight = entry.IsCurrent ? Microsoft.UI.Text.FontWeights.SemiBold : Microsoft.UI.Text.FontWeights.Normal,
                        TextTrimming = TextTrimming.CharacterEllipsis,
                        MaxLines = 1,
                    },
                    new TextBlock
                    {
                        Text = when,
                        FontSize = AppTheme.FontSize.Sm,
                        Foreground = AppTheme.Text.TertiaryBrush,
                    },
                },
            },
            entry.IsCurrent,
            entry.IsCurrent ? $"{entry.Title}, {when}, open now" : $"{entry.Title}, {when}");
        ToolTipService.SetToolTip(open, entry.IsCurrent ? "This chat is open" : "Open this chat");
        open.Click += (_, _) =>
        {
            _historyFlyout?.Hide();
            if (!entry.IsCurrent && _chat.OpenChat(entry.Id))
                AfterChatMoved();
        };

        var row = new Grid { ColumnSpacing = AppTheme.Spacing.Xxs };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        row.Children.Add(open);
        if (!entry.CanDelete)
            return row;

        // Deleting removes the saved file, so it takes a second click on the same row.
        var armed = _armedDelete == entry.Id;
        var delete = new Button
        {
            VerticalAlignment = VerticalAlignment.Center,
            Padding = armed ? AppTheme.Padding.SmXxs : AppTheme.Padding.Xs,
            CornerRadius = AppTheme.CornerRadius.XsSm,
            BorderThickness = new Thickness(0),
            Background = armed ? AppTheme.Status.ErrorBrush : new SolidColorBrush(Microsoft.UI.Colors.Transparent),
            Content = armed
                ? new TextBlock { Text = "Delete", FontSize = AppTheme.FontSize.Sm, Foreground = AppTheme.Text.PrimaryBrush }
                : new FluentIcon
                {
                    Icon = Icons.Delete,
                    Width = AppTheme.IconSize.Xs,
                    Height = AppTheme.IconSize.Xs,
                    Fill = AppTheme.Text.TertiaryBrush,
                },
        };
        // The confirm step appears under the pointer, so it must stay red while hovered and pressed.
        if (armed)
            KeepBackground(delete, AppTheme.Status.ErrorBrush);
        Grid.SetColumn(delete, 1);
        AutomationProperties.SetName(delete, armed ? $"Confirm delete chat {entry.Title}" : $"Delete chat {entry.Title}");
        ToolTipService.SetToolTip(delete, armed ? "Click again to delete this chat for good" : "Delete from history");
        delete.Click += (_, _) =>
        {
            if (armed)
            {
                DeleteFromHistory(entry);
            }
            else
            {
                _armedDelete = entry.Id;
            }
            FillHistory(body);
        };
        if (armed)
            focus = delete;
        row.Children.Add(delete);
        return row;
    }

    private static void KeepBackground(Button button, Brush brush)
    {
        button.Resources["ButtonBackgroundPointerOver"] = brush;
        button.Resources["ButtonBackgroundPressed"] = brush;
    }

    private void DeleteFromHistory(ChatHistoryEntry entry)
    {
        _armedDelete = null;
        try
        {
            _chat.DeleteChat(entry.Id);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            ChatErrorBar.Title = "Could not delete the chat";
            ChatErrorBar.Message = "Its saved file is in use or read-only. Close anything using the project folder and try again.";
            ChatErrorBar.IsOpen = true;
        }
    }

    private void ApplyComposerEnabled()
    {
        if (Busy)
        {
            InputBox.IsEnabled = false;
            SendButton.IsEnabled = true;
            return;
        }

        var chatReady = !_chatTab || _chat.IsConfigured;
        InputBox.IsEnabled = chatReady;
        // A message this PC did not send is resolved with Run or Discard first; the draft can still be typed.
        SendButton.IsEnabled = chatReady && !(_chatTab && _chat.HasForeignPendingTurn);
    }

    private void OpenSettings_Click(object sender, RoutedEventArgs e)
        => OpenSettingsRequested?.Invoke(this, EventArgs.Empty);

    private void OpenAccount_Click(object sender, RoutedEventArgs e)
        => OpenAccountRequested?.Invoke(this, EventArgs.Empty);

    private void FocusComposer_Click(object sender, RoutedEventArgs e)
        => InputBox.Focus(FocusState.Programmatic);

    /// <summary>The Connect card's second path. The Tools console needs no model.</summary>
    private void UseTools_Click(object sender, RoutedEventArgs e)
    {
        SelectTab(chat: false);
        InputBox.Focus(FocusState.Programmatic);
    }

    /// <summary>Suggestion chips prefill the composer and never send (rule).</summary>
    private void SuggestionChip_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string text } && !string.IsNullOrWhiteSpace(text))
            PrefillChat(text);
    }

    private static string StartupBanner()
    {
        if (App.McpHttpRunning && App.McpEndpoint is not null)
            return $"Tools CLI ready. Same tools as HTTP MCP at {App.McpEndpoint} — not a chat model. Connect Claude, Codex, Antigravity, Grok Build or any MCP client (Help → MCP Instructions).\nTry: help · get_timeline · get_projects · undo · redo";

        if (!App.McpPreferenceEnabled)
            return "Tools CLI ready. HTTP MCP is off (Settings → MCP). In-process tools still work.\nTry: help · get_timeline · get_projects · undo · redo";

        if (App.McpStartError is { } err)
            return $"Tools CLI ready. In-process MCP tools for this editor. HTTP {McpDefaults.Host}:{McpDefaults.Port} failed to bind ({err}).\nTry: help · get_timeline · get_projects · undo · redo";

        return "Tools CLI ready. In-process MCP tools for this editor — not a chat model.\nTry: help · get_timeline · get_projects · undo · redo";
    }

    private void Send_Click(object sender, RoutedEventArgs e)
    {
        if (Busy)
            CancelInFlight();
        else if (_chatTab)
            SendChat();
        else
            SendTool();
    }

    // Preview, because a multi-line TextBox consumes Enter and Tab before KeyDown.
    // Shift+Enter falls through to a new line; Tab / Shift+Tab move focus instead of inserting '\t'.
    private void InputBox_PreviewKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == VirtualKey.Tab)
        {
            var ctrl = InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Control)
                .HasFlag(CoreVirtualKeyStates.Down);
            var alt = InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Menu)
                .HasFlag(CoreVirtualKeyStates.Down);
            if (!ctrl && !alt)
            {
                var shift = InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Shift)
                    .HasFlag(CoreVirtualKeyStates.Down);
                e.Handled = true;
                if (XamlRoot?.Content is { } root)
                {
                    FocusManager.TryMoveFocus(
                        shift ? FocusNavigationDirection.Previous : FocusNavigationDirection.Next,
                        new FindNextElementOptions { SearchRoot = root });
                }
            }
            return;
        }
        if (e.Key != VirtualKey.Enter || InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Shift)
                .HasFlag(CoreVirtualKeyStates.Down))
            return;
        e.Handled = true;
        if (Busy)
            return;
        if (_chatTab)
            SendChat();
        else
            SendTool();
    }

    /// <summary>
    /// Cancel stops what the tab on screen is waiting for, and only that: a chat turn on Chat, the tool command on
    /// Tools (it used to clear both, so one tab's Cancel could abandon the other's work).
    /// </summary>
    private void CancelInFlight()
    {
        if (_chatTab)
        {
            _sendGeneration++;
            _chat.Cancel();
            SetBusy(_chat.IsBusy);
            ShowChatError("Cancelled.");
            return;
        }

        // The command may still finish in the background; its send sees it no longer owns the console and drops
        // the result.
        _toolSendId = 0;
        ApplyBusy();
        AppendToolsAssistant("Cancelled.", error: true);
    }

    // The multi-line TextBox reports line breaks as \r; the chat, the estimate and the Tools parser see \n.
    private string Draft => (InputBox.Text ?? "").ReplaceLineEndings("\n");

    private async void SendChat()
    {
        var inlineDraft = Draft.Trim();
        var text = LargeDraftPolicy.ComposeMessage(inlineDraft, _textAttachments);
        if ((string.IsNullOrEmpty(text) && _attachments.Count == 0) || _chatBusy)
            return;

        ChatErrorBar.IsOpen = false;
        if (!_chat.IsConfigured)
            return;
        if (_pendingIntakes > 0)
        {
            ShowChatError("An image is still being attached. Send again once it appears above the message.");
            return;
        }
        if (_chat.HasForeignPendingTurn)
        {
            ShowChatError("Run or discard the message above before you send another.");
            return;
        }

        // Sending while a turn is pending reconnects it. Keep a new draft for its own later turn.
        var beforeSend = _chat.Session;
        var resuming = _chat.HasPendingHostedTurn;
        // Attachments leave the strip with the text, and come back with it if the message is not sent.
        List<AgentImageAttachment> images = [];
        List<LargeDraftPolicy.PastedTextDraft> textAttachments = [];
        if (!resuming)
        {
            ChatDraft = "";
            images = TakeAttachments();
            textAttachments = TakeTextAttachments();
        }
        var generation = ++_sendGeneration;
        SetBusy(true);
        try
        {
            var hold = HostedAgentConversation.AutomaticHold;
            while (true)
            {
                try
                {
                    await _chat.SendAsync(text, images, hold).ConfigureAwait(true);
                    break;
                }
                catch (HostedApiException ex) when (!resuming && hold == HostedAgentConversation.AutomaticHold
                    && ex.Code == "hold_confirmation_required" && ex.SuggestedHoldCredits is { } suggested)
                {
                    // Nothing was held. Ask once; "Continue" resends the same text with the hold named.
                    // Only for this text: a resumed older message comes back to the composer instead (below).
                    // "Don't send" needs no error: the finally returns the text to the composer.
                    if (generation != _sendGeneration)
                        return;
                    RenderChat();
                    if (!await ConfirmHoldAsync(ex.Message).ConfigureAwait(true) || generation != _sendGeneration
                        || !_loaded || _chat.Session.Id != beforeSend.Id)
                        return;
                    SetBusy(true);
                    hold = suggested;
                }
            }
            if (generation != _sendGeneration)
                return;
            ApplyChatCapability();
            RenderChat();
        }
        catch (AnthropicClientException ex) when (ex.Kind == AnthropicClientErrorKind.MissingApiKey)
        {
            if (generation != _sendGeneration)
                return;
            ApplyChatCapability();
        }
        catch (HostedApiException ex)
        {
            if (generation != _sendGeneration)
                return;
            RenderChat();
            if (resuming && ex.WithdrawnText is { } withdrawn && (withdrawn.Length > 0 || ex.WithdrawnImages is { Count: > 0 }))
            {
                // The resumed message was never admitted and left the chat; do not lose it.
                if (withdrawn.Length > 0) RestoreDraft(withdrawn);
                RestoreAttachments(ex.WithdrawnImages);
                ShowChatError("Your earlier message was not sent and is back in the composer. " + ex.Message);
            }
            else
                ShowChatError(ex.Message);
        }
        catch (OperationCanceledException)
        {
            if (generation != _sendGeneration)
                return;
        }
        catch (Exception ex)
        {
            if (generation != _sendGeneration)
                return;
            RenderChat();
            ShowChatError(ex.Message);
        }
        finally
        {
            if (generation == _sendGeneration)
            {
                // The text goes back to the Chat draft, even if Tools is on screen now.
                var afterSend = _chat.Session;
                var unsent = afterSend.Id != beforeSend.Id || afterSend.Messages.Count == beforeSend.Messages.Count;
                if (unsent)
                {
                    RestoreTextAttachments(textAttachments);
                    RestoreAttachments(images);
                    if (string.IsNullOrEmpty(ChatDraft) && inlineDraft.Length > 0)
                        ChatDraft = inlineDraft;
                }
                SetBusy(_chat.IsBusy);
            }
            if (_chat.UsesHosted && !_chat.IsBusy)
                RefreshBalanceAfterTurn();
        }
    }

    // The card for a pending hosted turn this PC did not send. It shows what Run would send, and how.
    private void RenderPendingTurn()
    {
        if (PendingTurnBar is null)
            return;
        var pending = _chatTab ? _chat.ForeignPendingTurn() : null;
        PendingTurnBar.IsOpen = pending is not null;
        if (pending is null)
            return;
        PendingTurnBar.Message = $"{pending.Model} · {pending.Effort} · {pending.Hold}";
        PendingTurnMessage.Text = pending.Message.Length > 0 ? "“" + pending.Message + "”" : "It holds no message text.";
        var note = string.Join(" ", new[] { pending.Note, pending.RunBlocked }.Where(s => !string.IsNullOrEmpty(s)));
        PendingTurnNote.Text = note;
        PendingTurnNote.Visibility = note.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        RunPendingButton.IsEnabled = pending.CanRun && !_chatBusy;
        DiscardPendingButton.IsEnabled = !_chatBusy;
    }

    private async void RunPending_Click(object sender, RoutedEventArgs e)
    {
        if (_chatBusy)
            return;
        ChatErrorBar.IsOpen = false;
        var generation = ++_sendGeneration;
        var beforeRun = _chat.Session;
        SetBusy(true);
        try
        {
            try
            {
                await _chat.RunPendingAsync().ConfigureAwait(true);
            }
            catch (HostedApiException ex) when (ex.Code == "hold_confirmation_required"
                && ex.SuggestedHoldCredits is { } suggested && ex.WithdrawnText is { } withdrawn
                && (withdrawn.Length > 0 || ex.WithdrawnImages is { Count: > 0 }))
            {
                // Run quotes as a new message does: nothing was held. Ask once; Continue sends that text with
                // the hold named, and Don't send leaves it in the composer.
                if (generation != _sendGeneration)
                    return;
                RenderChat();
                if (!await ConfirmHoldAsync(ex.Message).ConfigureAwait(true) || generation != _sendGeneration
                    || !_loaded || _chat.Session.Id != beforeRun.Id)
                {
                    if (generation == _sendGeneration && _loaded)
                    {
                        if (withdrawn.Length > 0) RestoreDraft(withdrawn);
                        RestoreAttachments(ex.WithdrawnImages);
                    }
                    return;
                }
                SetBusy(true);
                await _chat.SendAsync(withdrawn, ex.WithdrawnImages, suggested).ConfigureAwait(true);
            }
            if (generation != _sendGeneration)
                return;
            ApplyChatCapability();
            RenderChat();
        }
        catch (HostedApiException ex)
        {
            if (generation != _sendGeneration)
                return;
            RenderChat();
            if (ex.WithdrawnText is { } withdrawn && (withdrawn.Length > 0 || ex.WithdrawnImages is { Count: > 0 }))
            {
                if (withdrawn.Length > 0) RestoreDraft(withdrawn);
                RestoreAttachments(ex.WithdrawnImages);
                ShowChatError("The message was not sent and is back in the composer. " + ex.Message);
            }
            else
                ShowChatError(ex.Message);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            if (generation != _sendGeneration)
                return;
            RenderChat();
            ShowChatError(ex.Message);
        }
        finally
        {
            if (generation == _sendGeneration)
            {
                SetBusy(_chat.IsBusy);
                ApplyChatCapability();
            }
            if (_chat.UsesHosted && !_chat.IsBusy)
                RefreshBalanceAfterTurn();
        }
    }

    private async void DiscardPending_Click(object sender, RoutedEventArgs e)
    {
        if (_chatBusy)
            return;
        ChatErrorBar.IsOpen = false;
        var generation = ++_sendGeneration;
        SetBusy(true);
        try
        {
            await _chat.DiscardPendingAsync().ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            if (generation == _sendGeneration)
                ShowChatError(ex.Message);
        }
        finally
        {
            if (generation == _sendGeneration)
                SetBusy(_chat.IsBusy);
            ApplyChatCapability();
            RenderChat();
        }
    }

    /// <summary>
    /// Asks on the UI thread, once per call. The answer is an approval for exactly that request; closing,
    /// Don't allow, a timeout, Cancel or a project switch all answer no. A dialog that cannot open is a no too.
    /// </summary>
    private sealed class DialogConsent(AgentPanelControl panel) : IAgentToolConsent
    {
        public async Task<AgentToolApproval?> AskAsync(AgentToolConsentRequest request, CancellationToken cancellationToken)
        {
            var answer = new TaskCompletionSource<AgentToolApproval?>(TaskCreationOptions.RunContinuationsAsynchronously);
            if (!panel.DispatcherQueue.TryEnqueue(async () =>
                {
                    try { answer.TrySetResult(await panel.AskConsentAsync(request, cancellationToken).ConfigureAwait(true)); }
                    catch (Exception ex) { answer.TrySetException(ex); }
                }))
                throw new InvalidOperationException("the agent panel is closed");
            using (cancellationToken.Register(() => answer.TrySetCanceled(cancellationToken)))
                return await answer.Task.ConfigureAwait(false);
        }
    }

    private async Task<AgentToolApproval?> AskConsentAsync(AgentToolConsentRequest request, CancellationToken cancellationToken)
    {
        if (!_loaded || XamlRoot is null)
            throw new InvalidOperationException("the agent panel is closed");
        cancellationToken.ThrowIfCancellationRequested();
        var dialog = AppDialog.Create(XamlRoot);
        dialog.Title = request.Title;
        dialog.Content = AgentConsentContent.Build(request, AgentConsentContent.InAppIntro);
        dialog.PrimaryButtonText = request.Action;
        dialog.CloseButtonText = "Don't allow";
        dialog.DefaultButton = ContentDialogButton.Close;
        using var hide = AppDialog.HideWhenCancelled(dialog, cancellationToken);
        var result = await dialog.ShowAsync();
        return result == ContentDialogResult.Primary && !cancellationToken.IsCancellationRequested
            ? new AgentToolApproval(request.Id) : null;
    }

    // Puts withdrawn text back ahead of anything typed since, on its own line. Very long withdrawn
    // drafts return as a pasted-text chip rather than re-entering WinUI's wrapped TextBox limit.
    private void RestoreDraft(string withdrawn)
    {
        if (LargeDraftPolicy.ShouldAttachAsChip(withdrawn))
        {
            AttachLargeTextDraft(withdrawn);
            return;
        }
        var current = ChatDraft.ReplaceLineEndings("\n").Trim();
        if (current.Contains(withdrawn, StringComparison.Ordinal))
            return;
        ChatDraft = current.Length == 0 ? withdrawn : withdrawn + "\n" + current;
    }

    // Refreshes the balance whenever a hosted turn starts holding credits or settles/cancels.
    private bool SyncHostedBalanceForTurnState()
    {
        if (!_chat.UsesHosted)
            return false;
        var hosted = _chat.Session.Hosted;
        var turnId = hosted?.TurnId;
        var active = hosted is { Terminal: not true, TurnId.Length: > 0 };
        var enteredHold = active && !string.Equals(_lastLiveBalanceTurnId, turnId, StringComparison.Ordinal);
        var leftHold = _lastLiveBalanceTurnActive && !active;
        _lastLiveBalanceTurnId = active ? turnId : null;
        _lastLiveBalanceTurnActive = active;
        if (!enteredHold && !leftHold)
            return false;
        RefreshBalanceAfterTurn();
        return true;
    }

    // The hold is placed, released or settled on hosted turn transitions; show the balance that results.
    private async void RefreshBalanceAfterTurn()
    {
        try { await AccountSessionService.Current.RefreshBalanceAsync().ConfigureAwait(true); }
        catch (Exception) { /* The account control reports balance errors; this is a courtesy refresh. */ }
        UpdateHostedEstimate();
    }

    private async Task<bool> ConfirmHoldAsync(string message)
    {
        if (XamlRoot is null)
            return false;
        var dialog = AppDialog.Create(XamlRoot);
        dialog.Title = "Hold more credits?";
        dialog.Content = message;
        dialog.PrimaryButtonText = "Continue";
        dialog.CloseButtonText = "Don't send";
        dialog.DefaultButton = ContentDialogButton.Close;
        return await dialog.ShowAsync() == ContentDialogResult.Primary;
    }

    private async void SendTool()
    {
        var text = Draft.Trim();
        if (string.IsNullOrEmpty(text) || ToolsBusy) return;
        InputBox.Text = "";
        AppendToolsUser(text);

        string tool;
        JsonObject args;
        try
        {
            (tool, args) = ParseCommand(text);
        }
        catch (Exception ex)
        {
            var parseDisplay = ToolsConsoleFeedback.ForParseFailure(ex.Message);
            AppendToolsFeedback(parseDisplay.BubbleText, parseDisplay.Severity);
            if (!_chatTab)
                ApplyToolsBanner(parseDisplay);
            return;
        }
        if (tool == "help")
        {
            if (!_chatTab)
                ChatErrorBar.IsOpen = false;
            AppendToolsAssistant(
                "Commands (tool dispatcher, not an LLM):\n" +
                "  help\n" +
                "  get_timeline\n" +
                "  get_projects\n" +
                "  undo / redo\n" +
                "  tool <name> {json-args}\n" +
                "Any bare tool name with no args is invoked empty.\n" +
                "Cancel stops waiting for the current tool; work already started may finish in the background.");
            return;
        }

        // This send owns the console until it ends or Tools' Cancel takes it back. Nothing else can clear or
        // keep the id, so the finally always frees the console for the send that took it.
        var sendId = ++_lastToolSendId;
        _toolSendId = sendId;
        ApplyBusy();
        try
        {
            var result = await Task.Run(() => ToolExecutor.Execute(tool, args)).ConfigureAwait(true);
            if (_toolSendId == sendId)
            {
                var rawText = string.Join("\n", result.Content.Where(c => !IsToolImage(c)).Select(c => c.Text));
                var display = ToolsConsoleFeedback.Classify(tool, result.IsError, rawText);
                AppendToolsResult(result, display);
                if (!_chatTab)
                    ApplyToolsBanner(display);
            }
            // A command that finished after Cancel still changed the project; the editor shows that either way.
            if (IsMutationTool(tool))
                ToolsMutated?.Invoke(this, EventArgs.Empty);
        }
        catch (Exception ex)
        {
            if (_toolSendId != sendId)
                return;
            var errDisplay = ToolsConsoleFeedback.Classify(tool, isError: true, ex.Message);
            AppendToolsFeedback(errDisplay.BubbleText, errDisplay.Severity);
            if (!_chatTab)
                ApplyToolsBanner(errDisplay);
        }
        finally
        {
            if (_toolSendId == sendId)
            {
                _toolSendId = 0;
                ApplyBusy();
            }
        }
    }

    /// <summary>The chat side's busy state: a chat send, Run, Discard, or a hosted turn the controller is running.</summary>
    private void SetBusy(bool busy)
    {
        _chatBusy = busy;
        ApplyBusy();
    }

    private void ApplyBusy()
    {
        var busy = Busy;
        SendButton.Content = busy ? "Cancel" : "Send";
        ApplyTabChrome();
        ToolTipService.SetToolTip(
            SendButton,
            busy ? "Stop waiting for this request" : (_chatTab ? "Send chat message" : "Send tool command"));
        if (busy)
            ArmBusyOverlay();
        else
            HideBusyOverlay();
        RenderPendingTurn();
    }

    private void ArmBusyOverlay()
    {
        _busyDelay ??= DispatcherQueue.CreateTimer();
        _busyDelay.Interval = TimeSpan.FromMilliseconds(BusyOverlayDelayMs);
        _busyDelay.IsRepeating = false;
        _busyDelay.Tick -= OnBusyDelayTick;
        _busyDelay.Tick += OnBusyDelayTick;
        _busyDelay.Start();
    }

    private void OnBusyDelayTick(Microsoft.UI.Dispatching.DispatcherQueueTimer sender, object args)
    {
        if (!Busy || (_chatTab && _chat.ReplyStreaming))
            return;
        ChatBusyLabel.Text = _chatTab ? "Waiting…" : "Running tool…";
        ChatBusyOverlay.Visibility = Visibility.Visible;
        ChatBusyRing.IsActive = true;
    }

    private void HideBusyOverlay()
    {
        _busyDelay?.Stop();
        ChatBusyOverlay.Visibility = Visibility.Collapsed;
        ChatBusyRing.IsActive = false;
    }

    private void UpdateEmptyChat()
    {
        if (EmptyChatState is null)
            return;
        var show = _chatTab && _chat.IsConfigured && !_chatBusy && ChatHost.Children.Count == 0;
        EmptyChatState.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
    }

    private static bool IsMutationTool(string name)
    {
        return name is not (
            "get_timeline" or "get_projects" or "get_project" or "list_tools" or
            "inspect_timeline" or "help");
    }

    private static (string Tool, JsonObject Args) ParseCommand(string text)
    {
        if (text.Equals("undo", StringComparison.OrdinalIgnoreCase))
            return ("undo", []);
        if (text.Equals("redo", StringComparison.OrdinalIgnoreCase))
            return ("redo", []);

        if (text.StartsWith("tool ", StringComparison.OrdinalIgnoreCase))
        {
            var rest = text[5..].Trim();
            var space = rest.IndexOfAny([' ', '\t', '\n']);
            if (space < 0) return (rest, []);
            var name = rest[..space];
            var json = rest[(space + 1)..].Trim();
            var node = string.IsNullOrEmpty(json) ? [] : JsonNode.Parse(json) as JsonObject ?? [];
            return (name, node);
        }

        var brace = text.IndexOf('{');
        if (brace > 0)
        {
            var name = text[..brace].Trim();
            var json = text[brace..];
            var node = JsonNode.Parse(json) as JsonObject ?? [];
            return (name, node);
        }

        return (text.Split(' ', 2)[0], []);
    }

    private void RenderChat()
    {
        ChatHost.Children.Clear();
        var snapshot = _chat.Session;
        var skillReads = new HashSet<string>(StringComparer.Ordinal);
        var loaderCalls = new HashSet<string>(StringComparer.Ordinal);
        foreach (var message in snapshot.Messages)
        {
            if (message.Role == AgentMessageRole.system)
                continue;
            // The user's attachments, as thumbnails in their own bubble above the message's text.
            if (message.Role == AgentMessageRole.user && message.Images is { Count: > 0 } pictures)
                AppendBubble(ChatHost, SentImages(pictures), user: true, error: false);
            foreach (var block in message.Blocks)
            {
                if (block.Kind == AgentContentBlock.KindText && !string.IsNullOrEmpty(block.Text))
                {
                    AppendChatBubble(
                        ChatHost,
                        block.Text,
                        user: message.Role == AgentMessageRole.user,
                        error: false,
                        receipt: false);
                }
                else if (block.Kind == AgentContentBlock.KindToolUse && block.Name == HostedToolGroups.Loader)
                {
                    // Loading tool schemas changes nothing; one quiet receipt names what was loaded.
                    if (block.Id is { } loaderId) loaderCalls.Add(loaderId);
                    var groups = HostedToolGroups.RequestedGroups(block.Input);
                    AppendChatBubble(ChatHost, "Loading tools: " + (groups.Count > 0 ? string.Join(", ", groups) : "none named"),
                        user: false, error: false, receipt: true);
                }
                else if (block.Kind == AgentContentBlock.KindToolResult && block.IsError != true
                    && block.ToolUseId is { } loadedId && loaderCalls.Contains(loadedId))
                {
                    continue;
                }
                else if (block.Kind == AgentContentBlock.KindToolUse)
                {
                    // A skill the agent reads is named, so the user sees which playbook it follows.
                    var skill = block.Name == SkillIndex.Tool ? SkillId(block.Input) : null;
                    if (skill is not null && block.Id is { } useId)
                        skillReads.Add(useId);
                    AppendChatBubble(
                        ChatHost,
                        skill is not null ? "Reading skill " + skill : "tool " + (block.Name ?? ""),
                        user: false,
                        error: false,
                        receipt: true);
                }
                else if (block.Kind == AgentContentBlock.KindToolResult)
                {
                    var text = block.Content?.FirstOrDefault(c => c.Kind == AgentToolResultBlock.KindText)?.Text ?? "";
                    if (block.IsError != true && block.ToolUseId is { } resultId && skillReads.Contains(resultId))
                        text = "skill loaded";
                    if (text.Length > 280)
                        text = text[..280] + "…";
                    AppendChatBubble(
                        ChatHost,
                        (block.IsError == true ? "tool error: " : "tool result: ") + text,
                        user: false,
                        error: block.IsError == true,
                        receipt: true);
                }
            }
        }

        _ = DispatcherQueue.TryEnqueue(() => ChatScroll.ChangeView(null, ChatScroll.ScrollableHeight, null));
        UpdateEmptyChat();
    }

    private static string? SkillId(string? input)
    {
        try
        {
            return JsonNode.Parse(string.IsNullOrWhiteSpace(input) ? "{}" : input)?["id"] is JsonValue value
                && value.TryGetValue<string>(out var id) && SkillDocument.IsValidName(id) ? id : null;
        }
        catch (Exception ex) when (ex is System.Text.Json.JsonException or ArgumentException or InvalidOperationException)
        {
            return null;
        }
    }

    private void ShowChatError(string text)
    {
        if (string.Equals(text, "Cancelled.", StringComparison.Ordinal))
        {
            ChatErrorBar.IsOpen = false;
            return;
        }

        ChatErrorBar.Title = "Request failed";
        var cause = text.Length > 280 ? text[..280] + "…" : text;
        // A hosted cause is already the user's message (HostedApiErrors); the old suffix was a developer note.
        ChatErrorBar.Message = _chatTab
            ? cause + (_chat.UsesHosted || cause.Contains("image", StringComparison.OrdinalIgnoreCase) ? "" : " Open Settings → AI Chat to verify the key and endpoint.")
            : cause + " Try help, or check the tool name and JSON arguments.";
        ChatErrorBar.IsOpen = true;
    }

    private void ApplyToolsBanner(ToolsResultDisplay display)
    {
        if (!display.ShowBanner)
        {
            ChatErrorBar.IsOpen = false;
            return;
        }
        ChatErrorBar.Severity = InfoBarSeverity.Error;
        ChatErrorBar.Title = display.BannerTitle ?? ToolsConsoleFeedback.ToolErrorTitle;
        ChatErrorBar.Message = display.BannerMessage ?? display.BubbleText;
        ChatErrorBar.IsOpen = true;
    }

    private void AppendToolsUser(string text) => AppendChatBubble(ToolsHost, text, user: true, error: false, receipt: false);
    private void AppendToolsAssistant(string text, bool error = false) =>
        AppendChatBubble(ToolsHost, text, user: false, error: error, receipt: false);
    private void AppendToolsFeedback(string text, ToolsResultSeverity severity) =>
        AppendToolsStyledBubble(BubbleText(text, user: false, error: severity != ToolsResultSeverity.Success, receipt: false), severity);
    private void AppendToolsSystem(string text) =>
        AppendChatBubble(ToolsHost, text, user: false, error: false, receipt: false);

    private const double BubbleMaxWidth = 320;

    // Decoded sent-image thumbnails, reused across renders: a streamed reply re-renders the chat every 100 ms.
    private readonly Dictionary<(string, int), BitmapImage> _sentThumbnails = [];

    private async Task LoadSentThumbnailAsync(Image target, string? base64, int decodeWidth)
    {
        if (string.IsNullOrEmpty(base64)) return;
        if (_sentThumbnails.TryGetValue((base64, decodeWidth), out var cached))
        {
            target.Source = cached;
            return;
        }
        await LoadThumbnailAsync(target, base64, decodeWidth);
        if (target.Source is BitmapImage decoded)
        {
            if (_sentThumbnails.Count >= 48) _sentThumbnails.Clear();
            _sentThumbnails[(base64, decodeWidth)] = decoded;
        }
    }

    private static (double Width, double Height) FitSentImageBox(int imageWidth, int imageHeight, double maxWidth)
    {
        if (imageWidth <= 0 || imageHeight <= 0)
            return (maxWidth, maxWidth);
        var scale = Math.Min(1.0, Math.Min(maxWidth / imageWidth, (2 * maxWidth) / imageHeight));
        return (Math.Max(1, Math.Round(imageWidth * scale)), Math.Max(1, Math.Round(imageHeight * scale)));
    }

    /// <summary>A sent message's images, two to a row, each no wider than half the bubble.</summary>
    private UIElement SentImages(IReadOnlyList<AgentImageAttachment> images)
    {
        var grid = new Grid { ColumnSpacing = AppTheme.Spacing.Sm, RowSpacing = AppTheme.Spacing.Sm };
        var columns = Math.Min(2, images.Count);
        for (var c = 0; c < columns; c++) grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var width = Math.Floor((ToolImageMaxWidth - (columns - 1) * AppTheme.Spacing.Sm) / columns);
        for (var i = 0; i < images.Count; i++)
        {
            if (i % columns == 0) grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            var image = images[i];
            // The box is sized from the stored dimensions before the pixels decode, so the transcript never shifts under the
            // reader; a chat file is untrusted, so a size that makes no sense gets a square box instead.
            var (boxWidth, boxHeight) = FitSentImageBox(image.Width, image.Height, width);
            var picture = new Image
            {
                Stretch = Stretch.Uniform,
                Width = boxWidth,
                Height = boxHeight,
                HorizontalAlignment = HorizontalAlignment.Left,
            };
            var name = string.IsNullOrWhiteSpace(image.Name) ? $"Image {i + 1}" : image.Name;
            AutomationProperties.SetName(picture, $"Attached {name}, {image.Width} by {image.Height}");
            ToolTipService.SetToolTip(picture, $"{name} · {image.Width}×{image.Height}");
            _ = LoadSentThumbnailAsync(picture, image.Base64, (int)Math.Round(boxWidth));
            Grid.SetRow(picture, i / columns);
            Grid.SetColumn(picture, i % columns);
            grid.Children.Add(picture);
        }
        // Downscale uniformly when the docked Agent panel is narrower than BubbleMaxWidth so images never clip on the right.
        return new Viewbox
        {
            Stretch = Stretch.Uniform,
            StretchDirection = StretchDirection.DownOnly,
            HorizontalAlignment = HorizontalAlignment.Left,
            Child = grid,
        };
    }

    private void AppendChatBubble(Panel host, string text, bool user, bool error, bool receipt)
        => AppendBubble(host, BubbleText(text, user, error, receipt), user, error);

    private void AppendBubble(Panel host, UIElement content, bool user, bool error)
    {
        var bg = error
            ? AppTheme.Status.ErrorBrush
            : user
                ? AppTheme.Background.ProminentBrush
                : AppTheme.Background.RaisedBrush;

        var border = new Border
        {
            Background = bg,
            CornerRadius = new CornerRadius(AppTheme.Radius.Sm),
            Padding = AppTheme.Padding.MdSmMd,
            HorizontalAlignment = user ? HorizontalAlignment.Right : HorizontalAlignment.Left,
            MaxWidth = BubbleMaxWidth,
            Child = content,
        };
        host.Children.Add(border);
        if (ReferenceEquals(host, ToolsHost))
            ScrollToolsToEnd();
    }

    private static TextBlock BubbleText(string text, bool user, bool error, bool receipt) => new()
    {
        Text = text,
        TextWrapping = TextWrapping.Wrap,
        FontSize = receipt ? AppTheme.FontSize.Sm : AppTheme.FontSize.SmMd,
        Foreground = error
            ? AppTheme.Text.PrimaryBrush
            : receipt
                ? AppTheme.Text.TertiaryBrush
                : AppTheme.Text.SecondaryBrush,
        FontFamily = new FontFamily(receipt || !user ? "Consolas" : "Segoe UI"),
        IsTextSelectionEnabled = true,
    };

    private void AppendToolsStyledBubble(UIElement content, ToolsResultSeverity severity)
    {
        var (bg, stroke) = severity switch
        {
            ToolsResultSeverity.Notice => (AppTheme.Accent.SelectedBrush, AppTheme.Accent.BrandBrush),
            ToolsResultSeverity.Error => (AppTheme.Status.ErrorFillBrush, AppTheme.Status.ErrorBrush),
            _ => (AppTheme.Background.RaisedBrush, (Brush?)null),
        };

        var border = new Border
        {
            Background = bg,
            BorderBrush = stroke,
            BorderThickness = stroke is not null ? new Thickness(1) : new Thickness(0),
            CornerRadius = new CornerRadius(AppTheme.Radius.Sm),
            Padding = AppTheme.Padding.MdSmMd,
            HorizontalAlignment = HorizontalAlignment.Left,
            MaxWidth = BubbleMaxWidth,
            Child = content,
        };
        ToolsHost.Children.Add(border);
        ScrollToolsToEnd();
    }

    private void ScrollToolsToEnd()
        => _ = DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
        {
            ToolsScroll.UpdateLayout();
            ToolsScroll.ChangeView(null, ToolsScroll.ScrollableHeight, null);
        });

    private static bool IsToolImage(TextContent block) => string.Equals(block.Type, "image", StringComparison.Ordinal);

    /// <summary>
    /// One Tools result, its blocks in order. Text reads cleanly by severity (normal, calm guard notice,
    /// or real command error); each image block (inspect_timeline, inspect_media) shows inline.
    /// </summary>
    private void AppendToolsResult(ToolCallResult result, ToolsResultDisplay display)
    {
        var highlightText = display.Severity != ToolsResultSeverity.Success;
        if (!result.Content.Any(IsToolImage))
        {
            AppendToolsFeedback(display.BubbleText, display.Severity);
            return;
        }

        var stack = new StackPanel { Spacing = AppTheme.Spacing.Sm };
        var text = new List<string?>();
        var images = 0;
        foreach (var block in result.Content)
        {
            if (!IsToolImage(block))
            {
                text.Add(block.Text);
                continue;
            }
            FlushText();
            stack.Children.Add(ToolImage(block, ++images, highlightText));
        }
        FlushText();
        AppendToolsStyledBubble(stack, display.Severity);

        void FlushText()
        {
            if (text.Count == 0)
                return;
            var joined = string.Join("\n", text);
            text.Clear();
            if (joined.Length > 0)
                stack.Children.Add(BubbleText(joined, user: false, highlightText, receipt: false));
        }
    }

    // The bubble's content width: an image never widens the bubble past what a text result would take.
    private static readonly double ToolImageMaxWidth =
        BubbleMaxWidth - AppTheme.Padding.MdSmMd.Left - AppTheme.Padding.MdSmMd.Right;

    private FrameworkElement ToolImage(TextContent block, int number, bool error)
    {
        var slot = new Grid();
        var image = new Image { Stretch = Stretch.Uniform, HorizontalAlignment = HorizontalAlignment.Left };
        AutomationProperties.SetName(image, $"Tool image {number}");
        slot.Children.Add(image);
        _ = LoadToolImageAsync(slot, image, block.Data, number, error);
        return slot;
    }

    private async Task LoadToolImageAsync(Grid slot, Image image, string? base64, int number, bool error)
    {
        try
        {
            var bytes = Convert.FromBase64String(base64 ?? "");
            if (bytes.Length == 0)
                throw new FormatException("The image block carries no data.");
            var width = Math.Max(1, Math.Min(ToolImageMaxWidth, PngWidth(bytes) ?? ToolImageMaxWidth));
            var bitmap = new BitmapImage
            {
                DecodePixelType = DecodePixelType.Logical,
                DecodePixelWidth = (int)Math.Round(width),
            };
            using (var stream = new Windows.Storage.Streams.InMemoryRandomAccessStream())
            {
                using (var writer = new Windows.Storage.Streams.DataWriter(stream.GetOutputStreamAt(0)))
                {
                    writer.WriteBytes(bytes);
                    await writer.StoreAsync();
                    await writer.FlushAsync();
                    writer.DetachStream();
                }
                stream.Seek(0);
                await bitmap.SetSourceAsync(stream);
            }
            image.ImageFailed += (_, _) => ShowToolImageError(slot, number, error);
            image.MaxWidth = width;
            image.Source = bitmap;
            ScrollToolsToEnd();
        }
        catch (Exception)
        {
            // Bad base64, bytes that are not an image, or a codec failure: the same designed line for each.
            ShowToolImageError(slot, number, error);
        }
    }

    private static void ShowToolImageError(Grid slot, int number, bool error)
    {
        var line = new TextBlock
        {
            Text = $"Tool image {number} could not be shown: Temno could not decode it.",
            FontSize = AppTheme.FontSize.Sm,
            // Inside an error bubble the red ground already says it; the line keeps the bubble's text colour.
            Foreground = error ? AppTheme.Text.PrimaryBrush : AppTheme.Status.ErrorBrush,
            TextWrapping = TextWrapping.Wrap,
        };
        AutomationProperties.SetName(line, line.Text);
        slot.Children.Clear();
        slot.Children.Add(line);
    }

    // The width a PNG declares in its header, so a small image is not stretched past its own pixels.
    private static double? PngWidth(byte[] png)
    {
        ReadOnlySpan<byte> signature = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];
        if (png.Length < 24 || !png.AsSpan(0, 8).SequenceEqual(signature))
            return null;
        var width = System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(png.AsSpan(16, 4));
        return width is > 0 and <= 100_000 ? width : null;
    }

    private void RenderHostedBar()
    {
        if (HostedChatBar is null)
            return;
        // An open list is mid-interaction. Clearing its items or moving its selection then —
        // a session update landing while the user holds it open — fails WinUI fast with 0x8000FFFF.
        // Skip the render and run it once the list closes.
        if (HostedModelBox.IsDropDownOpen || HostedEffortBox.IsDropDownOpen || ByokModelBox.IsDropDownOpen || ByokEffortBox.IsDropDownOpen)
        {
            _hostedRenderDeferred = true;
            return;
        }

        var show = _chatTab && _chat.UsesHosted && _chat.IsConfigured;
        HostedChatBar.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        if (!show)
            return;

        var editable = !_chat.IsBusy && !_chat.HasPendingHostedTurn;
        HostedModelBox.IsEnabled = editable;
        HostedEffortBox.IsEnabled = editable;

        _syncingHosted = true;
        try
        {
            var profile = _chat.SelectedProfile();
            // Each creator's name heads its models; a header row is never selectable.
            var models = new List<HostedPickerEntry>();
            foreach (var (creator, group) in HostedModelNames.Grouped(_chat.Catalog?.Models ?? []))
            {
                models.Add(new(null, creator, Header: true));
                models.AddRange(group.Select(model => new HostedPickerEntry(
                    model.Id,
                    HostedModelNames.Label(model),
                    MarkKey: HostedModelNames.AuthorFor(model))));
            }
            var rowTemplate = (DataTemplate)Resources["HostedModelRowTemplate"];
            SyncHostedItems(HostedModelBox, models, profile?.Id, StringComparison.Ordinal, rowTemplate, dense: true);

            if (profile is not null)
            {
                var efforts = profile.Efforts
                    .Select(effort => new HostedPickerEntry(effort, AgentChatController.EffortLabel(effort)))
                    .ToList();
                // A saved effort this model lacks (Kimi has no Medium) shows the one Send will use instead; a new
                // project's first chat shows the Settings effort, else High.
                SyncHostedItems(HostedEffortBox, efforts, _chat.EffortFor(profile), StringComparison.OrdinalIgnoreCase);

                HostedReasoningSwitch.IsOn = profile.OffEfforts.Length == 0
                    || (_chat.Session.Hosted?.ReasoningEnabled ?? true);
                HostedReasoningSwitch.IsEnabled = editable && profile.OffEfforts.Length > 0;
            }
            // A switch locked On says nothing. Show it only for a model whose OpenRouter listing lets reasoning turn off.
            HostedReasoningRow.Visibility = profile is { OffEfforts.Length: > 0 } ? Visibility.Visible : Visibility.Collapsed;

            UpdateHostedEstimate();
            HostedChargeText.Text = !string.IsNullOrWhiteSpace(_chat.HostedStatus)
                ? _chat.HostedStatus
                : _chat.LastChargeCredits is { } charge
                    ? $"Last settled charge {charge} credits."
                    : "Unused credits return when a request finishes. Cancel can still charge credits already used.";
        }
        finally
        {
            _syncingHosted = false;
        }
    }

    // No cap to type. The composer shows the likely charge for the draft and the balance; the quote
    // then states what it holds, and settlement what it returned.
    private void UpdateHostedEstimate()
    {
        if (HostedChatBar is null || HostedChatBar.Visibility != Visibility.Visible)
            return;
        if (!string.IsNullOrWhiteSpace(_chat.CatalogError))
        {
            HostedEstimateText.Text = _chat.CatalogError;
            return;
        }
        if (_chat.Catalog is { } catalog && catalog.BillingPolicy?.EstimatedHolds != true)
        {
            // Passive: nothing has been attempted. Send fetches the catalog again before refusing.
            HostedEstimateText.Text = "Hosted chat is unavailable until the service update finishes.";
            return;
        }
        var draft = LargeDraftPolicy.ComposeMessage(ChatDraft, _textAttachments);
        var estimate = (!string.IsNullOrWhiteSpace(draft) || _attachments.Count > 0)
            ? _chat.DraftEstimate(draft, _attachments)
            : null;
        HostedEstimateText.Text = HostedBalanceLine.Format(
            AccountSessionService.Current.Balance,
            AccountSessionService.Current.BalanceError,
            _chat.Session.Hosted,
            estimate);
    }

    private void InputBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (_chatTab)
        {
            PromoteLargeInlineDraftIfNeeded();
            UpdateHostedEstimate();
        }
    }

    private void HostedModel_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_syncingHosted)
            return;
        // A creator header carries no model. Should one ever be selected, put the chat's model back.
        if (HostedModelBox.SelectedItem is ComboBoxItem { Tag: null })
        {
            DispatcherQueue.TryEnqueue(RenderHostedBar);
            return;
        }
        CommitHostedChoices();
    }

    private void HostedEffort_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_syncingHosted)
            return;
        CommitHostedChoices();
    }

    private void HostedReasoning_Toggled(object sender, RoutedEventArgs e)
    {
        if (_syncingHosted)
            return;
        CommitHostedChoices();
    }

    private void CommitHostedChoices()
    {
        var model = (HostedModelBox.SelectedItem as ComboBoxItem)?.Tag as string;
        var effort = (HostedEffortBox.SelectedItem as ComboBoxItem)?.Tag as string;
        _chat.ApplyHostedChoices(model, effort, HostedReasoningSwitch.IsOn);
        // This runs inside a ComboBox's own SelectionChanged. Re-rendering here rebuilt that
        // ComboBox's items from inside the event and crashed the app (0x8000FFFF, reproduced by
        // picking a model or an effort). Render after the event has finished.
        DispatcherQueue.TryEnqueue(RenderHostedBar);
    }

    private void OnHostedDropDownClosed()
    {
        if (!_hostedRenderDeferred)
            return;
        _hostedRenderDeferred = false;
        DispatcherQueue.TryEnqueue(RenderHostedBar);
        DispatcherQueue.TryEnqueue(RenderByokBar);
    }

    /// <summary>
    /// The own-key bar, shown when chat runs on the user's key: the model (pick or type an ID) and the effort, saved
    /// to Settings as they change. The empty effort is the old rule, shown as the level it sends.
    /// </summary>
    private void RenderByokBar()
    {
        if (ByokChatBar is null)
            return;
        if (ByokModelBox.IsDropDownOpen || ByokEffortBox.IsDropDownOpen)
        {
            _hostedRenderDeferred = true;
            return;
        }
        var show = _chatTab && !_chat.UsesHosted && _chat.IsConfigured;
        ByokChatBar.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        if (!show)
            return;
        var choices = AgentChatController.ReadOwnKeyChoices();
        var editable = !_chat.IsBusy;
        ByokModelBox.IsEnabled = editable;
        ByokEffortBox.IsEnabled = editable;
        _syncingHosted = true;
        try
        {
            SyncHostedItems(ByokModelBox, choices.Models.Select(m => new HostedPickerEntry(m, m)).ToList(), choices.Model, StringComparison.Ordinal);
            if (!string.Equals(ByokModelBox.Text, choices.Model, StringComparison.Ordinal))
                ByokModelBox.Text = choices.Model;
            var sent = choices.OpenAiCompatible ? (choices.Effort.Length == 0 ? null : choices.Effort)
                : AgentEffort.Resolve(choices.Effort, choices.Model);
            var efforts = new List<HostedPickerEntry> { new(AgentEffort.ModelDefault, "Model default") };
            efforts.AddRange(choices.Efforts.Select(e => new HostedPickerEntry(e, AgentChatController.EffortLabel(e))));
            var selected = sent is null || sent == AgentEffort.ModelDefault ? AgentEffort.ModelDefault : sent;
            if (!efforts.Exists(e => e.Tag == selected))
                efforts.Add(new(selected, AgentChatController.EffortLabel(selected)));
            SyncHostedItems(ByokEffortBox, efforts, selected, StringComparison.OrdinalIgnoreCase);
            ByokStatusText.Text = choices.OpenAiCompatible
                ? $"Your OpenAI-compatible endpoint at {choices.Endpoint}. Replies stream; your provider bills your key."
                : "Your Anthropic key. Replies stream; Anthropic bills your key, and repeated context is cached.";
        }
        finally
        {
            _syncingHosted = false;
        }
    }

    private void ByokModel_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_syncingHosted || ByokModelBox.SelectedItem is not ComboBoxItem { Tag: string model })
            return;
        _chat.ApplyOwnKeyChoices(model, null);
        DispatcherQueue.TryEnqueue(RenderByokBar);
    }

    private void ByokModel_TextSubmitted(ComboBox sender, ComboBoxTextSubmittedEventArgs args)
    {
        if (_syncingHosted)
            return;
        var model = args.Text?.Trim() ?? "";
        if (model.Length == 0)
            return;
        args.Handled = true;
        _chat.ApplyOwnKeyChoices(model, null);
        DispatcherQueue.TryEnqueue(RenderByokBar);
    }

    private void ByokEffort_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_syncingHosted || ByokEffortBox.SelectedItem is not ComboBoxItem { Tag: string effort })
            return;
        _chat.ApplyOwnKeyChoices(null, effort);
        DispatcherQueue.TryEnqueue(RenderByokBar);
    }

    /// <summary>
    /// Brings <paramref name="box"/> to exactly <paramref name="entries"/> and the entry
    /// tagged <paramref name="selectedTag"/>, touching it only where it differs. The bar used to
    /// clear and refill both lists on every render — each session update, and each choice from
    /// inside its own SelectionChanged — replacing the very item being selected.
    /// </summary>
    private static void SyncHostedItems(
        ComboBox box,
        IReadOnlyList<HostedPickerEntry> entries,
        string? selectedTag,
        StringComparison comparison,
        DataTemplate? markRowTemplate = null,
        bool dense = false)
    {
        var same = box.Items.Count == entries.Count;
        for (var i = 0; same && i < entries.Count; i++)
        {
            var expectedMark = entries[i].MarkKey is null ? null : ProviderMarks.NormalizeKey(entries[i].MarkKey);
            same = box.Items[i] is ComboBoxItem item
                   && string.Equals(item.Tag as string, entries[i].Tag, StringComparison.Ordinal)
                   && (item.Tag is null) == entries[i].Header
                   && (entries[i].Header
                       ? string.Equals(AutomationProperties.GetName(item), entries[i].Label, StringComparison.Ordinal)
                       : markRowTemplate is not null && entries[i].MarkKey is not null
                           ? item.Content is ProviderMarkOption option
                             && string.Equals(option.Label, entries[i].Label, StringComparison.Ordinal)
                             && string.Equals(option.MarkKey, expectedMark, StringComparison.Ordinal)
                           : string.Equals(item.Content as string, entries[i].Label, StringComparison.Ordinal));
        }

        if (!same)
        {
            box.Items.Clear();
            var itemStyle = dense ? TemnoMenu.ComboItemStyle(dense: true) : null;
            foreach (var entry in entries)
            {
                if (entry.Header)
                {
                    box.Items.Add(TemnoMenu.ComboHeading(entry.Label, box.Items.Count == 0));
                    continue;
                }
                var item = new ComboBoxItem { Tag = entry.Tag };
                if (itemStyle is not null)
                    item.Style = itemStyle;
                if (markRowTemplate is not null && entry.MarkKey is not null)
                {
                    item.Content = new ProviderMarkOption(entry.Label, entry.MarkKey);
                    item.ContentTemplate = markRowTemplate;
                    AutomationProperties.SetName(item, entry.Label);
                }
                else
                {
                    item.Content = entry.Label;
                }
                box.Items.Add(item);
            }
        }

        ComboBoxItem? selected = null;
        foreach (ComboBoxItem item in box.Items)
        {
            if (item.Tag is string && string.Equals(item.Tag as string, selectedTag, comparison))
            {
                selected = item;
                break;
            }
        }

        if (!ReferenceEquals(box.SelectedItem, selected))
            box.SelectedItem = selected;
    }

    private sealed record HostedPickerEntry(string? Tag, string Label, bool Header = false, string? MarkKey = null);
}
