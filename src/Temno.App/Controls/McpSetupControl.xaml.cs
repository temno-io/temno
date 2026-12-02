using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Temno.App.Theme;
using Temno.Core.Agent;
using Temno.Mcp;
using Windows.ApplicationModel.DataTransfer;

namespace Temno.App.Controls;

public sealed partial class McpSetupControl : UserControl
{
    // The relative time in the health line ("2 min ago") is only as fresh as this.
    private static readonly TimeSpan HealthRefreshInterval = TimeSpan.FromSeconds(15);

    private static readonly McpExternalAccess[] AccessModes =
        [McpExternalAccess.Ask, McpExternalAccess.Trusted, McpExternalAccess.ReadOnly];

    private bool _loading = true;
    private bool _loaded;
    private bool _rotateArmed;
    // WP-191: the token is a credential; it stays masked in the field and the snippet until
    // Reveal is pressed. Copy always copies the real value.
    private bool _revealed;
    private string _selectedId = McpClientSetup.DefaultClientId;
    private IReadOnlyList<McpClientSnippet> _snippets = [];
    private McpExternalAccess _access = McpExternalAccess.Ask;
    private DispatcherQueue? _dispatcher;
    private DispatcherQueueTimer? _healthTimer;
    private int _healthQueued;

    private static string Mask(string token) =>
        token.Length <= 8 ? new string('•', 8) : token[..4] + new string('•', 12) + token[^4..];

    private string Display(string token) => _revealed ? token : Mask(token);

    private void RevealToken_Click(object sender, RoutedEventArgs e)
    {
        _revealed = RevealToken.IsChecked == true;
        Refresh();
    }

    public McpSetupControl()
    {
        InitializeComponent();
        BuildAccessPicker();
        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        _loaded = true;
        _dispatcher = DispatcherQueue;
        LoadSavedChoices();
        Refresh();

        // WP-460: the readout follows requests while this pane is open, and only then.
        McpActivity.Changed -= OnActivityChanged;
        McpActivity.Changed += OnActivityChanged;
        if (_healthTimer is null)
        {
            _healthTimer = _dispatcher.CreateTimer();
            _healthTimer.Interval = HealthRefreshInterval;
            _healthTimer.IsRepeating = true;
            _healthTimer.Tick += (_, _) => RefreshHealth();
        }
        _healthTimer.Start();
        RefreshHealth();
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        _loaded = false;
        McpActivity.Changed -= OnActivityChanged;
        _healthTimer?.Stop();
        Interlocked.Exchange(ref _healthQueued, 0);
    }

    // Raised on the request's thread: hand one refresh to the UI thread, however many requests land meanwhile.
    private void OnActivityChanged(object? sender, EventArgs e)
    {
        if (Interlocked.Exchange(ref _healthQueued, 1) != 0)
            return;
        var queued = _dispatcher?.TryEnqueue(() =>
        {
            Interlocked.Exchange(ref _healthQueued, 0);
            if (_loaded)
                RefreshHealth();
        }) ?? false;
        if (!queued)
            Interlocked.Exchange(ref _healthQueued, 0);
    }

    private void RefreshHealth()
    {
        var last = McpActivity.Last;
        if (last is null)
        {
            LastRequestText.Text = "No requests yet. Connect a client below and its calls show here.";
            RequestCountText.Visibility = Visibility.Collapsed;
            return;
        }

        var when = ChatSessionLibrary.RelativeTime(last.At, DateTimeOffset.Now);
        if (when == "Just now")
            when = "just now";
        var from = string.IsNullOrWhiteSpace(last.Client) ? "" : $" from {last.Client}";
        LastRequestText.Text = $"Last request: {last.Tool ?? last.Method}{from} · {when} · {last.Outcome}";
        var count = McpActivity.Count;
        RequestCountText.Text = count == 1 ? "1 request since Temno started" : $"{count:N0} requests since Temno started";
        RequestCountText.Visibility = Visibility.Visible;
    }

    private void EnabledSwitch_Toggled(object sender, RoutedEventArgs e)
    {
        if (_loading)
            return;
        App.SetMcpEnabled(EnabledSwitch.IsOn);
        Refresh();
    }

    private void CopyToken_Click(object sender, RoutedEventArgs e)
        => Copy(App.McpAuthToken is { } token ? $"{McpDefaults.AuthHeaderName}: {token}" : null);

    private void RotateToken_Click(object sender, RoutedEventArgs e)
    {
        if (!_rotateArmed)
        {
            _rotateArmed = true;
            ShowCopied("Click New token again to replace it. Existing client configs will need the new header.");
            return;
        }

        _rotateArmed = false;
        App.RotateMcpAuthToken();
        // T1 finding (WP-191): a replacement token must not inherit the Reveal state.
        _revealed = false;
        Refresh();
        ShowCopied("New token saved (shown masked). Update your client configs.");
    }

    private void Refresh()
    {
        _loading = true;
        EnabledSwitch.IsOn = App.McpPreferenceEnabled;
        EndpointBox.Text = McpDefaults.Endpoint;
        RevealToken.IsChecked = _revealed;
        TokenBox.Text = App.McpAuthToken is { } token
            ? $"{McpDefaults.AuthHeaderName}: {Display(token)}"
            : "(no token)";

        if (App.McpHttpRunning)
        {
            StatusDot.Fill = AppTheme.Status.SuccessBrush;
            StatusLabel.Text = $"Running on {McpDefaults.Host}:{McpDefaults.Port}";
            StatusLabel.Foreground = AppTheme.Text.PrimaryBrush;
        }
        else if (!App.McpPreferenceEnabled)
        {
            StatusDot.Fill = AppTheme.Text.MutedBrush;
            StatusLabel.Text = "Stopped";
            StatusLabel.Foreground = AppTheme.Text.TertiaryBrush;
        }
        else
        {
            StatusDot.Fill = AppTheme.Status.ErrorBrush;
            StatusLabel.Text = App.McpStartError is { } err
                ? $"Failed to bind ({err})"
                : "Not running";
            StatusLabel.Foreground = AppTheme.Status.ErrorBrush;
        }

        SelectAccess(_access);
        RebuildClientPicker();
        _loading = false;
    }

    // Saved access mode and client pick. Legacy picks migrate via NormalizeClientId; default is Claude.
    private void LoadSavedChoices()
    {
        var prefs = McpPreferences.Load(McpPreferences.DefaultPath);
        _access = prefs.ExternalAccess;
        _selectedId = McpClientSetup.NormalizeClientId(prefs.SelectedClient) ?? McpClientSetup.DefaultClientId;
    }

    private static bool TrySavePreferences(Action<McpPreferences> change, out string? error)
    {
        try
        {
            var prefs = McpPreferences.LoadOrCreate();
            change(prefs);
            McpPreferences.Save(prefs);
            error = null;
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            error = ex.Message;
            return false;
        }
    }

    private void BuildAccessPicker()
    {
        AccessPicker.Items.Clear();
        foreach (var mode in AccessModes)
        {
            var label = McpExternalAccessPolicy.Label(mode);
            var item = new ComboBoxItem { Content = label, Tag = mode };
            AutomationProperties.SetName(item, label);
            ToolTipService.SetToolTip(item, McpExternalAccessPolicy.Explanation(mode));
            AccessPicker.Items.Add(item);
        }
    }

    private void SelectAccess(McpExternalAccess mode)
    {
        foreach (ComboBoxItem item in AccessPicker.Items)
        {
            if (item.Tag is McpExternalAccess tagged && tagged == mode)
            {
                if (!ReferenceEquals(AccessPicker.SelectedItem, item))
                    AccessPicker.SelectedItem = item;
                break;
            }
        }
        AccessExplanation.Text = McpExternalAccessPolicy.Explanation(mode);
    }

    private void AccessPicker_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loading || AccessPicker.SelectedItem is not ComboBoxItem { Tag: McpExternalAccess mode } || mode == _access)
            return;

        // The listener keeps running: the server reads the saved mode on its next call.
        if (TrySavePreferences(prefs => prefs.ExternalAccess = mode, out var error))
        {
            _access = mode;
            AccessError.Visibility = Visibility.Collapsed;
            AccessExplanation.Text = McpExternalAccessPolicy.Explanation(mode);
            return;
        }

        AccessError.Text =
            $"Could not save the access mode ({error}). \"{McpExternalAccessPolicy.Label(_access)}\" stays in effect. Close anything using Temno's settings folder and try again.";
        AccessError.Visibility = Visibility.Visible;
        // Put the saved mode back once this selection event has finished.
        DispatcherQueue.TryEnqueue(() =>
        {
            _loading = true;
            SelectAccess(_access);
            _loading = false;
        });
    }

    private void RebuildClientPicker()
    {
        _snippets = McpClientSetup.ForCurrent(App.McpAuthToken);
        ClientPicker.Items.Clear();
        foreach (var snippet in _snippets)
            ClientPicker.Items.Add(new ComboBoxItem { Content = snippet.Name, Tag = snippet.Id });
        if (_snippets.Count == 0)
        {
            ClientPicker.IsEnabled = false;
            SnippetIntro.Text = "";
            SnippetBox.Text = "Waiting for a token…";
            return;
        }

        ClientPicker.IsEnabled = true;
        var index = -1;
        var fallback = 0;
        for (var i = 0; i < _snippets.Count; i++)
        {
            if (_snippets[i].Id == _selectedId)
                index = i;
            if (_snippets[i].Id == McpClientSetup.DefaultClientId)
                fallback = i;
        }
        if (index < 0)
            index = fallback;
        _selectedId = _snippets[index].Id;
        ClientPicker.SelectedIndex = index;
        UpdateSnippetView();
    }

    private McpClientSnippet? SelectedSnippet
    {
        get
        {
            foreach (var snippet in _snippets)
                if (snippet.Id == _selectedId)
                    return snippet;
            return null;
        }
    }

    private void ClientPicker_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (ClientPicker.SelectedItem is ComboBoxItem { Tag: string id })
            _selectedId = id;
        if (_loading)
            return;
        UpdateSnippetView();
        // Remembering the pick is a convenience: if it cannot be saved, this session still shows the pick.
        TrySavePreferences(prefs => prefs.SelectedClient = _selectedId, out _);
    }

    private void UpdateSnippetView()
    {
        var snippet = SelectedSnippet;
        if (snippet is null)
            return;
        SnippetIntro.Text = snippet.Value.Intro;
        var body = snippet.Value.Body;
        SnippetBox.Text = App.McpAuthToken is { } t && !_revealed ? body.Replace(t, Mask(t)) : body;
    }

    private void CopySnippet_Click(object sender, RoutedEventArgs e)
    {
        // Copy always carries the real token, even while the view is masked.
        if (SelectedSnippet is { } snippet)
            Copy(snippet.Body);
    }

    private void Copy(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return;
        var data = new DataPackage();
        data.SetText(text);
        Clipboard.SetContent(data);
        ShowCopied("Copied");
    }

    private void ShowCopied(string message)
    {
        CopyStatus.Text = message;
        CopyStatus.Visibility = Visibility.Visible;
    }
}
