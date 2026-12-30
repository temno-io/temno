using System.Security.Cryptography;
using System.Text.Json;
using Temno.Core.Export;
using Temno.Core.IO;
using Temno.Core.Models;
using Temno.Media.Audio;

namespace Temno.Media.Export;

public sealed record ExportRecoveryInfo(string TimelineId, string TimelineName, ExportAudioSettings Audio,
    long Bytes, DateTimeOffset ExpiresAt, string Stage, ExportAudioMeasurement? Measurement, string? UnavailableReason);

internal sealed record RetainedExport(string Id, string OutputPath, string? ReplaceHash, string TimelineId,
    string TimelineName, ExportRange Range, ExportPreset Preset, bool AllowMissing, string Identity, ExportVideoProof Video,
    long VideoBytes, string VideoHash, long MixBytes, string MixHash, DateTimeOffset Created, DateTimeOffset ExpiresAt,
    string Stage, string? Error, ExportAudioMeasurement? Measurement)
{
    public ExportRecoveryInfo Describe(string? unavailable = null) =>
        new(TimelineId, TimelineName, Preset.Audio, VideoBytes + MixBytes, ExpiresAt, Stage, Measurement, unavailable);
}

// Only locally generated GUID directories and fixed private leaf names are ever removed.
// A lease stays exclusive through publish, including across processes sharing the same app data.
internal sealed class ExportRecoveryStore
{
    private const long ReserveBytes = 512L << 20;
    private const int MaxJobs = 8;
    private static readonly object Gate = new();
    private readonly string _root;
    private readonly long _maxBytes;
    private readonly Func<long> _free;
    private readonly Func<DateTimeOffset> _now;

    internal ExportRecoveryStore(string root, long maxBytes = 64L << 30, Func<long>? freeBytes = null,
        Func<DateTimeOffset>? now = null)
    {
        _root = Path.GetFullPath(root);
        _maxBytes = maxBytes;
        _free = freeBytes ?? (() => new DriveInfo(Path.GetPathRoot(_root)!).AvailableFreeSpace);
        _now = now ?? (() => DateTimeOffset.UtcNow);
    }

    internal static ExportRecoveryStore Default { get; } =
        new(Path.Combine(UserDataRoots.LocalAppDataRoot, "export-recovery"));

    internal DateTimeOffset Now => _now();

    internal Lease Create(string id, long estimate, string outputPath)
    {
        lock (Gate)
        {
            if (ExportDestination.IsWithin(_root, outputPath))
                throw new InvalidOperationException("Choose a destination outside export recovery storage.");
            Directory.CreateDirectory(_root);
            if (!PlainDirectory(_root)) throw new IOException("Export recovery storage is unavailable.");
            Scan();
            CheckSpace(estimate, creating: true);
            var dir = Folder(id);
            if (Path.Exists(dir)) throw new IOException("The export recovery folder is already in use.");
            Directory.CreateDirectory(dir);
            var lease = Acquire(id, create: true);
            lease.DeleteOnClose = true;
            return lease;
        }
    }

    // A bitrate estimate is only an admission check. Profile-based codecs, stream copies
    // and VBR can exceed it. Recheck actual bytes while encoding and before committing.
    internal void CheckSpace(long additional = 0, bool creating = false)
    {
        lock (Gate)
        {
            var count = 0;
            long used = 0;
            foreach (var dir in Directory.EnumerateDirectories(_root))
            {
                if (!Guid.TryParseExact(Path.GetFileName(dir), "D", out _) || !PlainDirectory(dir)) continue;
                count++;
                used += Size(Path.Combine(dir, "video.mp4")) + Size(Path.Combine(dir, "video.mov"))
                    + Size(Path.Combine(dir, "mix.f32")) + Size(Path.Combine(dir, "audio.mov"));
            }
            if ((creating && count >= MaxJobs) || additional > _maxBytes - used || additional > _free() - ReserveBytes)
                throw new IOException("Not enough export recovery space. Free local disk space or discard retained exports.");
        }
    }

    internal Lease Open(string id)
    {
        lock (Gate)
        {
            var lease = Acquire(id);
            try
            {
                var record = lease.Read();
                if (Unavailable(record) is { } error) throw new InvalidOperationException(error);
                if (_free() < ReserveBytes) throw new IOException("Free local disk space to retry audio.");
                return lease;
            }
            catch
            {
                lease.Dispose();
                throw;
            }
        }
    }

    private string Folder(string id) => Guid.TryParseExact(id, "D", out _)
        ? Path.Combine(_root, id) : throw new InvalidDataException("Invalid export recovery ID.");

    private Lease Acquire(string id, bool create = false)
    {
        var dir = Folder(id);
        if (!PlainDirectory(_root) || !PlainDirectory(dir))
            throw new IOException("The retained export folder is missing or unavailable.");
        var file = Path.Combine(dir, "active");
        var state = ExportDestination.Inspect(file);
        if (state != (create ? ExportDestinationKind.Absent : ExportDestinationKind.File))
            throw new IOException("Invalid recovery lock.");
        return new Lease(dir, new FileStream(file, create ? FileMode.CreateNew : FileMode.Open, FileAccess.ReadWrite, FileShare.None));
    }

    internal List<RetainedExport> Scan()
    {
        lock (Gate)
        {
            var records = new List<RetainedExport>();
            if (!PlainDirectory(_root)) return records;
            foreach (var dir in Directory.EnumerateDirectories(_root))
            {
                var id = Path.GetFileName(dir);
                if (!Guid.TryParseExact(id, "D", out _) || !PlainDirectory(dir)) continue;
                try
                {
                    using var lease = Acquire(id);
                    try
                    {
                        var record = lease.Read();
                        if (record.ExpiresAt <= Now) lease.DeleteOnClose = true;
                        else records.Add(record);
                    }
                    catch (Exception ex) when (ex is InvalidDataException or JsonException or FileNotFoundException)
                    {
                        // An interrupted preparation has no committed picture.
                        lease.DeleteOnClose = lease.CleanupPending || !File.Exists(lease.RecordPath) ||
                            Directory.GetLastWriteTimeUtc(dir) < Now.UtcDateTime.AddDays(-7);
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* active or inaccessible */ }
            }
            return records;
        }
    }

    internal bool Discard(string id)
    {
        lock (Gate)
        {
            try
            {
                using var lease = Acquire(id);
                lease.DeleteOnClose = true;
                return true;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
        }
    }

    private static bool PlainDirectory(string dir) => Directory.Exists(dir) &&
        !File.GetAttributes(dir).HasFlag(FileAttributes.ReparsePoint);
    internal static long Size(string path) => ExportDestination.Inspect(path) == ExportDestinationKind.File
        ? new FileInfo(path).Length : 0;

    internal string? Unavailable(RetainedExport record)
    {
        if (record.ExpiresAt <= Now) return "The retained video expired. Start a new export.";
        var folder = Folder(record.Id);
        if (!PlainDirectory(folder) || Size(Path.Combine(folder, VideoName(record.Preset))) != record.VideoBytes ||
            Size(Path.Combine(folder, "mix.f32")) != record.MixBytes)
            return "The retained video or mix is missing or incomplete. Start a new export.";
        return null;
    }

    internal static string VideoName(ExportPreset preset) =>
        preset.Codec is VideoCodec.ProRes or VideoCodec.HevcHdr ? "video.mov" : "video.mp4";

    internal static async Task<string> DigestAsync(string path, CancellationToken ct)
    {
        using var file = File.OpenRead(path);
        return Convert.ToHexString(await SHA256.HashDataAsync(file, ct).ConfigureAwait(false));
    }

    internal sealed class Lease(string directory, FileStream handle) : IDisposable
    {
        internal string RecordPath => Path.Combine(directory, "job.record");
        internal string Mix => Path.Combine(directory, "mix.f32");
        internal string Audio => Path.Combine(directory, "audio.mov");
        internal string Video(ExportPreset preset) => Path.Combine(directory, VideoName(preset));
        internal bool DeleteOnClose { get; set; }
        internal bool CleanupPending => handle.Length != 0;

        internal RetainedExport Read()
        {
            if (handle.Length != 0) throw new InvalidDataException("Recovery cleanup is pending.");
            if (Size(RecordPath) is <= 0 or > 1048576) throw new InvalidDataException("Invalid export record.");
            var bytes = File.ReadAllBytes(RecordPath);
            if (bytes.Length <= 32 || !SHA256.HashData(bytes.AsSpan(32)).AsSpan().SequenceEqual(bytes.AsSpan(0, 32)))
                throw new InvalidDataException("Damaged export record.");
            var r = JsonSerializer.Deserialize<RetainedExport>(bytes.AsSpan(32));
            if (r == null || r.Id != Path.GetFileName(directory) || r.Preset?.Audio == null || r.Video == null ||
                r.MixBytes <= 0 || r.VideoBytes <= 0 || !Path.IsPathFullyQualified(r.OutputPath))
                throw new InvalidDataException("Incomplete export record.");
            return r;
        }

        internal void Save(RetainedExport record)
        {
            var bytes = JsonSerializer.SerializeToUtf8Bytes(record);
            var temp = RecordPath + ".new";
            File.Delete(temp);
            using (var f = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                f.Write(SHA256.HashData(bytes));
                f.Write(bytes);
                f.Flush(flushToDisk: true);
            }
            File.Move(temp, RecordPath, true);
            DeleteOnClose = false;
        }

        public void Dispose()
        {
            var clean = true;
            try
            {
                if (DeleteOnClose)
                {
                    // Persist retirement first. An antivirus lock on any one file must
                    // neither resurrect a delivered job nor prevent deleting its siblings.
                    try { handle.SetLength(1); handle.Flush(true); }
                    catch (IOException) { /* still attempt every deletion */ }
                    clean &= Remove(RecordPath);
                    clean &= Remove(Path.Combine(directory, "video.mp4"));
                    clean &= Remove(Path.Combine(directory, "video.mov"));
                    clean &= Remove(Mix);
                }
                clean &= Remove(Audio);
                clean &= Remove(RecordPath + ".new");
            }
            finally { handle.Dispose(); }
            if (!DeleteOnClose || !clean || !Remove(Path.Combine(directory, "active"))) return;
            try { Directory.Delete(directory); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* concurrent scan */ }
        }

        private static bool Remove(string path)
        {
            try { File.Delete(path); return true; }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
        }
    }
}
