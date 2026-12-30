using System.Net;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using Temno.Core.IO;
using Temno.Core.Models;
using Temno.Media;
using Temno.Media.Search;
using Xunit;

namespace Temno.Core.Tests.Search;

[Collection("EnvRegistry")]
public sealed class SiglipTextSearchTests : IDisposable
{
    private readonly string _tempRoot = Path.Combine(
        Path.GetTempPath(),
        "TemnoSiglipTextSearch_" + Guid.NewGuid().ToString("N"));
    private readonly string? _prevVisionEnv;
    private readonly string? _prevTextEnv;
    private readonly string? _prevTokenizerEnv;

    public SiglipTextSearchTests()
    {
        Directory.CreateDirectory(_tempRoot);
        _prevVisionEnv = Environment.GetEnvironmentVariable(SiglipModelStore.EnvironmentVariableName);
        _prevTextEnv = Environment.GetEnvironmentVariable(SiglipModelStore.TextEnvironmentVariableName);
        _prevTokenizerEnv = Environment.GetEnvironmentVariable(SiglipModelStore.TokenizerEnvironmentVariableName);
        Environment.SetEnvironmentVariable(SiglipModelStore.EnvironmentVariableName, null);
        Environment.SetEnvironmentVariable(SiglipModelStore.TextEnvironmentVariableName, null);
        Environment.SetEnvironmentVariable(SiglipModelStore.TokenizerEnvironmentVariableName, null);
        UserPreferences.SetPathForTests(Path.Combine(_tempRoot, "user-preferences.json"));
        SiglipModelStore.SetPathsForTests(
            Path.Combine(_tempRoot, "bundled"),
            Path.Combine(_tempRoot, "user"));
    }

    public void Dispose()
    {
        SiglipModelStore.SetPathsForTests(null, null);
        UserPreferences.SetPathForTests(null);
        Environment.SetEnvironmentVariable(SiglipModelStore.EnvironmentVariableName, _prevVisionEnv);
        Environment.SetEnvironmentVariable(SiglipModelStore.TextEnvironmentVariableName, _prevTextEnv);
        Environment.SetEnvironmentVariable(SiglipModelStore.TokenizerEnvironmentVariableName, _prevTokenizerEnv);
        try { Directory.Delete(_tempRoot, recursive: true); } catch { /* best-effort cleanup */ }
    }

    [Fact]
    public void SentencePieceBpeTokenizer_MatchesSiglip2GoldenIds()
    {
        var tokenizerPath = SiglipModelStore.TryFindDevelopmentTokenizerPath();
        if (tokenizerPath is null)
            return; // Optional local asset; public CI clones without dev weights skip cleanly.

        Assert.True(SentencePieceBpeTokenizer.TryLoad(tokenizerPath, out var tokenizer, out var loadErr), loadErr);
        Assert.NotNull(tokenizer);

        static long[] Padded(params long[] prefix)
        {
            var result = new long[SentencePieceBpeTokenizer.DefaultContextLength];
            Array.Copy(prefix, result, prefix.Length);
            return result;
        }

        Assert.Equal(Padded(1), tokenizer!.Encode(""));
        Assert.Equal(Padded(17534, 2134, 1), tokenizer.Encode("hello world"));
        Assert.Equal(
            Padded(3446, 235290, 1021, 576, 476, 3118, 1226, 2024, 1),
            tokenizer.Encode("CLOSE-UP OF A RED CAR!!"));
        Assert.Equal(
            Padded(235250, 139, 4991, 140, 477, 226, 235274, 235284, 235304, 108, 28135, 1),
            tokenizer.Encode("a  cat   on\t123\nstairs"));
        Assert.Equal(Padded(81453, 155245, 1), tokenizer.Encode("caf\u00e9 na\u00efve"));
        Assert.Equal(Padded(7838, 72373, 8089, 1), tokenizer.Encode("fire \U0001F525 scene"));
        // Rare emoji triggers 4-byte UTF-8 byte fallback tokens (<0xF0> <0x9F> <0xAA> <0xBF>).
        Assert.Equal(
            Padded(147516, 235248, 457, 376, 387, 408, 2121, 1),
            tokenizer.Encode("goose \U0001FABF test"));

        // Sequences longer than 63 tokens truncate cleanly and place <eos> = 1 at index 63.
        var longText = string.Concat(Enumerable.Repeat("word ", 80));
        var longIds = tokenizer.Encode(longText);
        Assert.Equal(64, longIds.Length);
        Assert.Equal(1928, longIds[0]);
        Assert.Equal(2204, longIds[1]);
        Assert.Equal(2204, longIds[62]);
        Assert.Equal(1, longIds[63]);
    }

    [Fact]
    public void SentencePieceBpeTokenizer_RejectsEmptyOrCorruptProtobuf()
    {
        var emptyPath = Path.Combine(_tempRoot, "empty.model");
        File.WriteAllBytes(emptyPath, []);
        Assert.False(SentencePieceBpeTokenizer.TryLoad(emptyPath, out var emptyTok, out var emptyErr));
        Assert.Null(emptyTok);
        Assert.False(string.IsNullOrWhiteSpace(emptyErr));

        var corruptPath = Path.Combine(_tempRoot, "corrupt.model");
        File.WriteAllBytes(corruptPath, [0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF]);
        Assert.False(SentencePieceBpeTokenizer.TryLoad(corruptPath, out var corruptTok, out var corruptErr));
        Assert.Null(corruptTok);
        Assert.False(string.IsNullOrWhiteSpace(corruptErr));

        // Length-delimited field declaring int.MaxValue must not wrap offset + len and escape TryLoad.
        var overflowPiecePath = Path.Combine(_tempRoot, "overflow-piece.model");
        File.WriteAllBytes(overflowPiecePath, [0x0A, 0xFF, 0xFF, 0xFF, 0xFF, 0x07]);
        Assert.False(SentencePieceBpeTokenizer.TryLoad(overflowPiecePath, out var overTok, out var overErr));
        Assert.Null(overTok);
        Assert.False(string.IsNullOrWhiteSpace(overErr));

        var overflowSkipPath = Path.Combine(_tempRoot, "overflow-skip.model");
        File.WriteAllBytes(overflowSkipPath, [0x1A, 0xFF, 0xFF, 0xFF, 0xFF, 0x07]);
        Assert.False(SentencePieceBpeTokenizer.TryLoad(overflowSkipPath, out var skipTok, out var skipErr));
        Assert.Null(skipTok);
        Assert.False(string.IsNullOrWhiteSpace(skipErr));
    }

    [Fact]
    public async Task SiglipTextModelDownloader_VerifiesExactSizeAndSha256_IsIdempotent_AndCleansUpOnFault()
    {
        var tokBytes = new byte[1024];
        var modelBytes = new byte[4096];
        new Random(42).NextBytes(tokBytes);
        new Random(99).NextBytes(modelBytes);
        var tokSha = Convert.ToHexString(SHA256.HashData(tokBytes));
        var modelSha = Convert.ToHexString(SHA256.HashData(modelBytes));

        var destDir = Path.Combine(_tempRoot, "dl-ok");
        var requests = 0;
        using var okHttp = new HttpClient(new StubHandler(url =>
        {
            Interlocked.Increment(ref requests);
            return url.EndsWith("tokenizer.model", StringComparison.Ordinal) ? tokBytes : modelBytes;
        }));

        var stages = new List<SiglipDownloadProgress>();
        var progress = new SyncProgress<SiglipDownloadProgress>(stages.Add);
        var downloader = new SiglipTextModelDownloader(okHttp);

        var first = await downloader.DownloadAsync(
            destDir,
            "https://test.local/text.onnx",
            SiglipModelStore.DefaultTextFileName,
            modelBytes.Length,
            modelSha,
            "https://test.local/tokenizer.model",
            SiglipModelStore.DefaultTokenizerFileName,
            tokBytes.Length,
            tokSha,
            progress);

        Assert.Equal(2, requests);
        Assert.True(File.Exists(first.TextModelPath));
        Assert.True(File.Exists(first.TokenizerPath));
        Assert.Empty(Directory.GetFiles(destDir, "*.tmp"));
        Assert.NotEmpty(stages);
        Assert.Equal(tokBytes.Length + modelBytes.Length, stages[^1].BytesDownloaded);

        // Second call sees verified pinned files and issues zero HTTP requests.
        var second = await downloader.DownloadAsync(
            destDir,
            "https://test.local/text.onnx",
            SiglipModelStore.DefaultTextFileName,
            modelBytes.Length,
            modelSha,
            "https://test.local/tokenizer.model",
            SiglipModelStore.DefaultTokenizerFileName,
            tokBytes.Length,
            tokSha);
        Assert.Equal(2, requests);
        Assert.Equal(first.TextModelPath, second.TextModelPath);

        // Byte-length mismatch is rejected and cleans up temporary files.
        var badSizeDir = Path.Combine(_tempRoot, "dl-bad-size");
        using var badSizeHttp = new HttpClient(new StubHandler(_ => new byte[512]));
        var badSizeDownloader = new SiglipTextModelDownloader(badSizeHttp);
        await Assert.ThrowsAsync<InvalidDataException>(() => badSizeDownloader.DownloadAsync(
            badSizeDir,
            "https://test.local/text.onnx",
            SiglipModelStore.DefaultTextFileName,
            modelBytes.Length,
            modelSha,
            "https://test.local/tokenizer.model",
            SiglipModelStore.DefaultTokenizerFileName,
            tokBytes.Length,
            tokSha));
        Assert.Empty(Directory.GetFiles(badSizeDir));

        // SHA-256 mismatch with identical byte length is rejected and cleans up temporary files.
        var badHashDir = Path.Combine(_tempRoot, "dl-bad-hash");
        var wrongBytes = (byte[])tokBytes.Clone();
        wrongBytes[0] ^= 0xFF;
        using var badHashHttp = new HttpClient(new StubHandler(_ => wrongBytes));
        var badHashDownloader = new SiglipTextModelDownloader(badHashHttp);
        await Assert.ThrowsAsync<InvalidDataException>(() => badHashDownloader.DownloadAsync(
            badHashDir,
            "https://test.local/text.onnx",
            SiglipModelStore.DefaultTextFileName,
            modelBytes.Length,
            modelSha,
            "https://test.local/tokenizer.model",
            SiglipModelStore.DefaultTokenizerFileName,
            tokBytes.Length,
            tokSha));
        Assert.Empty(Directory.GetFiles(badHashDir));

        // Cancellation cleans up temporary files cleanly.
        var cancelDir = Path.Combine(_tempRoot, "dl-cancel");
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => downloader.DownloadAsync(
            cancelDir,
            "https://test.local/text.onnx",
            SiglipModelStore.DefaultTextFileName,
            modelBytes.Length,
            modelSha,
            "https://test.local/tokenizer.model",
            SiglipModelStore.DefaultTokenizerFileName,
            tokBytes.Length,
            tokSha,
            cancellationToken: cts.Token));
        Assert.Empty(Directory.GetFiles(cancelDir));
    }

    [Fact]
    public async Task OnnxSiglipEmbedder_PairedVisionAndText_OutperformsConceptFallback_AndGroupsShots()
    {
        var visionPath = SiglipModelStore.TryFindDevelopmentModelPath();
        var textPath = SiglipModelStore.TryFindDevelopmentTextModelPath();
        var tokenizerPath = SiglipModelStore.TryFindDevelopmentTokenizerPath();
        if (visionPath is null || textPath is null || tokenizerPath is null)
            return; // Optional local dev weights; skipped cleanly on weightless CI clones.

        using var embedder = (OnnxSiglipEmbedder)SearchIndexConfig.CreateDefault(new SearchIndexCreateOptions
        {
            PreferOnnx = true,
            ModelPath = visionPath,
            TextModelPath = textPath,
            TokenizerPath = tokenizerPath,
        });

        Assert.Equal(SearchIndexConfig.TargetModelId, embedder.ModelId);
        Assert.Equal(SemanticSearchMode.Model, embedder.Mode);
        Assert.True(embedder.SupportsTextEncoding);
        Assert.True(embedder.EncodesPixels);

        // Multi-shot video asset: 0–4s solid red, 4–8s black/white checkerboard, 8–12s horizontal blue/yellow stripes.
        var videoPath = Path.Combine(_tempRoot, "shots.mp4");
        File.WriteAllText(videoPath, "synthetic-video");
        var frameSource = new DelegateFrameSource((_, sec) =>
        {
            if (sec < 4.0) return CreateSolidFrame(220, 30, 30);
            if (sec < 8.0) return CreateCheckerboardFrame();
            return CreateHorizontalStripesFrame();
        });

        var assets = new[]
        {
            new VisualSearchAsset("vid-1", "shots.mp4", ClipType.video, videoPath, 12.0),
        };

        var onnxService = new VisualSearchService(
            frameSource,
            new VisualSearchCache(Path.Combine(_tempRoot, "onnx-cache")),
            embedder);

        // Free-text geometric query that concept-space-v1 cannot parse (no color/luma keywords).
        var checkerOnnx = await onnxService.SearchAsync(new VisualSearchRequest("scope-onnx", assets, "checkerboard pattern"));
        Assert.Equal("ok", checkerOnnx.Status);
        Assert.Equal("model", checkerOnnx.IndexMode);
        Assert.Equal(SearchIndexConfig.TargetModelId, checkerOnnx.EmbedderModelId);
        Assert.NotEmpty(checkerOnnx.Results);
        Assert.InRange(checkerOnnx.Results[0].TimestampSeconds, 3.5, 8.5);
        Assert.True(checkerOnnx.Results[0].ShotEndSeconds > checkerOnnx.Results[0].ShotStartSeconds);

        var stripesOnnx = await onnxService.SearchAsync(new VisualSearchRequest("scope-onnx", assets, "horizontal stripes"));
        Assert.Equal("ok", stripesOnnx.Status);
        Assert.NotEmpty(stripesOnnx.Results);
        Assert.InRange(stripesOnnx.Results[0].TimestampSeconds, 7.5, 12.0);

        // Contrast against concept-space-v1 fallback on the same free-text query.
        var fallbackService = new VisualSearchService(
            frameSource,
            new VisualSearchCache(Path.Combine(_tempRoot, "fallback-cache")),
            new SemanticConceptEmbedder());
        var checkerFallback = await fallbackService.SearchAsync(new VisualSearchRequest("scope-fb", assets, "checkerboard pattern"));
        Assert.Equal("fallback", checkerFallback.IndexMode);
        Assert.Equal("unsupported_query", checkerFallback.Status);
        Assert.Empty(checkerFallback.Results);
    }

    [Fact]
    public async Task LibraryBackgroundIndexer_IndexesIdleAssets_PausesWhileBusy_AndSkipsCached()
    {
        var asset1 = Path.Combine(_tempRoot, "clip1.mp4");
        var asset2 = Path.Combine(_tempRoot, "clip2.mp4");
        File.WriteAllText(asset1, "a1");
        File.WriteAllText(asset2, "a2");

        var decodeCount = 0;
        var busy = 0;
        var gateAfterFirst = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var resumeFirst = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var frameSource = new DelegateFrameSource((path, _) =>
        {
            var count = Interlocked.Increment(ref decodeCount);
            if (count == 1)
            {
                // Flip busy right after the very first decode so the indexer pauses before asset2.
                Volatile.Write(ref busy, 1);
                gateAfterFirst.TrySetResult();
            }
            return CreateSolidFrame(40, 140, 220);
        });

        var cache = new VisualSearchCache(Path.Combine(_tempRoot, "bg-cache"));
        using var service = new VisualSearchService(frameSource, cache, new StubModelEmbedder());

        var observedStates = new List<LibraryIndexingState>();
        var pausedEvent = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var doneEvent = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        using var indexer = new LibraryBackgroundIndexer(
            () => service,
            isBusy: () => Volatile.Read(ref busy) != 0,
            pausePollInterval: TimeSpan.FromMilliseconds(25));

        indexer.StatusChanged += (_, snap) =>
        {
            lock (observedStates)
                observedStates.Add(snap.State);
            if (snap.State == LibraryIndexingState.Paused)
                pausedEvent.TrySetResult();
            if (snap.State == LibraryIndexingState.Idle && snap.CompletedAssets >= 2)
                doneEvent.TrySetResult();
        };

        var list = new[]
        {
            new VisualSearchAsset("c1", "clip1.mp4", ClipType.image, asset1, 0),
            new VisualSearchAsset("c2", "clip2.mp4", ClipType.image, asset2, 0),
        };
        indexer.EnqueueProject("bg-scope", list);

        await gateAfterFirst.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await pausedEvent.Task.WaitAsync(TimeSpan.FromSeconds(5));

        // While busy, decode count must stay frozen at 1 (asset2 has not decoded yet).
        var decodesWhilePaused = Volatile.Read(ref decodeCount);
        await Task.Delay(120);
        Assert.Equal(decodesWhilePaused, Volatile.Read(ref decodeCount));
        Assert.Equal(LibraryIndexingState.Paused, indexer.Snapshot.State);

        // Release busy and wait for background indexing to finish asset2.
        Volatile.Write(ref busy, 0);
        await doneEvent.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(Volatile.Read(ref decodeCount) >= 2);
        Assert.True(cache.MeasureBytes() > 0);

        // Re-enqueueing after cancel/reset sees the persisted disk cache and performs zero new decodes.
        var decodesAfterFirstPass = Volatile.Read(ref decodeCount);
        await indexer.CancelAndResetAsync();
        var secondDone = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        indexer.StatusChanged += (_, snap) =>
        {
            if (snap.State == LibraryIndexingState.Idle && snap.CompletedAssets >= 2)
                secondDone.TrySetResult();
        };
        indexer.EnqueueProject("bg-scope", list);
        await secondDone.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(decodesAfterFirstPass, Volatile.Read(ref decodeCount));

        // Also confirm background indexing skips work when only fallback concept-space is active.
        var fallbackDecodes = 0;
        using var fallbackService = new VisualSearchService(
            new DelegateFrameSource((_, _) => { Interlocked.Increment(ref fallbackDecodes); return CreateSolidFrame(10, 10, 10); }),
            new VisualSearchCache(Path.Combine(_tempRoot, "bg-fb-cache")),
            new SemanticConceptEmbedder());
        using var fallbackIndexer = new LibraryBackgroundIndexer(() => fallbackService);
        fallbackIndexer.EnqueueProject("bg-fb", list);
        await Task.Delay(100);
        Assert.Equal(0, Volatile.Read(ref fallbackDecodes));
        _ = resumeFirst;
    }

    [Fact]
    public void SettingsSearchPane_UsesPlainLanguage_AndBackgroundIndexingPrefRoundTrips()
    {
        var repoRoot = FindRepoRoot();
        var xamlPath = Path.Combine(repoRoot, "src", "Temno.App", "Controls", "SettingsControl.xaml");
        var xaml = File.ReadAllText(xamlPath);
        var paneMatch = Regex.Match(
            xaml,
            @"<StackPanel\s+x:Name=""PaneSearch"".*?</StackPanel>\s*<StackPanel\s+x:Name=""PaneExport""",
            RegexOptions.Singleline);
        Assert.True(paneMatch.Success, "Could not locate PaneSearch in SettingsControl.xaml.");
        var paneSearch = paneMatch.Value;

        Assert.DoesNotMatch(new Regex("(?i)onnx|siglip|palmier|hugging|mlpackage|concept|TEMNO_"), paneSearch);
        Assert.Contains("Visual search model", paneSearch, StringComparison.Ordinal);
        Assert.Contains("Index media in the background", paneSearch, StringComparison.Ordinal);

        // Preferences default + round-trip without clobbering stored engine fields.
        var defaults = UserPreferences.Load();
        Assert.True(defaults.Search.BackgroundIndexingEnabled);
        defaults.Search.PreferOnnx = false;
        defaults.Search.OnnxModelPath = @"C:\custom\model.onnx";
        UserPreferences.Save(defaults);

        var draft = SettingsPrefsMapper.FromPreferences(UserPreferences.Load());
        Assert.True(draft.BackgroundIndexingEnabled);
        draft.BackgroundIndexingEnabled = false;
        SettingsPrefsMapper.Save(draft);

        var reloaded = UserPreferences.Load();
        Assert.False(reloaded.Search.BackgroundIndexingEnabled);
        Assert.False(reloaded.Search.PreferOnnx);
        Assert.Equal(@"C:\custom\model.onnx", reloaded.Search.OnnxModelPath);
    }

    [Fact]
    public async Task VisualSearchService_DefersDisposalDuringInFlightIndex_AndPausesInferenceAfterDecode()
    {
        var img1 = Path.Combine(_tempRoot, "mid-decode.png");
        File.WriteAllText(img1, "img");
        var asset = new VisualSearchAsset("m1", "mid-decode.png", ClipType.image, img1, 0);

        // Part A: Pause flipping on while GetFrameAsync is mid-flight must hold inference until resumed.
        var decodeEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseDecode = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var encodeCalls = 0;
        var busy = 0;

        var blockingSource = new AsyncDelegateFrameSource(async (_, _, _) =>
        {
            decodeEntered.TrySetResult();
            await releaseDecode.Task.ConfigureAwait(false);
            return CreateSolidFrame(20, 120, 220);
        });
        var countingEmbedder = new StubModelEmbedder(() => Interlocked.Increment(ref encodeCalls));
        using var pauseService = new VisualSearchService(
            blockingSource,
            new VisualSearchCache(Path.Combine(_tempRoot, "pause-mid-cache")),
            countingEmbedder);

        var pausedObserved = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var indexTask = pauseService.EnsureAssetIndexedAsync(
            "pause-scope",
            asset,
            shouldPause: () =>
            {
                var b = Volatile.Read(ref busy) != 0;
                if (b) pausedObserved.TrySetResult();
                return b;
            },
            pausePollInterval: TimeSpan.FromMilliseconds(15));

        await decodeEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Volatile.Write(ref busy, 1);
        releaseDecode.TrySetResult();

        await pausedObserved.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await Task.Delay(80);
        Assert.Equal(0, Volatile.Read(ref encodeCalls));

        Volatile.Write(ref busy, 0);
        Assert.True(await indexTask.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Equal(1, Volatile.Read(ref encodeCalls));

        // Part B: Disposing the service while a background decode is in flight must not fault with ObjectDisposedException.
        var disposeDecodeEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var disposeDecodeRelease = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var disposeSource = new AsyncDelegateFrameSource(async (_, _, _) =>
        {
            disposeDecodeEntered.TrySetResult();
            await disposeDecodeRelease.Task.ConfigureAwait(false);
            return CreateSolidFrame(80, 90, 100);
        });

        var doomedService = new VisualSearchService(
            disposeSource,
            new VisualSearchCache(Path.Combine(_tempRoot, "dispose-race-cache")),
            new StubModelEmbedder());
        using var replacementService = new VisualSearchService(
            new DelegateFrameSource((_, _) => CreateSolidFrame(10, 20, 30)),
            new VisualSearchCache(Path.Combine(_tempRoot, "dispose-race-cache")),
            new StubModelEmbedder());

        VisualSearchService activeService = doomedService;
        using var indexer = new LibraryBackgroundIndexer(
            () => Volatile.Read(ref activeService),
            pausePollInterval: TimeSpan.FromMilliseconds(15));

        indexer.EnqueueProject("dispose-scope", [asset]);
        await disposeDecodeEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));

        Volatile.Write(ref activeService, replacementService);
        doomedService.Dispose();
        disposeDecodeRelease.TrySetResult();

        // CancelAndResetAsync must settle without throwing ObjectDisposedException and remain reusable.
        await indexer.CancelAndResetAsync().WaitAsync(TimeSpan.FromSeconds(5));
        var reDone = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        indexer.StatusChanged += (_, snap) =>
        {
            if (snap.State == LibraryIndexingState.Idle && snap.CompletedAssets >= 1)
                reDone.TrySetResult();
        };
        indexer.EnqueueProject("dispose-scope", [asset]);
        await reDone.Task.WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public void VisualIndexedFrame_Int8TileQuantization_PreservesCosineAccuracy()
    {
        var rng = new Random(1337);
        var a = new float[768];
        var b = new float[768];
        for (var i = 0; i < 768; i++)
        {
            a[i] = (float)(rng.NextDouble() * 2.0 - 1.0);
            b[i] = (float)(rng.NextDouble() * 2.0 - 1.0);
        }
        Assert.True(OnnxSiglipEmbedder.TryL2Normalize(a, out var unitA));
        Assert.True(OnnxSiglipEmbedder.TryL2Normalize(b, out var unitB));

        var exact = SemanticConceptEmbedder.Cosine(unitA, unitB);
        var encoded = VisualIndexedFrame.EncodeUnitInt8Base64(unitB);
        var approx = VisualIndexedFrame.DotUnitInt8Base64(unitA, encoded);

        Assert.InRange(Math.Abs(exact - approx), 0.0, 0.002);
        Assert.Equal(double.NegativeInfinity, VisualIndexedFrame.DotUnitInt8Base64(unitA, "not-base64!!!"));
    }

    [Fact]
    public async Task VisualSearchService_MergesContiguousMomentPeaks_AndRejectsFlatNoise()
    {
        // 12-frame synthetic video where only t=8..10s carries the target direction (simulating a brief 3s action),
        // while all other frames sit at a flat 0.075 baseline similarity.
        var videoPath = Path.Combine(_tempRoot, "action-peak.mp4");
        File.WriteAllText(videoPath, "synthetic-video");
        var assets = new[] { new VisualSearchAsset("v-peak", "action-peak.mp4", ClipType.video, videoPath, 12.0) };

        // Vary frame luma slightly per second (like live video) so each candidate second is kept.
        var frameSource = new DelegateFrameSource((_, sec) =>
        {
            var jitter = (byte)(((int)sec % 3) * 18);
            return sec is >= 8.0 and <= 10.6
                ? CreateSolidFrame((byte)(220 + jitter / 2), (byte)(20 + jitter), 20)
                : CreateSolidFrame((byte)(30 + jitter), (byte)(30 + jitter), (byte)(30 + jitter));
        });

        // Red frames yield cosine 0.130 against query; gray frames yield flat baseline 0.075.
        var embedder = new DirectionalStubEmbedder(
            queryVec: [1f, 0f, 0f, 0f],
            frameVecForPixel: frame => frame.Data[0] > 200
                ? Normalize4(0.130f, 0.9915f, 0f, 0f)
                : Normalize4(0.075f, 0.9972f, 0f, 0f));

        var service = new VisualSearchService(
            frameSource,
            new VisualSearchCache(Path.Combine(_tempRoot, "peak-cache")),
            embedder);

        var hitRes = await service.SearchAsync(new VisualSearchRequest("peak-scope", assets, "brief action"));
        Assert.Equal("ok", hitRes.Status);
        // Contiguous hits at 8.5s, 9.5s, 10.5s merge into ONE crisp Moment span (~7.5..11.0s) with zero baseline false positives.
        var hit = Assert.Single(hitRes.Results);
        Assert.InRange(hit.TimestampSeconds, 7.5, 11.0);
        Assert.InRange(hit.StartSeconds, 7.0, 8.5);
        Assert.InRange(hit.EndSeconds, 10.0, 12.0);

        // Flat noise query (every frame around 0.070 with no peak) returns zero false-positive hits.
        var flatEmbedder = new DirectionalStubEmbedder(
            queryVec: [0f, 0f, 1f, 0f],
            frameVecForPixel: _ => Normalize4(0f, 0.9975f, 0.070f, 0f));
        var flatService = new VisualSearchService(
            frameSource,
            new VisualSearchCache(Path.Combine(_tempRoot, "flat-cache")),
            flatEmbedder);
        var flatRes = await flatService.SearchAsync(new VisualSearchRequest("flat-scope", assets, "unrelated query"));
        Assert.Equal("no_results", flatRes.Status);
        Assert.Empty(flatRes.Results);
    }

    private static float[] Normalize4(float a, float b, float c, float d)
    {
        Assert.True(OnnxSiglipEmbedder.TryL2Normalize([a, b, c, d], out var unit));
        return unit;
    }

    private sealed class DirectionalStubEmbedder(float[] queryVec, Func<VideoFrame, float[]> frameVecForPixel) : ISemanticVisualEmbedder
    {
        public string ModelId => SearchIndexConfig.TargetModelId;
        public int EmbeddingDim => queryVec.Length;
        public SemanticEmbedderStatus Status => SemanticEmbedderStatus.Ready;
        public SemanticSearchMode Mode => SemanticSearchMode.Model;
        public bool EncodesPixels => true;
        public string? Message => "directional stub";
        public float[]? EncodeText(string query) => queryVec;
        public float[]? EncodeFrame(VideoFrame frame) => frameVecForPixel(frame);
        public float[]? EncodeSignature(VisualSignature signature) => null;
    }

    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        for (var i = 0; i < 12 && dir is not null; i++)
        {
            if (File.Exists(Path.Combine(dir.FullName, "TemnoWindows.sln")))
                return dir.FullName;
            dir = dir.Parent;
        }
        throw new DirectoryNotFoundException("Could not locate TemnoWindows.sln above test output.");
    }

    private static VideoFrame CreateSolidFrame(byte r, byte g, byte b, int width = 256, int height = 256)
    {
        var rgba = new byte[width * height * 4];
        for (var i = 0; i < rgba.Length; i += 4)
        {
            rgba[i] = r;
            rgba[i + 1] = g;
            rgba[i + 2] = b;
            rgba[i + 3] = 255;
        }
        return new VideoFrame(width, height, rgba, "rgba");
    }

    private static VideoFrame CreateCheckerboardFrame(int width = 256, int height = 256, int cell = 32)
    {
        var rgba = new byte[width * height * 4];
        for (var y = 0; y < height; y++)
        {
            for (var x = 0; x < width; x++)
            {
                var white = (((x / cell) + (y / cell)) & 1) == 0;
                var v = white ? (byte)245 : (byte)15;
                var idx = (y * width + x) * 4;
                rgba[idx] = v;
                rgba[idx + 1] = v;
                rgba[idx + 2] = v;
                rgba[idx + 3] = 255;
            }
        }
        return new VideoFrame(width, height, rgba, "rgba");
    }

    private static VideoFrame CreateHorizontalStripesFrame(int width = 256, int height = 256, int band = 24)
    {
        var rgba = new byte[width * height * 4];
        for (var y = 0; y < height; y++)
        {
            var even = ((y / band) & 1) == 0;
            var r = even ? (byte)20 : (byte)245;
            var g = even ? (byte)90 : (byte)215;
            var b = even ? (byte)230 : (byte)30;
            for (var x = 0; x < width; x++)
            {
                var idx = (y * width + x) * 4;
                rgba[idx] = r;
                rgba[idx + 1] = g;
                rgba[idx + 2] = b;
                rgba[idx + 3] = 255;
            }
        }
        return new VideoFrame(width, height, rgba, "rgba");
    }

    private sealed class StubHandler(Func<string, byte[]> resolver) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var bytes = resolver(request.RequestUri?.ToString() ?? "");
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(bytes),
            });
        }
    }

    private sealed class SyncProgress<T>(Action<T> onReport) : IProgress<T>
    {
        public void Report(T value) => onReport(value);
    }

    private sealed class DelegateFrameSource(Func<string, double, VideoFrame> factory) : IFrameSource
    {
        public Task<VideoFrame> GetFrameAsync(string path, double sourceSeconds, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult(factory(path, sourceSeconds));
        }
    }

    private sealed class AsyncDelegateFrameSource(Func<string, double, CancellationToken, Task<VideoFrame>> factory) : IFrameSource
    {
        public Task<VideoFrame> GetFrameAsync(string path, double sourceSeconds, CancellationToken cancellationToken = default)
            => factory(path, sourceSeconds, cancellationToken);
    }

    private sealed class StubModelEmbedder(Action? onEncodeFrame = null) : ISemanticVisualEmbedder
    {
        public string ModelId => SearchIndexConfig.TargetModelId;
        public int EmbeddingDim => 4;
        public SemanticEmbedderStatus Status => SemanticEmbedderStatus.Ready;
        public SemanticSearchMode Mode => SemanticSearchMode.Model;
        public bool EncodesPixels => true;
        public string? Message => "stub model";
        public float[]? EncodeText(string query) => [1f, 0f, 0f, 0f];
        public float[]? EncodeFrame(VideoFrame frame)
        {
            onEncodeFrame?.Invoke();
            return [1f, 0f, 0f, 0f];
        }
        public float[]? EncodeSignature(VisualSignature signature) => [1f, 0f, 0f, 0f];
    }
}
