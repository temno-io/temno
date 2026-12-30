using System.Security.Cryptography;

namespace Temno.Media.Search;

public sealed record SiglipDownloadProgress(
    string Stage,
    long BytesDownloaded,
    long TotalBytes)
{
    public double Fraction => TotalBytes > 0
        ? Math.Clamp((double)BytesDownloaded / TotalBytes, 0.0, 1.0)
        : 0.0;
}

public sealed record SiglipTextDownloadResult(
    string TextModelPath,
    string TokenizerPath,
    long TotalBytes);

/// <summary>
/// Opt-in downloader for the pinned Apache-2.0 SigLIP 2 text ONNX model and SentencePiece tokenizer.
/// Streams to temporary files, enforces exact byte length and SHA-256 against
/// <see cref="SiglipModelStore"/> pins before moving into place, and cleans up partial files on
/// error or cancellation.
/// </summary>
public sealed class SiglipTextModelDownloader
{
    private readonly HttpClient _http;
    private readonly bool _ownsClient;

    public SiglipTextModelDownloader(HttpClient? httpClient = null)
    {
        if (httpClient is not null)
        {
            _http = httpClient;
            _ownsClient = false;
        }
        else
        {
            _http = new HttpClient { Timeout = TimeSpan.FromMinutes(20) };
            _http.DefaultRequestHeaders.UserAgent.ParseAdd("Temno/1.0");
            _ownsClient = true;
        }
    }

    public Task<SiglipTextDownloadResult> DownloadPinnedAsync(
        string? destinationDirectory = null,
        IProgress<SiglipDownloadProgress>? progress = null,
        CancellationToken cancellationToken = default)
        => DownloadAsync(
            destinationDirectory ?? SiglipModelStore.UserDirectory,
            SiglipModelStore.PinnedTextModelUrl,
            SiglipModelStore.DefaultTextFileName,
            SiglipModelStore.PinnedTextModelBytes,
            SiglipModelStore.PinnedTextModelSha256,
            SiglipModelStore.PinnedTokenizerUrl,
            SiglipModelStore.DefaultTokenizerFileName,
            SiglipModelStore.PinnedTokenizerBytes,
            SiglipModelStore.PinnedTokenizerSha256,
            progress,
            cancellationToken);

    internal async Task<SiglipTextDownloadResult> DownloadAsync(
        string destinationDirectory,
        string textModelUrl,
        string textModelFileName,
        long textModelExpectedBytes,
        string textModelExpectedSha256,
        string tokenizerUrl,
        string tokenizerFileName,
        long tokenizerExpectedBytes,
        string tokenizerExpectedSha256,
        IProgress<SiglipDownloadProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(destinationDirectory))
            throw new ArgumentException("Destination directory is required.", nameof(destinationDirectory));

        Directory.CreateDirectory(destinationDirectory);

        var tokenizerDest = Path.Combine(destinationDirectory, tokenizerFileName);
        var textDest = Path.Combine(destinationDirectory, textModelFileName);
        var totalExpected = tokenizerExpectedBytes + textModelExpectedBytes;

        try
        {
            long completedBefore = 0;

            if (SiglipModelStore.TryVerifyPinned(tokenizerDest, tokenizerExpectedBytes, tokenizerExpectedSha256, out _))
            {
                completedBefore += tokenizerExpectedBytes;
                progress?.Report(new SiglipDownloadProgress("Tokenizer ready", completedBefore, totalExpected));
            }
            else
            {
                await DownloadAndVerifyFileAsync(
                    tokenizerUrl,
                    tokenizerDest,
                    tokenizerExpectedBytes,
                    tokenizerExpectedSha256,
                    "Downloading tokenizer…",
                    completedBefore,
                    totalExpected,
                    progress,
                    cancellationToken).ConfigureAwait(false);
                completedBefore += tokenizerExpectedBytes;
            }

            if (SiglipModelStore.TryVerifyPinned(textDest, textModelExpectedBytes, textModelExpectedSha256, out _))
            {
                progress?.Report(new SiglipDownloadProgress("Model ready", totalExpected, totalExpected));
            }
            else
            {
                await DownloadAndVerifyFileAsync(
                    textModelUrl,
                    textDest,
                    textModelExpectedBytes,
                    textModelExpectedSha256,
                    "Downloading visual search model…",
                    completedBefore,
                    totalExpected,
                    progress,
                    cancellationToken).ConfigureAwait(false);
            }

            return new SiglipTextDownloadResult(textDest, tokenizerDest, totalExpected);
        }
        finally
        {
            if (_ownsClient)
                _http.Dispose();
        }
    }

    private async Task DownloadAndVerifyFileAsync(
        string url,
        string destinationPath,
        long expectedBytes,
        string expectedSha256,
        string stageLabel,
        long completedOffset,
        long totalExpected,
        IProgress<SiglipDownloadProgress>? progress,
        CancellationToken cancellationToken)
    {
        var tmpPath = destinationPath + "." + Guid.NewGuid().ToString("N")[..8] + ".tmp";
        try
        {
            using var response = await _http.GetAsync(
                url, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
            response.EnsureSuccessStatusCode();

            using (var remote = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false))
            using (var file = new FileStream(
                tmpPath, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 18, FileOptions.Asynchronous))
            using (var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256))
            {
                var buffer = new byte[1 << 17];
                long written = 0;
                long lastReported = -1;

                while (true)
                {
                    var read = await remote.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
                    if (read == 0)
                        break;

                    written += read;
                    if (written > expectedBytes)
                        throw new InvalidDataException(
                            $"Downloaded file exceeded the pinned size ({expectedBytes} bytes).");

                    hasher.AppendData(buffer, 0, read);
                    await file.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);

                    if (progress is not null && (written - lastReported >= 262_144 || written == expectedBytes))
                    {
                        lastReported = written;
                        progress.Report(new SiglipDownloadProgress(
                            stageLabel,
                            completedOffset + written,
                            totalExpected));
                    }
                }

                await file.FlushAsync(cancellationToken).ConfigureAwait(false);

                if (written != expectedBytes)
                    throw new InvalidDataException(
                        $"Downloaded {written} bytes, expected pinned {expectedBytes} bytes.");

                var actualHash = Convert.ToHexString(hasher.GetHashAndReset());
                if (!actualHash.Equals(expectedSha256, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException(
                        $"Downloaded file SHA-256 ({actualHash}) did not match the pinned hash.");
            }

            File.Move(tmpPath, destinationPath, overwrite: true);
        }
        catch
        {
            try { if (File.Exists(tmpPath)) File.Delete(tmpPath); } catch { /* best-effort cleanup */ }
            throw;
        }
    }
}
