using System.Collections.Concurrent;
using System.Security.Cryptography;
using Temno.Core.Export;
using Temno.Core.IO;
using Temno.Core.Models;
using Temno.Media.Audio;
using Temno.Media.Compositing;
using Temno.Media.Export;
using Temno.Media.Hardware;
using Xunit;

namespace Temno.Core.Tests;

public sealed class ExportRecoveryTests : IDisposable
{
    private const string Sentinel = "another application saved this file";
    private readonly string _root = Directory.CreateTempSubdirectory("temno_recovery_").FullName;
    private readonly ExportRange _range = new(9, 39);
    private readonly ExportPreset _preset = new("Software AVC", bitrateMbps: 2);
    private readonly MediaResolver _resolver;
    private readonly Timeline _timeline = new()
    {
        Width = 160, Height = 90, Fps = 30,
        Tracks =
        [
            new Track { Clips = [new Clip { MediaRef = "source", DurationFrames = 60 }] },
            new Track { Type = ClipType.audio, Clips = [new Clip
            {
                MediaRef = "source", MediaType = ClipType.audio, SourceClipType = ClipType.video, DurationFrames = 60,
            }] },
        ],
    };
    private string Source => Path.Combine(_root, "recording.mp4");
    private string Storage => Path.Combine(_root, "recovery");
    private string Saved(ExportJob job, string name = "video.mp4") => Path.Combine(Storage, job.Id, name);

    public ExportRecoveryTests()
    {
        var manifest = new MediaManifest
        {
            Entries = [new MediaManifestEntry
            {
                Id = "source", Type = ClipType.video, Source = MediaSource.External(Source),
                HasAudio = true, Duration = 2, SourceWidth = 160, SourceHeight = 90, SourceFps = 30,
            }],
        };
        _resolver = new MediaResolver(() => manifest, () => null);
    }

    public void Dispose() => Directory.Delete(_root, recursive: true);

    private Task WriteSource() => FfmpegFixture.RunAsync("-v", "error", "-f", "lavfi", "-i",
        "testsrc2=size=160x90:rate=30:duration=2", "-f", "lavfi", "-i", "sine=frequency=880:sample_rate=48000:duration=2",
        "-c:v", "libx264", "-preset", "ultrafast", "-c:a", "aac", "-ac", "2", Source);

    private ExportJob Start(ExportJobQueue queue, string file = "result.mp4")
    {
        var exporter = new TimelineExporter(new CpuCompositor(), new ExportFrameSource(), _resolver,
            acceleration: HardwareAccelerationMode.Software, ownsFrameSource: true);
        return queue.EnqueueVideo(exporter, _timeline, _preset, Path.Combine(_root, file), overwrite: false, range: _range);
    }

    private ExportJobQueue Reopen(Func<DateTimeOffset>? clock = null)
    {
        var queue = new ExportJobQueue(new ExportRecoveryStore(Storage, now: clock));
        queue.RestoreRecoveries();
        return queue;
    }

    private static async Task Settle(ExportJobQueue queue, ExportJob job, ExportJobState state)
    {
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void Check(ExportJob changed)
        {
            if (ReferenceEquals(changed, job) && job.State.IsFinished()) done.TrySetResult();
        }
        queue.JobChanged += Check;
        try
        {
            Check(job);
            await done.Task.WaitAsync(TimeSpan.FromSeconds(60));
            Assert.True(job.State == state, $"Expected {state}, got {job.State} at {job.Stage}. {job.Error}");
        }
        finally { queue.JobChanged -= Check; }
    }

    private static void TakeDestination(ExportJob job)
    {
        if (job.State == ExportJobState.Rendering && job.Stage == "Muxing audio" && !File.Exists(job.OutputPath))
            File.WriteAllText(job.OutputPath, Sentinel);
    }

    private async Task<ExportJob> Retain(ExportJobQueue queue)
    {
        await WriteSource();
        queue.JobChanged += TakeDestination;
        var failed = Start(queue);
        try { await Settle(queue, failed, ExportJobState.Failed); }
        finally { queue.JobChanged -= TakeDestination; }
        Assert.True(failed.Recovery is not null, failed.Error);
        Assert.Equal(Sentinel, File.ReadAllText(failed.OutputPath));
        File.Delete(failed.OutputPath);
        Assert.Equal(_range.FrameCount, failed.CurrentFrame);
        Assert.True(failed.Recovery.Bytes >= new FileInfo(Saved(failed)).Length);
        Assert.True(File.Exists(Saved(failed, "mix.f32")));
        return failed;
    }

    [Fact]
    public async Task FailedPublish_RetryCanFailAgainThenReopenAndChangeAudioWithoutRendering()
    {
        if (!FfmpegFixture.IsAvailable) return;
        var queue = Reopen();
        var stages = new ConcurrentQueue<string?>();
        queue.JobChanged += job => stages.Enqueue(job.Stage);
        var failed = await Retain(queue);
        Assert.Contains("Rendering video", stages);
        Assert.Contains("Video complete", stages);
        var proof = await ExportStreamVerifier.VerifyAsync(Saved(failed), _timeline, _preset, _range, null, default);
        var changed = _preset.Audio with { SampleRate = 44100, BitrateKbps = 192 };
        stages.Clear();
        queue.JobChanged += TakeDestination;
        var second = queue.RetryAudio(failed.Id, _timeline, _resolver, null, changed);
        await Settle(queue, second, ExportJobState.Failed);
        Assert.Equal(Sentinel, File.ReadAllText(failed.OutputPath));
        File.Delete(failed.OutputPath);
        Assert.DoesNotContain("Rendering video", stages);
        Assert.NotNull(second.Recovery);
        Assert.Equal(failed.Id, second.Id);

        var reopened = Reopen();
        var restored = Assert.Single(reopened.Jobs);
        Assert.Equal(failed.Id, restored.Id);
        Assert.Equal(changed, restored.Recovery?.Audio);
        var timeline = ProjectFile.Decode(new ProjectFile { Timelines = [_timeline] }.Encode()).Timelines.Single();
        reopened.JobChanged += job => stages.Enqueue(job.Stage);
        var completed = reopened.RetryAudio(restored.Id, timeline, _resolver, null, changed);
        await Settle(reopened, completed, ExportJobState.Completed);
        Assert.Contains("Processing audio", stages);
        Assert.DoesNotContain("Rendering video", stages);
        Assert.Equal(proof, await ExportStreamVerifier.VerifyAsync(completed.OutputPath, timeline, _preset, _range, changed, default));
        var decoded = await new FfmpegAudioSource().ReadAudioAsync(completed.OutputPath, 44100, 2);
        Assert.Contains(decoded.Samples, sample => Math.Abs(sample) > 0.01);
        Assert.Null(completed.Recovery);
        Assert.Null(completed.EncoderName);
        Assert.Equal(0, completed.CurrentFrame);
        Assert.Empty(Reopen().Jobs);
        Assert.False(File.Exists(Saved(failed)));
        Assert.False(File.Exists(Saved(failed, "mix.f32")));
        Assert.True(File.Exists(Source));
    }

    [Fact]
    public async Task PendingRetry_IsExclusiveAndCancelledMuxKeepsVideoForNextAttempt()
    {
        if (!FfmpegFixture.IsAvailable) return;
        var queue = Reopen();
        var failed = await Retain(queue);
        var original = File.ReadAllBytes(Saved(failed));
        ExportJob Retry() => queue.RetryAudio(failed.Id, _timeline, _resolver, null, _preset.Audio);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        queue.Enqueue("blocker", Path.Combine(_root, "other.mp4"), (_, _) => release.Task);
        void CancelMux(ExportJob job)
        {
            if (job.Id == failed.Id && job.State == ExportJobState.Rendering && job.Stage == "Muxing audio")
                queue.Cancel(job.Id);
        }
        queue.JobChanged += CancelMux;
        ExportJob retry;
        try
        {
            retry = Retry();
            Assert.Equal(ExportJobState.Waiting, retry.State);
            Assert.Throws<InvalidOperationException>(() => Retry());
            Assert.False(queue.DiscardRecovery(failed.Id));
        }
        finally { release.TrySetResult(); }
        await Settle(queue, retry, ExportJobState.Cancelled);
        queue.JobChanged -= CancelMux;
        Assert.False(File.Exists(failed.OutputPath));
        Assert.Equal(original, File.ReadAllBytes(Saved(failed)));
        Assert.NotNull(retry.Recovery);
        await Settle(queue, Retry(), ExportJobState.Completed);
    }

    [Theory]
    [InlineData("edit")]
    [InlineData("replace")]
    [InlineData("missing")]
    [InlineData("video.mp4")]
    [InlineData("mix.f32")]
    public async Task Retry_RefusesChangedInputsOrDamagedAssets(string problem)
    {
        if (!FfmpegFixture.IsAvailable) return;
        var failed = await Retain(Reopen());
        var queue = Reopen();
        if (problem == "edit") _timeline.Tracks[0].Clips[0].Transform.Rotation = 12;
        else if (problem == "missing") File.Delete(Saved(failed));
        else
        {
            var path = problem == "replace" ? Source : Saved(failed, problem);
            var stamp = File.GetLastWriteTimeUtc(path);
            var bytes = File.ReadAllBytes(path);
            bytes[bytes.Length / 2] ^= 1;
            File.WriteAllBytes(path, bytes);
            File.SetLastWriteTimeUtc(path, stamp);
        }
        ExportJob? retry = null;
        try { retry = queue.RetryAudio(failed.Id, _timeline, _resolver, null, _preset.Audio); }
        catch (InvalidOperationException e) { Assert.False(string.IsNullOrWhiteSpace(e.Message)); }
        if (retry is not null)
        {
            await Settle(queue, retry, ExportJobState.Failed);
            Assert.False(string.IsNullOrWhiteSpace(retry.Error));
        }
        Assert.False(File.Exists(failed.OutputPath));
        if (problem is "edit" or "replace") Assert.True(File.Exists(Saved(failed)));
    }

    [Fact]
    public async Task MultipleJobs_DiscardAndExpiryOnlyRemoveTheirOwnAssets()
    {
        if (!FfmpegFixture.IsAvailable) return;
        await WriteSource();
        var original = SHA256.HashData(File.ReadAllBytes(Source));
        var queue = Reopen();
        queue.JobChanged += TakeDestination;
        var a = Start(queue, "first.mp4");
        var b = Start(queue, "second.mp4");
        await Settle(queue, a, ExportJobState.Failed);
        await Settle(queue, b, ExportJobState.Failed);
        Assert.Equal(2, Reopen().Jobs.Count);
        Assert.True(queue.DiscardRecovery(a.Id));
        Assert.False(File.Exists(Saved(a)));
        Assert.True(File.Exists(Saved(b)));
        var expiry = b.Recovery!.ExpiresAt;
        var later = Reopen(() => expiry.AddMinutes(1));
        Assert.False(File.Exists(Saved(b)));
        Assert.Throws<InvalidOperationException>(() => later.RetryAudio(b.Id, _timeline, _resolver, null, _preset.Audio));
        Assert.Equal(Sentinel, File.ReadAllText(a.OutputPath));
        Assert.Equal(Sentinel, File.ReadAllText(b.OutputPath));
        Assert.Equal(original, SHA256.HashData(File.ReadAllBytes(Source)));
    }

    [Fact]
    public async Task CancelledWaitingRetry_ReservesUntilCancellationAndDoesNotOrphanLease()
    {
        if (!FfmpegFixture.IsAvailable) return;
        var queue = Reopen();
        var failed = await Retain(queue);
        var later = new ExportRecoveryStore(Storage, now: () => failed.Recovery!.ExpiresAt.AddHours(1));
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        queue.Enqueue("blocker", Path.Combine(_root, "other.mp4"), (_, _) => release.Task);
        try
        {
            var waiting = queue.RetryAudio(failed.Id, _timeline, _resolver, null, _preset.Audio);
            Assert.Empty(later.Scan());
            Assert.True(File.Exists(Saved(failed)));
            Assert.True(queue.Cancel(waiting.Id));
            Assert.Single(Reopen().Jobs);
            Assert.True(queue.DiscardRecovery(failed.Id));
        }
        finally { release.TrySetResult(); }
    }

    [Fact]
    public async Task ActiveLease_ProtectsExpiredMovieAcrossIndependentStoreScans()
    {
        if (!FfmpegFixture.IsAvailable) return;
        var failed = await Retain(Reopen());
        var afterExpiry = failed.Recovery!.ExpiresAt.AddMinutes(1);
        var later = new ExportRecoveryStore(Storage, now: () => afterExpiry);
        using (new ExportRecoveryStore(Storage).Open(failed.Id))
        {
            Assert.Empty(later.Scan());
            Assert.False(later.Discard(failed.Id));
            Assert.True(File.Exists(Saved(failed)));
            Assert.True(File.Exists(Saved(failed, "mix.f32")));
        }
        Assert.Empty(later.Scan());
        Assert.False(File.Exists(Saved(failed)));
        Assert.False(File.Exists(Saved(failed, "mix.f32")));
    }

    [Fact]
    public void StorageCap_RefusesReservationWithoutTouchingUnrelatedFiles()
    {
        var store = new ExportRecoveryStore(Storage, maxBytes: 32, freeBytes: () => 10L << 30);
        Directory.CreateDirectory(Storage);
        var unrelated = Path.Combine(Storage, "video.mp4");
        File.WriteAllText(unrelated, Sentinel);
        var id = Guid.NewGuid().ToString();
        Assert.Throws<IOException>(() => store.Create(id, 33, Path.Combine(_root, "result.mp4")));
        Assert.Equal(Sentinel, File.ReadAllText(unrelated));
        Assert.False(Directory.Exists(Path.Combine(Storage, id)));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task LowDiskOrCancelledRender_LeavesNoPartialMovie(bool lowDisk)
    {
        if (!FfmpegFixture.IsAvailable) return;
        await WriteSource();
        var queue = lowDisk ? new ExportJobQueue(new ExportRecoveryStore(Storage, freeBytes: () => 0)) : Reopen();
        var rendered = false;
        queue.JobChanged += job =>
        {
            if (job.Stage != "Rendering video" || job.State != ExportJobState.Rendering) return;
            rendered = true;
            if (!lowDisk) queue.Cancel(job.Id);
        };
        var job = Start(queue);
        await Settle(queue, job, lowDisk ? ExportJobState.Failed : ExportJobState.Cancelled);
        Assert.Equal(!lowDisk, rendered);
        Assert.Null(job.Recovery);
        Assert.False(File.Exists(job.OutputPath));
        Assert.False(File.Exists(Saved(job)));
        Assert.Empty(Reopen().Jobs);
    }

    [Fact]
    public async Task ApprovedReplacement_ChangedAtPublication_PreservesTheNewFileAndRetryNeedsOriginal()
    {
        if (!FfmpegFixture.IsAvailable) return;
        await WriteSource();
        var queue = Reopen();
        var output = Path.Combine(_root, "occupied.mp4");
        File.WriteAllText(output, "prior");
        var exporter = new TimelineExporter(new CpuCompositor(), new ExportFrameSource(), _resolver,
            acceleration: HardwareAccelerationMode.Software, ownsFrameSource: true);
        void Replace(ExportJob j)
        {
            if (j.State == ExportJobState.Rendering && j.Stage == "Publishing")
                File.WriteAllText(output, Sentinel);
        }
        queue.JobChanged += Replace;
        var failed = queue.EnqueueVideo(exporter, _timeline, _preset, output, overwrite: true, range: _range);
        await Settle(queue, failed, ExportJobState.Failed);
        queue.JobChanged -= Replace;
        Assert.Equal(Sentinel, File.ReadAllText(output));
        Assert.NotNull(failed.Recovery);
        var retry = queue.RetryAudio(failed.Id, _timeline, _resolver, null, _preset.Audio);
        await Settle(queue, retry, ExportJobState.Failed);
        Assert.Equal(Sentinel, File.ReadAllText(output));
        File.Delete(output);
        await Settle(queue, queue.RetryAudio(failed.Id, _timeline, _resolver, null, _preset.Audio), ExportJobState.Failed);
        Assert.False(File.Exists(output));
        File.WriteAllText(output, "prior");
        await Settle(queue, queue.RetryAudio(failed.Id, _timeline, _resolver, null, _preset.Audio), ExportJobState.Completed);
        Assert.True(new FileInfo(output).Length > 1000);
        Assert.Empty(Reopen().Jobs);
    }

    [Fact]
    public async Task ExportDestination_CannotReplaceAnInputRecording()
    {
        if (!FfmpegFixture.IsAvailable) return;
        await WriteSource();
        var queue = Reopen();
        var original = SHA256.HashData(File.ReadAllBytes(Source));
        using var exporter = new TimelineExporter(new CpuCompositor(), new ExportFrameSource(), _resolver,
            acceleration: HardwareAccelerationMode.Software, ownsFrameSource: true);
        var failed = queue.EnqueueVideo(exporter, _timeline, _preset, Source, overwrite: true, range: _range);
        await Settle(queue, failed, ExportJobState.Failed);
        Assert.Equal(0, failed.CurrentFrame);
        Assert.Equal(original, SHA256.HashData(File.ReadAllBytes(Source)));
    }

    [Fact]
    public async Task PostVideoCancellation_CheckpointRemainsUsable()
    {
        if (!FfmpegFixture.IsAvailable) return;
        await WriteSource();
        var queue = Reopen();
        queue.JobChanged += job =>
        {
            if (job.State == ExportJobState.Rendering && job.Stage == "Video complete")
                queue.Cancel(job.Id);
        };
        var cancelled = Start(queue);
        await Settle(queue, cancelled, ExportJobState.Cancelled);
        Assert.NotNull(cancelled.Recovery);
        Assert.True(File.Exists(Saved(cancelled)));
        var reopened = Reopen();
        var retry = reopened.RetryAudio(cancelled.Id, _timeline, _resolver, null, _preset.Audio);
        await Settle(reopened, retry, ExportJobState.Completed);
        Assert.Equal(0, retry.CurrentFrame);
        Assert.False(File.Exists(Saved(cancelled)));
    }


    [Fact]
    public async Task LockedTemporaryAudio_LeavesNoPublishedJobAfterRestart()
    {
        if (!FfmpegFixture.IsAvailable || !OperatingSystem.IsWindows()) return;
        await WriteSource();
        var queue = Reopen();
        FileStream? locked = null;
        queue.JobChanged += job =>
        {
            if (job.State == ExportJobState.Rendering && job.Stage == "Publishing")
                locked = File.OpenRead(Saved(job, "audio.mov"));
        };
        var done = Start(queue);
        try
        {
            await Settle(queue, done, ExportJobState.Completed);
            Assert.NotNull(locked);
            Assert.True(File.Exists(done.OutputPath));
            Assert.False(File.Exists(Saved(done)));
            Assert.Empty(Reopen().Jobs);
        }
        finally { locked?.Dispose(); }
        Assert.Empty(Reopen().Jobs);
        Assert.False(Directory.Exists(Path.Combine(Storage, done.Id)));
    }

    [Fact]
    public void ProResStorage_AccountsForRateAndProfileAndChecksActualBytes()
    {
        var preset = new ExportPreset("ProRes", VideoCodec.ProRes, ExportResolution.R4k);
        var hq = ExportAudioDelivery.EstimateBytes(_timeline, preset, _range, 1);
        preset.CustomFps = 60;
        var fast = ExportAudioDelivery.EstimateBytes(_timeline, preset, _range, 1);
        preset.ProResProfile = ProResProfile.Proxy;
        var proxy = ExportAudioDelivery.EstimateBytes(_timeline, preset, _range, 1);
        Assert.True(fast > hq && hq > proxy);

        var store = new ExportRecoveryStore(Storage, maxBytes: 1024);
        using var lease = store.Create(Guid.NewGuid().ToString(), 512, Path.Combine(_root, "test.mov"));
        File.WriteAllBytes(lease.Video(preset), new byte[1025]);
        Assert.Throws<IOException>(() => store.CheckSpace());
    }
}
