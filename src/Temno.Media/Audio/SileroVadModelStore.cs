using System.Security.Cryptography;

namespace Temno.Media.Audio;

internal static class SileroVadModelStore
{
    internal const string FileName = "silero_vad.onnx";
    internal const int PinnedModelBytes = 2_204_103;
    internal const string PinnedModelSha256 = "F6F4407B41E05E277E7F5CFD9B9AE957B1DFE763C6076A934734C0B448E09B31";

    internal static string ModelPath => Environment.GetEnvironmentVariable("TEMNO_SILERO_VAD_MODEL")
        ?? Path.Combine(AppContext.BaseDirectory, "silero", FileName);

    // Pass the verified buffer itself to ONNX, even for a writable test override.
    internal static byte[]? ReadPinned(string path)
    {
        if (!File.Exists(path)) return null;
        using var file = File.OpenRead(path);
        if (file.Length != PinnedModelBytes)
            throw new InvalidDataException("The Silero VAD model has an unexpected length.");
        var bytes = new byte[PinnedModelBytes];
        file.ReadExactly(bytes);
        if (Convert.ToHexString(SHA256.HashData(bytes)) != PinnedModelSha256)
            throw new InvalidDataException("The Silero VAD model failed SHA-256 verification.");
        return bytes;
    }
}
