using System.Security.Cryptography;
using Temno.Core.IO;

namespace Temno.Media.Search;

/// <summary>
/// Locates the SigLIP 2 ONNX vision-only image tower. HuggingFace
/// <c>palmier-io/siglip2-base-coreml</c> is CoreML-only — those
/// <c>.mlpackage</c> trees are never treated as ONNX.
/// Search order: <c>TEMNO_SIGLIP_MODEL</c>, user-preferences path,
/// %LocalAppData%\Temno\siglip\, app <c>siglip\</c> folder.
/// </summary>
public static class SiglipModelStore
{
    public const string DefaultFileName = "siglip2-base-patch16-256.onnx";
    public const string BundledFolderName = "siglip";
    public const string EnvironmentVariableName = "TEMNO_SIGLIP_MODEL";

    /// <summary>Upstream license of google/siglip2-base-patch16-256 (GPL-3.0 compatible).</summary>
    public const string PinnedModelLicense = "Apache-2.0";
    public const string PinnedModelLicenseUrl = "https://www.apache.org/licenses/LICENSE-2.0";
    public const string PinnedUpstreamRepo = "google/siglip2-base-patch16-256";
    public const string PinnedUpstreamRevision = "3f9f96cb90da5dbc758b01813f2f6f1aee24c1ab";
    public const string PinnedOnnxRepo = "onnx-community/siglip2-base-patch16-256-ONNX";

    /// <summary>Fixed HuggingFace commit for onnx/vision_model_q4.onnx; scripts/ensure-siglip-model.ps1 pins the same commit.</summary>
    public const string PinnedModelRevision = "d1114256522a37ffa257a0a58017348ab0058db2";
    public const string PinnedRemotePath = "onnx/vision_model_q4.onnx";

    /// <summary>Exact byte length of the pinned SigLIP 2 q4 vision-only ONNX (~60.51 MiB).</summary>
    public const long PinnedModelBytes = 63_451_786;

    /// <summary>SHA-256 of the pinned SigLIP 2 q4 vision-only ONNX; scripts/lib/app-payload.ps1 pins the same hash.</summary>
    public const string PinnedModelSha256 = "712064DAE0CCE3FB4C94497C7DFD65D11F4AD34EADAFE09442208474068CF777";

    public const string PinnedModelUrl =
        "https://huggingface.co/" + PinnedOnnxRepo + "/resolve/" + PinnedModelRevision + "/" + PinnedRemotePath;

    /// <summary>
    /// Throws <see cref="InvalidDataException"/> unless <paramref name="path"/> holds exactly the pinned SigLIP 2 ONNX bytes.
    /// </summary>
    public static void VerifyPinned(string path) => VerifyPinned(path, PinnedModelBytes, PinnedModelSha256);

    internal static void VerifyPinned(string path, long expectedBytes, string expectedSha256)
    {
        if (!TryVerifyPinned(path, expectedBytes, expectedSha256, out var problem))
            throw new InvalidDataException(problem);
    }

    /// <summary>Checks whether <paramref name="path"/> matches the pinned byte length and SHA-256.</summary>
    public static bool TryVerifyPinned(string path, out string? problem)
        => TryVerifyPinned(path, PinnedModelBytes, PinnedModelSha256, out problem);

    internal static bool TryVerifyPinned(string path, long expectedBytes, string expectedSha256, out string? problem)
    {
        problem = null;
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
        {
            problem = $"The SigLIP 2 model at '{path}' is missing.";
            return false;
        }

        using var stream = new FileStream(
            path, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 20, FileOptions.SequentialScan);
        if (stream.Length != expectedBytes)
        {
            problem = $"The SigLIP 2 model at {path} is {stream.Length} bytes, not the pinned {DefaultFileName} ({expectedBytes} bytes).";
            return false;
        }

        var actual = Convert.ToHexString(SHA256.HashData(stream));
        if (!actual.Equals(expectedSha256, StringComparison.OrdinalIgnoreCase))
        {
            problem = $"The SigLIP 2 model at {path} has SHA-256 {actual}, not the pinned {expectedSha256}.";
            return false;
        }

        return true;
    }

    /// <summary>
    /// Development checkout helper: walks parent directories from <see cref="AppContext.BaseDirectory"/>
    /// looking for <c>tools/siglip/siglip2-base-patch16-256.onnx</c>. Kept separate from
    /// <see cref="TryResolvePath(string?)"/> so isolated store tests never pick up a developer cache.
    /// </summary>
    public static string? TryFindDevelopmentModelPath(string? startDirectory = null, int maxParentHops = 12)
    {
        var dir = new DirectoryInfo(string.IsNullOrWhiteSpace(startDirectory) ? AppContext.BaseDirectory : startDirectory);
        for (var hop = 0; hop <= maxParentHops && dir is not null; hop++)
        {
            var candidate = Path.Combine(dir.FullName, "tools", BundledFolderName, DefaultFileName);
            if (File.Exists(candidate) && IsOnnxFile(candidate))
                return candidate;
            dir = dir.Parent;
        }

        return null;
    }

    private static string? _bundledOverride;
    private static string? _userOverride;

    public static void SetPathsForTests(string? bundledDirectoryOrFile, string? userDirectoryOrFile)
    {
        _bundledOverride = bundledDirectoryOrFile;
        _userOverride = userDirectoryOrFile;
    }

    public static string BundledDirectory => DirectoryOf(
        _bundledOverride,
        Path.Combine(AppContext.BaseDirectory, BundledFolderName));

    public static string UserDirectory => DirectoryOf(
        _userOverride,
        Path.Combine(
            UserDataRoots.LocalAppDataRoot,
            BundledFolderName));

    public static string BundledModelPath => FileOrDefault(_bundledOverride, BundledDirectory);

    public static string UserModelPath => FileOrDefault(_userOverride, UserDirectory);

    private static string DirectoryOf(string? overridePath, string fallbackDirectory)
    {
        if (string.IsNullOrWhiteSpace(overridePath)) return fallbackDirectory;
        if (Directory.Exists(overridePath)) return overridePath;
        if (File.Exists(overridePath)) return Path.GetDirectoryName(overridePath) ?? fallbackDirectory;
        return overridePath.EndsWith(".onnx", StringComparison.OrdinalIgnoreCase)
            ? Path.GetDirectoryName(overridePath) ?? fallbackDirectory
            : overridePath;
    }

    private static string FileOrDefault(string? overridePath, string directory)
    {
        if (!string.IsNullOrWhiteSpace(overridePath)
            && (File.Exists(overridePath) || overridePath.EndsWith(".onnx", StringComparison.OrdinalIgnoreCase)))
            return overridePath;
        return Path.Combine(directory, DefaultFileName);
    }

    public static string? TryResolvePath(string? preferencesPath = null)
    {
        if (TryUsableOnnx(EnvCompat.Get(EnvironmentVariableName), out var env))
            return env;
        if (TryUsableOnnx(preferencesPath, out var prefs))
            return prefs;
        if (TryUsableOnnx(UserModelPath, out var user))
            return user;
        if (TryUsableOnnx(UserDirectory, out var userDir))
            return userDir;
        if (TryUsableOnnx(BundledModelPath, out var bundled))
            return bundled;
        if (TryUsableOnnx(BundledDirectory, out var bundledDir))
            return bundledDir;
        return null;
    }

    public static string? TryResolvePath(UserPreferences preferences)
    {
        ArgumentNullException.ThrowIfNull(preferences);
        return TryResolvePath(preferences.ResolveSiglipModelPath());
    }

    public static bool IsReady => TryResolvePath() is not null;

    public static bool IsCoreMlPackage(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return false;
        var trimmed = path.Trim();
        if (trimmed.EndsWith(".mlpackage", StringComparison.OrdinalIgnoreCase)) return true;
        if (trimmed.EndsWith(".mlmodel", StringComparison.OrdinalIgnoreCase)) return true;
        if (trimmed.EndsWith(".mlpackage.zip", StringComparison.OrdinalIgnoreCase)) return true;
        var name = Path.GetFileName(trimmed);
        return name.Equals("ImageEncoder.mlpackage.zip", StringComparison.OrdinalIgnoreCase)
            || name.Equals("TextEncoder.mlpackage.zip", StringComparison.OrdinalIgnoreCase)
            || name.Equals("tokenizer.zip", StringComparison.OrdinalIgnoreCase);
    }

    public static bool IsOnnxFile(string? path)
        => !string.IsNullOrWhiteSpace(path)
            && path.EndsWith(".onnx", StringComparison.OrdinalIgnoreCase)
            && !IsCoreMlPackage(path);

    internal static bool TryUsableOnnx(string? candidate, out string resolved)
    {
        resolved = "";
        if (string.IsNullOrWhiteSpace(candidate)) return false;
        var path = candidate.Trim();
        if (IsCoreMlPackage(path)) return false;

        if (Directory.Exists(path))
        {
            var inside = Path.Combine(path, DefaultFileName);
            if (File.Exists(inside) && IsOnnxFile(inside))
            {
                resolved = inside;
                return true;
            }

            return false;
        }

        if (File.Exists(path) && IsOnnxFile(path))
        {
            resolved = path;
            return true;
        }

        return false;
    }
}
