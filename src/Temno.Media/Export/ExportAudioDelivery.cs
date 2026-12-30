using Temno.Core.Export;
using Temno.Core.IO;
using Temno.Core.Models;
using Temno.Media.Audio;

namespace Temno.Media.Export;

// The queue owns a durable picture and the exact float mix for that picture. Only the
// first attempt needs the renderer. Retries can run in a process that never created it.
internal sealed class ExportAudioDelivery : IDisposable
{
    private readonly ExportRun _run;
    private readonly ExportRecoveryStore.Lease _lease;
    private readonly Timeline _timeline;
    private readonly MediaResolver? _resolver;
    private readonly Func<string, Timeline?>? _lookup;
    private readonly ExportPreset _preset;
    private readonly ExportRange _range;
    private readonly string _output;
    private string? _replaceHash;
    private readonly string _identity;
    private readonly bool _allowMissing;
    private RetainedExport? _record;
    private ExportAudioMeasurement? _measurement;

    internal ExportAudioDelivery(ExportRun run, Timeline timeline, MediaResolver? resolver,
        Func<string, Timeline?>? lookup, ExportPreset preset, ExportRange range, double bitrate, string identity, bool allowMissing,
        ExportRecoveryStore.Lease? lease = null)
    {
        _run = run;
        _timeline = timeline;
        _resolver = resolver;
        _lookup = lookup;
        _preset = preset;
        _range = range;
        _identity = identity;
        _allowMissing = allowMissing;
        _output = Path.GetFullPath(run.Job.OutputPath);
        _lease = lease ?? run.Store.Create(run.Job.Id, EstimateBytes(timeline, preset, range, bitrate), _output);
    }

    internal static long EstimateBytes(Timeline timeline, ExportPreset preset, ExportRange range, double bitrate)
    {
        var seconds = timeline.Rate.SecondsForFrames(range.FrameCount);
        if (preset.Codec == VideoCodec.ProRes)
        {
            // Storage planning only. Scale the per-pixel allowance with the actual output cadence.
            var (w, h) = ExportOutputSize.Resolve(timeline, preset);
            var rate = ExportFrameRate.ResolveOverride(preset.CustomFps, timeline.Rate.FramesPerSecond)
                ?? timeline.Rate.FramesPerSecond;
            var bitsPerPixel = preset.ProResProfile switch
            {
                ProResProfile.Proxy => 0.8, ProResProfile.Lt => 1.8, ProResProfile.Standard => 2.5,
                ProResProfile.Hq => 3.8, _ => 5.6,
            };
            bitrate = rate * w * h * bitsPerPixel / 1_000_000;
        }
        var audioBytesPerSecond = preset.Audio.Codec == "aac" ? preset.Audio.BitrateKbps * 125
            : preset.Audio.SampleRate * preset.Audio.Channels * 3;
        return checked((long)Math.Ceiling(seconds * (48000 * 8 + audioBytesPerSecond + bitrate * 125000)));
    }

    internal void CheckSpace(int done, int total)
    {
        if (done == total || done % Math.Max(1, _timeline.Fps) == 0)
        {
            try { _run.Store.CheckSpace(); }
            catch (IOException ex) { throw new InvalidOperationException(ex.Message, ex); }
        }
    }

    internal string VideoPath => _lease.Video(_preset);
    public void Dispose() => _lease.Dispose();

    private Task<string> IdentityAsync(CancellationToken ct) =>
        ExportRecoveryIdentity.CaptureAsync(_timeline, _preset, _range, _resolver, _lookup, ct, _output, _allowMissing);

    internal async Task PrepareAsync(bool overwrite, Func<Stream, CancellationToken, Task> writeMix, CancellationToken ct)
    {
        if (overwrite && ExportDestination.Inspect(_output) == ExportDestinationKind.File)
            _replaceHash = await ExportRecoveryStore.DigestAsync(_output, ct).ConfigureAwait(false);
        using (var file = new FileStream(_lease.Mix, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            await writeMix(file, ct).ConfigureAwait(false);
        await MasterAsync(ct).ConfigureAwait(false);
    }

    private async Task MasterAsync(CancellationToken ct)
    {
        _run.Stage("Processing audio");
        async Task Write(Stream dest, CancellationToken token)
        {
            using var file = File.OpenRead(_lease.Mix);
            await file.CopyToAsync(dest, token).ConfigureAwait(false);
        }
        File.Delete(_lease.Audio);
        _measurement = await ExportAudioMaster.EncodeAsync(FFmpegResolver.GetFFmpegPath(), _preset.Audio,
            _lease.Audio, Write, ct, level =>
            {
                _measurement = level;
                _run.Job.SetAudioMeasurement(level);
            }).ConfigureAwait(false);
    }

    internal async Task<ExportAudioMeasurement> CompleteAsync(CancellationToken ct)
    {
        // Once the encoder has closed successfully, a pending cancellation must not
        // strand its finished output between verification and the recovery checkpoint.
        _run.Store.CheckSpace();
        var proof = await ExportStreamVerifier.VerifyAsync(VideoPath, _timeline, _preset, _range, null,
            CancellationToken.None).ConfigureAwait(false);
        var videoHash = await ExportRecoveryStore.DigestAsync(VideoPath, CancellationToken.None).ConfigureAwait(false);
        var digest = await ExportRecoveryStore.DigestAsync(_lease.Mix, CancellationToken.None).ConfigureAwait(false);
        var created = _run.Store.Now;
        _record = new RetainedExport(_run.Job.Id, _output, _replaceHash, _timeline.Id, _timeline.Name,
            _range, _preset, _allowMissing, _identity, proof, ExportRecoveryStore.Size(VideoPath), videoHash, ExportRecoveryStore.Size(_lease.Mix),
            digest, created, created.AddDays(7), "Video complete", null, _measurement);
        _lease.Save(_record);
        _run.Job.SetRecovery(_record.Describe());
        _run.Stage("Video complete");
        return await DeliverAsync(false, ct).ConfigureAwait(false);
    }

    internal static async Task RetryAsync(ExportRecoveryStore.Lease lease, RetainedExport record,
        Timeline timeline, MediaResolver resolver, Func<string, Timeline?>? lookup, ExportAudioSettings audio,
        ExportRun run, CancellationToken ct)
    {
        record.Preset.Audio = audio;
        var delivery = new ExportAudioDelivery(run, timeline, resolver, lookup, record.Preset,
            record.Range, 0, record.Identity, record.AllowMissing, lease)
        {
            _record = record,
            _replaceHash = record.ReplaceHash,
        };
        await delivery.DeliverAsync(true, ct).ConfigureAwait(false);
    }

    private async Task<ExportAudioMeasurement> DeliverAsync(bool retry, CancellationToken ct)
    {
        var record = _record!;
        var stagePath = TimelineExporter.StagingPath(_output);
        try
        {
            if (retry)
            {
                _run.Stage("Checking saved video");
                if (await IdentityAsync(ct).ConfigureAwait(false) != record.Identity)
                    throw new InvalidOperationException("The timeline or its media changed. Restore the original edit or start a new export.");
                if (await ExportRecoveryStore.DigestAsync(_lease.Mix, ct).ConfigureAwait(false) != record.MixHash ||
                    await ExportRecoveryStore.DigestAsync(VideoPath, ct).ConfigureAwait(false) != record.VideoHash)
                    throw new InvalidOperationException("The saved picture or audio mix changed. Start a new export.");
                await MasterAsync(ct).ConfigureAwait(false);
            }
            _run.Stage("Muxing audio");
            ct.ThrowIfCancellationRequested();
            Directory.CreateDirectory(Path.GetDirectoryName(stagePath)!);
            await MuxAsync(VideoPath, _lease.Audio, stagePath, _preset.Codec, ct).ConfigureAwait(false);
            _run.Stage("Verifying export");
            if (await ExportStreamVerifier.VerifyAsync(stagePath, _timeline, _preset, _range, _preset.Audio, ct)
                .ConfigureAwait(false) != record.Video)
                throw new InvalidOperationException("The final file did not preserve the encoded video.");
            if (await IdentityAsync(ct).ConfigureAwait(false) != record.Identity)
                throw new InvalidOperationException("The timeline or its media changed. Restore the original edit or start a new export.");

            _run.Stage("Publishing");
            var replace = _replaceHash is not null;
            if (replace && (ExportDestination.Inspect(_output) != ExportDestinationKind.File ||
                await ExportRecoveryStore.DigestAsync(_output, ct).ConfigureAwait(false) != _replaceHash))
                throw new IOException("The destination changed. The existing file was left intact.");
            ct.ThrowIfCancellationRequested();
            File.Move(stagePath, _output, replace);
            _lease.DeleteOnClose = true;
            _run.Job.SetRecovery(null);
            return _measurement!;
        }
        catch (Exception ex)
        {
            record = record with { Stage = _run.Job.Stage ?? "Audio", Measurement = _measurement,
                Error = ex is OperationCanceledException ? "Audio cancelled. The video is saved." : ex.Message };
            _run.Job.SetRecovery(record.Describe());
            _lease.Save(record);
            throw;
        }
        finally { TimelineExporter.DeleteIfExists(stagePath); }
    }

    internal static async Task MuxAsync(string video, string audio, string output, VideoCodec codec, CancellationToken ct)
    {
        var args = $"-hide_banner -nostats -loglevel error -n -i \"{video}\" -i \"{audio}\" " +
            "-map 0:v:0 -map 1:a:0 -c copy " + ExportEncodeArguments.CopyColorFlags(codec == VideoCodec.HevcHdr) +
            $"-movflags +faststart \"{output}\"";
        await ExportAudioMaster.RunAsync(FFmpegResolver.GetFFmpegPath(), args, null, ct).ConfigureAwait(false);
    }
}
