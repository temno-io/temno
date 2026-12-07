using System.Net;
using System.Text;
using System.Text.Json;
using Temno.Core.Transcription;
using Xunit;

namespace Temno.Core.Tests;

public sealed class HostedTranscriptionRecoveryTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "temno-transcription-recovery-" + Guid.NewGuid().ToString("N"));
    private HostedTranscriptionClient Client(HttpClient http) => new("https://transcription.example.test", () => "token", http,
        new HostedTranscriptionRequestStore(_root), () => "owner-a", (gap, ct) => Task.Delay(1, ct));
    public void Dispose() { if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true); }
    private static readonly PreparedPcmWav Audio = Pcm16Wav.FromMonoFloats(new float[160], 16_000);

    [Fact]
    public async Task Successful_request_admits_one_job()
    {
        using var server = new TranscriptionServer();
        using var http = new HttpClient(server);
        var client = Client(http);
        Assert.Equal("recognized", (await client.TranscribeAsync(Audio, "en", null)).Text);
        Assert.Equal(1, server.Admissions);
    }

    [Fact]
    public async Task Retry_after_lost_admission_response_reuses_the_same_job()
    {
        using var server = new TranscriptionServer { LoseAdmissionResponse = true };
        using var http = new HttpClient(server);
        var client = Client(http);
        try { await client.TranscribeAsync(Audio, "en", null); }
        catch (HttpRequestException) { }
        var relaunched = Client(http);
        Assert.Equal("recognized", (await relaunched.TranscribeAsync(Audio, "en", null)).Text);
        Assert.Equal(1, server.Admissions);
    }

    [Fact]
    public async Task User_cancellation_calls_the_server_to_release_the_hold()
    {
        using var cancel = new CancellationTokenSource();
        using var server = new TranscriptionServer { CancelOnStatus = cancel };
        using var http = new HttpClient(server);
        var client = Client(http);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => client.TranscribeAsync(Audio, "en", null, cancel.Token));
        Assert.Equal(1, server.Cancellations);
    }

    [Theory]
    [InlineData("upload")]
    [InlineData("part")]
    [InlineData("finalize")]
    [InlineData("status")]
    [InlineData("result")]
    public async Task Lost_transport_at_each_stage_does_not_admit_twice(string phase)
    {
        using var server = new TranscriptionServer { FailPhase = phase };
        using var http = new HttpClient(server);
        Assert.Equal("recognized", (await Client(http).TranscribeAsync(Audio, "en", null)).Text);
        Assert.Equal(1, server.Admissions);
        Assert.Equal(1, server.Uploads);
        Assert.True(server.FailedOnce);
    }

    [Fact]
    public async Task Process_loss_after_admission_is_recovered_from_disk_without_audio_resubmission()
    {
        Directory.CreateDirectory(_root);
        var media = Path.Combine(_root, "source.wav");
        File.WriteAllBytes(media, Audio.Bytes);
        using var server = new TranscriptionServer { CrashAfterAdmission = true };
        using var http = new HttpClient(server);
        await Assert.ThrowsAsync<SimulatedProcessExit>(() => Client(http).TranscribeAsync(Audio, "en", null, sourcePath: media));
        var journal = File.ReadAllText(Directory.GetFiles(_root, "*.json", SearchOption.AllDirectories).Single());
        Assert.Contains("\"submitStarted\":true", journal);
        Assert.DoesNotContain("token", journal);
        await Client(http).ResumePendingAsync(new NoAudioPreparation());
        Assert.True(TranscriptDiskCache.TryLoad(media, out var recovered));
        Assert.Equal("recognized", recovered!.Text);
        Assert.Equal(1, server.Admissions);
        Assert.Equal(1, server.PartsWritten);
    }

    [Fact]
    public async Task Cancellation_after_lost_admission_uses_request_key_without_readmitting()
    {
        using var cancel = new CancellationTokenSource();
        using var server = new TranscriptionServer { LoseAdmissionResponse = true, CancelOnAdmission = cancel };
        using var http = new HttpClient(server);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Client(http).TranscribeAsync(Audio, "en", null, cancel.Token));
        Assert.Equal(1, server.Admissions);
        Assert.Equal(1, server.RequestCancellations);
        Assert.Equal(1, server.Cancellations);
    }

    [Fact]
    public async Task An_unacknowledged_offline_cancel_survives_relaunch()
    {
        using var cancel = new CancellationTokenSource();
        using var server = new TranscriptionServer { CancelOnStatus = cancel, RejectCancellation = true };
        using var http = new HttpClient(server);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Client(http).TranscribeAsync(Audio, "en", null, cancel.Token));
        var pending = new HostedTranscriptionRequestStore(_root).Pending("owner-a", "https://transcription.example.test");
        Assert.True(Assert.Single(pending).CancelRequested);
        server.RejectCancellation = false;
        await Client(http).ResumePendingAsync(new NoAudioPreparation());
        Assert.Empty(new HostedTranscriptionRequestStore(_root).Pending("owner-a", "https://transcription.example.test"));
        Assert.Equal(1, server.Admissions);
        Assert.Equal(1, server.Cancellations);
    }

    [Fact]
    public async Task Corrupt_recovery_metadata_never_mints_fresh_keys()
    {
        using var server = new TranscriptionServer();
        using var http = new HttpClient(server);
        await Client(http).TranscribeAsync(Audio, "en", null);
        File.WriteAllText(Directory.GetFiles(_root, "*.json", SearchOption.AllDirectories).Single(), "{}");
        var error = await Assert.ThrowsAsync<Temno.Core.Account.HostedApiException>(() => Client(http).TranscribeAsync(Audio, "en", null));
        Assert.Equal("transcription_recovery_invalid", error.Code);
        Assert.Equal(1, server.Admissions);
    }

    [Fact]
    public async Task Account_switch_stops_polling_but_preserves_the_original_request()
    {
        var account = "owner-a";
        using var server = new TranscriptionServer { OnStatus = () => account = "owner-b" };
        using var http = new HttpClient(server);
        var client = new HostedTranscriptionClient("https://transcription.example.test", () => "token", http,
            new HostedTranscriptionRequestStore(_root), () => account, (gap, ct) => Task.Delay(1, ct));
        var error = await Assert.ThrowsAsync<Temno.Core.Account.HostedApiException>(() => client.TranscribeAsync(Audio, "en", null));
        Assert.Equal("transcription_account_changed", error.Code);
        account = "owner-a"; server.OnStatus = null;
        Assert.Equal("recognized", (await client.TranscribeAsync(Audio, "en", null)).Text);
        Assert.Equal(1, server.Admissions);
        Assert.Equal(0, server.Cancellations);
    }

    [Fact]
    public async Task Relaunch_after_finalization_does_not_upload_parts_again()
    {
        using var server = new TranscriptionServer { CrashPhase = "finalize" };
        using var http = new HttpClient(server);
        await Assert.ThrowsAsync<SimulatedProcessExit>(() => Client(http).TranscribeAsync(Audio, "en", null));
        Assert.Equal("recognized", (await Client(http).TranscribeAsync(Audio, "en", null)).Text);
        Assert.Equal(1, server.PartsWritten);
        Assert.Equal(1, server.Admissions);
    }

    [Fact]
    public async Task Separate_clients_serialize_the_same_persisted_request()
    {
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var server = new TranscriptionServer { AdmissionWait = release.Task };
        using var http = new HttpClient(server);
        var first = Client(http).TranscribeAsync(Audio, "en", null);
        await server.AdmissionObserved.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var second = Client(http).TranscribeAsync(Audio, "en", null);
        release.SetResult();
        var results = await Task.WhenAll(first, second).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.All(results, result => Assert.Equal("recognized", result.Text));
        Assert.Equal(1, server.Admissions);
    }

    [Fact]
    public async Task Normal_app_exit_cancels_active_jobs_and_waits_for_acknowledgement()
    {
        using var server = new TranscriptionServer { KeepWorking = true };
        using var http = new HttpClient(server);
        var running = Client(http).TranscribeAsync(Audio, "en", null);
        await server.StatusObserved.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await HostedTranscriptionClient.CancelActiveAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => running);
        Assert.Equal(1, server.Cancellations);
        Assert.Empty(new HostedTranscriptionRequestStore(_root).Pending("owner-a", "https://transcription.example.test"));
    }

    [Fact]
    public async Task Saved_requests_are_partitioned_by_account_and_host()
    {
        using var server = new TranscriptionServer();
        using var http = new HttpClient(server);
        await Client(http).TranscribeAsync(Audio, "en", null);
        var other = new HostedTranscriptionClient("https://transcription.example.test", () => "token", http,
            new HostedTranscriptionRequestStore(_root), () => "owner-b");
        await other.TranscribeAsync(Audio, "en", null);
        var host = new HostedTranscriptionClient("https://other.example.test", () => "token", http,
            new HostedTranscriptionRequestStore(_root), () => "owner-a");
        await host.TranscribeAsync(Audio, "en", null);
        Assert.Equal(3, server.Admissions);
    }

    [Fact]
    public async Task One_corrupt_journal_does_not_block_a_valid_paid_request()
    {
        Directory.CreateDirectory(_root);
        var media = Path.Combine(_root, "recoverable.wav");
        File.WriteAllBytes(media, Audio.Bytes);
        using var server = new TranscriptionServer { CrashAfterAdmission = true };
        using var http = new HttpClient(server);
        await Assert.ThrowsAsync<SimulatedProcessExit>(() => Client(http).TranscribeAsync(Audio, "en", null, sourcePath: media));
        var folder = Path.GetDirectoryName(Directory.GetFiles(_root, "*.json", SearchOption.AllDirectories).Single())!;
        var corrupt = Path.Combine(folder, "broken.json");
        File.WriteAllText(corrupt, "{}");
        await Client(http).ResumePendingAsync(new NoAudioPreparation());
        Assert.True(TranscriptDiskCache.TryLoad(media, out var result));
        Assert.Equal("recognized", result!.Text);
        Assert.Equal(1, server.Admissions);
        Assert.Equal("{}", File.ReadAllText(corrupt));
    }

    [Fact]
    public async Task A_new_acknowledged_operation_recovers_to_its_current_source_path()
    {
        Directory.CreateDirectory(_root);
        var oldMedia = Path.Combine(_root, "old.wav");
        var newMedia = Path.Combine(_root, "new.wav");
        File.WriteAllBytes(oldMedia, Audio.Bytes); File.WriteAllBytes(newMedia, Audio.Bytes);
        using var server = new TranscriptionServer();
        using var http = new HttpClient(server);
        await Client(http).TranscribeAsync(Audio, "en", null, sourcePath: oldMedia,
            persistResult: result => TranscriptDiskCache.Store(oldMedia, result));
        File.Delete(TranscriptDiskCache.PathForKey(TranscriptDiskCache.KeyForPath(oldMedia)));
        server.CrashAfterAdmission = true;
        await Assert.ThrowsAsync<SimulatedProcessExit>(() => Client(http).TranscribeAsync(Audio, "en", null, sourcePath: newMedia));
        await Client(http).ResumePendingAsync(new NoAudioPreparation());
        Assert.True(TranscriptDiskCache.TryLoad(newMedia, out var result));
        Assert.Equal("recognized", result!.Text);
        Assert.Equal(2, server.Admissions);
    }

    [Theory]
    [InlineData("transcription_not_ready", "Cloud transcription is not configured.")]
    [InlineData("not_configured", "Hosted services are not configured on this build.")]
    [InlineData("generation_disabled", "Hosted generation is turned off on the gateway.")]
    [InlineData("transcription_provider_unfunded", "The hosted provider is down.")]
    [InlineData("transcription_funding_unavailable", "The hosted provider is down.")]
    [InlineData("openrouter_unfunded", "The hosted provider is down.")]
    public async Task Non_transient_service_refusals_fail_fast_without_retries_or_stale_journal(string code, string expectedMessage)
    {
        var delays = 0;
        var reports = new List<string>();
        using var server = new TranscriptionServer
        {
            UploadStatus = HttpStatusCode.ServiceUnavailable,
            UploadErrorBody = $$"""{"code":"{{code}}"}""",
        };
        using var http = new HttpClient(server);
        var client = new HostedTranscriptionClient("https://transcription.example.test", () => "token", http,
            new HostedTranscriptionRequestStore(_root), () => "owner-a", (gap, ct) => { delays++; return Task.Delay(1, ct); });

        var error = await Assert.ThrowsAsync<Temno.Core.Account.HostedApiException>(() =>
            client.TranscribeAsync(Audio, "en", new SyncProgress(reports.Add)));

        Assert.Equal(503, error.StatusCode);
        Assert.Equal(code, error.Code);
        Assert.Equal(expectedMessage, error.Message);
        Assert.Equal(1, server.UploadRequests);
        Assert.Equal(0, delays);
        Assert.DoesNotContain(reports, r => r.Contains("Connection interrupted", StringComparison.Ordinal));
        Assert.Empty(new HostedTranscriptionRequestStore(_root).Pending("owner-a", "https://transcription.example.test"));

        await client.ResumePendingAsync(new NoAudioPreparation());
        Assert.Equal(1, server.UploadRequests);
    }

    [Fact]
    public async Task Non_transient_refusal_during_part_upload_fails_fast_and_preserves_upload_journal_without_exhausting_quota()
    {
        var delays = 0;
        using var server = new TranscriptionServer
        {
            MaxLiveUploads = 2,
            PartStatus = HttpStatusCode.ServiceUnavailable,
            PartErrorBody = """{"code":"transcription_not_ready"}""",
        };
        using var http = new HttpClient(server);
        var client = new HostedTranscriptionClient("https://transcription.example.test", () => "token", http,
            new HostedTranscriptionRequestStore(_root), () => "owner-a", (gap, ct) => { delays++; return Task.Delay(1, ct); });

        // Repeat the refusal twice (matching the 2-slot live upload limit on the server).
        for (var i = 0; i < 2; i++)
        {
            var error = await Assert.ThrowsAsync<Temno.Core.Account.HostedApiException>(() => client.TranscribeAsync(Audio, "en", null));
            Assert.Equal(503, error.StatusCode);
            Assert.Equal("transcription_not_ready", error.Code);
        }
        Assert.Equal(0, delays);
        Assert.Equal(1, server.Uploads);
        Assert.Equal(1, server.UploadRequests);
        var pending = Assert.Single(new HostedTranscriptionRequestStore(_root).Pending("owner-a", "https://transcription.example.test"));
        Assert.NotNull(pending.UploadId);
        Assert.False(pending.SubmitStarted);

        // Once readiness recovers, the third attempt reuses the saved UploadId instead of hitting 429 transcription_quota.
        server.PartStatus = null;
        server.PartErrorBody = null;
        Assert.Equal("recognized", (await client.TranscribeAsync(Audio, "en", null)).Text);
        Assert.Equal(1, server.Uploads);
        Assert.Equal(1, server.Admissions);
    }

    [Fact]
    public async Task Non_transient_refusal_during_finalize_fails_fast_and_preserves_upload_journal()
    {
        var delays = 0;
        using var server = new TranscriptionServer
        {
            MaxLiveUploads = 2,
            FinalizeStatus = HttpStatusCode.ServiceUnavailable,
            FinalizeErrorBody = """{"code":"transcription_not_ready"}""",
        };
        using var http = new HttpClient(server);
        var client = new HostedTranscriptionClient("https://transcription.example.test", () => "token", http,
            new HostedTranscriptionRequestStore(_root), () => "owner-a", (gap, ct) => { delays++; return Task.Delay(1, ct); });

        var error = await Assert.ThrowsAsync<Temno.Core.Account.HostedApiException>(() => client.TranscribeAsync(Audio, "en", null));
        Assert.Equal(503, error.StatusCode);
        Assert.Equal("transcription_not_ready", error.Code);
        Assert.Equal(0, delays);
        var pending = Assert.Single(new HostedTranscriptionRequestStore(_root).Pending("owner-a", "https://transcription.example.test"));
        Assert.NotNull(pending.UploadId);
        Assert.False(pending.SubmitStarted);

        server.FinalizeStatus = null;
        server.FinalizeErrorBody = null;
        Assert.Equal("recognized", (await client.TranscribeAsync(Audio, "en", null)).Text);
        Assert.Equal(1, server.Uploads);
        Assert.Equal(1, server.Admissions);
    }

    [Fact]
    public async Task Non_transient_refusal_after_ambiguous_upload_create_preserves_upload_key()
    {
        var delays = 0;
        using var server = new TranscriptionServer
        {
            MaxLiveUploads = 2,
            FailPhase = "upload",
            RefuseUploadAfterFirstCommit = true,
            UploadErrorBody = """{"code":"transcription_not_ready"}""",
        };
        using var http = new HttpClient(server);
        var client = new HostedTranscriptionClient("https://transcription.example.test", () => "token", http,
            new HostedTranscriptionRequestStore(_root), () => "owner-a", (gap, ct) => { delays++; return Task.Delay(1, ct); });

        var error = await Assert.ThrowsAsync<Temno.Core.Account.HostedApiException>(() => client.TranscribeAsync(Audio, "en", null));
        Assert.Equal(503, error.StatusCode);
        Assert.Equal("transcription_not_ready", error.Code);
        Assert.Equal(1, delays);
        Assert.Equal(2, server.UploadRequests);
        Assert.Equal(1, server.Uploads);
        var pending = Assert.Single(new HostedTranscriptionRequestStore(_root).Pending("owner-a", "https://transcription.example.test"));
        Assert.Null(pending.UploadId);
        var savedUploadKey = pending.UploadKey;

        server.RefuseUploadAfterFirstCommit = false;
        server.UploadStatus = null;
        Assert.Equal("recognized", (await client.TranscribeAsync(Audio, "en", null)).Text);
        Assert.Equal(1, server.Uploads);
        Assert.Equal(savedUploadKey, Assert.Single(new HostedTranscriptionRequestStore(_root).Pending("owner-a", "https://transcription.example.test")).UploadKey);
    }

    [Fact]
    public async Task Non_transient_refusal_on_preexisting_journal_preserves_upload_key()
    {
        var store = new HostedTranscriptionRequestStore(_root);
        Guid originalKey;
        using (var seeded = await store.AcquireAsync("owner-a", "https://transcription.example.test", Audio.Sha256.ToUpperInvariant(), "en", null, CancellationToken.None))
            originalKey = seeded.Request.UploadKey;

        var delays = 0;
        using var server = new TranscriptionServer
        {
            UploadStatus = HttpStatusCode.ServiceUnavailable,
            UploadErrorBody = """{"code":"transcription_not_ready"}""",
        };
        using var http = new HttpClient(server);
        var client = new HostedTranscriptionClient("https://transcription.example.test", () => "token", http,
            store, () => "owner-a", (gap, ct) => { delays++; return Task.Delay(1, ct); });

        var error = await Assert.ThrowsAsync<Temno.Core.Account.HostedApiException>(() => client.TranscribeAsync(Audio, "en", null));
        Assert.Equal(503, error.StatusCode);
        Assert.Equal("transcription_not_ready", error.Code);
        Assert.Equal(0, delays);
        var pending = Assert.Single(store.Pending("owner-a", "https://transcription.example.test"));
        Assert.Equal(originalKey, pending.UploadKey);
    }

    [Fact]
    public async Task Non_transient_refusal_on_job_admission_fails_fast_and_preserves_submitted_journal()
    {
        var delays = 0;
        using var server = new TranscriptionServer
        {
            AdmissionStatus = HttpStatusCode.ServiceUnavailable,
            AdmissionErrorBody = """{"code":"transcription_not_ready"}""",
        };
        using var http = new HttpClient(server);
        var client = new HostedTranscriptionClient("https://transcription.example.test", () => "token", http,
            new HostedTranscriptionRequestStore(_root), () => "owner-a", (gap, ct) => { delays++; return Task.Delay(1, ct); });

        var error = await Assert.ThrowsAsync<Temno.Core.Account.HostedApiException>(() => client.TranscribeAsync(Audio, "en", null));

        Assert.Equal(503, error.StatusCode);
        Assert.Equal("transcription_not_ready", error.Code);
        Assert.Equal(1, server.AdmissionRequests);
        Assert.Equal(0, delays);
        var pending = Assert.Single(new HostedTranscriptionRequestStore(_root).Pending("owner-a", "https://transcription.example.test"));
        Assert.True(pending.SubmitStarted);

        server.AdmissionStatus = null;
        server.AdmissionErrorBody = null;
        Assert.Equal("recognized", (await client.TranscribeAsync(Audio, "en", null)).Text);
        Assert.Equal(1, server.PartsWritten);
        Assert.Equal(1, server.Admissions);
    }

    [Theory]
    [InlineData(HttpStatusCode.ServiceUnavailable, "{}")]
    [InlineData(HttpStatusCode.ServiceUnavailable, """{"code":"dependency_unavailable"}""")]
    [InlineData(HttpStatusCode.ServiceUnavailable, """{"code":"transcription_store_unavailable"}""")]
    [InlineData(HttpStatusCode.BadGateway, "")]
    [InlineData(HttpStatusCode.InternalServerError, "{}")]
    [InlineData(HttpStatusCode.GatewayTimeout, "")]
    [InlineData(HttpStatusCode.TooManyRequests, """{"code":"transcription_quota"}""")]
    [InlineData(HttpStatusCode.RequestTimeout, "{}")]
    public async Task Transient_http_errors_still_retry_and_recover(HttpStatusCode status, string body)
    {
        var delays = 0;
        var reports = new List<string>();
        using var server = new TranscriptionServer
        {
            UploadStatusOnce = status,
            UploadErrorBody = body,
        };
        using var http = new HttpClient(server);
        var client = new HostedTranscriptionClient("https://transcription.example.test", () => "token", http,
            new HostedTranscriptionRequestStore(_root), () => "owner-a", (gap, ct) => { delays++; return Task.Delay(1, ct); });

        var result = await client.TranscribeAsync(Audio, "en", new SyncProgress(reports.Add));

        Assert.Equal("recognized", result.Text);
        Assert.Equal(2, server.UploadRequests);
        Assert.Equal(1, server.Uploads);
        Assert.Equal(1, server.Admissions);
        Assert.True(delays >= 1);
        Assert.Contains(reports, r => r.Contains("Connection interrupted", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Finalize_conflict_409_still_retries_and_recovers()
    {
        var delays = 0;
        using var server = new TranscriptionServer
        {
            FinalizeConflictOnce = true,
        };
        using var http = new HttpClient(server);
        var client = new HostedTranscriptionClient("https://transcription.example.test", () => "token", http,
            new HostedTranscriptionRequestStore(_root), () => "owner-a", (gap, ct) => { delays++; return Task.Delay(1, ct); });

        var result = await client.TranscribeAsync(Audio, "en", null);

        Assert.Equal("recognized", result.Text);
        Assert.Equal(2, server.FinalizeRequests);
        Assert.Equal(1, server.Admissions);
        Assert.True(delays >= 1);
    }

    [Theory]
    [InlineData("alignment_quality_failed")]
    [InlineData("speaker_attribution_unreliable")]
    [InlineData("speech_span_too_long")]
    [InlineData("executor_retry_exhausted")]
    [InlineData("provider_unfunded")]
    [InlineData(null)]
    public async Task Failed_job_surfaces_specific_message_and_removes_journal(string? jobError)
    {
        using var server = new TranscriptionServer
        {
            FailedJob = true,
            FailedJobError = jobError,
        };
        using var http = new HttpClient(server);
        var client = Client(http);

        var error = await Assert.ThrowsAsync<Temno.Core.Account.HostedApiException>(() => client.TranscribeAsync(Audio, "en", null));

        var expectedCode = jobError ?? "transcription_processing_failed";
        Assert.Equal(expectedCode, error.Code);
        Assert.Equal(Temno.Core.Account.HostedApiErrors.Describe(null, expectedCode, null), error.Message);
        Assert.DoesNotContain("Hosted request failed", error.Message);
        Assert.Empty(new HostedTranscriptionRequestStore(_root).Pending("owner-a", "https://transcription.example.test"));
    }

    [Fact]
    public async Task Cancel_preserves_cancel_intent_and_does_not_hang_on_not_configured()
    {
        var retryDelays = 0;
        using var cancel = new CancellationTokenSource();
        using var server = new TranscriptionServer
        {
            CancelOnStatus = cancel,
            CancelStatus = HttpStatusCode.ServiceUnavailable,
            CancelErrorBody = """{"code":"not_configured"}""",
        };
        using var http = new HttpClient(server);
        var client = new HostedTranscriptionClient("https://transcription.example.test", () => "token", http,
            new HostedTranscriptionRequestStore(_root), () => "owner-a", (gap, ct) =>
            {
                if (!ct.IsCancellationRequested) retryDelays++;
                return Task.Delay(1, ct);
            });

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => client.TranscribeAsync(Audio, "en", null, cancel.Token));

        Assert.Equal(1, server.CancelRequests);
        Assert.Equal(0, retryDelays);
        var pending = Assert.Single(new HostedTranscriptionRequestStore(_root).Pending("owner-a", "https://transcription.example.test"));
        Assert.True(pending.CancelRequested);

        server.CancelStatus = null;
        server.CancelErrorBody = null;
        await client.ResumePendingAsync(new NoAudioPreparation());
        Assert.Empty(new HostedTranscriptionRequestStore(_root).Pending("owner-a", "https://transcription.example.test"));
        Assert.Equal(1, server.Cancellations);
    }

    private sealed class SyncProgress(Action<string> report) : IProgress<string>
    {
        public void Report(string value) => report(value);
    }

    private sealed class SimulatedProcessExit : Exception { }
    private sealed class NoAudioPreparation : IPcmWavPreparer
    {
        public Task<PreparedPcmWav> PrepareAsync(string path, CancellationToken ct = default)
            => throw new InvalidOperationException("Recovery must not prepare audio for an admitted job.");
    }

    private sealed class TranscriptionServer : HttpMessageHandler
    {
        public bool LoseAdmissionResponse;
        public bool CrashAfterAdmission, RejectCancellation, FailedOnce, KeepWorking;
        public bool FinalizeConflictOnce, FailedJob, RefuseUploadAfterFirstCommit;
        public int? MaxLiveUploads;
        public string? FailPhase, CrashPhase, FailedJobError;
        public HttpStatusCode? UploadStatus, UploadStatusOnce, PartStatus, FinalizeStatus, AdmissionStatus, CancelStatus;
        public string? UploadErrorBody, PartErrorBody, FinalizeErrorBody, AdmissionErrorBody, CancelErrorBody;
        public Task? AdmissionWait;
        public TaskCompletionSource AdmissionObserved = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource StatusObserved = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Action? OnStatus;
        public CancellationTokenSource? CancelOnAdmission;
        public CancellationTokenSource? CancelOnStatus;
        public int Admissions, AdmissionRequests, Cancellations, CancelRequests, RequestCancellations, PartsWritten, UploadRequests, FinalizeRequests;
        public int Uploads => _uploads.Count;
        private readonly Dictionary<string, string> _uploads = [];
        private readonly Dictionary<string, string> _jobs = [];
        private readonly HashSet<string> _finalized = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path.EndsWith("/uploads") && request.Method == HttpMethod.Post)
            {
                UploadRequests++;
                if (UploadStatus is { } status) return Error(status, UploadErrorBody);
                if (UploadStatusOnce is { } once) { UploadStatusOnce = null; return Error(once, UploadErrorBody); }
                if (RefuseUploadAfterFirstCommit && _uploads.Count > 0) return Error(HttpStatusCode.ServiceUnavailable, UploadErrorBody);
                var key = request.Headers.GetValues("Idempotency-Key").Single();
                if (!_uploads.TryGetValue(key, out var id))
                {
                    if (MaxLiveUploads is { } cap && _uploads.Count >= cap)
                        return Error(HttpStatusCode.TooManyRequests, """{"code":"transcription_quota"}""");
                    _uploads[key] = id = Guid.NewGuid().ToString();
                }
                Fail("upload");
                return Reply(new { id, partCount = 1 });
            }
            if (path.Contains("/parts/"))
            {
                PartsWritten++;
                if (PartStatus is { } status) return Error(status, PartErrorBody);
                Fail("part");
                return Reply(new { stored = true });
            }
            if (path.Contains("/uploads/") && request.Method == HttpMethod.Get)
                return Reply(new { id = path.Split('/').Last(), state = _finalized.Contains(path.Split('/').Last()) ? "finalized" : "uploading", quotedCredits = 5, storedParts = Array.Empty<int>() });
            if (path.EndsWith("/finalize"))
            {
                FinalizeRequests++;
                if (FinalizeStatus is { } status) return Error(status, FinalizeErrorBody);
                if (FinalizeConflictOnce) { FinalizeConflictOnce = false; return Error(HttpStatusCode.Conflict, """{"code":"transcription_conflict"}"""); }
                _finalized.Add(path.Split('/')[4]);
                Fail("finalize");
                return Reply(new { id = path.Split('/')[4], quotedCredits = 5 });
            }
            if (path.EndsWith("/jobs") && request.Method == HttpMethod.Post)
            {
                AdmissionRequests++;
                if (AdmissionStatus is { } status) return Error(status, AdmissionErrorBody);
                var key = request.Headers.GetValues("Idempotency-Key").Single();
                if (!_jobs.TryGetValue(key, out var id)) { _jobs[key] = id = Guid.NewGuid().ToString(); Admissions++; }
                if (CrashAfterAdmission) { CrashAfterAdmission = false; throw new SimulatedProcessExit(); }
                CancelOnAdmission?.Cancel();
                if (LoseAdmissionResponse) { LoseAdmissionResponse = false; throw new HttpRequestException("Response lost after admission"); }
                AdmissionObserved.TrySetResult();
                if (AdmissionWait is not null) return AdmissionReplyAsync(id);
                return Reply(new { id, status = "queued" });
            }
            if (path.EndsWith("/cancel") || path.EndsWith("/cancel-request"))
            {
                CancelRequests++;
                if (CancelStatus is { } status) return Error(status, CancelErrorBody);
                if (RejectCancellation) return Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable) { Content = new StringContent("{}") });
                if (path.Contains("/submissions/")) RequestCancellations++;
                Cancellations++; return Reply(new { status = "canceled" });
            }
            if (path.EndsWith("/result")) { Fail("result"); return Reply(new { text = "recognized", language = "en", words = Array.Empty<object>() }); }
            if (path.Contains("/jobs/"))
            {
                OnStatus?.Invoke();
                Fail("status");
                CancelOnStatus?.Cancel();
                StatusObserved.TrySetResult();
                if (FailedJob) return Reply(new { id = path.Split('/').Last(), status = "failed", error = FailedJobError });
                return Reply(new { id = path.Split('/').Last(), status = CancelOnStatus is null && !KeepWorking ? "succeeded" : "working" });
            }
            throw new InvalidOperationException("Unexpected fixture request");
        }

        private void Fail(string phase)
        {
            if (CrashPhase == phase) { CrashPhase = null; throw new SimulatedProcessExit(); }
            if (FailPhase == phase && !FailedOnce) { FailedOnce = true; throw new HttpRequestException("Response lost"); }
        }

        private async Task<HttpResponseMessage> AdmissionReplyAsync(string id)
        {
            await AdmissionWait!;
            return await Reply(new { id, status = "queued" });
        }

        private static Task<HttpResponseMessage> Error(HttpStatusCode status, string? body) => Task.FromResult(new HttpResponseMessage(status)
        {
            Content = new StringContent(body ?? "", Encoding.UTF8, "application/json")
        });

        private static Task<HttpResponseMessage> Reply(object value) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(JsonSerializer.Serialize(value), Encoding.UTF8, "application/json")
        });
    }
}
