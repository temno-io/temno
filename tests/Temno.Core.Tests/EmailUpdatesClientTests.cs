using System.Net;
using System.Text;
using Temno.Core.Account;
using Xunit;

namespace Temno.Core.Tests;

public sealed class EmailUpdatesClientTests
{
    [Fact]
    public async Task Status_read_maps_all_four_states_and_stamps_environment_header()
    {
        var handler = new ScriptedHandler();
        handler.Enqueue("""{"status":"unsubscribed","available":true}""");
        handler.Enqueue("""{"status":"pending","available":true}""");
        handler.Enqueue("""{"status":"confirmed","available":true}""");
        handler.Enqueue("""{"status":"suppressed","available":false}""");
        using var http = new HttpClient(handler);
        var client = new EmailUpdatesClient(http);

        var unsubscribed = await client.GetStatusAsync("https://accounts.example.test", "tok");
        var pending = await client.GetStatusAsync("https://accounts.example.test", "tok");
        var confirmed = await client.GetStatusAsync("https://accounts.example.test", "tok");
        var suppressed = await client.GetStatusAsync("https://accounts.example.test", "tok");

        Assert.Equal(AccountEmailUpdatesStatus.Unsubscribed, unsubscribed.Status);
        Assert.False(unsubscribed.IsChecked);
        Assert.True(unsubscribed.CanSubscribe);
        Assert.False(unsubscribed.CanUnsubscribe);

        // An unconfirmed (pending) subscription is NEVER shown as confirmed or checked.
        Assert.Equal(AccountEmailUpdatesStatus.Pending, pending.Status);
        Assert.True(pending.IsPending);
        Assert.False(pending.IsConfirmed);
        Assert.False(pending.IsChecked);
        Assert.True(pending.CanUnsubscribe);

        Assert.Equal(AccountEmailUpdatesStatus.Confirmed, confirmed.Status);
        Assert.True(confirmed.IsConfirmed);
        Assert.True(confirmed.IsChecked);
        Assert.True(confirmed.CanUnsubscribe);

        Assert.Equal(AccountEmailUpdatesStatus.Suppressed, suppressed.Status);
        Assert.True(suppressed.IsSuppressed);
        Assert.False(suppressed.IsChecked);
        Assert.False(suppressed.CanSubscribe);
        Assert.False(suppressed.CanUnsubscribe);

        Assert.Equal("https://accounts.example.test/email-updates/account", handler.Urls[0]);
        Assert.Equal("development", handler.Header(0, "X-Temno-Environment"));
        Assert.Equal("Bearer tok", handler.Header(0, "Authorization"));
    }

    [Fact]
    public async Task Set_subscribed_sends_only_the_boolean_and_never_marks_pending_as_confirmed()
    {
        var handler = new ScriptedHandler();
        handler.Enqueue("""{"status":"pending","confirmation_sent":true,"available":true}""");
        handler.Enqueue("""{"status":"unsubscribed","confirmation_sent":false,"available":true}""");
        using var http = new HttpClient(handler);
        var client = new EmailUpdatesClient(http);

        var sub = await client.SetSubscribedAsync("https://accounts.example.test", "tok", subscribed: true);
        var unsub = await client.SetSubscribedAsync("https://accounts.example.test", "tok", subscribed: false);

        Assert.Equal(AccountEmailUpdatesStatus.Pending, sub.Status);
        Assert.True(sub.ConfirmationSent);
        Assert.False(sub.IsConfirmed);
        Assert.False(sub.IsChecked);
        Assert.Equal("{\"subscribed\":true}", handler.Bodies[0]);

        Assert.Equal(AccountEmailUpdatesStatus.Unsubscribed, unsub.Status);
        Assert.False(unsub.ConfirmationSent);
        Assert.False(unsub.IsChecked);
        Assert.Equal("{\"subscribed\":false}", handler.Bodies[1]);
    }

    [Fact]
    public async Task Unknown_status_and_error_responses_fail_closed_with_calm_copy()
    {
        var handler = new ScriptedHandler();
        handler.Enqueue("""{"status":"maybe","available":true}""");
        handler.Enqueue("""{"error":"email_updates_unavailable"}""", HttpStatusCode.ServiceUnavailable);
        handler.Enqueue("""{"error":"rate_limited"}""", HttpStatusCode.TooManyRequests);
        handler.Enqueue("""{"error":"account_suspended"}""", HttpStatusCode.Forbidden);
        handler.EnqueueThrow(new HttpRequestException("offline"));
        using var http = new HttpClient(handler);
        var client = new EmailUpdatesClient(http);

        var unknown = await Assert.ThrowsAsync<HostedApiException>(() =>
            client.GetStatusAsync("https://accounts.example.test", "tok"));
        var unavailable = await Assert.ThrowsAsync<HostedApiException>(() =>
            client.SetSubscribedAsync("https://accounts.example.test", "tok", true));
        var limited = await Assert.ThrowsAsync<HostedApiException>(() =>
            client.SetSubscribedAsync("https://accounts.example.test", "tok", true));
        var suspended = await Assert.ThrowsAsync<HostedApiException>(() =>
            client.GetStatusAsync("https://accounts.example.test", "tok"));
        var network = await Assert.ThrowsAsync<HostedApiException>(() =>
            client.GetStatusAsync("https://accounts.example.test", "tok"));

        Assert.Equal("email_updates_unavailable", unknown.Code);
        Assert.Equal("email_updates_unavailable", unavailable.Code);
        Assert.Equal(EmailUpdatesSurfaceCopy.Unavailable, unavailable.Message);
        Assert.Equal("rate_limited", limited.Code);
        Assert.Equal(EmailUpdatesSurfaceCopy.RateLimited, limited.Message);
        Assert.Equal("account_suspended", suspended.Code);
        Assert.Equal("network_error", network.Code);
        Assert.Equal(EmailUpdatesSurfaceCopy.NetworkError, network.Message);
    }

    [Fact]
    public void First_sign_in_prompt_is_offered_once_per_project_and_account_and_skipped_if_already_decided()
    {
        var temp = Path.Combine(Path.GetTempPath(), "temno-email-prompt-" + Guid.NewGuid().ToString("N"));
        try
        {
            var store = new FileEmailUpdatesPromptStore(temp);
            var projectA = "https://project-a.example.test";
            var projectB = "https://project-b.example.test";
            var userA = "11111111-1111-4111-8111-111111111111";
            var userB = "22222222-2222-4222-8222-222222222222";

            var unsubscribedOpen = new AccountEmailUpdatesState(AccountEmailUpdatesStatus.Unsubscribed, Available: true);
            var unsubscribedClosed = new AccountEmailUpdatesState(AccountEmailUpdatesStatus.Unsubscribed, Available: false);
            var pending = new AccountEmailUpdatesState(AccountEmailUpdatesStatus.Pending, Available: true);
            var confirmed = new AccountEmailUpdatesState(AccountEmailUpdatesStatus.Confirmed, Available: true);
            var suppressed = new AccountEmailUpdatesState(AccountEmailUpdatesStatus.Suppressed, Available: true);

            Assert.True(EmailUpdatesPromptRules.ShouldOfferAfterSignIn(unsubscribedOpen, projectA, userA, store));
            Assert.False(EmailUpdatesPromptRules.ShouldOfferAfterSignIn(unsubscribedClosed, projectA, userA, store));
            Assert.False(EmailUpdatesPromptRules.ShouldOfferAfterSignIn(pending, projectA, userA, store));
            Assert.False(EmailUpdatesPromptRules.ShouldOfferAfterSignIn(confirmed, projectA, userA, store));
            Assert.False(EmailUpdatesPromptRules.ShouldOfferAfterSignIn(suppressed, projectA, userA, store));
            Assert.True(EmailUpdatesPromptRules.ShouldRetireWithoutShowing(pending));
            Assert.True(EmailUpdatesPromptRules.ShouldRetireWithoutShowing(confirmed));
            Assert.True(EmailUpdatesPromptRules.ShouldRetireWithoutShowing(suppressed));
            Assert.False(EmailUpdatesPromptRules.ShouldRetireWithoutShowing(unsubscribedOpen));

            store.MarkOffered(projectA, userA);

            // Never offered twice for the same project + account, even across store reloads.
            Assert.False(EmailUpdatesPromptRules.ShouldOfferAfterSignIn(unsubscribedOpen, projectA, userA, store));
            Assert.False(EmailUpdatesPromptRules.ShouldOfferAfterSignIn(
                unsubscribedOpen, projectA, userA.ToUpperInvariant(), new FileEmailUpdatesPromptStore(temp)));

            // Other account or other project stays independent.
            Assert.True(EmailUpdatesPromptRules.ShouldOfferAfterSignIn(unsubscribedOpen, projectA, userB, store));
            Assert.True(EmailUpdatesPromptRules.ShouldOfferAfterSignIn(unsubscribedOpen, projectB, userA, store));
        }
        finally
        {
            if (Directory.Exists(temp))
                Directory.Delete(temp, recursive: true);
        }
    }

    [Fact]
    public void Purpose_line_matches_approved_release_updates_copy()
    {
        Assert.Equal("Email me Temno news and updates", EmailUpdatesSurfaceCopy.ToggleLabel);
        Assert.Equal("Temno news and launch updates. Unsubscribe anytime.", EmailUpdatesSurfaceCopy.PurposeLine);
        Assert.Equal("Email me updates", EmailUpdatesSurfaceCopy.FirstSignInJoinLabel);
        Assert.Equal("Not now", EmailUpdatesSurfaceCopy.FirstSignInDismissLabel);
        Assert.Contains("Settings → Privacy", EmailUpdatesSurfaceCopy.FirstSignInNote);
    }

    private sealed class ScriptedHandler : HttpMessageHandler
    {
        private readonly Queue<Func<HttpRequestMessage, HttpResponseMessage>> _steps = new();
        public List<string> Urls { get; } = new();
        public List<string> Bodies { get; } = new();
        private readonly List<Dictionary<string, string>> _headers = new();

        public void Enqueue(string body, HttpStatusCode status = HttpStatusCode.OK) =>
            _steps.Enqueue(_ => new HttpResponseMessage(status)
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json"),
            });

        public void EnqueueThrow(Exception ex) => _steps.Enqueue(_ => throw ex);

        public string? Header(int index, string name) =>
            _headers[index].TryGetValue(name, out var value) ? value : null;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Urls.Add(request.RequestUri!.ToString());
            Bodies.Add(request.Content is null ? "" : await request.Content.ReadAsStringAsync(ct));
            var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var h in request.Headers)
                map[h.Key] = string.Join(",", h.Value);
            _headers.Add(map);
            return _steps.Dequeue()(request);
        }
    }
}
