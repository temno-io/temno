using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Temno.App.Controls.Shared;
using Temno.App.Services;
using Temno.App.Theme;
using Temno.Core.Account;
using Temno.Core.Agent;
using Temno.Core.Ui;
using Temno.Environments;
using Temno.Core.IO;
using Temno.Core.Updates;
using Temno.Media.Cache;
using Temno.Media.Compositing;
using Temno.Media.Export;
using Temno.Media.Search;
using Windows.ApplicationModel.DataTransfer;

namespace Temno.App.Controls;

public sealed partial class SettingsControl : UserControl
{
    private const string DevCertCommand =
        @".\scripts\new-dev-cert.ps1 -Password 'dev-only-pw' -Trust";

    private const string BuildMsixCommand =
        @".\scripts\build-msix.ps1 -Environment development -CertificatePath '.\artifacts\dev-cert\temno-dev.pfx' -CertificatePassword 'dev-only-pw' -Clean";

    private string _tab = "account";
    private bool _updateBusy;
    // Telemetry has no backend and no switch here; Save keeps whatever value is already stored.
    private bool _telemetryEnabled;
    // The search engine settings have no controls here either; Save keeps the stored values.
    private bool _searchPreferOnnx = true;
    private string _searchOnnxModelPath = "";
    // The model and reasoning effort a new project's first chat starts on ("" = the default model, High). The
    // menu's models come from the Gateway's catalog and may not have loaded (signed out); the saved choice is then
    // shown by name.
    private string _hostedChoice = "";
    private string _hostedEffort = "";
    private IReadOnlyList<HostedAgentProfile>? _hostedModels;
    private CancellationTokenSource? _searchModelDownloadCts;
    private CancellationTokenSource? _diagnosticsProbeCts;
    private Microsoft.UI.Dispatching.DispatcherQueue? _diagnosticsDispatcher;
    private int _diagnosticsSubscribed;
    private int _diagnosticsRefreshPending;

    /// <summary>Raised when visual search model assets or index cache change so open editors can re-sync background indexing.</summary>
    public static event EventHandler? SearchSettingsChanged;

    /// <summary>The pane to show first; the chat gate passes "agent". opens Account.</summary>
    public string InitialTab { get; set; } = "account";
    private bool _loading = true;

    public SettingsControl()
    {
        InitializeComponent();
        Loaded += (_, _) =>
        {
            _diagnosticsDispatcher = DispatcherQueue;
            _loading = true;
            LoadFromDisk();
            SubscribeDiagnostics();
            ShowTab(InitialTab);
            _loading = false;
            _ = LoadHostedModelsAsync();
            _ = LoadCompositorSelectionAsync();
        };
        Unloaded += (_, _) =>
        {
            // WinUI 3 ContentDialog fires a transient Unloaded on its content shortly after Loaded
            // while the dialog is still open (IsLoaded remains true). Only tear down subscriptions
            // and cancel background work once the control has genuinely left the visual tree.
            if (IsLoaded)
                return;

            UnsubscribeDiagnostics();
            if (_diagnosticsProbeCts is { } probeCts)
            {
                _diagnosticsProbeCts = null;
                try { probeCts.Cancel(); } catch (ObjectDisposedException) { }
                probeCts.Dispose();
            }
            if (_searchModelDownloadCts is { } cts)
            {
                try { cts.Cancel(); } catch (ObjectDisposedException) { }
            }
        };
    }

    public void Save()
    {
        SettingsPrefsMapper.Save(ReadDraft());
    }

    /// <summary>A skill edit that closing would lose. Skills save on their own Save, not the dialog's.</summary>
    public bool HasUnsavedWork => SkillsPane.HasUnsavedWork;

    public void ShowUnsavedWarning()
    {
        ShowTab("skills");
        SkillsPane.ShowUnsavedWarning();
    }

    private void LoadFromDisk()
    {
        var draft = SettingsPrefsMapper.FromPreferences(UserPreferences.Load());
        // Both providers' fields are kept; the boxes show the chosen provider's.
        _ownKey = new OwnKeyFields(draft.AgentBaseUrl, draft.AgentApiKey, draft.AgentModel,
            draft.AgentOpenAiBaseUrl, draft.AgentOpenAiApiKey, draft.AgentOpenAiModel);
        _effort = draft.AgentEffort;
        _loadingProvider = true;
        AgentProviderBox.SelectedIndex = string.Equals(draft.AgentProvider, AgentPrefs.OpenAiProvider, StringComparison.OrdinalIgnoreCase) ? 1 : 0;
        _loadingProvider = false;
        ShowProviderFields();
        _hostedChoice = draft.AgentNewChatModel;
        _hostedEffort = draft.AgentNewChatEffort;
        RenderDefaultModel();
        GenerationBaseUrlBox.Text = draft.GenerationBaseUrl;
        GenerationApiKeyBox.Password = draft.GenerationApiKey;
        _telemetryEnabled = draft.TelemetryEnabled;
        _searchPreferOnnx = draft.PreferOnnx;
        _searchOnnxModelPath = draft.OnnxModelPath;
        BackgroundIndexingSwitch.IsOn = draft.BackgroundIndexingEnabled;
        SearchIndexStatusText.Visibility = Visibility.Collapsed;
        VisualSearchModelMessageText.Visibility = Visibility.Collapsed;
        RefreshSearchIndex();
        UpdateFeedUrlBox.Text = draft.UpdateFeedUrl;
        // Production reads its compiled feed (download.temno.io), so the field is a development tool.
        UpdateFeedPanel.Visibility = HostedEndpoints.BuildEnvironment == TemnoEnvironment.Development
            ? Visibility.Visible
            : Visibility.Collapsed;
        // A build from source installs no package, so the sideload signing sentence has nothing to describe.
        var honesty = AppUpdateService.InstallsPackages
            ? UpdateChannelCopy.SideloadHonestyFor(HostedEndpoints.BuildEnvironment)
            : "";
        UpdateHonestyText.Text = honesty;
        UpdateHonestyText.Visibility = string.IsNullOrEmpty(honesty) ? Visibility.Collapsed : Visibility.Visible;
        if (HostedEndpoints.BuildEnvironment == TemnoEnvironment.Development)
            ToolTipService.SetToolTip(TabUpdates, "Update feed and checks. Empty uses this build's own feed");
        PreferHardwareEncodeSwitch.IsOn = draft.PreferHardwareEncode;
        PreferByokSwitch.IsOn = draft.AgentPreferByok;
        // The version the update check compares, so "Installed" and "You're up to date" agree.
        var version = AppUpdateService.InstalledVersion();
        CurrentVersionText.Text = "Installed version " + version.Split('+')[0];
        ToolTipService.SetToolTip(CurrentVersionText, version);
        var prefs = UserPreferences.Load();
        var ownKey = prefs.UsesOpenAiCompatibleChat
            ? OpenAiCompatibleAgentClient.FromPreferences(prefs).HasApiKey && prefs.ResolveOpenAiModel().Length > 0
            : !string.IsNullOrWhiteSpace(prefs.ResolveAgentApiKey());
        AgentStatusText.Text = !ownKey
            ? (HostedEndpoints.GatewayConfigured() && AccountSessionService.Current.IsSignedIn
                ? "Hosted chat is available while signed in."
                : "No chat model configured.")
            : "Chat model configured.";
        GenerationStatusText.Text =
            Temno.Mcp.ToolExecutor.IsGenerationConfigured() ? "Generation endpoint configured."
            : Temno.Mcp.ToolExecutor.IsGenerationEndpointMissing() ? Temno.Mcp.ToolExecutor.GenerationEndpointMissingMessage
            : "Generation is unavailable until a BYOK endpoint URL or a signed-in hosted gateway is configured.";
        ApplyUpdateResult(AppUpdateService.Current.LastResult);
        CacheStatusText.Text = "";
        // Never block the UI dispatcher on first open with a synchronous D3D11 + ffmpeg probe:
        // render immediately from cache if warm, otherwise show a non-blocking status while
        // LoadCompositorSelectionAsync completes in the background.
        if (CompositorFactory.TryDescribeSelectionCached(out var cachedCompositor))
            SetDiagnosticsText(CompositorStatusText, cachedCompositor);
        else
            SetDiagnosticsText(CompositorStatusText, "Checking graphics hardware\u2026");

        RefreshDiagnosticsActivity();
        CopyStatus.Visibility = Visibility.Collapsed;
        // The dev-certificate command and its password are a development-build affordance.
        // A production build exposes nothing certificate-related.
        DeveloperToolsExpander.Visibility = HostedEndpoints.BuildEnvironment == TemnoEnvironment.Development
            ? Visibility.Visible
            : Visibility.Collapsed;
    }

    private async Task LoadHostedModelsAsync()
    {
        var models = await AgentChatController.LoadCatalogModelsAsync();
        if (models is null || models.Count == 0)
            return;
        _hostedModels = models;
        RenderDefaultModel();
    }

    private async Task LoadCompositorSelectionAsync()
    {
        if (CompositorFactory.TryDescribeSelectionCached(out var cached))
        {
            if (IsLoaded)
                SetDiagnosticsText(CompositorStatusText, cached);
            return;
        }

        if (_diagnosticsProbeCts is { } previous)
        {
            try { previous.Cancel(); } catch (ObjectDisposedException) { }
            previous.Dispose();
        }

        var dispatcher = _diagnosticsDispatcher ?? DispatcherQueue;
        var cts = new CancellationTokenSource();
        _diagnosticsProbeCts = cts;
        string description;
        try
        {
            description = await CompositorFactory.DescribeSelectionAsync().ConfigureAwait(false);
        }
        catch
        {
            description = "CPU reference — Direct3D 11 hardware device unavailable";
        }

        // Always marshal explicitly via DispatcherQueue rather than relying on
        // SynchronizationContext.Current across WinRT ContentDialog Loaded callbacks.
        void ApplyResult()
        {
            var current = ReferenceEquals(_diagnosticsProbeCts, cts);
            var canceled = false;
            try { canceled = cts.IsCancellationRequested; } catch (ObjectDisposedException) { canceled = true; }
            if (current)
            {
                _diagnosticsProbeCts = null;
                cts.Dispose();
            }
            if (!IsLoaded || canceled || !current)
                return;
            SetDiagnosticsText(CompositorStatusText, description);
            RefreshDiagnosticsActivity();
        }

        if (dispatcher is not null && !dispatcher.TryEnqueue(ApplyResult))
        {
            if (ReferenceEquals(_diagnosticsProbeCts, cts))
            {
                _diagnosticsProbeCts = null;
                cts.Dispose();
            }
        }
    }

    private void SubscribeDiagnostics()
    {
        if (Interlocked.Exchange(ref _diagnosticsSubscribed, 1) != 0) return;
        CompositorDiagnostics.ActivityChanged += OnDiagnosticsActivityChanged;
        CompositorDiagnostics.Transition += OnDiagnosticsTransition;
        ExportTransportDiagnostics.ActivityChanged += OnDiagnosticsActivityChanged;
        ExportTransportDiagnostics.Transition += OnDiagnosticsTransition;
    }

    private void UnsubscribeDiagnostics()
    {
        if (Interlocked.Exchange(ref _diagnosticsSubscribed, 0) == 0) return;
        CompositorDiagnostics.ActivityChanged -= OnDiagnosticsActivityChanged;
        CompositorDiagnostics.Transition -= OnDiagnosticsTransition;
        ExportTransportDiagnostics.ActivityChanged -= OnDiagnosticsActivityChanged;
        ExportTransportDiagnostics.Transition -= OnDiagnosticsTransition;
        Interlocked.Exchange(ref _diagnosticsRefreshPending, 0);
    }

    private void OnDiagnosticsActivityChanged() => ScheduleDiagnosticsRefresh();

    private void OnDiagnosticsTransition(string _) => ScheduleDiagnosticsRefresh();

    private void ScheduleDiagnosticsRefresh()
    {
        if (Volatile.Read(ref _diagnosticsSubscribed) == 0) return;
        var dispatcher = _diagnosticsDispatcher;
        if (dispatcher is null) return;
        if (Interlocked.Exchange(ref _diagnosticsRefreshPending, 1) != 0)
            return;
        if (!dispatcher.TryEnqueue(ApplyDiagnosticsRefresh))
            Interlocked.Exchange(ref _diagnosticsRefreshPending, 0);
    }

    private void ApplyDiagnosticsRefresh()
    {
        Interlocked.Exchange(ref _diagnosticsRefreshPending, 0);
        if (!IsLoaded) return;
        RefreshDiagnosticsActivity();
    }

    private void RefreshDiagnosticsActivity()
    {
        if (CompositorFactory.TryDescribeSelectionCached(out var cached))
            SetDiagnosticsText(CompositorStatusText, cached);
        SetDiagnosticsText(CompositorActivityText, CompositorDiagnostics.Summary);
        SetDiagnosticsText(TransportStatusText, ExportTransportDiagnostics.DescribeSelection());
        SetDiagnosticsText(TransportActivityText, ExportTransportDiagnostics.Summary);
    }

    private static void SetDiagnosticsText(TextBlock target, string text)
    {
        target.Text = text;
        AutomationProperties.SetName(target, text);
    }

    // The default model's ID: the one new projects start on with nothing chosen, from the loaded catalog or, before it
    // loads, the build's own default.
    private string HostedDefaultId() =>
        _hostedModels is { Count: > 0 } models
            ? HostedModelNames.DefaultFor(models.Where(m => m.Qualified))?.Id ?? HostedModelNames.DefaultModelId
            : HostedModelNames.DefaultModelId;

    private sealed record DefaultPick(string ModelId, string Effort);

    // The button names the model and effort new projects start on. Its menu lists the qualified models under their
    // creator, the default one marked "(default)", and each model opens a submenu of its reasoning levels (a
    // MenuFlyoutSubItem opens on hover, on click and on the right arrow). A saved model the Gateway cannot serve is named
    // as not available; with no catalog the menu is the default and the saved choice by name.
    private void RenderDefaultModel()
    {
        var defaultId = HostedDefaultId();
        var state = HostedModelNames.ChoiceState(_hostedModels, _hostedChoice);
        var profile = _hostedModels is { Count: > 0 } models
            ? HostedModelNames.ForChoice(models.Where(m => m.Qualified), _hostedChoice)
            : null;
        var effort = profile is null
            ? (_hostedEffort.Length > 0 ? _hostedEffort : "high")
            : HostedModelNames.EffortFor(profile, null, chatNamesModel: false, _hostedEffort);

        string text;
        string markKey;
        if (state == HostedChoiceState.NotAvailable)
        {
            text = HostedModelNames.LabelFor(_hostedChoice) + " (not available)";
            markKey = HostedModelNames.AuthorFor(_hostedChoice);
        }
        else
        {
            var label = profile is not null ? HostedModelNames.Label(profile) : HostedModelNames.LabelFor(_hostedChoice.Length > 0 ? _hostedChoice : defaultId);
            markKey = profile is not null
                ? HostedModelNames.AuthorFor(profile)
                : HostedModelNames.AuthorFor(_hostedChoice.Length > 0 ? _hostedChoice : defaultId);
            text = $"{label} · {AgentChatController.EffortLabel(effort)}";
            // The default is a model at a level, so "(default)" follows the level, and only while nothing is chosen.
            if (_hostedChoice.Length == 0 && _hostedEffort.Length == 0)
                text = HostedModelNames.WithDefaultMark(text);
        }
        AgentDefaultModelButton.Content = ProviderMarks.CreateLabelContent(text, markKey);
        AutomationProperties.SetHelpText(AgentDefaultModelButton, text);
        AgentDefaultModelButton.Flyout = BuildDefaultModelMenu(state, profile, effort, defaultId);

        var fallback = HostedModelNames.LabelFor(profile?.Id ?? defaultId);
        var note = state == HostedChoiceState.NotAvailable
            ? $"{HostedModelNames.LabelFor(_hostedChoice)} is not available right now, so new projects use {fallback}."
            : "Used for new projects. Existing projects keep their last model and effort.";
        AgentHostedModelNote.Text = note;
        AutomationProperties.SetName(AgentHostedModelNote, note);
    }

    private MenuFlyout BuildDefaultModelMenu(HostedChoiceState state, HostedAgentProfile? selected, string effort, string defaultId)
    {
        // Opens below the button, inside the Temno window, and no taller than the cap or the room under the button:
        // a long list scrolls instead of running off the screen.
        var menu = new MenuFlyout();
        WindowPopout.AttachMenu(menu, AgentDefaultModelButton, PopoutSide.Bottom, PopoutAlignment.Center, maxCap: AppTheme.ComponentSize.MenuMaxHeight);
        if (state == HostedChoiceState.NotAvailable)
        {
            menu.Items.Add(NamedItem(new MenuFlyoutItem
            {
                Text = HostedModelNames.LabelFor(_hostedChoice) + " (not available)",
                Icon = ProviderMarks.CreateMenuIcon(HostedModelNames.AuthorFor(_hostedChoice)),
                IsEnabled = false,
                Style = TemnoMenu.BrandItemStyle(),
            }));
            menu.Items.Add(new MenuFlyoutSeparator());
        }

        if (_hostedModels is not { Count: > 0 } models)
        {
            // No catalog: the efforts are not known, so the default and the saved choice are plain entries.
            var plain = NamedItem(new MenuFlyoutItem
            {
                Text = HostedModelNames.WithDefaultMark(HostedModelNames.LabelFor(defaultId)),
                Icon = ProviderMarks.CreateMenuIcon(HostedModelNames.AuthorFor(defaultId)),
                Tag = new DefaultPick("", ""),
                Style = TemnoMenu.BrandItemStyle(),
            });
            plain.Click += DefaultModelPlain_Click;
            menu.Items.Add(plain);
            if (_hostedChoice.Length > 0 && state == HostedChoiceState.CatalogUnknown)
            {
                var saved = NamedItem(new MenuFlyoutItem
                {
                    Text = HostedModelNames.LabelFor(_hostedChoice),
                    Icon = ProviderMarks.CreateMenuIcon(HostedModelNames.AuthorFor(_hostedChoice)),
                    Tag = new DefaultPick(_hostedChoice, _hostedEffort),
                    Style = TemnoMenu.BrandItemStyle(),
                });
                saved.Click += DefaultModelPlain_Click;
                menu.Items.Add(saved);
            }
            return menu;
        }

        var first = true;
        foreach (var (creator, group) in HostedModelNames.Grouped(models.Where(m => m.Qualified)))
        {
            if (!first)
                menu.Items.Add(new MenuFlyoutSeparator());
            first = false;
            // A provider's name heads its models. The rows are the app's dense menu rows (TemnoMenu): this list is long.
            menu.Items.Add(TemnoMenu.HeadingItem(creator));
            foreach (var model in group)
            {
                var isDefault = string.Equals(model.Id, defaultId, StringComparison.Ordinal);
                var label = isDefault ? HostedModelNames.WithDefaultMark(HostedModelNames.Label(model)) : HostedModelNames.Label(model);
                var sub = new MenuFlyoutSubItem
                {
                    Text = label,
                    Icon = ProviderMarks.CreateMenuIcon(HostedModelNames.AuthorFor(model)),
                    Style = TemnoMenu.BrandSubItemStyle(),
                };
                AutomationProperties.SetName(sub, label);
                foreach (var level in model.Efforts)
                {
                    var item = new RadioMenuFlyoutItem
                    {
                        Text = AgentChatController.EffortLabel(level),
                        GroupName = "DefaultModelEffort",
                        IsChecked = state != HostedChoiceState.NotAvailable && selected is not null
                            && string.Equals(selected.Id, model.Id, StringComparison.Ordinal)
                            && string.Equals(effort, level, StringComparison.OrdinalIgnoreCase),
                        Tag = new DefaultPick(model.Id, level),
                        Style = TemnoMenu.RadioItemStyle(dense: true),
                    };
                    AutomationProperties.SetName(item, AgentChatController.EffortLabel(level));
                    item.Click += DefaultModelEffort_Click;
                    sub.Items.Add(item);
                }
                menu.Items.Add(sub);
            }
        }
        return menu;
    }

    private static MenuFlyoutItem NamedItem(MenuFlyoutItem item)
    {
        AutomationProperties.SetName(item, item.Text);
        return item;
    }

    // A model and a level of its own: choosing the default model at the level it starts at is saving nothing.
    private void DefaultModelEffort_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { Tag: DefaultPick pick } || _hostedModels?.FirstOrDefault(m => m.Id == pick.ModelId) is not { } model)
            return;
        _hostedChoice = string.Equals(pick.ModelId, HostedDefaultId(), StringComparison.Ordinal) ? "" : pick.ModelId;
        _hostedEffort = string.Equals(pick.Effort, HostedModelNames.StartingEffort(model), StringComparison.OrdinalIgnoreCase) ? "" : pick.Effort;
        // The menu is closing: rebuild it after the click has finished.
        DispatcherQueue.TryEnqueue(RenderDefaultModel);
    }

    private void DefaultModelPlain_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { Tag: DefaultPick pick })
            return;
        _hostedChoice = pick.ModelId;
        _hostedEffort = pick.Effort;
        DispatcherQueue.TryEnqueue(RenderDefaultModel);
    }

    // Each provider's endpoint, key and model, so switching the provider never loses the other's.
    private sealed record OwnKeyFields(string AnthropicUrl, string AnthropicKey, string AnthropicModel,
        string OpenAiUrl, string OpenAiKey, string OpenAiModel);
    private OwnKeyFields _ownKey = new(AgentPrefs.DefaultBaseUrl, "", AgentPrefs.DefaultModel, "", "", "");
    private string _effort = "";
    // The level the effort box was set to when it was filled, so a provider switch that only falls back (a level the other
    // provider lacks) never overwrites the user's choice.
    private string _effortShown = "";
    private bool _loadingProvider;
    private bool _showingOpenAi;

    private bool OpenAiSelected => (AgentProviderBox.SelectedItem as ComboBoxItem)?.Tag as string == AgentPrefs.OpenAiProvider;

    // Keeps what the boxes hold for the provider they show.
    private void CaptureProviderFields()
    {
        _ownKey = _showingOpenAi
            ? _ownKey with { OpenAiUrl = AgentBaseUrlBox.Text ?? "", OpenAiKey = AgentApiKeyBox.Password ?? "", OpenAiModel = AgentModelBox.Text ?? "" }
            : _ownKey with { AnthropicUrl = AgentBaseUrlBox.Text ?? "", AnthropicKey = AgentApiKeyBox.Password ?? "", AnthropicModel = AgentModelBox.Text ?? "" };
        if (AgentEffortBox.SelectedItem is ComboBoxItem { Tag: string effort } && effort != _effortShown)
            _effort = effort;
    }

    private void ShowProviderFields()
    {
        _showingOpenAi = OpenAiSelected;
        AgentBaseUrlBox.Text = _showingOpenAi ? _ownKey.OpenAiUrl : _ownKey.AnthropicUrl;
        AgentApiKeyBox.Password = _showingOpenAi ? _ownKey.OpenAiKey : _ownKey.AnthropicKey;
        AgentModelBox.Text = _showingOpenAi ? _ownKey.OpenAiModel : _ownKey.AnthropicModel;
        AgentBaseUrlBox.PlaceholderText = _showingOpenAi ? OpenAiCompatibleAgentClient.DefaultBaseUrl : AgentPrefs.DefaultBaseUrl;
        ToolTipService.SetToolTip(AgentBaseUrlBox, _showingOpenAi
            ? "The API root, such as https://api.openai.com/v1, https://openrouter.ai/api/v1 or http://localhost:1234/v1. TEMNO_OPENAI_BASE_URL overlays this when set."
            : "Anthropic-compatible base URL. TEMNO_ANTHROPIC_BASE_URL overlays this when set.");
        AgentModelLabel.Text = _showingOpenAi ? "Model (your OpenAI-compatible endpoint)" : "Model (your Anthropic key)";
        AgentModelBox.PlaceholderText = _showingOpenAi ? "Enter model ID, such as gpt-6.2-sol" : "Enter model ID";
        ToolTipService.SetToolTip(AgentModelBox, _showingOpenAi ? "TEMNO_OPENAI_MODEL overlays this when set." : "TEMNO_ANTHROPIC_MODEL overlays this when set.");
        ToolTipService.SetToolTip(AgentApiKeyBox, _showingOpenAi
            ? "TEMNO_OPENAI_API_KEY overlays this when set. A server on this PC usually needs none."
            : "ANTHROPIC_API_KEY and TEMNO_ANTHROPIC_API_KEY overlay this when set.");
        AgentEffortBox.Items.Clear();
        AgentEffortBox.Items.Add(new ComboBoxItem { Content = _showingOpenAi ? "Model default" : "Automatic (Low on the default model)", Tag = "" });
        if (!_showingOpenAi) AgentEffortBox.Items.Add(new ComboBoxItem { Content = "Model default", Tag = AgentEffort.ModelDefault });
        foreach (var level in _showingOpenAi ? AgentEffort.OpenAiLevels : AgentEffort.AnthropicLevels)
            AgentEffortBox.Items.Add(new ComboBoxItem { Content = AgentChatController.EffortLabel(level), Tag = level });
        var wanted = _showingOpenAi && _effort == AgentEffort.ModelDefault ? "" : _effort;
        AgentEffortBox.SelectedItem = AgentEffortBox.Items.OfType<ComboBoxItem>().FirstOrDefault(i => i.Tag as string == wanted)
            ?? AgentEffortBox.Items[0];
        _effortShown = (AgentEffortBox.SelectedItem as ComboBoxItem)?.Tag as string ?? "";
    }

    private void AgentProvider_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loadingProvider || AgentBaseUrlBox is null)
            return;
        CaptureProviderFields();
        ShowProviderFields();
    }

    private SettingsDraft ReadDraft()
    {
        CaptureProviderFields();
        return ReadDraftFields();
    }

    private SettingsDraft ReadDraftFields() => new()
    {
        AgentBaseUrl = _ownKey.AnthropicUrl,
        AgentApiKey = _ownKey.AnthropicKey,
        AgentModel = _ownKey.AnthropicModel,
        AgentProvider = OpenAiSelected ? AgentPrefs.OpenAiProvider : AgentPrefs.AnthropicProvider,
        AgentOpenAiBaseUrl = _ownKey.OpenAiUrl,
        AgentOpenAiApiKey = _ownKey.OpenAiKey,
        AgentOpenAiModel = _ownKey.OpenAiModel,
        AgentEffort = _effort,
        AgentNewChatModel = _hostedChoice,
        AgentNewChatEffort = _hostedEffort,
        GenerationBaseUrl = GenerationBaseUrlBox.Text ?? "",
        GenerationApiKey = GenerationApiKeyBox.Password ?? "",
        TelemetryEnabled = _telemetryEnabled,
        PreferOnnx = _searchPreferOnnx,
        OnnxModelPath = _searchOnnxModelPath,
        BackgroundIndexingEnabled = BackgroundIndexingSwitch.IsOn,
        UpdateFeedUrl = UpdateFeedUrlBox.Text ?? "",
        PreferHardwareEncode = PreferHardwareEncodeSwitch.IsOn,
        AgentPreferByok = PreferByokSwitch.IsOn,
    };

    private void Tab_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string id })
            ShowTab(id);
    }

    private static readonly string[] KnownTabs = ["account", "mcp", "agent", "skills", "generation", "search", "export", "privacy", "updates"];

    private void ShowTab(string id)
    {
        // T1 finding: an unknown id must land somewhere, not collapse every pane.
        _tab = Array.IndexOf(KnownTabs, id) >= 0 ? id : "account";
        PaneAccount.Visibility = Vis("account");
        PaneMcp.Visibility = Vis("mcp");
        PaneAgent.Visibility = Vis("agent");
        PaneSkills.Visibility = Vis("skills");
        PaneGeneration.Visibility = Vis("generation");
        PaneSearch.Visibility = Vis("search");
        PaneExport.Visibility = Vis("export");
        PanePrivacy.Visibility = Vis("privacy");
        PaneUpdates.Visibility = Vis("updates");
        StyleTab(TabAccount, "account");
        StyleTab(TabMcp, "mcp");
        StyleTab(TabAgent, "agent");
        StyleTab(TabSkills, "skills");
        if (_tab == "skills")
            SkillsPane.Refresh();
        StyleTab(TabGeneration, "generation");
        StyleTab(TabSearch, "search");
        if (_tab == "search")
            RefreshSearchIndex();
        StyleTab(TabExport, "export");
        if (_tab == "export")
            RefreshDiagnosticsActivity();
        StyleTab(TabPrivacy, "privacy");
        if (_tab == "privacy")
            EmailUpdatesSection.Refresh();
        StyleTab(TabUpdates, "updates");
    }

    private Visibility Vis(string id)
        => _tab == id ? Visibility.Visible : Visibility.Collapsed;

    private void StyleTab(Button button, string id)
    {
        var on = _tab == id;
        button.Foreground = on ? AppTheme.Accent.ReadableBrush : AppTheme.Text.SecondaryBrush;
        button.Background = on ? AppTheme.Accent.SelectedBrush : AppTheme.Background.SurfaceBrush;
    }

    private async void CheckNow_Click(object sender, RoutedEventArgs e)
    {
        if (_loading || _updateBusy)
            return;

        Save();
        SetUpdateBusy(true, "Checking…");
        try
        {
            var result = await AppUpdateService.Current.CheckAsync(force: true);
            ApplyUpdateResult(result);
        }
        finally
        {
            SetUpdateBusy(false);
        }
    }

    private const string InstallUpdateLabel = "Install update";
    private const string InstallUpdateTip =
        "Downloads a remote package, or installs a local one, then asks Windows to install it. Unsigned packages are refused.";
    private const string DownloadPageTip = "Opens temno.io in your browser";

    private async void InstallUpdate_Click(object sender, RoutedEventArgs e)
    {
        if (_loading || _updateBusy)
            return;

        // A copy that runs from a folder has nothing to install; the same button opens temno.io.
        if (AppUpdateService.Delivery == UpdateDelivery.DownloadsRelease)
        {
            AppUpdateService.OpenDownloadPage();
            return;
        }

        Save();
        UpdateInstallProgressBar.Apply(UpdateInstallProgress.Checking());
        SetUpdateBusy(true, installing: true);
        try
        {
            var progress = new Progress<UpdateInstallProgress>(UpdateInstallProgressBar.Apply);
            var outcome = await AppUpdateService.Current.DownloadAndInstallAsync(progress: progress);
            SetUpdateStatus(
                outcome.Message,
                outcome.Installed ? AppTheme.Status.SuccessBrush : AppTheme.Status.ErrorBrush);
            if (outcome.Installed)
                InstallUpdateButton.Visibility = Visibility.Collapsed;
        }
        finally
        {
            SetUpdateBusy(false);
        }
    }

    private void SetUpdateBusy(bool busy, string? status = null, bool installing = false)
    {
        _updateBusy = busy;
        CheckNowButton.IsEnabled = !busy;
        InstallUpdateButton.IsEnabled = !busy;
        var showSpinner = busy && !installing;
        UpdateProgress.IsActive = showSpinner;
        UpdateProgress.Visibility = showSpinner ? Visibility.Visible : Visibility.Collapsed;
        var showInstallBar = busy && installing;
        UpdateInstallProgressBar.Visibility = showInstallBar ? Visibility.Visible : Visibility.Collapsed;
        UpdateStatusText.Visibility = showInstallBar ? Visibility.Collapsed : Visibility.Visible;
        if (status is not null)
            SetUpdateStatus(status, AppTheme.Text.SecondaryBrush);
    }

    private void SetUpdateStatus(string text, Microsoft.UI.Xaml.Media.Brush foreground)
    {
        UpdateStatusText.Text = text;
        UpdateStatusText.Foreground = foreground;
        AutomationProperties.SetName(UpdateStatusText, text);
    }

    private void ApplyUpdateResult(UpdateCheckResult? result)
    {
        if (result is null)
        {
            SetUpdateStatus(
                string.IsNullOrWhiteSpace(UserPreferences.Load().ResolveUpdateFeedUrl())
                    ? UpdateChecker.UnconfiguredMessage
                    : "",
                AppTheme.Text.TertiaryBrush);
            InstallUpdateButton.Visibility = Visibility.Collapsed;
            return;
        }

        SetUpdateStatus(AppUpdateService.FormatStatus(result), result.Kind switch
        {
            UpdateCheckKind.Error => AppTheme.Status.ErrorBrush,
            UpdateCheckKind.UpdateAvailable => AppTheme.Accent.TimecodeBrush,
            UpdateCheckKind.Unconfigured => AppTheme.Text.TertiaryBrush,
            _ => AppTheme.Status.SuccessBrush,
        });
        var opensDownloadPage = UpdateOffer.ShowsDownload(result, AppUpdateService.Delivery);
        InstallUpdateButton.Content = opensDownloadPage ? UpdateChannelCopy.DownloadPageLabel : InstallUpdateLabel;
        AutomationProperties.SetName(
            InstallUpdateButton, opensDownloadPage ? UpdateChannelCopy.DownloadPageLabel : InstallUpdateLabel);
        ToolTipService.SetToolTip(InstallUpdateButton, opensDownloadPage ? DownloadPageTip : InstallUpdateTip);
        InstallUpdateButton.Visibility = opensDownloadPage || UpdateOffer.ShowsInstall(result, AppUpdateService.Delivery)
            ? Visibility.Visible
            : Visibility.Collapsed;
    }

    private void ClearCache_Click(object sender, RoutedEventArgs e)
    {
        var media = DiskCache.ClearTree(MediaCachePaths.Default.Root);
        var visual = DiskCache.ClearTree(new VisualSearchCache().RootDirectory);
        var result = CacheTreeClearResult.Combine(media, visual);
        CacheStatusText.Text = result.Describe();
        CacheStatusText.Foreground = result.FilesSkipped > 0
            ? AppTheme.Status.ErrorBrush
            : AppTheme.Text.SecondaryBrush;
    }

    private void RefreshSearchIndex()
    {
        var textReady = SiglipModelStore.IsTextSearchReady;
        var downloadedBytes = SiglipModelStore.MeasureDownloadedTextAssetsBytes();

        SearchSummaryText.Text = textReady
            ? "Find clips by what\u2019s said in them or by describing any scene, object, or action. Speech is searchable once a clip has a transcript. Search runs on this PC."
            : "Find clips by what\u2019s said in them and by color and light, such as \u201Csunset\u201D, \u201Csnow\u201D or \u201Cnight\u201D. Download the visual search model below to search by any phrase, object, or scene. Search runs on this PC.";

        if (_searchModelDownloadCts is null)
        {
            VisualSearchDownloadBar.Visibility = Visibility.Collapsed;
            if (textReady && downloadedBytes > 0 && !File.Exists(SiglipModelStore.BundledTextModelPath))
            {
                VisualSearchModelStatusText.Text = $"Ready \u00b7 uses {VisualSearchCache.FormatSize(downloadedBytes)} on this PC.";
                VisualSearchModelButton.Visibility = Visibility.Visible;
                VisualSearchModelButton.Content = "Remove model";
                VisualSearchModelButton.IsEnabled = true;
                AutomationProperties.SetName(VisualSearchModelButton, "Remove visual search model");
                ToolTipService.SetToolTip(VisualSearchModelButton, "Deletes the downloaded visual search model from this PC. Basic color and light search still works.");
            }
            else if (textReady)
            {
                VisualSearchModelStatusText.Text = "Included with Temno \u00b7 ready on this PC.";
                VisualSearchModelButton.Visibility = Visibility.Collapsed;
                VisualSearchModelButton.IsEnabled = false;
                AutomationProperties.SetName(VisualSearchModelButton, "Visual search model included and ready");
                ToolTipService.SetToolTip(VisualSearchModelButton, "Visual search model is included with Temno on this PC.");
            }
            else
            {
                VisualSearchModelStatusText.Text = $"Not downloaded \u00b7 ~{VisualSearchCache.FormatSize(SiglipModelStore.PinnedTextDownloadTotalBytes)}. Enables searching clips by any phrase on this PC.";
                VisualSearchModelButton.Visibility = Visibility.Visible;
                VisualSearchModelButton.Content = "Download";
                VisualSearchModelButton.IsEnabled = true;
                AutomationProperties.SetName(VisualSearchModelButton, "Download visual search model");
                ToolTipService.SetToolTip(VisualSearchModelButton, "Downloads the visual search model to this PC so you can search footage by any phrase.");
            }
            AutomationProperties.SetName(VisualSearchModelStatusText, VisualSearchModelStatusText.Text);
        }

        var bytes = new VisualSearchCache().MeasureBytes();
        SearchIndexSizeText.Text = bytes > 0
            ? $"Uses {VisualSearchCache.FormatSize(bytes)} on this PC."
            : "Empty. It builds as clips are indexed or the first time you search in the Media panel.";
        AutomationProperties.SetName(SearchIndexSizeText, SearchIndexSizeText.Text);
        ClearSearchIndexButton.IsEnabled = bytes > 0;
    }

    private async void VisualSearchModel_Click(object sender, RoutedEventArgs e)
    {
        if (_searchModelDownloadCts is { } activeCts)
        {
            try { activeCts.Cancel(); } catch (ObjectDisposedException) { }
            VisualSearchModelButton.IsEnabled = false;
            VisualSearchModelStatusText.Text = "Cancelling download\u2026";
            return;
        }

        if (SiglipModelStore.IsTextSearchReady && SiglipModelStore.MeasureDownloadedTextAssetsBytes() > 0)
        {
            VisualSearchModelButton.IsEnabled = false;
            var (bytesFreed, filesSkipped) = await Task.Run(() =>
            {
                Temno.Mcp.ToolExecutor.ResetVisualSearchService();
                return SiglipModelStore.RemoveDownloadedTextAssets();
            }).ConfigureAwait(true);
            var message = filesSkipped > 0
                ? "Could not remove all files while search was busy. Try again in a moment."
                : bytesFreed > 0
                    ? $"Removed {VisualSearchCache.FormatSize(bytesFreed)}. Basic color and light search still works."
                    : "Visual search model removed.";
            ShowVisualSearchMessage(message, isError: filesSkipped > 0);
            RefreshSearchIndex();
            SearchSettingsChanged?.Invoke(null, EventArgs.Empty);
            return;
        }

        var cts = new CancellationTokenSource();
        _searchModelDownloadCts = cts;
        VisualSearchModelMessageText.Visibility = Visibility.Collapsed;
        VisualSearchDownloadBar.IsIndeterminate = false;
        VisualSearchDownloadBar.Value = 0;
        VisualSearchDownloadBar.Visibility = Visibility.Visible;
        VisualSearchModelButton.Content = "Cancel";
        VisualSearchModelButton.IsEnabled = true;
        AutomationProperties.SetName(VisualSearchModelButton, "Cancel visual search model download");
        VisualSearchModelStatusText.Text = "Starting download\u2026";

        var progress = new Progress<SiglipDownloadProgress>(p =>
        {
            if (!ReferenceEquals(_searchModelDownloadCts, cts))
                return;
            var pct = Math.Clamp(p.Fraction * 100.0, 0, 100);
            VisualSearchDownloadBar.Value = pct;
            VisualSearchModelStatusText.Text =
                $"{p.Stage} {pct:0}% ({VisualSearchCache.FormatSize(p.BytesDownloaded)} / {VisualSearchCache.FormatSize(p.TotalBytes)})";
            AutomationProperties.SetName(VisualSearchModelStatusText, VisualSearchModelStatusText.Text);
        });

        try
        {
            var downloader = new SiglipTextModelDownloader();
            await downloader.DownloadPinnedAsync(progress: progress, cancellationToken: cts.Token).ConfigureAwait(true);
            await Task.Run(Temno.Mcp.ToolExecutor.ResetVisualSearchService).ConfigureAwait(true);
            ShowVisualSearchMessage("Visual search model ready. Free-text visual search is enabled on this PC.", isError: false);
            SearchSettingsChanged?.Invoke(null, EventArgs.Empty);
        }
        catch (OperationCanceledException)
        {
            ShowVisualSearchMessage("Download cancelled. You can download it again any time.", isError: false);
        }
        catch (Exception ex)
        {
            ShowVisualSearchMessage("Could not download the visual search model: " + ex.Message, isError: true);
        }
        finally
        {
            if (ReferenceEquals(_searchModelDownloadCts, cts))
                _searchModelDownloadCts = null;
            cts.Dispose();
            RefreshSearchIndex();
        }
    }

    private void ShowVisualSearchMessage(string text, bool isError)
    {
        VisualSearchModelMessageText.Text = text;
        VisualSearchModelMessageText.Foreground = isError ? AppTheme.Status.ErrorBrush : AppTheme.Text.SecondaryBrush;
        AutomationProperties.SetName(VisualSearchModelMessageText, text);
        VisualSearchModelMessageText.Visibility = Visibility.Visible;
    }

    private void ClearSearchIndex_Click(object sender, RoutedEventArgs e)
    {
        var result = DiskCache.ClearTree(new VisualSearchCache().RootDirectory);
        var text = result.FilesSkipped switch
        {
            0 => result.BytesFreed > 0
                ? $"Cleared {VisualSearchCache.FormatSize(result.BytesFreed)}. The index rebuilds the next time you search."
                : "Cleared. The index rebuilds the next time you search.",
            1 => "1 file is in use and was left. Try again when no search is running.",
            var n => $"{n} files are in use and were left. Try again when no search is running.",
        };
        SearchIndexStatusText.Text = text;
        SearchIndexStatusText.Foreground = result.FilesSkipped > 0
            ? AppTheme.Status.ErrorBrush
            : AppTheme.Text.SecondaryBrush;
        AutomationProperties.SetName(SearchIndexStatusText, text);
        SearchIndexStatusText.Visibility = Visibility.Visible;
        RefreshSearchIndex();
        SearchSettingsChanged?.Invoke(null, EventArgs.Empty);
    }

    private void CopyDevCert_Click(object sender, RoutedEventArgs e)
        => Copy(DevCertCommand);

    private void CopyBuildMsix_Click(object sender, RoutedEventArgs e)
        => Copy(BuildMsixCommand);

    private void Copy(string text)
    {
        var data = new DataPackage();
        data.SetText(text);
        Clipboard.SetContent(data);
        CopyStatus.Text = "Copied";
        CopyStatus.Visibility = Visibility.Visible;
    }
}
