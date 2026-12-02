using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json.Nodes;

namespace Temno.Core.Account;

/// <summary>
/// A signed-in account's status on the Temno email-updates list (WP-326, docs/contracts/email-updates.md).
/// Only <see cref="Confirmed"/> is an active subscription; <see cref="Pending"/> is never shown as confirmed.
/// </summary>
public enum AccountEmailUpdatesStatus
{
    Unsubscribed,
    Pending,
    Confirmed,
    Suppressed,
}

public sealed record AccountEmailUpdatesState(
    AccountEmailUpdatesStatus Status,
    bool Available,
    bool ConfirmationSent = false)
{
    public bool IsConfirmed => Status == AccountEmailUpdatesStatus.Confirmed;
    public bool IsPending => Status == AccountEmailUpdatesStatus.Pending;
    public bool IsSuppressed => Status == AccountEmailUpdatesStatus.Suppressed;

    /// <summary>Only a confirmed subscription checks the Account panel option.</summary>
    public bool IsChecked => Status == AccountEmailUpdatesStatus.Confirmed;

    public bool CanSubscribe => Available && Status == AccountEmailUpdatesStatus.Unsubscribed;
    public bool CanUnsubscribe => Status is AccountEmailUpdatesStatus.Confirmed or AccountEmailUpdatesStatus.Pending;
}

/// <summary>
/// Sentences the Account panel and first-sign-in prompt show for email updates (WP-323 / WP-326).
/// </summary>
public static class EmailUpdatesSurfaceCopy
{
    public const string ToggleLabel = "Email me Temno news and updates";

    /// <summary>Owner-approved consent and purpose line (WP-323).</summary>
    public const string PurposeLine = "Temno news and launch updates. Unsubscribe anytime.";

    public const string AccountMailNote = "Account emails are not affected.";

    public const string SignedOutNote =
        "Sign in under Account to manage Temno email updates. Account emails are not affected.";

    public const string FirstSignInHeading = "Get Temno email updates?";

    public const string FirstSignInJoinLabel = "Email me updates";

    public const string FirstSignInDismissLabel = "Not now";

    public const string FirstSignInNote =
        "Optional. Nothing is sent until you confirm by email. Manage anytime in Settings \u2192 Privacy. Account emails are not affected.";

    public const string FirstSignInPendingSent =
        "Confirmation email sent. Open the link in your inbox to finish subscribing. Manage anytime in Settings \u2192 Privacy.";

    public const string FirstSignInPendingCooldown =
        "A confirmation email was sent recently. Check your inbox to confirm. Manage anytime in Settings \u2192 Privacy.";

    public const string Loading = "Checking email update preference…";
    public const string Confirmed = "Subscribed. Uncheck anytime to stop; account emails are not affected.";
    public const string PendingSent = "Confirmation email sent. Open the link in your inbox to finish subscribing.";
    public const string PendingWaiting = "Confirmation pending. Open the link in your inbox to finish subscribing.";
    public const string PendingCooldown = "A confirmation email was sent recently. Check your inbox to confirm.";
    public const string UnsubscribedJustNow = "Unsubscribed. Account emails are not affected.";
    public const string Suppressed = "Email updates can't be sent to this address. Contact support@temno.io to restore them.";
    public const string Unavailable = "Email updates are not available right now.";
    public const string NetworkError = "Email update status could not be loaded. Check the connection and try again.";
    public const string RateLimited = "Too many confirmation requests. Wait a little while before trying again.";
    public const string NoAccountEmail = "This account has no email address for updates.";

    public static string ForError(string? code) => (code ?? "").Trim().ToLowerInvariant() switch
    {
        "email_updates_unavailable" or "accounts_not_configured" => Unavailable,
        "rate_limited" => RateLimited,
        "no_account_email" => NoAccountEmail,
        "unauthorized" => "Sign in again to manage email updates.",
        "account_suspended" => "This account is suspended.",
        "environment_mismatch" => Unavailable,
        "network_error" => NetworkError,
        _ => NetworkError,
    };

    public static bool IsCalm(string? code) => code is "email_updates_unavailable" or "accounts_not_configured"
        or "no_account_email" or "environment_mismatch";
}

/// <summary>
/// Desktop caller for Billing's signed-in email-update endpoints (<c>GET/POST /email-updates/account</c>).
/// Identity comes strictly from the verified Bearer token; this client never supplies an email address.
/// </summary>
public sealed class EmailUpdatesClient
{
    public const string AccountPath = "/email-updates/account";

    private readonly HttpClient _http;

    public EmailUpdatesClient(HttpClient? httpClient = null)
    {
        _http = httpClient ?? new HttpClient { Timeout = TimeSpan.FromSeconds(15) };
    }

    public async Task<AccountEmailUpdatesState> GetStatusAsync(
        string accountsUrl, string accessToken, CancellationToken cancellationToken = default)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, Service(accountsUrl, AccountPath));
        Authorize(request, accessToken);
        var json = await SendAsync(request, cancellationToken).ConfigureAwait(false);
        return ParseState(json, expectConfirmationSent: false);
    }

    public async Task<AccountEmailUpdatesState> SetSubscribedAsync(
        string accountsUrl, string accessToken, bool subscribed, CancellationToken cancellationToken = default)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, Service(accountsUrl, AccountPath))
        {
            Content = new StringContent(
                subscribed ? "{\"subscribed\":true}" : "{\"subscribed\":false}",
                Encoding.UTF8,
                "application/json"),
        };
        Authorize(request, accessToken);
        var json = await SendAsync(request, cancellationToken).ConfigureAwait(false);
        return ParseState(json, expectConfirmationSent: true);
    }

    private static AccountEmailUpdatesState ParseState(JsonNode? node, bool expectConfirmationSent)
    {
        if (node is not JsonObject obj
            || obj["status"] is not JsonValue statusValue
            || !statusValue.TryGetValue<string>(out var statusText)
            || obj["available"] is not JsonValue availableValue
            || !availableValue.TryGetValue<bool>(out var available))
        {
            throw new HostedApiException(EmailUpdatesSurfaceCopy.Unavailable, code: "email_updates_unavailable");
        }

        var status = statusText switch
        {
            "unsubscribed" => AccountEmailUpdatesStatus.Unsubscribed,
            "pending" => AccountEmailUpdatesStatus.Pending,
            "confirmed" => AccountEmailUpdatesStatus.Confirmed,
            "suppressed" => AccountEmailUpdatesStatus.Suppressed,
            _ => throw new HostedApiException(EmailUpdatesSurfaceCopy.Unavailable, code: "email_updates_unavailable"),
        };

        var confirmationSent = false;
        if (expectConfirmationSent)
        {
            if (obj["confirmation_sent"] is not JsonValue sentValue || !sentValue.TryGetValue<bool>(out confirmationSent))
            {
                throw new HostedApiException(EmailUpdatesSurfaceCopy.Unavailable, code: "email_updates_unavailable");
            }
        }

        return new AccountEmailUpdatesState(status, available, confirmationSent);
    }

    private async Task<JsonNode?> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        HttpResponseMessage response;
        try
        {
            response = await _http.SendAsync(request, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            throw new HostedApiException(EmailUpdatesSurfaceCopy.NetworkError, code: "network_error");
        }

        using (response)
        {
            var body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            JsonNode? json = null;
            if (!string.IsNullOrWhiteSpace(body))
            {
                try
                {
                    json = JsonNode.Parse(body);
                }
                catch (System.Text.Json.JsonException)
                {
                    json = null;
                }
            }

            if (!response.IsSuccessStatusCode)
            {
                HostedApiErrors.TryParse(body, out var code, out _);
                code ??= ((int)response.StatusCode) switch
                {
                    401 => "unauthorized",
                    403 => "environment_mismatch",
                    429 => "rate_limited",
                    503 => "email_updates_unavailable",
                    _ => "network_error",
                };
                throw new HostedApiException(EmailUpdatesSurfaceCopy.ForError(code), (int)response.StatusCode, code);
            }

            return json;
        }
    }

    private static Uri Service(string accountsUrl, string path)
    {
        if (!HostedEndpoints.IsServiceUrl(accountsUrl))
            throw new ArgumentException("The accounts host must use HTTPS or a local test endpoint.", nameof(accountsUrl));
        return new Uri(accountsUrl.TrimEnd('/') + path);
    }

    private static void Authorize(HttpRequestMessage request, string accessToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(accessToken);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        HostedEndpoints.StampEnvironment(request);
    }
}
