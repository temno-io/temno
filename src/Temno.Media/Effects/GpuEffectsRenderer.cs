using System.Runtime.InteropServices;
using Temno.Core.Editing;
using Temno.Core.Models;
using Temno.Media.Hardware;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.D3DCompiler;
using Vortice.DXGI;

namespace Temno.Media.Effects;

/// <summary>
/// D3D11 compute path for all 11 v1 color adjustments (<c>color.exposure</c>, <c>color.contrast</c>,
/// <c>color.saturation</c>, <c>color.temperature</c>, <c>color.vibrance</c>,
/// <c>color.highlightsShadows</c>, <c>color.blacksWhites</c>, <c>color.curves</c>,
/// <c>color.wheels</c>, <c>color.hueCurves</c>, <c>color.lut</c>) with deterministic fall-through
/// to the CPU oracle for unsupported spatial effects or device failures. Glow uses separate compute passes.
/// </summary>
public sealed partial class GpuEffectsRenderer : IFrameEffectsRenderer, IDisposable
{
    public static readonly HashSet<string> GpuSupportedTypes = new(StringComparer.Ordinal)
    {
        "color.exposure",
        "color.contrast",
        "color.saturation",
        "color.temperature",
        "color.vibrance",
        "color.highlightsShadows",
        "color.blacksWhites",
        "color.curves",
        "color.wheels",
        "color.hueCurves",
        "color.lut",
        "stylize.glow",
    };

    private static readonly Lazy<byte[]> ColorShaderBytecode = new(() =>
        Compiler.Compile(
            ColorComputeHlsl,
            entryPoint: "CSMain",
            sourceName: "ColorCompute.hlsl",
            profile: "cs_5_0").ToArray());

    private readonly CpuEffectsRenderer _cpuOracle;
    private readonly HardwareCapabilities _caps;
    private readonly object _gate = new();

    private ID3D11Device? _device;
    private ID3D11DeviceContext? _context;
    private ID3D11ComputeShader? _shader;
    private ID3D11Buffer? _constantBuffer;

    private ID3D11Buffer? _inputBuffer;
    private ID3D11ShaderResourceView? _inputSrv;
    private int _inputCapacityPixels;

    private ID3D11Buffer? _outputBuffer;
    private ID3D11UnorderedAccessView? _outputUav;
    private ID3D11Buffer? _stagingBuffer;
    private int _outputPixels;

    private ID3D11Buffer? _opBuffer;
    private ID3D11ShaderResourceView? _opSrv;
    private int _opCapacity;

    private ID3D11Buffer? _curveBuffer;
    private ID3D11ShaderResourceView? _curveSrv;
    private int _curveCapacity;

    private ID3D11Buffer? _hueBuffer;
    private ID3D11ShaderResourceView? _hueSrv;
    private int _hueCapacity;

    private ID3D11Buffer? _lutBuffer;
    private ID3D11ShaderResourceView? _lutSrv;
    private CubeLut[] _cachedLuts = [];

    private bool _initAttempted;
    private bool _gpuReady;
    private bool _disposed;
    private string? _lastGpuError;

    public GpuEffectsRenderer(CpuEffectsRenderer? cpuOracle = null, HardwareCapabilities? caps = null)
    {
        _cpuOracle = cpuOracle ?? new CpuEffectsRenderer();
        _caps = caps ?? HardwareCapabilities.Probe();
    }

    /// <summary>
    /// When set, GPU-rendered frames are read back into a buffer rented from this pool
    /// (mirroring <c>GpuCompositor.OutputPool</c>) so preview playback allocates zero
    /// full-frame LOH arrays per frame. Export leaves this null.
    /// </summary>
    public FrameBufferPool? OutputPool { get; set; }

    public bool IsGpuReady
    {
        get { EnsureDevice(); return _gpuReady; }
    }

    public string? LastGpuError
    {
        get { EnsureDevice(); return _lastGpuError; }
    }

    public static bool CanAccelerate(IReadOnlyList<Effect>? effects)
    {
        if (effects is null || effects.Count == 0) return true;
        foreach (var e in effects)
        {
            if (!e.Enabled) continue;
            if (!GpuSupportedTypes.Contains(e.Type)) return false;
        }
        return true;
    }

    /// <summary>
    /// A stack with an effect mask runs whole on the CPU reference, which is exact by construction
    /// (DESIGN.md § Preview vs export, R2). Unmasked stacks take the GPU path below unchanged.
    /// </summary>
    public VideoFrame Apply(VideoFrame source, IReadOnlyList<Effect>? effects, int clipRelativeFrame, MaskSpace maskSpace)
    {
        if (MaskMath.AnyEffectMasked(effects))
            return _cpuOracle.Apply(source, effects, clipRelativeFrame, OutputPool, maskSpace);
        if (effects is not null && effects.Any(e => e.Enabled && e.Type == "blur.mosaic"))
            return ApplyMixedStack(source, effects, clipRelativeFrame, maskSpace);
        return Apply(source, effects, clipRelativeFrame);
    }

    public VideoFrame Apply(VideoFrame source, IReadOnlyList<Effect>? effects, int clipRelativeFrame)
    {
        ArgumentNullException.ThrowIfNull(source);
        if (clipRelativeFrame < 0)
            throw new ArgumentOutOfRangeException(nameof(clipRelativeFrame));

        // An empty or fully-bypassed stack is identity: return the source frame without cloning or
        // initializing D3D11. A masked stack never reaches the shader, which has no masks: the CPU reference
        // validates and applies them over the whole frame, as its own three-argument overload does.
        if (!CpuEffectsRenderer.HasEnabledEffect(effects) || MaskMath.AnyEffectMasked(effects))
            return _cpuOracle.Apply(source, effects, clipRelativeFrame, OutputPool);

        if (CanAccelerate(effects) && !effects.Any(e => e.Enabled && e.Type == "stylize.glow"))
            return ApplyGpuOrFallback(source, effects, clipRelativeFrame);

        if (!HasAnyGpuEffect(effects))
            return _cpuOracle.Apply(source, effects, clipRelativeFrame, OutputPool);

        // Mixed color + spatial stack: preserve exact stack order while still running contiguous
        // color runs on the GPU instead of pushing the entire grade onto the CPU.
        return ApplyMixedStack(source, effects, clipRelativeFrame);
    }

    private static bool HasAnyGpuEffect(IReadOnlyList<Effect> effects)
    {
        for (var i = 0; i < effects.Count; i++)
        {
            var e = effects[i];
            if (e.Enabled && GpuSupportedTypes.Contains(e.Type))
                return true;
        }
        return false;
    }

    private VideoFrame ApplyMixedStack(
        VideoFrame source, IReadOnlyList<Effect> effects, int clipRelativeFrame, MaskSpace? maskSpace = null)
    {
        var current = source;
        var run = new List<Effect>(effects.Count);
        try
        {
            var i = 0;
            while (i < effects.Count)
            {
                if (!effects[i].Enabled)
                {
                    i++;
                    continue;
                }

                // Glow samples a neighbourhood of the preceding run's quantized output.
                if (effects[i].Type == "stylize.glow")
                {
                    var glowing = ApplyGlowOrFallback(current, effects[i++], clipRelativeFrame);
                    if (!ReferenceEquals(glowing, current) && !ReferenceEquals(current, source))
                        current.Dispose();
                    current = glowing;
                    continue;
                }

                var isGpuRun = GpuSupportedTypes.Contains(effects[i].Type);
                run.Clear();
                while (i < effects.Count)
                {
                    if (!effects[i].Enabled)
                    {
                        i++;
                        continue;
                    }
                    if (effects[i].Type == "stylize.glow" || GpuSupportedTypes.Contains(effects[i].Type) != isGpuRun)
                        break;
                    run.Add(effects[i]);
                    i++;
                }

                if (run.Count == 0) continue;

                var next = isGpuRun
                    ? ApplyGpuOrFallback(current, run, clipRelativeFrame)
                    : _cpuOracle.Apply(current, run, clipRelativeFrame, OutputPool, maskSpace);

                if (!ReferenceEquals(next, current) && !ReferenceEquals(current, source))
                    current.Dispose();
                current = next;
            }

            return current;
        }
        catch
        {
            if (!ReferenceEquals(current, source))
                current.Dispose();
            throw;
        }
    }

    private VideoFrame ApplyGpuOrFallback(VideoFrame source, IReadOnlyList<Effect> effects, int clipRelativeFrame)
    {
        var format = source.PixelFormat.Trim();
        var isRgba = string.Equals(format, "rgba", StringComparison.OrdinalIgnoreCase);
        var isBgra = string.Equals(format, "bgra", StringComparison.OrdinalIgnoreCase);
        if (!isRgba && !isBgra)
            return _cpuOracle.Apply(source, effects, clipRelativeFrame, OutputPool);

        if (source.Width <= 0 || source.Height <= 0)
            return _cpuOracle.Apply(source, effects, clipRelativeFrame, OutputPool);

        var pixelCount = checked(source.Width * source.Height);
        var required = checked(pixelCount * 4);
        if (source.Data.Length < required)
            throw new ArgumentException("Frame data too small.", nameof(source));

        var plan = BuildPlan(effects, clipRelativeFrame);
        if (plan.Ops.Count == 0)
        {
            // Every enabled color effect in this run resolved to mathematical identity (e.g. ev=0,
            // contrast=1, neutral wheels, identity curve, intensity=0 LUT). Skip GPU and CPU copy.
            return source;
        }

        EnsureDevice();
        if (!_gpuReady)
            return _cpuOracle.Apply(source, effects, clipRelativeFrame, OutputPool);

        try
        {
            VideoFrame? rendered;
            lock (_gate)
            {
                if (_disposed || !_gpuReady || _device is null || _context is null || _shader is null)
                    rendered = null;
                else
                    rendered = DispatchLocked(source, pixelCount, required, isBgra, plan);
            }

            return rendered ?? _cpuOracle.Apply(source, effects, clipRelativeFrame, OutputPool);
        }
        catch (Exception ex)
        {
            _lastGpuError = ex.GetType().Name + ": " + ex.Message;
            lock (_gate) InvalidateAfterFailure();
            return _cpuOracle.Apply(source, effects, clipRelativeFrame, OutputPool);
        }
    }

    private unsafe VideoFrame DispatchLocked(
        VideoFrame source,
        int pixelCount,
        int requiredBytes,
        bool isBgra,
        in DispatchPlan plan)
    {
        UploadInputPixels(source.Data.AsSpan(0, requiredBytes), pixelCount);
        EnsureOutputBuffers(pixelCount);
        DispatchColor(_inputSrv!, _outputUav!, source.Width, source.Height, isBgra, plan);
        return ReadBackLocked(source, requiredBytes);
    }

    private void DispatchColor(ID3D11ShaderResourceView input, ID3D11UnorderedAccessView output,
        int width, int height, bool isBgra, in DispatchPlan plan)
    {
        var context = _context!;
        UploadOps(CollectionsMarshal.AsSpan(plan.Ops));
        UploadCurves(plan.CurveFloats is { Count: > 0 } cf ? CollectionsMarshal.AsSpan(cf) : default);
        UploadHuePoints(plan.HuePoints is { Count: > 0 } hp ? CollectionsMarshal.AsSpan(hp) : default);
        EnsureLutBuffer(plan.Luts);

        WriteConstants(new GpuConstants
        {
            Width = (uint)width,
            Height = (uint)height,
            IsBgra = isBgra ? 1u : 0u,
            OpCount = (uint)plan.Ops.Count,
        });

        context.CSSetShader(_shader);
        context.CSSetShaderResource(0, input);
        context.CSSetShaderResource(1, _opSrv);
        context.CSSetShaderResource(2, _curveSrv);
        context.CSSetShaderResource(3, _hueSrv);
        context.CSSetShaderResource(4, _lutSrv);
        context.CSSetUnorderedAccessView(0, output);
        context.CSSetConstantBuffer(0, _constantBuffer);

        var groupsX = ((uint)width + 7) / 8;
        var groupsY = ((uint)height + 7) / 8;
        context.Dispatch(groupsX, groupsY, 1);

        context.CSSetShaderResource(0, null);
        context.CSSetShaderResource(1, null);
        context.CSSetShaderResource(2, null);
        context.CSSetShaderResource(3, null);
        context.CSSetShaderResource(4, null);
        context.CSSetUnorderedAccessView(0, null);
        context.CSSetShader(null);
    }

    private unsafe VideoFrame ReadBackLocked(VideoFrame source, int requiredBytes)
    {
        var context = _context!;
        var output = OutputPool?.Rent(source.Width, source.Height, source.PixelFormat)
            ?? new VideoFrame(source.Width, source.Height, new byte[requiredBytes], source.PixelFormat);
        try
        {
            context.CopyResource(_stagingBuffer!, _outputBuffer!);
            var mapped = context.Map(_stagingBuffer!, 0, MapMode.Read, Vortice.Direct3D11.MapFlags.None);
            try
            {
                new ReadOnlySpan<byte>((void*)mapped.DataPointer, requiredBytes).CopyTo(output.Data);
            }
            finally
            {
                context.Unmap(_stagingBuffer!, 0);
            }
        }
        catch
        {
            output.Dispose();
            throw;
        }

        return output;
    }

    private unsafe void UploadInputPixels(ReadOnlySpan<byte> bytes, int pixels)
    {
        if (_inputBuffer is null || _inputCapacityPixels < pixels)
        {
            _inputSrv?.Dispose(); _inputSrv = null;
            _inputBuffer?.Dispose(); _inputBuffer = null;
            _inputCapacityPixels = 0;

            var buffer = _device!.CreateBuffer(new BufferDescription(
                (uint)(pixels * sizeof(uint)),
                BindFlags.ShaderResource,
                ResourceUsage.Dynamic,
                CpuAccessFlags.Write,
                ResourceOptionFlags.BufferStructured,
                structureByteStride: sizeof(uint)));
            try
            {
                var srv = CreateStructuredSrv(buffer, pixels);
                _inputBuffer = buffer;
                _inputSrv = srv;
                _inputCapacityPixels = pixels;
            }
            catch
            {
                buffer.Dispose();
                throw;
            }
        }

        var packed = MemoryMarshal.Cast<byte, uint>(bytes);
        var mapped = _context!.Map(_inputBuffer!, 0, MapMode.WriteDiscard, Vortice.Direct3D11.MapFlags.None);
        try
        {
            packed.CopyTo(new Span<uint>((void*)mapped.DataPointer, pixels));
        }
        finally
        {
            _context.Unmap(_inputBuffer!, 0);
        }
    }

    private void EnsureOutputBuffers(int pixels)
    {
        if (_outputBuffer is not null && _outputPixels == pixels) return;

        DisposeOutputBuffers();

        ID3D11Buffer? buffer = null;
        ID3D11UnorderedAccessView? uav = null;
        ID3D11Buffer? staging = null;
        try
        {
            buffer = _device!.CreateBuffer(new BufferDescription(
                (uint)(pixels * sizeof(uint)),
                BindFlags.UnorderedAccess | BindFlags.ShaderResource,
                ResourceUsage.Default,
                CpuAccessFlags.None,
                ResourceOptionFlags.BufferStructured,
                structureByteStride: sizeof(uint)));
            uav = _device.CreateUnorderedAccessView(buffer, new UnorderedAccessViewDescription
            {
                Format = Format.Unknown,
                ViewDimension = UnorderedAccessViewDimension.Buffer,
                Buffer = new BufferUnorderedAccessView { FirstElement = 0, NumElements = (uint)pixels },
            });
            staging = _device.CreateBuffer(new BufferDescription(
                (uint)(pixels * sizeof(uint)),
                BindFlags.None,
                ResourceUsage.Staging,
                CpuAccessFlags.Read));
        }
        catch
        {
            staging?.Dispose();
            uav?.Dispose();
            buffer?.Dispose();
            throw;
        }

        _outputBuffer = buffer;
        _outputUav = uav;
        _stagingBuffer = staging;
        _outputPixels = pixels;
    }

    private unsafe void UploadOps(ReadOnlySpan<GpuOp> ops)
    {
        var needed = Math.Max(16, ops.Length);
        if (_opBuffer is null || _opCapacity < ops.Length)
        {
            _opSrv?.Dispose(); _opSrv = null;
            _opBuffer?.Dispose(); _opBuffer = null;
            _opCapacity = 0;

            var buffer = _device!.CreateBuffer(new BufferDescription(
                (uint)(needed * sizeof(GpuOp)),
                BindFlags.ShaderResource,
                ResourceUsage.Dynamic,
                CpuAccessFlags.Write,
                ResourceOptionFlags.BufferStructured,
                structureByteStride: (uint)sizeof(GpuOp)));
            try
            {
                var srv = CreateStructuredSrv(buffer, needed);
                _opBuffer = buffer;
                _opSrv = srv;
                _opCapacity = needed;
            }
            catch
            {
                buffer.Dispose();
                throw;
            }
        }

        var mapped = _context!.Map(_opBuffer!, 0, MapMode.WriteDiscard, Vortice.Direct3D11.MapFlags.None);
        try
        {
            ops.CopyTo(new Span<GpuOp>((void*)mapped.DataPointer, ops.Length));
        }
        finally
        {
            _context.Unmap(_opBuffer!, 0);
        }
    }

    private unsafe void UploadCurves(ReadOnlySpan<float> curveFloats)
    {
        var count = curveFloats.Length;
        var needed = Math.Max(1, count);
        if (_curveBuffer is null || _curveCapacity < needed)
        {
            _curveSrv?.Dispose(); _curveSrv = null;
            _curveBuffer?.Dispose(); _curveBuffer = null;
            _curveCapacity = 0;

            var cap = count > 0 ? Math.Max(768, count) : 1;
            var buffer = _device!.CreateBuffer(new BufferDescription(
                (uint)(cap * sizeof(float)),
                BindFlags.ShaderResource,
                ResourceUsage.Dynamic,
                CpuAccessFlags.Write,
                ResourceOptionFlags.BufferStructured,
                structureByteStride: sizeof(float)));
            try
            {
                var srv = CreateStructuredSrv(buffer, cap);
                _curveBuffer = buffer;
                _curveSrv = srv;
                _curveCapacity = cap;
            }
            catch
            {
                buffer.Dispose();
                throw;
            }
        }

        if (count == 0) return;

        var mapped = _context!.Map(_curveBuffer!, 0, MapMode.WriteDiscard, Vortice.Direct3D11.MapFlags.None);
        try
        {
            curveFloats.CopyTo(new Span<float>((void*)mapped.DataPointer, count));
        }
        finally
        {
            _context.Unmap(_curveBuffer!, 0);
        }
    }

    private unsafe void UploadHuePoints(ReadOnlySpan<Float2> huePoints)
    {
        var count = huePoints.Length;
        var needed = Math.Max(1, count);
        if (_hueBuffer is null || _hueCapacity < needed)
        {
            _hueSrv?.Dispose(); _hueSrv = null;
            _hueBuffer?.Dispose(); _hueBuffer = null;
            _hueCapacity = 0;

            var cap = count > 0 ? Math.Max(64, count) : 1;
            var buffer = _device!.CreateBuffer(new BufferDescription(
                (uint)(cap * sizeof(Float2)),
                BindFlags.ShaderResource,
                ResourceUsage.Dynamic,
                CpuAccessFlags.Write,
                ResourceOptionFlags.BufferStructured,
                structureByteStride: (uint)sizeof(Float2)));
            try
            {
                var srv = CreateStructuredSrv(buffer, cap);
                _hueBuffer = buffer;
                _hueSrv = srv;
                _hueCapacity = cap;
            }
            catch
            {
                buffer.Dispose();
                throw;
            }
        }

        if (count == 0) return;

        var mapped = _context!.Map(_hueBuffer!, 0, MapMode.WriteDiscard, Vortice.Direct3D11.MapFlags.None);
        try
        {
            huePoints.CopyTo(new Span<Float2>((void*)mapped.DataPointer, count));
        }
        finally
        {
            _context.Unmap(_hueBuffer!, 0);
        }
    }

    private void EnsureLutBuffer(List<CubeLut>? luts)
    {
        var count = luts?.Count ?? 0;
        if (count == 0)
        {
            if (_lutBuffer is not null) return;
            Span<float> dummy = [0f];
            CreateStaticLutBuffer(dummy, []);
            return;
        }

        if (_lutBuffer is not null && SameLutReferences(_cachedLuts, luts!))
            return;

        if (count == 1)
        {
            var single = luts![0];
            CreateStaticLutBuffer(single.Rgb.AsSpan(), [single]);
            return;
        }

        var totalFloats = 0;
        for (var i = 0; i < count; i++)
            totalFloats = checked(totalFloats + luts![i].Rgb.Length);
        var packed = new float[totalFloats];
        var offset = 0;
        for (var i = 0; i < count; i++)
        {
            var rgb = luts![i].Rgb;
            rgb.CopyTo(packed, offset);
            offset += rgb.Length;
        }
        CreateStaticLutBuffer(packed.AsSpan(), luts!.ToArray());
    }

    private void CreateStaticLutBuffer(ReadOnlySpan<float> data, CubeLut[] refs)
    {
        var buffer = _device!.CreateBuffer(data, new BufferDescription(
            (uint)(data.Length * sizeof(float)),
            BindFlags.ShaderResource,
            ResourceUsage.Default,
            CpuAccessFlags.None,
            ResourceOptionFlags.BufferStructured,
            structureByteStride: sizeof(float)));
        ID3D11ShaderResourceView srv;
        try
        {
            srv = CreateStructuredSrv(buffer, data.Length);
        }
        catch
        {
            buffer.Dispose();
            throw;
        }

        _lutSrv?.Dispose();
        _lutBuffer?.Dispose();
        _lutBuffer = buffer;
        _lutSrv = srv;
        _cachedLuts = refs;
    }

    private static bool SameLutReferences(CubeLut[] cached, List<CubeLut> requested)
    {
        if (cached.Length != requested.Count) return false;
        for (var i = 0; i < cached.Length; i++)
        {
            if (!ReferenceEquals(cached[i], requested[i]))
                return false;
        }
        return true;
    }

    private unsafe void WriteConstants(in GpuConstants constants)
    {
        var mapped = _context!.Map(_constantBuffer!, 0, MapMode.WriteDiscard, Vortice.Direct3D11.MapFlags.None);
        try
        {
            *(GpuConstants*)mapped.DataPointer = constants;
        }
        finally
        {
            _context.Unmap(_constantBuffer!, 0);
        }
    }

    private ID3D11ShaderResourceView CreateStructuredSrv(ID3D11Buffer buffer, int elements)
        => _device!.CreateShaderResourceView(buffer, new ShaderResourceViewDescription
        {
            Format = Format.Unknown,
            ViewDimension = ShaderResourceViewDimension.Buffer,
            Buffer = new BufferShaderResourceView { FirstElement = 0, NumElements = (uint)elements },
        });

    private void EnsureDevice()
    {
        // The first request can race preview preparation. An attempt in
        // progress is not a failed device and must not switch that frame to CPU.
        lock (_gate)
        {
            if (_initAttempted) return;
            _initAttempted = true;

            if (_disposed)
            {
                _lastGpuError = "effects renderer disposed before its first frame";
                return;
            }

            if (!_caps.D3D11ComputeAvailable)
            {
                _lastGpuError = _caps.D3D11Error ?? _caps.DescribeUserUnavailableReason();
                return;
            }

            try
            {
                var hr = D3D11.D3D11CreateDevice(
                    null,
                    DriverType.Hardware,
                    DeviceCreationFlags.BgraSupport,
                    [HardwareCapabilities.RequiredComputeFeatureLevel],
                    out _device,
                    out _context);
                if (!hr.Success || _device is null || _context is null)
                {
                    _lastGpuError = "D3D11CreateDevice failed: " + hr;
                    return;
                }
                if (_device.FeatureLevel < HardwareCapabilities.RequiredComputeFeatureLevel)
                {
                    _lastGpuError = $"D3D11 feature level {HardwareCapabilities.FormatFeatureLevel(_device.FeatureLevel)} is below {HardwareCapabilities.FormatFeatureLevel(HardwareCapabilities.RequiredComputeFeatureLevel)} required for compute shaders";
                    DisposeDevice();
                    return;
                }

                CreateColorShader();
                _gpuReady = true;
            }
            catch (Exception ex)
            {
                _lastGpuError = ex.GetType().Name + ": " + ex.Message;
                DisposeDevice();
            }
        }
    }

    private void CreateColorShader()
    {
        _shader = _device!.CreateComputeShader(ColorShaderBytecode.Value.AsSpan());
        _constantBuffer = _device.CreateBuffer(new BufferDescription(
            (uint)Marshal.SizeOf<GpuConstants>(),
            BindFlags.ConstantBuffer,
            ResourceUsage.Dynamic,
            CpuAccessFlags.Write));
    }

    private void InvalidateAfterFailure()
    {
        if (_disposed) return;

        var deviceLost = false;
        try { deviceLost = _device is not null && _device.DeviceRemovedReason.Failure; }
        catch { deviceLost = true; }

        if (deviceLost)
        {
            DisposeDevice();
            return;
        }

        DisposeWorkingBuffers();
    }

    private void DisposeOutputBuffers()
    {
        DisposeGlowBuffers();
        _stagingBuffer?.Dispose(); _stagingBuffer = null;
        _outputUav?.Dispose(); _outputUav = null;
        _outputBuffer?.Dispose(); _outputBuffer = null;
        _outputPixels = 0;
    }

    private void DisposeWorkingBuffers()
    {
        DisposeOutputBuffers();
        _inputSrv?.Dispose(); _inputSrv = null;
        _inputBuffer?.Dispose(); _inputBuffer = null;
        _inputCapacityPixels = 0;
        _opSrv?.Dispose(); _opSrv = null;
        _opBuffer?.Dispose(); _opBuffer = null;
        _opCapacity = 0;
        _curveSrv?.Dispose(); _curveSrv = null;
        _curveBuffer?.Dispose(); _curveBuffer = null;
        _curveCapacity = 0;
        _hueSrv?.Dispose(); _hueSrv = null;
        _hueBuffer?.Dispose(); _hueBuffer = null;
        _hueCapacity = 0;
        _lutSrv?.Dispose(); _lutSrv = null;
        _lutBuffer?.Dispose(); _lutBuffer = null;
        _cachedLuts = [];
    }

    private void DisposeDevice()
    {
        DisposeWorkingBuffers();
        DisposeGlowShaders();
        _constantBuffer?.Dispose(); _constantBuffer = null;
        _shader?.Dispose(); _shader = null;
        _context?.Dispose(); _context = null;
        _device?.Dispose(); _device = null;
        _gpuReady = false;
    }

    /// <summary>
    /// Serialize disposal with in-flight renders under <c>_gate</c> and mark
    /// <c>_disposed</c> so neither an in-flight dispatch nor a racing first-frame init can touch or
    /// leak a disposed D3D11 device.
    /// </summary>
    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        lock (_gate) DisposeDevice();
    }

    private static DispatchPlan BuildPlan(IReadOnlyList<Effect> effects, int frame)
    {
        var ops = new List<GpuOp>(effects.Count);
        List<float>? curveFloats = null;
        List<Float2>? huePoints = null;
        List<CubeLut>? luts = null;
        var lutFloatOffset = 0;

        foreach (var effect in effects)
        {
            if (!effect.Enabled) continue;
            switch (effect.Type)
            {
                case "color.exposure":
                {
                    var ev = CpuEffectsRenderer.ResolveParameter(effect, "ev", frame);
                    if (Math.Abs(ev) < 1e-9) continue;
                    ops.Add(new GpuOp { Kind = 1, F0 = (float)Math.Pow(2.0, ev) });
                    break;
                }
                case "color.contrast":
                {
                    var amount = CpuEffectsRenderer.ResolveParameter(effect, "amount", frame);
                    if (Math.Abs(amount - 1.0) < 1e-9) continue;
                    ops.Add(new GpuOp { Kind = 2, F0 = (float)amount });
                    break;
                }
                case "color.saturation":
                {
                    var amount = CpuEffectsRenderer.ResolveParameter(effect, "amount", frame);
                    if (Math.Abs(amount - 1.0) < 1e-9) continue;
                    ops.Add(new GpuOp { Kind = 3, F0 = (float)amount });
                    break;
                }
                case "color.temperature":
                {
                    var temp = CpuEffectsRenderer.ResolveParameter(effect, "temperature", frame);
                    var tint = CpuEffectsRenderer.ResolveParameter(effect, "tint", frame);
                    if (Math.Abs(temp - ColorTemperature.D65Kelvin) < 1e-9 && Math.Abs(tint) < 1e-9)
                        continue;
                    var t = (temp - ColorTemperature.D65Kelvin) / 4500.0;
                    var tn = tint / 100.0;
                    ops.Add(new GpuOp
                    {
                        Kind = 4,
                        F0 = (float)(t * 0.12),
                        F1 = (float)(tn * 0.08),
                        F2 = (float)(tn * 0.04),
                    });
                    break;
                }
                case "color.vibrance":
                {
                    var amount = CpuEffectsRenderer.ResolveParameter(effect, "amount", frame);
                    if (Math.Abs(amount) < 1e-9) continue;
                    ops.Add(new GpuOp { Kind = 5, F0 = (float)amount });
                    break;
                }
                case "color.highlightsShadows":
                {
                    var highlights = CpuEffectsRenderer.ResolveParameter(effect, "highlights", frame);
                    var shadows = CpuEffectsRenderer.ResolveParameter(effect, "shadows", frame);
                    if (Math.Abs(highlights) < 1e-9 && Math.Abs(shadows) < 1e-9) continue;
                    ops.Add(new GpuOp
                    {
                        Kind = 6,
                        F0 = (float)(highlights * 0.25),
                        F1 = (float)(shadows * 0.25),
                    });
                    break;
                }
                case "color.blacksWhites":
                {
                    var blacks = CpuEffectsRenderer.ResolveParameter(effect, "blacks", frame);
                    var whites = CpuEffectsRenderer.ResolveParameter(effect, "whites", frame);
                    if (Math.Abs(blacks) < 1e-9 && Math.Abs(whites) < 1e-9) continue;
                    var blackPoint = blacks * 0.15;
                    var whitePoint = 1.0 - whites * 0.15;
                    if (Math.Abs(whitePoint - blackPoint) < 1e-4) continue;
                    ops.Add(new GpuOp
                    {
                        Kind = 7,
                        F0 = (float)blackPoint,
                        F1 = (float)(1.0 / (whitePoint - blackPoint)),
                    });
                    break;
                }
                case "color.wheels":
                {
                    var lx = CpuEffectsRenderer.ResolveParameter(effect, "lift_x", frame);
                    var ly = CpuEffectsRenderer.ResolveParameter(effect, "lift_y", frame);
                    var lm = CpuEffectsRenderer.ResolveParameter(effect, "lift_m", frame);
                    var gx = CpuEffectsRenderer.ResolveParameter(effect, "gamma_x", frame);
                    var gy = CpuEffectsRenderer.ResolveParameter(effect, "gamma_y", frame);
                    var gm = CpuEffectsRenderer.ResolveParameter(effect, "gamma_m", frame);
                    var hx = CpuEffectsRenderer.ResolveParameter(effect, "gain_x", frame);
                    var hy = CpuEffectsRenderer.ResolveParameter(effect, "gain_y", frame);
                    var hm = CpuEffectsRenderer.ResolveParameter(effect, "gain_m", frame);
                    if (ColorWheelsMath.IsNeutral(lx, ly, lm, gx, gy, gm, hx, hy, hm)) continue;
                    var coef = ColorWheelsMath.FromParams(lx, ly, lm, gx, gy, gm, hx, hy, hm);
                    ops.Add(new GpuOp
                    {
                        Kind = 8,
                        F0 = (float)coef.LiftR,
                        F1 = (float)coef.LiftG,
                        F2 = (float)coef.LiftB,
                        F3 = (float)coef.GainR,
                        F4 = (float)coef.GainG,
                        F5 = (float)coef.GainB,
                        F6 = (float)coef.InvGammaR,
                        F7 = (float)coef.InvGammaG,
                        F8 = (float)coef.InvGammaB,
                    });
                    break;
                }
                case "color.curves":
                {
                    if (effect.Params is not null
                        && effect.Params.TryGetValue("curve", out var cv)
                        && cv.String is { Length: > 0 } json)
                    {
                        var lut = GradeCurveLutCache.Get(json);
                        if (lut is { Length: >= 768 })
                        {
                            curveFloats ??= new List<float>(768);
                            var baseOffset = (uint)curveFloats.Count;
                            curveFloats.AddRange(lut);
                            ops.Add(new GpuOp { Kind = 9, U0 = baseOffset });
                        }
                    }
                    break;
                }
                case "color.hueCurves":
                {
                    if (effect.Params is not null
                        && effect.Params.TryGetValue("curves", out var hc)
                        && hc.String is { Length: > 0 } hjson)
                    {
                        var prepared = HueCurvesCache.Get(hjson);
                        if (prepared is not null)
                        {
                            huePoints ??= new List<Float2>(32);
                            var hueOff = (uint)huePoints.Count;
                            AppendCurvePoints(huePoints, prepared.HueVsHue);
                            var hueCount = (uint)prepared.HueVsHue.Length;

                            var satOff = (uint)huePoints.Count;
                            AppendCurvePoints(huePoints, prepared.HueVsSat);
                            var satCount = (uint)prepared.HueVsSat.Length;

                            var lumOff = (uint)huePoints.Count;
                            AppendCurvePoints(huePoints, prepared.HueVsLum);
                            var lumCount = (uint)prepared.HueVsLum.Length;

                            ops.Add(new GpuOp
                            {
                                Kind = 10,
                                U0 = hueOff,
                                U1 = hueCount,
                                U2 = satOff,
                                U3 = satCount,
                                U4 = lumOff,
                                U5 = lumCount,
                            });
                        }
                    }
                    break;
                }
                case "color.lut":
                {
                    if (effect.Params is not null
                        && effect.Params.TryGetValue("path", out var pathParam)
                        && pathParam.String is { Length: > 0 } path)
                    {
                        var cube = CubeLutCache.Get(path);
                        if (cube is not null)
                        {
                            var intensity = CpuEffectsRenderer.ResolveParameter(effect, "intensity", frame);
                            if (intensity <= 0) continue;

                            luts ??= new List<CubeLut>(2);
                            var baseOffset = ResolveLutOffset(luts, cube, ref lutFloatOffset);
                            ops.Add(new GpuOp
                            {
                                Kind = 11,
                                U0 = (uint)baseOffset,
                                U1 = (uint)cube.Dimension,
                                F0 = (float)intensity,
                            });
                        }
                    }
                    break;
                }
            }
        }

        return new DispatchPlan(ops, curveFloats, huePoints, luts);
    }

    private static int ResolveLutOffset(List<CubeLut> luts, CubeLut cube, ref int totalFloats)
    {
        var offset = 0;
        for (var i = 0; i < luts.Count; i++)
        {
            if (ReferenceEquals(luts[i], cube))
                return offset;
            offset += luts[i].Rgb.Length;
        }

        var assigned = totalFloats;
        luts.Add(cube);
        totalFloats = checked(totalFloats + cube.Rgb.Length);
        return assigned;
    }

    private static void AppendCurvePoints(List<Float2> target, CurvePoint[] points)
    {
        for (var i = 0; i < points.Length; i++)
            target.Add(new Float2((float)points[i].X, (float)points[i].Y));
    }

    private readonly record struct DispatchPlan(
        List<GpuOp> Ops,
        List<float>? CurveFloats,
        List<Float2>? HuePoints,
        List<CubeLut>? Luts);

    [StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
    private readonly struct Float2(float x, float y)
    {
        public readonly float X = x;
        public readonly float Y = y;
    }

    [StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
    private struct GpuOp
    {
        public uint Kind;
        public uint U0;
        public uint U1;
        public uint U2;
        public float F0;
        public float F1;
        public float F2;
        public float F3;
        public float F4;
        public float F5;
        public float F6;
        public float F7;
        public float F8;
        public uint U3;
        public uint U4;
        public uint U5;
    }

    [StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
    private struct GpuConstants
    {
        public uint Width;
        public uint Height;
        public uint IsBgra;
        public uint OpCount;
    }

    private const string ColorComputeHlsl = """
struct GpuOp
{
    uint Kind;
    uint U0;
    uint U1;
    uint U2;
    float F0;
    float F1;
    float F2;
    float F3;
    float F4;
    float F5;
    float F6;
    float F7;
    float F8;
    uint U3;
    uint U4;
    uint U5;
};

StructuredBuffer<uint>   InputPixels  : register(t0);
StructuredBuffer<GpuOp>  Ops          : register(t1);
StructuredBuffer<float>  CurveLuts    : register(t2);
StructuredBuffer<float2> HuePoints    : register(t3);
StructuredBuffer<float>  CubeLuts     : register(t4);
RWStructuredBuffer<uint> OutputPixels : register(u0);

cbuffer Params : register(b0)
{
    uint Width;
    uint Height;
    uint IsBgra;
    uint OpCount;
};

float SrgbToLinear(float v)
{
    v = saturate(v);
    return (v <= 0.04045) ? (v / 12.92) : pow((v + 0.055) / 1.055, 2.4);
}

float LinearToSrgb(float v)
{
    return (v <= 0.0031308) ? (v * 12.92) : (1.055 * pow(v, 1.0 / 2.4) - 0.055);
}

void ApplyExposure(inout float r, inout float g, inout float b, float multiplier)
{
    r = saturate(LinearToSrgb(SrgbToLinear(r) * multiplier));
    g = saturate(LinearToSrgb(SrgbToLinear(g) * multiplier));
    b = saturate(LinearToSrgb(SrgbToLinear(b) * multiplier));
}

void ApplyContrast(inout float r, inout float g, inout float b, float amount)
{
    r = saturate((r - 0.5) * amount + 0.5);
    g = saturate((g - 0.5) * amount + 0.5);
    b = saturate((b - 0.5) * amount + 0.5);
}

void ApplySaturation(inout float r, inout float g, inout float b, float amount)
{
    float luma = r * 0.2126 + g * 0.7152 + b * 0.0722;
    r = saturate(luma + (r - luma) * amount);
    g = saturate(luma + (g - luma) * amount);
    b = saturate(luma + (b - luma) * amount);
}

void ApplyTemperature(inout float r, inout float g, inout float b, float tempShift, float tintGreen, float tintRb)
{
    r = saturate(r + tempShift);
    b = saturate(b - tempShift);
    g = saturate(g + tintGreen);
    r = saturate(r - tintRb);
    b = saturate(b - tintRb);
}

void ApplyVibrance(inout float r, inout float g, inout float b, float amount)
{
    float mx = max(r, max(g, b));
    float mn = min(r, min(g, b));
    float sat = (mx <= 1e-6) ? 0.0 : (mx - mn) / mx;
    float strength = 1.0 + amount * (1.0 - sat);
    ApplySaturation(r, g, b, strength);
}

void ApplyHighlightsShadows(inout float r, inout float g, inout float b, float highScaled, float shadowScaled)
{
    float luma = r * 0.2126 + g * 0.7152 + b * 0.0722;
    float tS = saturate(luma * 2.0);
    float shadowW = 1.0 - (tS * tS * (3.0 - 2.0 * tS));
    float tH = saturate((luma - 0.5) * 2.0);
    float highW = tH * tH * (3.0 - 2.0 * tH);
    float lift = shadowScaled * shadowW + highScaled * highW;
    r = saturate(r + lift);
    g = saturate(g + lift);
    b = saturate(b + lift);
}

void ApplyBlacksWhites(inout float r, inout float g, inout float b, float blackPoint, float invSpan)
{
    r = saturate((r - blackPoint) * invSpan);
    g = saturate((g - blackPoint) * invSpan);
    b = saturate((b - blackPoint) * invSpan);
}

float ApplyWheelChannel(float v, float lift, float gain, float invGamma)
{
    float lifted = max(0.0, v * (1.0 - lift) + lift);
    float gained = max(0.0, lifted * gain);
    if (gained <= 0.0) return 0.0;
    return saturate(pow(gained, invGamma));
}

void ApplyWheels(inout float r, inout float g, inout float b, GpuOp op)
{
    r = ApplyWheelChannel(r, op.F0, op.F3, op.F6);
    g = ApplyWheelChannel(g, op.F1, op.F4, op.F7);
    b = ApplyWheelChannel(b, op.F2, op.F5, op.F8);
}

float SampleCurveChannel(uint baseOffset, uint channel, float value)
{
    uint baseIdx = baseOffset + channel * 256u;
    float scaled = saturate(value) * 255.0;
    uint i0 = (uint)scaled;
    if (i0 >= 255u) return CurveLuts[baseIdx + 255u];
    float t = scaled - (float)i0;
    return CurveLuts[baseIdx + i0] * (1.0 - t) + CurveLuts[baseIdx + i0 + 1u] * t;
}

void ApplyCurves(inout float r, inout float g, inout float b, uint baseOffset)
{
    r = SampleCurveChannel(baseOffset, 0u, r);
    g = SampleCurveChannel(baseOffset, 1u, g);
    b = SampleCurveChannel(baseOffset, 2u, b);
}

float SampleHueCurve(uint offset, uint count, float x)
{
    x = saturate(x);
    if (count == 0u) return x;
    float2 p0 = HuePoints[offset];
    if (count == 1u || x <= p0.x) return saturate(p0.y);
    float2 pLast = HuePoints[offset + count - 1u];
    if (x >= pLast.x) return saturate(pLast.y);
    [loop]
    for (uint i = 1u; i < count; i++)
    {
        float2 b = HuePoints[offset + i];
        if (x > b.x) continue;
        float2 a = HuePoints[offset + i - 1u];
        float span = b.x - a.x;
        if (span < 1e-9) return saturate(b.y);
        float t = (x - a.x) / span;
        return saturate(a.y + t * (b.y - a.y));
    }
    return x;
}

float Hue2Rgb(float p, float q, float t)
{
    if (t < 0.0) t += 1.0;
    if (t > 1.0) t -= 1.0;
    if (t < 1.0 / 6.0) return p + (q - p) * 6.0 * t;
    if (t < 0.5) return q;
    if (t < 2.0 / 3.0) return p + (q - p) * (2.0 / 3.0 - t) * 6.0;
    return p;
}

void ApplyHueCurves(inout float r, inout float g, inout float b, GpuOp op)
{
    float mx = max(r, max(g, b));
    float mn = min(r, min(g, b));
    float l = (mx + mn) * 0.5;
    float d = mx - mn;
    float h = 0.0;
    float s = 0.0;
    if (d >= 1e-6)
    {
        float denom = (l > 0.5) ? (2.0 - mx - mn) : (mx + mn);
        s = (denom > 1e-9) ? (d / denom) : 0.0;
        if (mx == r) h = ((g - b) / d + ((g < b) ? 6.0 : 0.0)) / 6.0;
        else if (mx == g) h = ((b - r) / d + 2.0) / 6.0;
        else h = ((r - g) / d + 4.0) / 6.0;
    }

    if (op.U1 > 0u)
    {
        float y = SampleHueCurve(op.U0, op.U1, h);
        h += (y - 0.5) * 2.0;
        h -= floor(h);
    }
    if (op.U3 > 0u)
    {
        float y = SampleHueCurve(op.U2, op.U3, h);
        s = saturate(s * (y * 2.0));
    }
    if (op.U5 > 0u)
    {
        float y = SampleHueCurve(op.U4, op.U5, h);
        l = saturate(l + (y - 0.5));
    }

    if (s <= 1e-9)
    {
        r = l;
        g = l;
        b = l;
        return;
    }
    float q = (l < 0.5) ? (l * (1.0 + s)) : (l + s - l * s);
    float p = 2.0 * l - q;
    r = saturate(Hue2Rgb(p, q, h + 1.0 / 3.0));
    g = saturate(Hue2Rgb(p, q, h));
    b = saturate(Hue2Rgb(p, q, h - 1.0 / 3.0));
}

float3 LoadCubeCorner(uint baseOffset, uint dim, uint ri, uint gi, uint bi)
{
    uint idx = baseOffset + (((bi * dim + gi) * dim + ri) * 3u);
    return float3(CubeLuts[idx], CubeLuts[idx + 1u], CubeLuts[idx + 2u]);
}

void ApplyCubeLut(inout float r, inout float g, inout float b, uint baseOffset, uint dim, float intensity)
{
    intensity = saturate(intensity);
    if (intensity <= 0.0 || dim < 2u) return;

    float maxIdx = (float)(dim - 1u);
    float rf = saturate(r) * maxIdx;
    float gf = saturate(g) * maxIdx;
    float bf = saturate(b) * maxIdx;

    uint r0 = min((uint)floor(rf), dim - 1u);
    uint g0 = min((uint)floor(gf), dim - 1u);
    uint b0 = min((uint)floor(bf), dim - 1u);
    uint r1 = min(r0 + 1u, dim - 1u);
    uint g1 = min(g0 + 1u, dim - 1u);
    uint b1 = min(b0 + 1u, dim - 1u);
    float tr = rf - (float)r0;
    float tg = gf - (float)g0;
    float tb = bf - (float)b0;

    float3 c000 = LoadCubeCorner(baseOffset, dim, r0, g0, b0);
    float3 c100 = LoadCubeCorner(baseOffset, dim, r1, g0, b0);
    float3 c010 = LoadCubeCorner(baseOffset, dim, r0, g1, b0);
    float3 c110 = LoadCubeCorner(baseOffset, dim, r1, g1, b0);
    float3 c001 = LoadCubeCorner(baseOffset, dim, r0, g0, b1);
    float3 c101 = LoadCubeCorner(baseOffset, dim, r1, g0, b1);
    float3 c011 = LoadCubeCorner(baseOffset, dim, r0, g1, b1);
    float3 c111 = LoadCubeCorner(baseOffset, dim, r1, g1, b1);

    float3 c00 = lerp(c000, c100, tr);
    float3 c01 = lerp(c001, c101, tr);
    float3 c10 = lerp(c010, c110, tr);
    float3 c11 = lerp(c011, c111, tr);
    float3 c0  = lerp(c00, c10, tg);
    float3 c1  = lerp(c01, c11, tg);
    float3 sampled = lerp(c0, c1, tb);

    if (intensity >= 1.0)
    {
        r = sampled.x;
        g = sampled.y;
        b = sampled.z;
    }
    else
    {
        r = lerp(r, sampled.x, intensity);
        g = lerp(g, sampled.y, intensity);
        b = lerp(b, sampled.z, intensity);
    }
}

[numthreads(8, 8, 1)]
void CSMain(uint3 id : SV_DispatchThreadID)
{
    if (id.x >= Width || id.y >= Height) return;
    uint idx = id.y * Width + id.x;
    uint packed = InputPixels[idx];
    float r = (packed & 255u) / 255.0;
    float g = ((packed >> 8) & 255u) / 255.0;
    float b = ((packed >> 16) & 255u) / 255.0;
    uint a = packed & 0xFF000000u;
    if (IsBgra != 0u) { float t = r; r = b; b = t; }

    [loop]
    for (uint i = 0u; i < OpCount; i++)
    {
        GpuOp op = Ops[i];
        if (op.Kind == 1u) ApplyExposure(r, g, b, op.F0);
        else if (op.Kind == 2u) ApplyContrast(r, g, b, op.F0);
        else if (op.Kind == 3u) ApplySaturation(r, g, b, op.F0);
        else if (op.Kind == 4u) ApplyTemperature(r, g, b, op.F0, op.F1, op.F2);
        else if (op.Kind == 5u) ApplyVibrance(r, g, b, op.F0);
        else if (op.Kind == 6u) ApplyHighlightsShadows(r, g, b, op.F0, op.F1);
        else if (op.Kind == 7u) ApplyBlacksWhites(r, g, b, op.F0, op.F1);
        else if (op.Kind == 8u) ApplyWheels(r, g, b, op);
        else if (op.Kind == 9u) ApplyCurves(r, g, b, op.U0);
        else if (op.Kind == 10u) ApplyHueCurves(r, g, b, op);
        else if (op.Kind == 11u) ApplyCubeLut(r, g, b, op.U0, op.U1, op.F0);
    }

    if (IsBgra != 0u) { float t = r; r = b; b = t; }
    uint R = (uint)(saturate(r) * 255.0 + 0.5);
    uint G = (uint)(saturate(g) * 255.0 + 0.5);
    uint B = (uint)(saturate(b) * 255.0 + 0.5);
    OutputPixels[idx] = R | (G << 8) | (B << 16) | a;
}
""";
}
