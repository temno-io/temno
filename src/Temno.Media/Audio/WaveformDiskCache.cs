using System.Security.Cryptography;
using System.Text;
using System.Runtime.InteropServices;

namespace Temno.Media.Audio;

/// <summary>
/// Best-effort on-disk store for <see cref="WaveformEnvelope"/> data so reopening a project
/// reuses waveforms without re-decoding. File identity (byte length + last-write
/// ticks) is validated on load; a mismatch or corrupt file is a cache miss, never an error.
/// Lives under <c>{cacheRoot}/waveforms</c> next to the thumbnail/proxy subdirectories.
/// </summary>
public sealed class WaveformDiskCache
{
    public const string SubdirectoryName = "waveforms";

    private const uint Magic = 0x574D4E54; // "TNMW" little-endian
    private const int Version = 1;
    private const int TileVersion = 2;
    private const int HeaderBytes = 4 + 4 + 4 + 4 + 8 + 8;

    private readonly string _directory;

    public WaveformDiskCache(string? cacheRootDirectory = null)
    {
        var root = cacheRootDirectory ?? Cache.MediaCachePaths.Default.Root;
        _directory = Path.Combine(root, SubdirectoryName);
    }

    public string CacheDirectory => _directory;

    public bool TryLoad(string mediaPath, int peaksPerSecond, out WaveformEnvelope? envelope)
        => TryRead(WaveformFileIdentity.Capture(mediaPath), peaksPerSecond, null, false, out envelope);

    internal bool TryLoadTile(WaveformFileIdentity source, long index, out WaveformEnvelope? envelope)
        => TryRead(source, WaveformEnvelope.DefaultPeaksPerSecond, index, true, out envelope)
        || TryRead(source, WaveformEnvelope.DefaultPeaksPerSecond, index, false, out envelope);

    private bool TryRead(WaveformFileIdentity source, int peaksPerSecond, long? index, bool tiled, out WaveformEnvelope? envelope)
    {
        envelope = null;
        try
        {
            if (source == WaveformFileIdentity.Missing) return false;
            var cachePath = CachePathFor(source.FullPath, tiled ? index : null);
            if (!File.Exists(cachePath)) return false;

            using var stream = File.OpenRead(cachePath);
            if (stream.Length < HeaderBytes) return false;
            using var reader = new BinaryReader(stream, Encoding.UTF8, leaveOpen: true);
            if (reader.ReadUInt32() != Magic) return false;
            if (reader.ReadInt32() != (tiled ? TileVersion : Version)) return false;
            if (reader.ReadInt32() != peaksPerSecond) return false;
            var peakCount = reader.ReadInt32();
            var sourceLength = reader.ReadInt64();
            var sourceMtimeTicks = reader.ReadInt64();
            if (peakCount < 0 || sourceLength != source.Length || sourceMtimeTicks != source.MtimeTicks) return false;
            if (tiled && (reader.ReadInt64() != index || peakCount > WaveformTileCache.PeaksPerTile)) return false;
            if (stream.Length != stream.Position + (long)peakCount * sizeof(float)) return false;
            if (!tiled && index.HasValue)
            {
                // Existing complete envelopes remain useful, but only page in the requested peaks.
                var offset = Math.Min(peakCount, checked(index.Value * WaveformTileCache.PeaksPerTile));
                stream.Position += offset * sizeof(float);
                peakCount = Math.Min(peakCount - (int)offset, WaveformTileCache.PeaksPerTile);
            }

            var peaks = new float[peakCount];
            stream.ReadExactly(MemoryMarshal.AsBytes(peaks.AsSpan()));
            foreach (var peak in peaks)
                if (!(peak >= 0 && peak <= 1)) return false;
            envelope = new WaveformEnvelope(peaks, peaksPerSecond);
            return true;
        }
        catch
        {
            envelope = null;
            return false;
        }
    }

    public void Save(string mediaPath, WaveformEnvelope envelope)
        => Save(WaveformFileIdentity.Capture(mediaPath), null, envelope);

    internal void Save(WaveformFileIdentity source, long? index, WaveformEnvelope envelope)
    {
        ArgumentNullException.ThrowIfNull(envelope);
        string? tempPath = null;
        try
        {
            if (!source.Matches(source.FullPath)) return;
            System.IO.Directory.CreateDirectory(_directory);
            var cachePath = CachePathFor(source.FullPath, index);
            tempPath = cachePath + "." + Guid.NewGuid().ToString("N") + ".tmp";
            using (var stream = File.Open(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            using (var writer = new BinaryWriter(stream, Encoding.UTF8, leaveOpen: true))
            {
                writer.Write(Magic);
                writer.Write(index.HasValue ? TileVersion : Version);
                writer.Write(envelope.PeaksPerSecond);
                writer.Write(envelope.Peaks.Length);
                writer.Write(source.Length);
                writer.Write(source.MtimeTicks);
                if (index.HasValue) writer.Write(index.Value);
                writer.Write(MemoryMarshal.AsBytes(envelope.Peaks.AsSpan()));
            }
            File.Move(tempPath, cachePath, overwrite: true);
        }
        catch
        {
            // Cache writes must never fail a waveform request.
            if (tempPath is not null)
                try { File.Delete(tempPath); } catch { }
        }
    }

    private string CachePathFor(string mediaPath, long? index)
    {
        if (index.HasValue && OperatingSystem.IsWindows()) mediaPath = mediaPath.ToUpperInvariant();
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(mediaPath));
        var suffix = index is long tile ? FormattableString.Invariant($".{tile}.waveform") : ".waveform";
        return Path.Combine(_directory, Convert.ToHexString(hash) + suffix);
    }
}
