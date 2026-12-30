using System.Text;
using System.Text.RegularExpressions;
using Temno.Media;
using Temno.Media.Search;
using Xunit;

namespace Temno.Core.Tests.Search;

[Collection("EnvRegistry")]
public sealed class OnnxSiglipImageTowerTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "temno-siglip-tower-" + Guid.NewGuid().ToString("N"));
    private readonly string? _prevModel;

    public OnnxSiglipImageTowerTests()
    {
        Directory.CreateDirectory(_root);
        _prevModel = Environment.GetEnvironmentVariable(SiglipModelStore.EnvironmentVariableName);
        Environment.SetEnvironmentVariable(SiglipModelStore.EnvironmentVariableName, null);
        SiglipModelStore.SetPathsForTests(Path.Combine(_root, "bundled"), Path.Combine(_root, "user"));
        Directory.CreateDirectory(Path.Combine(_root, "bundled"));
        Directory.CreateDirectory(Path.Combine(_root, "user"));
    }

    public void Dispose()
    {
        SiglipModelStore.SetPathsForTests(null, null);
        Environment.SetEnvironmentVariable(SiglipModelStore.EnvironmentVariableName, _prevModel);
        try { Directory.Delete(_root, recursive: true); } catch { /* ignore */ }
    }

    [Fact]
    public void PreprocessFrameToNchw_SquashResizesRgbaAndBgraIntoMinusOneToOneRange()
    {
        using var rgba = new VideoFrame(2, 2,
        [
            255, 0, 0, 255,   0, 255, 0, 255,
            0, 0, 255, 255,   255, 255, 255, 255,
        ], "rgba");
        using var bgra = new VideoFrame(2, 2,
        [
            0, 0, 255, 255,   0, 255, 0, 255,
            255, 0, 0, 255,   255, 255, 255, 255,
        ], "bgra");

        var nchwRgba = OnnxSiglipEmbedder.PreprocessFrameToNchw(rgba, 256, 256);
        var nchwBgra = OnnxSiglipEmbedder.PreprocessFrameToNchw(bgra, 256, 256);

        Assert.Equal(3 * 256 * 256, nchwRgba.Length);
        for (var i = 0; i < nchwRgba.Length; i++)
        {
            Assert.InRange(nchwRgba[i], -1.0001f, 1.0001f);
            Assert.Equal(nchwRgba[i], nchwBgra[i], 5);
        }

        // Top-left corner is pure red -> R=+1, G=-1, B=-1.
        const int plane = 256 * 256;
        Assert.Equal(1.0f, nchwRgba[0], 3);
        Assert.Equal(-1.0f, nchwRgba[plane], 3);
        Assert.Equal(-1.0f, nchwRgba[2 * plane], 3);

        // Exact 256x256 fast path matches full range too.
        var solid = new byte[256 * 256 * 4];
        for (var i = 0; i < solid.Length; i += 4)
        {
            solid[i] = 128;
            solid[i + 1] = 255;
            solid[i + 2] = 0;
            solid[i + 3] = 255;
        }
        using var exact = new VideoFrame(256, 256, solid, "rgba");
        var fast = OnnxSiglipEmbedder.PreprocessFrameToNchw(exact, 256, 256);
        Assert.InRange(fast[0], -0.01f, 0.02f);
        Assert.Equal(1.0f, fast[plane], 4);
        Assert.Equal(-1.0f, fast[2 * plane], 4);
    }

    [Fact]
    public void TryL2Normalize_ReturnsUnitLengthAndRejectsZeroOrNonFinite()
    {
        Assert.True(OnnxSiglipEmbedder.TryL2Normalize([3f, 4f], out var unit));
        Assert.Equal(0.6f, unit[0], 5);
        Assert.Equal(0.8f, unit[1], 5);

        Assert.False(OnnxSiglipEmbedder.TryL2Normalize([0f, 0f], out _));
        Assert.False(OnnxSiglipEmbedder.TryL2Normalize([float.NaN, 1f], out _));
        Assert.False(OnnxSiglipEmbedder.TryL2Normalize([float.PositiveInfinity, 1f], out _));
    }

    [Fact]
    public void Load_MinimalVisionOnnx_IsReadyEncodesPixelsAndKeepsEncodeTextNull()
    {
        var modelPath = Path.Combine(_root, "mini-vision.onnx");
        File.WriteAllBytes(modelPath, BuildMinimalVisionTowerOnnx());

        using var embedder = OnnxSiglipEmbedder.Load(modelPath);

        Assert.Equal(SemanticEmbedderStatus.Ready, embedder.Status);
        Assert.Equal(SemanticSearchMode.Model, embedder.Mode);
        Assert.True(embedder.EncodesPixels);
        Assert.False(embedder.SupportsTextEncoding);
        Assert.Equal("pixel_values", embedder.InputName);
        Assert.Equal("pooler_output", embedder.OutputName);
        Assert.Equal(256, embedder.InputImageSize);
        Assert.Equal(3, embedder.EmbeddingDim);
        Assert.Equal("CPUExecutionProvider", embedder.ExecutionProvider);
        Assert.Contains("image-tower-only", embedder.Message, StringComparison.OrdinalIgnoreCase);

        // Text and heuristic signature paths remain null for image-tower-only ONNX.
        Assert.Null(embedder.EncodeText("red banner"));
        Assert.Null(embedder.EncodeSignature(new VisualSignature()));

        using var red = SolidFrame(32, 32, 255, 20, 20);
        using var blue = SolidFrame(32, 32, 20, 20, 255);

        var redVec = embedder.EncodeFrame(red);
        var blueVec = embedder.EncodeFrame(blue);
        Assert.NotNull(redVec);
        Assert.NotNull(blueVec);
        Assert.Equal(3, redVec.Length);

        var redNorm = Math.Sqrt(redVec.Sum(v => (double)v * v));
        var blueNorm = Math.Sqrt(blueVec.Sum(v => (double)v * v));
        Assert.Equal(1.0, redNorm, 4);
        Assert.Equal(1.0, blueNorm, 4);
        Assert.Equal(1.0, SemanticConceptEmbedder.Cosine(redVec, redVec), 4);
        Assert.True(SemanticConceptEmbedder.Cosine(redVec, blueVec) < 0.0,
            "Opposite color frames should produce distinct embeddings.");

        // Batch encoding matches single-frame encoding.
        var batch = embedder.EncodeFrames([red, blue]);
        Assert.Equal(2, batch.Length);
        Assert.NotNull(batch[0]);
        Assert.NotNull(batch[1]);
        Assert.Equal(1.0, SemanticConceptEmbedder.Cosine(redVec, batch[0]!), 4);
        Assert.Equal(1.0, SemanticConceptEmbedder.Cosine(blueVec, batch[1]!), 4);

        // SearchIndexConfig keeps free-text search on concept-space-v1 when given an image-tower-only ONNX.
        var defaultForText = SearchIndexConfig.CreateDefault(new SearchIndexCreateOptions
        {
            PreferOnnx = true,
            ModelPath = modelPath,
        });
        Assert.Equal(SemanticConceptEmbedder.ModelIdValue, defaultForText.ModelId);
        Assert.Equal(SemanticSearchMode.Fallback, defaultForText.Mode);
        Assert.NotNull(defaultForText.EncodeText("blue sky"));
    }

    [Fact]
    public void Load_NonImage2DOnnx_FailsContractValidationCleanly()
    {
        var modelPath = Path.Combine(_root, "not-vision.onnx");
        File.WriteAllBytes(modelPath, BuildNonVision2DOnnx());

        using var embedder = OnnxSiglipEmbedder.Load(modelPath);

        Assert.Equal(SemanticEmbedderStatus.Failed, embedder.Status);
        Assert.Equal(SemanticSearchMode.Unavailable, embedder.Mode);
        Assert.False(embedder.EncodesPixels);
        Assert.Contains("4-D float32 NCHW", embedder.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void SearchIndexConfig_CorruptOnnx_PreservesOnnxFailureMessageInsteadOfImageTowerMessage()
    {
        var corruptPath = Path.Combine(_root, "corrupt.onnx");
        File.WriteAllBytes(corruptPath, "corrupt-onnx-bytes"u8.ToArray());

        var embedder = SearchIndexConfig.CreateDefault(new SearchIndexCreateOptions
        {
            PreferOnnx = true,
            ModelPath = corruptPath,
        });

        Assert.Equal(SemanticConceptEmbedder.ModelIdValue, embedder.ModelId);
        Assert.Equal(SemanticSearchMode.Fallback, embedder.Mode);
        Assert.Contains("Could not open", embedder.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("image-tower-only", embedder.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void SiglipModelStore_PinnedMetadataMatchesScriptsAndNotices()
    {
        var repo = BuildProvenanceTests.RepoRoot();
        var ensureScript = File.ReadAllText(Path.Combine(repo, "scripts", "ensure-siglip-model.ps1"));
        var appPayload = File.ReadAllText(Path.Combine(repo, "scripts", "lib", "app-payload.ps1"));
        var buildMsix = File.ReadAllText(Path.Combine(repo, "scripts", "build-msix.ps1"));
        var notices = File.ReadAllText(Path.Combine(repo, "THIRD-PARTY-NOTICES.md"));
        var allowlistPath = Path.Combine(repo, "scripts", "public-export", "allowlist.txt");

        Assert.Equal("Apache-2.0", SiglipModelStore.PinnedModelLicense);
        Assert.Matches("^[0-9a-f]{40}$", SiglipModelStore.PinnedModelRevision);
        Assert.DoesNotContain("resolve/main", ensureScript);
        Assert.Contains($"$revision = \"{SiglipModelStore.PinnedModelRevision}\"", ensureScript, StringComparison.Ordinal);
        Assert.Contains($"$pinnedBytes = {SiglipModelStore.PinnedModelBytes}", ensureScript, StringComparison.Ordinal);
        Assert.Contains($"$pinnedSha256 = \"{SiglipModelStore.PinnedModelSha256}\"", ensureScript, StringComparison.Ordinal);
        Assert.Contains($"$textPinnedBytes = {SiglipModelStore.PinnedTextModelBytes}", ensureScript, StringComparison.Ordinal);
        Assert.Contains($"$textPinnedSha256 = \"{SiglipModelStore.PinnedTextModelSha256}\"", ensureScript, StringComparison.Ordinal);
        Assert.Contains($"$tokenizerPinnedBytes = {SiglipModelStore.PinnedTokenizerBytes}", ensureScript, StringComparison.Ordinal);
        Assert.Contains($"$tokenizerPinnedSha256 = \"{SiglipModelStore.PinnedTokenizerSha256}\"", ensureScript, StringComparison.Ordinal);

        var payloadBytes = Regex.Match(appPayload, "\\$siglipModelBytes = (\\d+)").Groups[1].Value;
        var payloadSha = Regex.Match(appPayload, "\\$siglipModelSha256 = '([0-9A-F]{64})'").Groups[1].Value;
        var payloadTextBytes = Regex.Match(appPayload, "\\$siglipTextModelBytes = (\\d+)").Groups[1].Value;
        var payloadTextSha = Regex.Match(appPayload, "\\$siglipTextModelSha256 = '([0-9A-F]{64})'").Groups[1].Value;
        var payloadTokBytes = Regex.Match(appPayload, "\\$siglipTokenizerBytes = (\\d+)").Groups[1].Value;
        var payloadTokSha = Regex.Match(appPayload, "\\$siglipTokenizerSha256 = '([0-9A-F]{64})'").Groups[1].Value;
        Assert.Equal(SiglipModelStore.PinnedModelBytes.ToString(), payloadBytes);
        Assert.Equal(SiglipModelStore.PinnedModelSha256, payloadSha);
        Assert.Equal(SiglipModelStore.PinnedTextModelBytes.ToString(), payloadTextBytes);
        Assert.Equal(SiglipModelStore.PinnedTextModelSha256, payloadTextSha);
        Assert.Equal(SiglipModelStore.PinnedTokenizerBytes.ToString(), payloadTokBytes);
        Assert.Equal(SiglipModelStore.PinnedTokenizerSha256, payloadTokSha);
        Assert.Contains("Assert-TemnoSiglipModelFile", buildMsix, StringComparison.Ordinal);
        Assert.Contains("Assert-TemnoSiglipPackageEntry", buildMsix, StringComparison.Ordinal);
        Assert.Contains(SiglipModelStore.PinnedModelSha256, notices, StringComparison.Ordinal);
        Assert.Contains(SiglipModelStore.PinnedTextModelSha256, notices, StringComparison.Ordinal);
        Assert.Contains(SiglipModelStore.PinnedTokenizerSha256, notices, StringComparison.Ordinal);
        Assert.Contains("Apache License, Version 2.0", notices, StringComparison.Ordinal);
        if (File.Exists(allowlistPath))
        {
            var allowlist = File.ReadAllText(allowlistPath);
            Assert.Contains("scripts/ensure-siglip-model.ps1", allowlist, StringComparison.Ordinal);
        }

        // VerifyPinned accepts matching bytes/hash and rejects mismatches.
        var sample = Path.Combine(_root, "pinned.onnx");
        var bytes = "siglip-pin-test"u8.ToArray();
        File.WriteAllBytes(sample, bytes);
        var sha = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes));
        SiglipModelStore.VerifyPinned(sample, bytes.Length, sha);
        Assert.Throws<InvalidDataException>(() => SiglipModelStore.VerifyPinned(sample, bytes.Length + 1, sha));
        Assert.Throws<InvalidDataException>(() => SiglipModelStore.VerifyPinned(sample, bytes.Length, new string('0', 64)));
    }

    [Fact]
    public void Load_RealPinnedSiglip2Onnx_WhenDownloaded_Encodes768DimUnitEmbeddings()
    {
        var modelPath = SiglipModelStore.TryFindDevelopmentModelPath();
        if (modelPath is null)
            return; // Optional when running without downloaded tools/siglip weight cache.

        SiglipModelStore.VerifyPinned(modelPath);
        using var embedder = OnnxSiglipEmbedder.Load(modelPath);

        Assert.Equal(SemanticEmbedderStatus.Ready, embedder.Status);
        Assert.Equal(SemanticSearchMode.Model, embedder.Mode);
        Assert.True(embedder.EncodesPixels);
        Assert.False(embedder.SupportsTextEncoding);
        Assert.Equal("pixel_values", embedder.InputName);
        Assert.Equal("pooler_output", embedder.OutputName);
        Assert.Equal(256, embedder.InputImageSize);
        Assert.Equal(768, embedder.EmbeddingDim);
        Assert.Null(embedder.EncodeText("K.O. screen"));

        using var koA = PerceptualHashTests.CreatePatternFrame(256, 256, seed: 101, withBanner: true);
        using var koB = PerceptualHashTests.CreatePatternFrame(256, 256, seed: 202, withBanner: true);
        using var plainB = PerceptualHashTests.CreatePatternFrame(256, 256, seed: 202, withBanner: false);

        var embKoA = embedder.EncodeFrame(koA);
        var embKoB = embedder.EncodeFrame(koB);
        var embPlainB = embedder.EncodeFrame(plainB);

        Assert.NotNull(embKoA);
        Assert.NotNull(embKoB);
        Assert.NotNull(embPlainB);
        Assert.Equal(768, embKoA.Length);
        Assert.Equal(1.0, Math.Sqrt(embKoA.Sum(v => (double)v * v)), 4);

        var posCos = SemanticConceptEmbedder.Cosine(embKoA, embKoB);
        var negCos = SemanticConceptEmbedder.Cosine(embKoA, embPlainB);
        Assert.True(posCos > negCos + 0.10,
            $"Expected real SigLIP 2 to score matching K.O. banner ({posCos:F4}) cleanly above non-banner ({negCos:F4}).");

        // Dense spatial feature extraction (pooler_output + last_hidden_state 6x6 center patch grid)
        // runs in the same single forward pass and round-trips through compact int8 serialization.
        Assert.True(embedder.SupportsDenseSpatialFeatures);
        var denseKoA = embedder.EncodeFrameDense(koA);
        var denseKoB = embedder.EncodeFrameDense(koB);
        var densePlainB = embedder.EncodeFrameDense(plainB);
        Assert.NotNull(denseKoA?.Center6x6);
        Assert.NotNull(denseKoB?.Center6x6);
        Assert.NotNull(densePlainB?.Center6x6);

        var roundTripped = QuantizedSpatialGrid.FromBytes(denseKoA!.Center6x6!.ToBytes());
        Assert.NotNull(roundTripped);
        Assert.Equal(1.0, QuantizedSpatialGrid.MeanCellCosine(denseKoA.Center6x6, roundTripped), 3);

        var posSpatial = QuantizedSpatialGrid.MeanPooled3x3Cosine(denseKoA.Center6x6, denseKoB!.Center6x6!);
        var negSpatial = QuantizedSpatialGrid.MeanPooled3x3Cosine(denseKoA.Center6x6, densePlainB!.Center6x6!);
        Assert.True(posSpatial > negSpatial + 0.15,
            $"Expected dense spatial 3x3 similarity on matching banner ({posSpatial:F4}) to exceed non-banner ({negSpatial:F4}).");
    }

    private static VideoFrame SolidFrame(int w, int h, byte r, byte g, byte b)
    {
        var data = new byte[w * h * 4];
        for (var i = 0; i < data.Length; i += 4)
        {
            data[i] = r;
            data[i + 1] = g;
            data[i + 2] = b;
            data[i + 3] = 255;
        }
        return new VideoFrame(w, h, data, "rgba");
    }

    // Minimal valid ONNX opset 13 ModelProto:
    // pixel_values [N, 3, 256, 256] -> GlobalAveragePool -> Flatten(axis=1) -> pooler_output [N, 3].
    private static byte[] BuildMinimalVisionTowerOnnx()
    {
        var poolNode = Field(1, [.. Text(1, "pixel_values"), .. Text(2, "pooled"), .. Text(4, "GlobalAveragePool")]);
        var flattenNode = Field(1, [.. Text(1, "pooled"), .. Text(2, "pooler_output"), .. Text(4, "Flatten")]);
        var input = ValueInfo(11, "pixel_values", elemType: 1, [DimParam("batch"), DimVal(3), DimVal(256), DimVal(256)]);
        var output = ValueInfo(12, "pooler_output", elemType: 1, [DimParam("batch"), DimVal(3)]);
        var graph = Field(7, [.. poolNode, .. flattenNode, .. Text(2, "mini_siglip_vision"), .. input, .. output]);
        return [.. Integer(1, 7), .. graph, .. Field(8, [.. Text(1, ""), .. Integer(2, 13)])];
    }

    // Valid ONNX opset 13 ModelProto with 2-D input (should be rejected by vision contract validation).
    private static byte[] BuildNonVision2DOnnx()
    {
        var idNode = Field(1, [.. Text(1, "x"), .. Text(2, "y"), .. Text(4, "Identity")]);
        var input = ValueInfo(11, "x", elemType: 1, [DimVal(1), DimVal(8)]);
        var output = ValueInfo(12, "y", elemType: 1, [DimVal(1), DimVal(8)]);
        var graph = Field(7, [.. idNode, .. Text(2, "not_vision"), .. input, .. output]);
        return [.. Integer(1, 7), .. graph, .. Field(8, [.. Text(1, ""), .. Integer(2, 13)])];
    }

    private static byte[] Varint(ulong value)
    {
        var bytes = new List<byte>();
        do
        {
            var b = (byte)(value & 0x7F);
            value >>= 7;
            bytes.Add(value == 0 ? b : (byte)(b | 0x80));
        }
        while (value != 0);
        return [.. bytes];
    }

    private static byte[] Field(int number, byte[] payload) =>
        [.. Varint((ulong)(number << 3 | 2)), .. Varint((ulong)payload.Length), .. payload];

    private static byte[] Text(int number, string value) => Field(number, Encoding.UTF8.GetBytes(value));
    private static byte[] Integer(int number, long value) => [.. Varint((ulong)(number << 3)), .. Varint((ulong)value)];
    private static byte[] DimVal(long d) => Field(1, Integer(1, d));
    private static byte[] DimParam(string name) => Field(1, Text(2, name));

    private static byte[] ValueInfo(int fieldNumber, string name, int elemType, byte[][] dims)
    {
        var shape = dims.SelectMany(d => d).ToArray();
        var tensorType = (byte[])[.. Integer(1, elemType), .. Field(2, shape)];
        return Field(fieldNumber, [.. Text(1, name), .. Field(2, Field(1, tensorType))]);
    }
}
