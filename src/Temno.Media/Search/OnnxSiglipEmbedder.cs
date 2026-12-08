using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;

namespace Temno.Media.Search;

/// <summary>
/// Loads and runs a SigLIP 2 ONNX vision-only image tower via ONNX Runtime.
/// Inspects input/output tensor metadata dynamically (e.g. <c>pixel_values</c> [N,3,256,256]
/// normalized to [-1,1] NCHW -> <c>pooler_output</c>/<c>image_embeds</c> [N,768] L2-normalized).
/// Text encoding stays unimplemented (returns <see langword="null"/>) because ships
/// the Apache-2.0 image tower for query-by-example visual matching without a tokenizer.
/// CoreML <c>.mlpackage</c> paths are always rejected.
/// </summary>
public sealed class OnnxSiglipEmbedder : ISemanticVisualEmbedder, IDisposable
{
    public const string ExpectedFileName = SiglipModelStore.DefaultFileName;
    private const int MaxBatchSize = 8;

    private readonly object _sessionGate = new();
    private InferenceSession? _session;
    private readonly bool _supportsDynamicBatch;
    private readonly bool _outputIsSequence3D;
    private readonly string? _patchOutputName;
    private bool _disposed;

    private OnnxSiglipEmbedder(
        SemanticEmbedderStatus status,
        string message,
        InferenceSession? session = null,
        string inputName = "",
        string outputName = "",
        int inputImageSize = SearchIndexConfig.TargetImageSize,
        int embeddingDim = SearchIndexConfig.TargetEmbeddingDim,
        string executionProvider = "none",
        bool supportsDynamicBatch = false,
        bool outputIsSequence3D = false,
        string? patchOutputName = null)
    {
        Status = status;
        Message = message;
        _session = session;
        InputName = inputName;
        OutputName = outputName;
        InputImageSize = inputImageSize;
        EmbeddingDim = embeddingDim;
        ExecutionProvider = executionProvider;
        _supportsDynamicBatch = supportsDynamicBatch;
        _outputIsSequence3D = outputIsSequence3D;
        _patchOutputName = patchOutputName;
        EncodesPixels = status == SemanticEmbedderStatus.Ready && session is not null;
        Mode = EncodesPixels ? SemanticSearchMode.Model : SemanticSearchMode.Unavailable;
    }

    public string ModelId => SearchIndexConfig.TargetModelId;
    public int EmbeddingDim { get; }
    public SemanticEmbedderStatus Status { get; }
    public SemanticSearchMode Mode { get; }
    public string? Message { get; }
    public bool EncodesPixels { get; }
    public bool SupportsTextEncoding => false;
    public string InputName { get; }
    public string OutputName { get; }
    public int InputImageSize { get; }
    public string ExecutionProvider { get; }
    internal bool SupportsDenseSpatialFeatures => EncodesPixels && !string.IsNullOrEmpty(_patchOutputName);

    public static OnnxSiglipEmbedder Load(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return new OnnxSiglipEmbedder(
                SemanticEmbedderStatus.NotInstalled,
                "No SigLIP ONNX path. Set TEMNO_SIGLIP_MODEL to "
                + ExpectedFileName
                + " or copy it to %LocalAppData%\\Temno\\siglip\\.");
        }

        var trimmed = path.Trim();
        if (SiglipModelStore.IsCoreMlPackage(trimmed))
        {
            return new OnnxSiglipEmbedder(
                SemanticEmbedderStatus.NotInstalled,
                "HuggingFace palmier-io/siglip2-base-coreml is CoreML-only. "
                + "Do not load .mlpackage as ONNX. Use the SigLIP 2 vision ONNX model ("
                + ExpectedFileName
                + ") and set TEMNO_SIGLIP_MODEL or run scripts\\ensure-siglip-model.ps1.");
        }

        if (!File.Exists(trimmed))
        {
            return new OnnxSiglipEmbedder(
                SemanticEmbedderStatus.NotInstalled,
                $"SigLIP ONNX not found at '{trimmed}'. Expected {ExpectedFileName}.");
        }

        if (!SiglipModelStore.IsOnnxFile(trimmed))
        {
            return new OnnxSiglipEmbedder(
                SemanticEmbedderStatus.Failed,
                $"'{trimmed}' is not a .onnx file. Expected {ExpectedFileName}.");
        }

        InferenceSession? session = null;
        string providerName;
        try
        {
            (session, providerName) = CreateSessionWithCpuFallback(trimmed);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return new OnnxSiglipEmbedder(
                SemanticEmbedderStatus.Failed,
                $"Could not open '{trimmed}' as ONNX: {ex.Message}");
        }

        if (!TryInspectVisionContract(
                session,
                out var inputName,
                out var outputName,
                out var imageSize,
                out var embeddingDim,
                out var dynamicBatch,
                out var outputIsSequence3D,
                out var patchOutputName,
                out var contractError))
        {
            session.Dispose();
            return new OnnxSiglipEmbedder(
                SemanticEmbedderStatus.Failed,
                $"Opened {Path.GetFileName(trimmed)} as ONNX, but it does not match a SigLIP image tower: {contractError}");
        }

        return new OnnxSiglipEmbedder(
            SemanticEmbedderStatus.Ready,
            $"SigLIP2 ONNX image tower ready ({Path.GetFileName(trimmed)}, {providerName}, {imageSize}x{imageSize} -> {embeddingDim}-d); text queries are not yet supported (image-tower-only).",
            session,
            inputName,
            outputName,
            imageSize,
            embeddingDim,
            providerName,
            dynamicBatch,
            outputIsSequence3D,
            patchOutputName);
    }

    public float[]? EncodeText(string text) => null;

    public float[]? EncodeSignature(VisualSignature signature) => null;

    public float[]? EncodeFrame(VideoFrame frame)
    {
        if (frame is null || !EncodesPixels)
            return null;

        float[] nchw;
        try
        {
            nchw = PreprocessFrameToNchw(frame, InputImageSize, InputImageSize);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException)
        {
            return null;
        }

        return RunBatch(nchw, batchCount: 1)[0];
    }

    /// <summary>
    /// Encodes a frame into both its global L2-normalized embedding and (when the ONNX vision
    /// encoder exposes a 16x16 <c>last_hidden_state</c> patch map) a compact quantized center
    /// 6x6 spatial patch descriptor extracted in the same single forward pass.
    /// </summary>
    internal SiglipDenseFrameEmbedding? EncodeFrameDense(VideoFrame frame)
    {
        if (frame is null || !EncodesPixels)
            return null;

        float[] nchw;
        try
        {
            nchw = PreprocessFrameToNchw(frame, InputImageSize, InputImageSize);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException)
        {
            return null;
        }

        return RunSingleDense(nchw);
    }

    internal SiglipDenseFrameEmbedding?[] EncodeFramesDense(
        IReadOnlyList<VideoFrame> frames,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(frames);
        var results = new SiglipDenseFrameEmbedding?[frames.Count];
        if (frames.Count == 0 || !EncodesPixels)
            return results;

        // Single-frame inference runs fastest on CPU ORT 1.30.0 (~92 ms/frame for SigLIP2 q4)
        // because each ViT pass fits comfortably in L2/L3 cache without batch tensor bloat.
        for (var i = 0; i < frames.Count; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            results[i] = EncodeFrameDense(frames[i]);
        }

        return results;
    }

    /// <summary>
    /// Encodes multiple frames in bounded ONNX batches when the model accepts dynamic batch size,
    /// falling back to single-frame inference otherwise. Invalid entries yield <see langword="null"/>.
    /// </summary>
    public float[]?[] EncodeFrames(IReadOnlyList<VideoFrame> frames)
    {
        ArgumentNullException.ThrowIfNull(frames);
        var results = new float[]?[frames.Count];
        if (frames.Count == 0 || !EncodesPixels)
            return results;

        if (!_supportsDynamicBatch || frames.Count == 1)
        {
            for (var i = 0; i < frames.Count; i++)
                results[i] = EncodeFrame(frames[i]);
            return results;
        }

        var pixelsPerFrame = 3 * InputImageSize * InputImageSize;
        var validIndices = new List<int>(MaxBatchSize);
        var batchBuffer = new float[Math.Min(frames.Count, MaxBatchSize) * pixelsPerFrame];

        var cursor = 0;
        while (cursor < frames.Count)
        {
            validIndices.Clear();
            while (cursor < frames.Count && validIndices.Count < MaxBatchSize)
            {
                var frame = frames[cursor];
                var targetSlot = validIndices.Count;
                try
                {
                    if (frame is not null)
                    {
                        PreprocessFrameToNchw(
                            frame,
                            InputImageSize,
                            InputImageSize,
                            batchBuffer.AsSpan(targetSlot * pixelsPerFrame, pixelsPerFrame));
                        validIndices.Add(cursor);
                    }
                }
                catch (Exception ex) when (ex is ArgumentException or NotSupportedException)
                {
                    // Leave null in results for unreadable frame.
                }

                cursor++;
            }

            if (validIndices.Count == 0)
                continue;

            var batchCount = validIndices.Count;
            var inputArray = batchCount * pixelsPerFrame == batchBuffer.Length
                ? batchBuffer
                : batchBuffer.AsSpan(0, batchCount * pixelsPerFrame).ToArray();
            var batchEmbeddings = RunBatch(inputArray, batchCount);
            for (var i = 0; i < batchCount; i++)
                results[validIndices[i]] = batchEmbeddings[i];
        }

        return results;
    }

    public void Dispose()
    {
        lock (_sessionGate)
        {
            if (_disposed) return;
            _disposed = true;
            _session?.Dispose();
            _session = null;
        }
    }

    /// <summary>
    /// Bilinear squash-resizes an RGBA/BGRA <see cref="VideoFrame"/> to <c>targetWidth x targetHeight</c>
    /// RGB float32 NCHW normalized to <c>[-1, 1]</c>, matching SigLIP 2's <c>SiglipImageProcessor</c>.
    /// </summary>
    internal static float[] PreprocessFrameToNchw(
        VideoFrame frame,
        int targetWidth = SearchIndexConfig.TargetImageSize,
        int targetHeight = SearchIndexConfig.TargetImageSize)
    {
        var destination = new float[checked(3 * targetWidth * targetHeight)];
        PreprocessFrameToNchw(frame, targetWidth, targetHeight, destination);
        return destination;
    }

    internal static void PreprocessFrameToNchw(
        VideoFrame frame,
        int targetWidth,
        int targetHeight,
        Span<float> destination)
    {
        ArgumentNullException.ThrowIfNull(frame);
        if (frame.Width <= 0 || frame.Height <= 0)
            throw new ArgumentOutOfRangeException(nameof(frame), "Frame dimensions must be positive.");
        if (targetWidth <= 0 || targetHeight <= 0)
            throw new ArgumentOutOfRangeException(nameof(targetWidth), "Target dimensions must be positive.");

        var requiredBytes = checked(frame.Width * frame.Height * 4);
        if (frame.Data.Length < requiredBytes)
            throw new ArgumentException("Frame data is smaller than its declared RGBA/BGRA dimensions.", nameof(frame));

        var format = frame.PixelFormat.Trim();
        var isRgba = string.Equals(format, "rgba", StringComparison.OrdinalIgnoreCase);
        var isBgra = string.Equals(format, "bgra", StringComparison.OrdinalIgnoreCase);
        if (!isRgba && !isBgra)
            throw new NotSupportedException($"SigLIP encoding requires RGBA or BGRA frames, not '{frame.PixelFormat}'.");

        var planeSize = checked(targetWidth * targetHeight);
        if (destination.Length < planeSize * 3)
            throw new ArgumentException("Destination tensor buffer is too small.", nameof(destination));

        var redOffset = isRgba ? 0 : 2;
        var blueOffset = isRgba ? 2 : 0;
        var data = frame.Data;
        var srcW = frame.Width;
        var srcH = frame.Height;
        const float scale = 2.0f / 255.0f;

        var rPlane = destination[..planeSize];
        var gPlane = destination.Slice(planeSize, planeSize);
        var bPlane = destination.Slice(planeSize * 2, planeSize);

        // Exact-size fast path (common when decoded directly at 256x256 via streaming FFmpeg).
        if (srcW == targetWidth && srcH == targetHeight)
        {
            for (var i = 0; i < planeSize; i++)
            {
                var px = i * 4;
                rPlane[i] = data[px + redOffset] * scale - 1.0f;
                gPlane[i] = data[px + 1] * scale - 1.0f;
                bPlane[i] = data[px + blueOffset] * scale - 1.0f;
            }

            return;
        }

        // Bilinear squash-resize matching PIL Image.BILINEAR / SiglipImageProcessor.
        var scaleX = (double)srcW / targetWidth;
        var scaleY = (double)srcH / targetHeight;
        var maxX = srcW - 1;
        var maxY = srcH - 1;

        for (var y = 0; y < targetHeight; y++)
        {
            var fy = (y + 0.5) * scaleY - 0.5;
            var y0 = Math.Clamp((int)Math.Floor(fy), 0, maxY);
            var y1 = Math.Min(y0 + 1, maxY);
            var wy = (float)Math.Clamp(fy - y0, 0.0, 1.0);
            var wy0 = 1.0f - wy;
            var row0 = y0 * srcW * 4;
            var row1 = y1 * srcW * 4;
            var dstRow = y * targetWidth;

            for (var x = 0; x < targetWidth; x++)
            {
                var fx = (x + 0.5) * scaleX - 0.5;
                var x0 = Math.Clamp((int)Math.Floor(fx), 0, maxX);
                var x1 = Math.Min(x0 + 1, maxX);
                var wx = (float)Math.Clamp(fx - x0, 0.0, 1.0);
                var wx0 = 1.0f - wx;

                var p00 = row0 + x0 * 4;
                var p01 = row0 + x1 * 4;
                var p10 = row1 + x0 * 4;
                var p11 = row1 + x1 * 4;

                var w00 = wy0 * wx0;
                var w01 = wy0 * wx;
                var w10 = wy * wx0;
                var w11 = wy * wx;

                var r = data[p00 + redOffset] * w00 + data[p01 + redOffset] * w01
                      + data[p10 + redOffset] * w10 + data[p11 + redOffset] * w11;
                var g = data[p00 + 1] * w00 + data[p01 + 1] * w01
                      + data[p10 + 1] * w10 + data[p11 + 1] * w11;
                var b = data[p00 + blueOffset] * w00 + data[p01 + blueOffset] * w01
                      + data[p10 + blueOffset] * w10 + data[p11 + blueOffset] * w11;

                var dst = dstRow + x;
                rPlane[dst] = r * scale - 1.0f;
                gPlane[dst] = g * scale - 1.0f;
                bPlane[dst] = b * scale - 1.0f;
            }
        }
    }

    internal static bool TryL2Normalize(ReadOnlySpan<float> source, out float[] normalized)
    {
        if (source.Length == 0)
        {
            normalized = [];
            return false;
        }

        double sumSq = 0.0;
        for (var i = 0; i < source.Length; i++)
        {
            var value = source[i];
            if (!float.IsFinite(value))
            {
                normalized = [];
                return false;
            }

            sumSq += (double)value * value;
        }

        if (sumSq < 1e-20 || !double.IsFinite(sumSq))
        {
            normalized = [];
            return false;
        }

        var invNorm = (float)(1.0 / Math.Sqrt(sumSq));
        normalized = new float[source.Length];
        for (var i = 0; i < source.Length; i++)
            normalized[i] = source[i] * invNorm;
        return true;
    }

    private SiglipDenseFrameEmbedding? RunSingleDense(float[] nchwData)
    {
        lock (_sessionGate)
        {
            if (_disposed || _session is null)
                return null;

            var inputTensor = new DenseTensor<float>(
                nchwData,
                [1, 3, InputImageSize, InputImageSize]);
            var inputs = new List<NamedOnnxValue>(1)
            {
                NamedOnnxValue.CreateFromTensor(InputName, inputTensor),
            };

            var wantPatches = !string.IsNullOrEmpty(_patchOutputName);
            string[] outputNames = wantPatches ? [OutputName, _patchOutputName!] : [OutputName];

            try
            {
                using var outputs = _session.Run(inputs, outputNames);
                var globalVal = outputs.FirstOrDefault(v => string.Equals(v.Name, OutputName, StringComparison.Ordinal))
                    ?? outputs.FirstOrDefault();
                if (globalVal is null)
                    return null;

                var globalEmbeddings = ExtractNormalizedEmbeddings(globalVal.AsTensor<float>(), 1, _outputIsSequence3D);
                var globalVec = globalEmbeddings[0];
                if (globalVec is null)
                    return null;

                QuantizedSpatialGrid? center6x6 = null;
                if (wantPatches)
                {
                    var patchVal = outputs.FirstOrDefault(v => string.Equals(v.Name, _patchOutputName, StringComparison.Ordinal));
                    if (patchVal is not null)
                        center6x6 = ExtractCenter6x6SpatialGrid(patchVal.AsTensor<float>());
                }

                return new SiglipDenseFrameEmbedding(globalVec, center6x6);
            }
            catch (OnnxRuntimeException)
            {
                return null;
            }
        }
    }

    private static QuantizedSpatialGrid? ExtractCenter6x6SpatialGrid(Tensor<float> tensor)
    {
        var dims = tensor.Dimensions;
        if (dims.Length != 3 || dims[0] < 1)
            return null;

        var tokens = dims[1];
        var dim = dims[2];
        var side = (int)Math.Round(Math.Sqrt(tokens));
        if (side < 6 || side * side != tokens || dim <= 0)
            return null;

        var flat = tensor is DenseTensor<float> dense ? dense.Buffer.Span : tensor.ToArray().AsSpan();
        if (flat.Length < tokens * dim)
            return null;

        // Extract the centered 6x6 patch subgrid (for 16x16 patches: rows 5..10, cols 5..10 = 31%..69% of frame).
        const int cropSide = 6;
        var rowStart = (side - cropSide) / 2;
        var colStart = (side - cropSide) / 2;
        const int cellCount = cropSide * cropSide;

        var quantized = new sbyte[cellCount * dim];
        var scales = new float[cellCount];
        var unit = new float[dim];

        var cellIdx = 0;
        for (var r = 0; r < cropSide; r++)
        {
            for (var c = 0; c < cropSide; c++)
            {
                var tokenIdx = (rowStart + r) * side + (colStart + c);
                var slice = flat.Slice(tokenIdx * dim, dim);
                if (!TryL2NormalizeInto(slice, unit))
                    return null;

                var maxAbs = 0.0f;
                for (var d = 0; d < dim; d++)
                {
                    var abs = Math.Abs(unit[d]);
                    if (abs > maxAbs) maxAbs = abs;
                }

                var scale = maxAbs > 1e-8f ? maxAbs / 127.0f : 1.0f / 127.0f;
                var invScale = 1.0f / scale;
                scales[cellIdx] = scale;
                var dstOffset = cellIdx * dim;
                for (var d = 0; d < dim; d++)
                    quantized[dstOffset + d] = (sbyte)Math.Clamp((int)Math.Round(unit[d] * invScale), -127, 127);

                cellIdx++;
            }
        }

        return new QuantizedSpatialGrid(cropSide, dim, quantized, scales);
    }

    private static bool TryL2NormalizeInto(ReadOnlySpan<float> source, Span<float> destination)
    {
        double sumSq = 0.0;
        for (var i = 0; i < source.Length; i++)
        {
            var v = source[i];
            if (!float.IsFinite(v))
                return false;
            sumSq += (double)v * v;
        }

        if (sumSq < 1e-20 || !double.IsFinite(sumSq))
            return false;

        var invNorm = (float)(1.0 / Math.Sqrt(sumSq));
        for (var i = 0; i < source.Length; i++)
            destination[i] = source[i] * invNorm;
        return true;
    }

    private float[]?[] RunBatch(float[] nchwData, int batchCount)
    {
        var results = new float[]?[batchCount];
        lock (_sessionGate)
        {
            if (_disposed || _session is null)
                return results;

            var inputTensor = new DenseTensor<float>(
                nchwData,
                [batchCount, 3, InputImageSize, InputImageSize]);
            var inputs = new List<NamedOnnxValue>(1)
            {
                NamedOnnxValue.CreateFromTensor(InputName, inputTensor),
            };

            try
            {
                using var outputs = _session.Run(inputs, [OutputName]);
                var outputValue = outputs.FirstOrDefault(v => string.Equals(v.Name, OutputName, StringComparison.Ordinal))
                    ?? outputs.FirstOrDefault();
                if (outputValue is null)
                    return results;

                var tensor = outputValue.AsTensor<float>();
                return ExtractNormalizedEmbeddings(tensor, batchCount, _outputIsSequence3D);
            }
            catch (OnnxRuntimeException)
            {
                return results;
            }
        }
    }

    private static float[]?[] ExtractNormalizedEmbeddings(
        Tensor<float> tensor,
        int batchCount,
        bool sequence3D)
    {
        var results = new float[]?[batchCount];
        var dims = tensor.Dimensions;
        var flat = tensor is DenseTensor<float> dense ? dense.Buffer.Span : tensor.ToArray().AsSpan();

        if (!sequence3D && dims.Length == 2)
        {
            var rows = Math.Min(batchCount, dims[0]);
            var dim = dims[1];
            if (dim <= 0 || flat.Length < rows * dim)
                return results;

            for (var b = 0; b < rows; b++)
            {
                if (TryL2Normalize(flat.Slice(b * dim, dim), out var vec))
                    results[b] = vec;
            }

            return results;
        }

        if (dims.Length == 3)
        {
            // Mean-pool sequence outputs [batch, tokens, dim] into [batch, dim].
            var rows = Math.Min(batchCount, dims[0]);
            var tokens = dims[1];
            var dim = dims[2];
            if (tokens <= 0 || dim <= 0 || flat.Length < rows * tokens * dim)
                return results;

            var pooled = new float[dim];
            var invTokens = 1.0f / tokens;
            for (var b = 0; b < rows; b++)
            {
                Array.Clear(pooled);
                var batchOffset = b * tokens * dim;
                for (var t = 0; t < tokens; t++)
                {
                    var tokOffset = batchOffset + t * dim;
                    for (var d = 0; d < dim; d++)
                        pooled[d] += flat[tokOffset + d];
                }

                for (var d = 0; d < dim; d++)
                    pooled[d] *= invTokens;

                if (TryL2Normalize(pooled, out var vec))
                    results[b] = vec;
            }

            return results;
        }

        if (dims.Length == 1 && batchCount == 1 && TryL2Normalize(flat, out var single))
            results[0] = single;

        return results;
    }

    private static (InferenceSession Session, string ProviderName) CreateSessionWithCpuFallback(string modelPath)
    {
        using var options = new SessionOptions
        {
            GraphOptimizationLevel = GraphOptimizationLevel.ORT_ENABLE_ALL,
            ExecutionMode = ExecutionMode.ORT_SEQUENTIAL,
            IntraOpNumThreads = Math.Clamp(Environment.ProcessorCount / 2, 1, 8),
            InterOpNumThreads = 1,
        };
        options.LogSeverityLevel = OrtLoggingLevel.ORT_LOGGING_LEVEL_ERROR;

        // CPUExecutionProvider is always bundled with Microsoft.ML.OnnxRuntime and works reliably
        // in desktop, headless, RDP, and CI test environments without GPU driver failures.
        var session = new InferenceSession(modelPath, options);
        return (session, "CPUExecutionProvider");
    }

    private static bool TryInspectVisionContract(
        InferenceSession session,
        out string inputName,
        out string outputName,
        out int imageSize,
        out int embeddingDim,
        out bool dynamicBatch,
        out bool outputIsSequence3D,
        out string? patchOutputName,
        out string error)
    {
        inputName = "";
        outputName = "";
        imageSize = SearchIndexConfig.TargetImageSize;
        embeddingDim = SearchIndexConfig.TargetEmbeddingDim;
        dynamicBatch = false;
        outputIsSequence3D = false;
        patchOutputName = null;
        error = "";

        KeyValuePair<string, NodeMetadata>? chosenInput = null;
        foreach (var kvp in session.InputMetadata)
        {
            var meta = kvp.Value;
            if (!meta.IsTensor || meta.ElementType != typeof(float) || meta.Dimensions.Length != 4)
                continue;
            var channels = meta.Dimensions[1];
            if (channels > 0 && channels != 3)
                continue;

            var nameLooksLikeImage = kvp.Key.Contains("pixel", StringComparison.OrdinalIgnoreCase)
                || kvp.Key.Contains("image", StringComparison.OrdinalIgnoreCase);
            if (chosenInput is null || nameLooksLikeImage)
            {
                chosenInput = kvp;
                if (nameLooksLikeImage)
                    break;
            }
        }

        if (chosenInput is null)
        {
            error = "expected a 4-D float32 NCHW RGB input tensor (e.g. pixel_values [N,3,256,256]).";
            return false;
        }

        var inDims = chosenInput.Value.Value.Dimensions;
        var h = inDims[2];
        var w = inDims[3];
        if (h > 0 && w > 0 && h != w)
        {
            error = $"non-square vision input [{string.Join(",", inDims)}] is not supported.";
            return false;
        }

        inputName = chosenInput.Value.Key;
        imageSize = h > 0 ? h : (w > 0 ? w : SearchIndexConfig.TargetImageSize);
        dynamicBatch = inDims[0] <= 0;

        KeyValuePair<string, NodeMetadata>? chosenOutput = null;
        var chosenPriority = int.MaxValue;
        foreach (var kvp in session.OutputMetadata)
        {
            var meta = kvp.Value;
            if (!meta.IsTensor || meta.ElementType != typeof(float))
                continue;
            if (meta.Dimensions.Length is not (2 or 3))
                continue;

            var priority = OutputPriority(kvp.Key, meta.Dimensions.Length);
            if (priority < chosenPriority)
            {
                chosenPriority = priority;
                chosenOutput = kvp;
            }
        }

        if (chosenOutput is null)
        {
            error = "expected a 2-D or 3-D float32 embedding output tensor (e.g. pooler_output or image_embeds).";
            return false;
        }

        var outDims = chosenOutput.Value.Value.Dimensions;
        outputName = chosenOutput.Value.Key;
        outputIsSequence3D = outDims.Length == 3;
        var rawDim = outDims[^1];
        embeddingDim = rawDim > 0 ? rawDim : SearchIndexConfig.TargetEmbeddingDim;

        // Discover an optional 3-D spatial patch token map (e.g. last_hidden_state [N, 256, 768])
        // alongside the 2-D pooler output so query-by-example can leverage SigLIP 2's dense features
        // in the same forward pass with zero extra inference cost.
        if (!outputIsSequence3D)
        {
            foreach (var kvp in session.OutputMetadata)
            {
                if (string.Equals(kvp.Key, outputName, StringComparison.Ordinal))
                    continue;
                var meta = kvp.Value;
                if (!meta.IsTensor || meta.ElementType != typeof(float) || meta.Dimensions.Length != 3)
                    continue;
                var tokens = meta.Dimensions[1];
                var d = meta.Dimensions[2];
                if (d > 0 && d != embeddingDim)
                    continue;
                if (tokens > 0)
                {
                    var side = (int)Math.Round(Math.Sqrt(tokens));
                    if (side < 6 || side * side != tokens)
                        continue;
                }

                patchOutputName = kvp.Key;
                if (kvp.Key.Equals("last_hidden_state", StringComparison.OrdinalIgnoreCase))
                    break;
            }
        }

        return true;
    }

    private static int OutputPriority(string name, int rank)
    {
        if (name.Equals("pooler_output", StringComparison.OrdinalIgnoreCase)) return 0;
        if (name.Equals("image_embeds", StringComparison.OrdinalIgnoreCase)) return 1;
        if (name.Equals("image_embeddings", StringComparison.OrdinalIgnoreCase)) return 2;
        if (rank == 2 && (name.Contains("pooler", StringComparison.OrdinalIgnoreCase)
            || name.Contains("embed", StringComparison.OrdinalIgnoreCase))) return 3;
        if (rank == 2) return 4;
        return 5;
    }
}

/// <summary>
/// Compact int8-quantized spatial patch grid (<c>Side x Side</c> unit vectors of dimension <c>Dim</c>).
/// Supports both fine-grained 6x6 patch alignment and 2x2-pooled 3x3 spatial cell alignment.
/// </summary>
internal sealed class QuantizedSpatialGrid
{
    public QuantizedSpatialGrid(int side, int dim, sbyte[] quantized, float[] scales)
    {
        Side = side;
        Dim = dim;
        Quantized = quantized;
        Scales = scales;
    }

    public int Side { get; }
    public int Dim { get; }
    public sbyte[] Quantized { get; }
    public float[] Scales { get; }

    public int CellCount => Side * Side;

    /// <summary>Mean patch-to-patch cosine similarity across all <c>Side x Side</c> cells.</summary>
    public static double MeanCellCosine(QuantizedSpatialGrid a, QuantizedSpatialGrid b)
    {
        if (a.Side != b.Side || a.Dim != b.Dim || a.CellCount == 0)
            return 0.0;

        var cells = a.CellCount;
        var dim = a.Dim;
        var qa = a.Quantized;
        var qb = b.Quantized;
        var sum = 0.0;
        for (var c = 0; c < cells; c++)
        {
            var offset = c * dim;
            long dot = 0;
            for (var d = 0; d < dim; d++)
                dot += qa[offset + d] * qb[offset + d];
            sum += dot * (double)a.Scales[c] * b.Scales[c];
        }

        return Math.Clamp(sum / cells, -1.0, 1.0);
    }

    /// <summary>
    /// Pools a 6x6 grid into a 3x3 grid (2x2 patches per cell, L2-normalized) and computes
    /// mean cell-to-cell cosine similarity. More tolerant of slight spatial shifts than 6x6.
    /// </summary>
    public static double MeanPooled3x3Cosine(QuantizedSpatialGrid a, QuantizedSpatialGrid b)
    {
        if (a.Side != 6 || b.Side != 6 || a.Dim != b.Dim)
            return MeanCellCosine(a, b);

        var dim = a.Dim;
        var vecA = new float[dim];
        var vecB = new float[dim];
        var sum = 0.0;

        for (var br = 0; br < 3; br++)
        {
            for (var bc = 0; bc < 3; bc++)
            {
                Array.Clear(vecA);
                Array.Clear(vecB);
                for (var dr = 0; dr < 2; dr++)
                {
                    for (var dc = 0; dc < 2; dc++)
                    {
                        var cell = (br * 2 + dr) * 6 + (bc * 2 + dc);
                        var offset = cell * dim;
                        var sa = a.Scales[cell];
                        var sb = b.Scales[cell];
                        for (var d = 0; d < dim; d++)
                        {
                            vecA[d] += a.Quantized[offset + d] * sa;
                            vecB[d] += b.Quantized[offset + d] * sb;
                        }
                    }
                }

                double dot = 0.0, normA = 0.0, normB = 0.0;
                for (var d = 0; d < dim; d++)
                {
                    var va = vecA[d];
                    var vb = vecB[d];
                    dot += va * vb;
                    normA += va * va;
                    normB += vb * vb;
                }

                var denom = Math.Sqrt(normA * normB);
                if (denom > 1e-12)
                    sum += dot / denom;
            }
        }

        return Math.Clamp(sum / 9.0, -1.0, 1.0);
    }

    public byte[] ToBytes()
    {
        var headerBytes = sizeof(int) * 2;
        var scaleBytes = CellCount * sizeof(float);
        var dataBytes = Quantized.Length;
        var buffer = new byte[headerBytes + scaleBytes + dataBytes];
        BitConverter.TryWriteBytes(buffer.AsSpan(0, 4), Side);
        BitConverter.TryWriteBytes(buffer.AsSpan(4, 4), Dim);
        Buffer.BlockCopy(Scales, 0, buffer, headerBytes, scaleBytes);
        Buffer.BlockCopy(Quantized, 0, buffer, headerBytes + scaleBytes, dataBytes);
        return buffer;
    }

    public static QuantizedSpatialGrid? FromBytes(byte[]? bytes)
    {
        if (bytes is null || bytes.Length < 8)
            return null;
        var side = BitConverter.ToInt32(bytes, 0);
        var dim = BitConverter.ToInt32(bytes, 4);
        if (side <= 0 || side > 16 || dim <= 0 || dim > 4096)
            return null;
        var cells = side * side;
        var scaleBytes = cells * sizeof(float);
        var dataBytes = cells * dim;
        if (bytes.Length != 8 + scaleBytes + dataBytes)
            return null;

        var scales = new float[cells];
        var quantized = new sbyte[dataBytes];
        Buffer.BlockCopy(bytes, 8, scales, 0, scaleBytes);
        Buffer.BlockCopy(bytes, 8 + scaleBytes, quantized, 0, dataBytes);
        return new QuantizedSpatialGrid(side, dim, quantized, scales);
    }
}

internal sealed record SiglipDenseFrameEmbedding(
    float[] GlobalEmbedding,
    QuantizedSpatialGrid? Center6x6 = null);
