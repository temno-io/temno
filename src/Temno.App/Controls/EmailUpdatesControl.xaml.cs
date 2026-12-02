using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Temno.App.Services;
using Temno.App.Theme;
using Temno.Core.Account;

namespace Temno.App.Controls;

/// <summary>
/// Ongoing signed-in email-updates preference hosted in Settings → Privacy (WP-326).
/// Never pre-checked; an unconfirmed (pending) subscription stays unchecked until email confirmation lands.
/// </summary>
public sealed partial class EmailUpdatesControl : UserControl
{
    private static event Action<AccountEmailUpdatesState?>? SharedStateChanged;

    private readonly EmailUpdatesClient _client = new();
    private bool _windowHooked;
    private bool _windowDeactivated;
    private int _generation;
    private bool _started;
    private bool _known;
    private bool _busy;
    private AccountEmailUpdatesState? _state;
    private string? _errorCode;
    private string? _notice;
    private bool _noticeSuccess;

    public EmailUpdatesControl()
    {
        InitializeComponent();
        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
        Render();
    }

    /// <summary>Notifies mounted Privacy panels when the first-sign-in prompt updates subscription state.</summary>
    internal static void NotifyStateChanged(AccountEmailUpdatesState? state) =>
        SharedStateChanged?.Invoke(state);

    /// <summary>Refreshes from Billing when the user switches to the Privacy tab.</summary>
    public void Refresh()
    {
        if (!AccountSessionService.Current.IsSignedIn)
        {
            Reset();
            Render();
            return;
        }

        if (!_started)
        {
            StartLoad();
            return;
        }

        if (!_busy)
            _ = RefreshQuietlyAsync();
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        AccountSessionService.Current.Changed += OnSessionChanged;
        SharedStateChanged += OnSharedStateChanged;
        HookWindow(true);
        if (AccountSessionService.Current.IsSignedIn)
            StartLoad();
        Render();
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        AccountSessionService.Current.Changed -= OnSessionChanged;
        SharedStateChanged -= OnSharedStateChanged;
        HookWindow(false);
        Reset();
    }

    private void OnSessionChanged(object? sender, EventArgs e)
    {
        if (!AccountSessionService.Current.IsSignedIn)
            Reset();
        else if (!_known)
            StartLoad();
        DispatcherQueue.TryEnqueue(Render);
    }

    private void OnSharedStateChanged(AccountEmailUpdatesState? updated)
    {
        DispatcherQueue.TryEnqueue(() =>
        {
            if (!AccountSessionService.Current.IsSignedIn)
                return;
            if (updated is null)
            {
                if (!_busy)
                    _ = RefreshQuietlyAsync();
                return;
            }

            ApplyTransition(_state, updated);
            _state = updated;
            _errorCode = null;
            _known = true;
            _started = true;
            if (updated.IsPending)
            {
                _notice = updated.ConfirmationSent
                    ? EmailUpdatesSurfaceCopy.PendingSent
                    : EmailUpdatesSurfaceCopy.PendingCooldown;
                _noticeSuccess = false;
            }
            Render();
        });
    }

    private void HookWindow(bool on)
    {
        if (App.MainAppWindow is not { } window)
            return;
        if (on && !_windowHooked)
        {
            window.Activated += OnWindowActivated;
            _windowHooked = true;
        }
        else if (!on && _windowHooked)
        {
            window.Activated -= OnWindowActivated;
            _windowHooked = false;
        }
    }

    private void OnWindowActivated(object sender, WindowActivatedEventArgs e)
    {
        if (e.WindowActivationState == WindowActivationState.Deactivated)
        {
            _windowDeactivated = true;
            return;
        }

        if (!_windowDeactivated)
            return;
        _windowDeactivated = false;
        if (AccountSessionService.Current.IsSignedIn && _known && !_busy)
            _ = RefreshQuietlyAsync();
    }

    private void Render()
    {
        var signedIn = AccountSessionService.Current.IsSignedIn;
        SignedOutText.Visibility = signedIn ? Visibility.Collapsed : Visibility.Visible;
        SignedInPane.Visibility = signedIn ? Visibility.Visible : Visibility.Collapsed;
        if (!signedIn)
            return;

        var interactive = !_busy;
        EmailUpdatesCheckBox.IsChecked = _state?.IsChecked == true;
        var canToggle = _known && interactive && _state is { } toggleState
            && (toggleState.CanSubscribe || toggleState.IsConfirmed);
        SetEnabled(EmailUpdatesCheckBox, canToggle);

        var showRefresh = _state?.IsPending == true;
        var showCancel = _state?.IsPending == true;
        var showRetry = false;

        if (!_known)
        {
            EmailUpdatesStatusText.Text = EmailUpdatesSurfaceCopy.Loading;
            EmailUpdatesStatusText.Foreground = AppTheme.Text.TertiaryBrush;
            EmailUpdatesStatusText.Visibility = Visibility.Visible;
        }
        else if (_busy)
        {
            EmailUpdatesStatusText.Text = _notice ?? EmailUpdatesSurfaceCopy.Loading;
            EmailUpdatesStatusText.Foreground = AppTheme.Text.TertiaryBrush;
            EmailUpdatesStatusText.Visibility = Visibility.Visible;
        }
        else if (_errorCode is not null)
        {
            EmailUpdatesStatusText.Text = EmailUpdatesSurfaceCopy.ForError(_errorCode);
            EmailUpdatesStatusText.Foreground = EmailUpdatesSurfaceCopy.IsCalm(_errorCode)
                ? AppTheme.Text.TertiaryBrush
                : AppTheme.Status.ErrorBrush;
            EmailUpdatesStatusText.Visibility = Visibility.Visible;
            showRetry = _state is null
                || _errorCode is "network_error" or "email_updates_unavailable";
        }
        else if (_state is { } state)
        {
            switch (state.Status)
            {
                case AccountEmailUpdatesStatus.Confirmed:
                    EmailUpdatesStatusText.Text = EmailUpdatesSurfaceCopy.Confirmed;
                    EmailUpdatesStatusText.Foreground = _noticeSuccess
                        ? AppTheme.Status.SuccessBrush
                        : AppTheme.Text.SecondaryBrush;
                    EmailUpdatesStatusText.Visibility = Visibility.Visible;
                    break;
                case AccountEmailUpdatesStatus.Pending:
                    EmailUpdatesStatusText.Text = _notice ?? EmailUpdatesSurfaceCopy.PendingWaiting;
                    EmailUpdatesStatusText.Foreground = AppTheme.Text.SecondaryBrush;
                    EmailUpdatesStatusText.Visibility = Visibility.Visible;
                    break;
                case AccountEmailUpdatesStatus.Suppressed:
                    EmailUpdatesStatusText.Text = EmailUpdatesSurfaceCopy.Suppressed;
                    EmailUpdatesStatusText.Foreground = AppTheme.Text.TertiaryBrush;
                    EmailUpdatesStatusText.Visibility = Visibility.Visible;
                    break;
                default:
                    if (!state.Available)
                    {
                        EmailUpdatesStatusText.Text = EmailUpdatesSurfaceCopy.Unavailable;
                        EmailUpdatesStatusText.Foreground = AppTheme.Text.TertiaryBrush;
                    }
                    else if (!string.IsNullOrEmpty(_notice))
                    {
                        EmailUpdatesStatusText.Text = _notice;
                        EmailUpdatesStatusText.Foreground = AppTheme.Text.SecondaryBrush;
                    }
                    else
                    {
                        EmailUpdatesStatusText.Text = EmailUpdatesSurfaceCopy.AccountMailNote;
                        EmailUpdatesStatusText.Foreground = AppTheme.Text.TertiaryBrush;
                    }
                    EmailUpdatesStatusText.Visibility = Visibility.Visible;
                    break;
            }
        }

        RefreshEmailUpdatesButton.Visibility = showRefresh ? Visibility.Visible : Visibility.Collapsed;
        CancelEmailUpdatesButton.Visibility = showCancel ? Visibility.Visible : Visibility.Collapsed;
        RetryEmailUpdatesButton.Visibility = showRetry ? Visibility.Visible : Visibility.Collapsed;
        EmailUpdatesActionRow.Visibility = showRefresh || showCancel || showRetry
            ? Visibility.Visible
            : Visibility.Collapsed;
        SetEnabled(RefreshEmailUpdatesButton, interactive);
        SetEnabled(CancelEmailUpdatesButton, interactive);
        SetEnabled(RetryEmailUpdatesButton, interactive);
    }

    private async void EmailUpdates_Click(object sender, RoutedEventArgs e)
    {
        // Never leave the checkbox checked while unconfirmed or while a network change is in flight.
        EmailUpdatesCheckBox.IsChecked = _state?.IsChecked == true;
        if (_busy || _state is not { } state)
            return;

        var subscribe = !state.IsConfirmed;
        if (subscribe ? !state.CanSubscribe : !state.CanUnsubscribe)
            return;

        await UpdateAsync(subscribe);
    }

    private async void RefreshEmailUpdates_Click(object sender, RoutedEventArgs e)
    {
        if (_busy)
            return;
        await LoadAsync();
    }

    private async void CancelEmailUpdates_Click(object sender, RoutedEventArgs e)
    {
        if (_busy)
            return;
        await UpdateAsync(subscribe: false);
    }

    private async void RetryEmailUpdates_Click(object sender, RoutedEventArgs e)
    {
        if (_busy)
            return;
        _known = false;
        _started = false;
        _errorCode = null;
        await LoadAsync();
    }

    private void StartLoad()
    {
        if (_started || !AccountSessionService.Current.IsSignedIn)
            return;
        _started = true;
        _ = LoadAsync();
    }

    private async Task LoadAsync()
    {
        var generation = ++_generation;
        var token = AccountSessionService.Current.AccessToken;
        var backend = HostedEndpoints.Current;
        if (string.IsNullOrEmpty(token))
        {
            _started = false;
            return;
        }

        _busy = true;
        _notice = EmailUpdatesSurfaceCopy.Loading;
        Render();

        var previous = _state;
        AccountEmailUpdatesState? loaded = null;
        string? errorCode = null;
        try
        {
            if (!backend.AccountsConfigured)
                errorCode = "accounts_not_configured";
            else
                loaded = await _client.GetStatusAsync(backend.AccountsUrl, token);
        }
        catch (HostedApiException ex)
        {
            errorCode = ex.Code ?? "network_error";
        }
        catch (Exception)
        {
            errorCode = "network_error";
        }
        finally
        {
            if (generation == _generation)
            {
                _busy = false;
                if (loaded is not null)
                {
                    ApplyTransition(previous, loaded);
                    _state = loaded;
                    _errorCode = null;
                }
                else
                {
                    _errorCode = errorCode;
                    _notice = null;
                }

                _known = true;
                Render();
            }
        }
    }

    private async Task RefreshQuietlyAsync()
    {
        if (_busy || !AccountSessionService.Current.IsSignedIn)
            return;
        var generation = _generation;
        var token = AccountSessionService.Current.AccessToken;
        var backend = HostedEndpoints.Current;
        if (string.IsNullOrEmpty(token) || !backend.AccountsConfigured)
            return;

        var previous = _state;
        try
        {
            var loaded = await _client.GetStatusAsync(backend.AccountsUrl, token);
            if (generation != _generation || !AccountSessionService.Current.IsSignedIn)
                return;
            ApplyTransition(previous, loaded);
            _state = loaded;
            _errorCode = null;
            _known = true;
            Render();
        }
        catch (Exception)
        {
            // Quiet background refresh leaves the last known state alone; explicit Check status reports errors.
        }
    }

    private async Task UpdateAsync(bool subscribe)
    {
        var generation = ++_generation;
        var token = AccountSessionService.Current.AccessToken;
        var backend = HostedEndpoints.Current;
        if (string.IsNullOrEmpty(token) || !backend.AccountsConfigured)
        {
            _errorCode = string.IsNullOrEmpty(token) ? "unauthorized" : "accounts_not_configured";
            _known = true;
            Render();
            return;
        }

        _busy = true;
        _notice = subscribe ? "Sending confirmation email…" : "Unsubscribing from email updates…";
        Render();

        try
        {
            var updated = await _client.SetSubscribedAsync(backend.AccountsUrl, token, subscribe);
            if (generation != _generation)
                return;
            _state = updated;
            _errorCode = null;
            _known = true;
            _noticeSuccess = false;
            _notice = updated.Status switch
            {
                AccountEmailUpdatesStatus.Pending => updated.ConfirmationSent
                    ? EmailUpdatesSurfaceCopy.PendingSent
                    : EmailUpdatesSurfaceCopy.PendingCooldown,
                AccountEmailUpdatesStatus.Unsubscribed => EmailUpdatesSurfaceCopy.UnsubscribedJustNow,
                _ => null,
            };
        }
        catch (HostedApiException ex)
        {
            if (generation != _generation)
                return;
            _errorCode = ex.Code ?? "network_error";
            _notice = null;
        }
        catch (Exception)
        {
            if (generation != _generation)
                return;
            _errorCode = "network_error";
            _notice = null;
        }
        finally
        {
            if (generation == _generation)
            {
                _busy = false;
                Render();
            }
        }
    }

    private void ApplyTransition(AccountEmailUpdatesState? previous, AccountEmailUpdatesState current)
    {
        if (previous is not null && previous.Status == current.Status)
        {
            if (_notice == EmailUpdatesSurfaceCopy.Loading)
                _notice = null;
            return;
        }

        if (previous?.Status == AccountEmailUpdatesStatus.Pending && current.Status == AccountEmailUpdatesStatus.Confirmed)
        {
            _notice = null;
            _noticeSuccess = true;
        }
        else if (previous?.Status is AccountEmailUpdatesStatus.Confirmed or AccountEmailUpdatesStatus.Pending
                 && current.Status == AccountEmailUpdatesStatus.Unsubscribed)
        {
            _notice = EmailUpdatesSurfaceCopy.UnsubscribedJustNow;
            _noticeSuccess = false;
        }
        else
        {
            _notice = null;
            _noticeSuccess = false;
        }
    }

    private void Reset()
    {
        _generation++;
        _started = false;
        _known = false;
        _busy = false;
        _windowDeactivated = false;
        _state = null;
        _errorCode = null;
        _notice = null;
        _noticeSuccess = false;
        EmailUpdatesCheckBox.IsChecked = false;
    }

    private static void SetEnabled(Control control, bool enabled)
    {
        control.IsEnabled = enabled;
        control.Opacity = enabled ? AppTheme.Opacity.Opaque : AppTheme.Opacity.Strong;
    }
}
