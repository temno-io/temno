using System.Runtime.InteropServices;
using Temno.Core.Models;
using Vortice.D3DCompiler;
using Vortice.Direct3D11;
using Vortice.DXGI;

namespace Temno.Media.Effects;

public sealed partial class GpuEffectsRenderer
{
    private static readonly Lazy<byte[][]> GlowBytecode = new(() =>
        new[] { "Bright", "Horizontal", "Vertical", "Finish" }
            .Select(entry => Compiler.Compile(GlowHlsl, entry, "Glow.hlsl", "cs_5_0").ToArray()).ToArray());

    private readonly ID3D11ComputeShader?[] _glowShaders = new ID3D11ComputeShader?[4];
    internal int GlowDispatchCount { get; private set; }
    private ID3D11Buffer? _glowConstants;
    private ID3D11ShaderResourceView? _glowOutputSrv;
    private ID3D11Buffer? _glowTemp;
    private ID3D11ShaderResourceView? _glowTempSrv;
    private ID3D11UnorderedAccessView? _glowTempUav;

    [StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
    private struct GlowConstants
    {
        public uint Width, Height, Radius, IsBgra;
        public float Intensity, WhiteLevel, InverseWidth, Warmth;
    }

    private VideoFrame ApplyGlowOrFallback(VideoFrame source, Effect glow, int frame)
    {
        var bgra = source.PixelFormat.Trim().Equals("bgra", StringComparison.OrdinalIgnoreCase);
        if ((!bgra && !source.PixelFormat.Trim().Equals("rgba", StringComparison.OrdinalIgnoreCase))
            || source.Width <= 0 || source.Height <= 0)
            return _cpuOracle.Apply(source, [glow], frame, OutputPool);

        var length = checked(source.Width * source.Height * 4);
        if (source.Data.Length < length)
            throw new ArgumentException("Frame data too small.", nameof(source));

        var intensity = CpuEffectsRenderer.ResolveParameter(glow, "intensity", frame);
        if (intensity <= 1e-6) return source;
        var threshold = CpuEffectsRenderer.ResolveParameter(glow, "threshold", frame);
        var width = Math.Max(1e-9, Math.Min(1, threshold + .2) - threshold);
        var constants = new GlowConstants
        {
            Width = (uint)source.Width,
            Height = (uint)source.Height,
            Radius = (uint)CpuSpatialEffects.ClampRadius(
                CpuEffectsRenderer.ResolveParameter(glow, "radius", frame), source.Width, source.Height),
            IsBgra = bgra ? 1u : 0u,
            Intensity = (float)intensity,
            WhiteLevel = (float)((1 - threshold) / width),
            InverseWidth = (float)(1 / width),
            Warmth = (float)CpuEffectsRenderer.ResolveParameter(glow, "warmth", frame)
        };
        EnsureDevice();
        lock (_gate)
        {
            if (!_disposed && _gpuReady)
            {
                try
                {
                    return DispatchGlowLocked(source, length, constants);
                }
                catch (Exception ex)
                {
                    _lastGpuError = ex.GetType().Name + ": " + ex.Message;
                    InvalidateAfterFailure();
                }
            }
        }
        return _cpuOracle.Apply(source, [glow], frame, OutputPool);
    }

    private unsafe VideoFrame DispatchGlowLocked(VideoFrame source, int length, GlowConstants constants)
    {
        var device = _device!;
        var context = _context!;
        var pixels = length / 4;
        UploadInputPixels(source.Data.AsSpan(0, length), pixels);
        EnsureOutputBuffers(pixels);
        for (var i = 0; i < _glowShaders.Length; i++)
            _glowShaders[i] ??= device.CreateComputeShader(GlowBytecode.Value[i].AsSpan());
        _glowConstants ??= device.CreateBuffer(new BufferDescription((uint)sizeof(GlowConstants),
            BindFlags.ConstantBuffer, ResourceUsage.Dynamic, CpuAccessFlags.Write));
        _glowOutputSrv ??= CreateStructuredSrv(_outputBuffer!, pixels);
        _glowTemp ??= device.CreateBuffer(new BufferDescription((uint)length,
            BindFlags.UnorderedAccess | BindFlags.ShaderResource, ResourceUsage.Default,
            CpuAccessFlags.None, ResourceOptionFlags.BufferStructured, structureByteStride: sizeof(uint)));
        _glowTempSrv ??= CreateStructuredSrv(_glowTemp, pixels);
        _glowTempUav ??= device.CreateUnorderedAccessView(_glowTemp, new UnorderedAccessViewDescription
        {
            Format = Format.Unknown,
            ViewDimension = UnorderedAccessViewDimension.Buffer,
            Buffer = new BufferUnorderedAccessView { NumElements = (uint)pixels }
        });

        var mapped = context.Map(_glowConstants, 0, MapMode.WriteDiscard, Vortice.Direct3D11.MapFlags.None);
        try { *(GlowConstants*)mapped.DataPointer = constants; }
        finally { context.Unmap(_glowConstants, 0); }

        var gx = (constants.Width + 15) / 16;
        var gy = (constants.Height + 15) / 16;
        try
        {
            context.CSSetConstantBuffer(0, _glowConstants);
            context.CSSetShaderResource(0, _inputSrv);
            Pass(0, null, _outputUav);
            Pass(1, _glowOutputSrv, _glowTempUav);
            Pass(2, _glowTempSrv, _outputUav);
            Pass(1, _glowOutputSrv, _glowTempUav);
            Pass(3, _glowTempSrv, _outputUav);
        }
        finally
        {
            context.CSSetShaderResource(0, null);
            context.CSSetShaderResource(1, null);
            context.CSSetUnorderedAccessView(0, null);
            context.CSSetShader(null);
        }
        var result = ReadBackLocked(source, length);
        GlowDispatchCount++;
        return result;

        void Pass(int shader, ID3D11ShaderResourceView? input, ID3D11UnorderedAccessView? output)
        {
            context.CSSetShader(_glowShaders[shader]);
            context.CSSetShaderResource(1, input);
            context.CSSetUnorderedAccessView(0, output);
            context.Dispatch(gx, gy, 1);
            context.CSSetUnorderedAccessView(0, null);
        }
    }

    private void DisposeGlowBuffers()
    {
        _glowOutputSrv?.Dispose(); _glowOutputSrv = null;
        _glowTempUav?.Dispose(); _glowTempUav = null;
        _glowTempSrv?.Dispose(); _glowTempSrv = null;
        _glowTemp?.Dispose(); _glowTemp = null;
    }

    private void DisposeGlowShaders()
    {
        _glowConstants?.Dispose(); _glowConstants = null;
        for (var i = 0; i < _glowShaders.Length; i++)
        {
            _glowShaders[i]?.Dispose();
            _glowShaders[i] = null;
        }
    }

    // Match the reference's byte rounding after the bright pass and integer truncation after
    // each blur axis. The 16x16 tile includes the entire 64-pixel halo on both sides.
    private const string GlowHlsl = """
StructuredBuffer<uint> Original : register(t0);
StructuredBuffer<uint> Previous : register(t1);
RWStructuredBuffer<uint> Output : register(u0);
cbuffer Params : register(b0) {
    uint W, H, Radius, IsBgra;
    float Intensity, WhiteLevel, InverseWidth, Warmth;
};
groupshared uint Tile[16 * (16 + 2 * 64)];
uint3 RGB(uint p) { return uint3(p, p >> 8, p >> 16) & 255u; }
uint Pack(uint3 c) { return c.x | (c.y << 8) | (c.z << 16); }

[numthreads(16,16,1)]
void Bright(uint3 p : SV_DispatchThreadID)
{
    if (p.x >= W || p.y >= H) return;
    uint i = p.y * W + p.x;
    float3 c = RGB(Original[i]);
    if (IsBgra) c = c.zyx;
    // Relative to white so a threshold just below 1 never rounds up to 1.
    float deficit = dot(255.0 - c, float3(0.2126, 0.7152, 0.0722)) / 255.0;
    float t = saturate(WhiteLevel - deficit * InverseWidth);
    float amount = t*t*(3.0-2.0*t)*Intensity;
    uint3 bright = (uint3)min(255.0, c * amount * (1.0 + Warmth * float3(.3,.1,-.2)) + .5);
    Output[i] = Pack(IsBgra ? bright.zyx : bright);
}

void Blur(uint2 p, uint2 local, bool vertical, bool finish)
{
    uint2 axis = vertical ? uint2(0,1) : uint2(1,0);
    uint stride = vertical ? 16 : 144;
    uint step = vertical ? 16 : 1;
    uint base = local.y * stride + local.x;
    for (uint k=0; k<16+2*Radius; k+=16)
    {
        uint2 q = p + (k-Radius) * axis;
        Tile[base + k*step] = (q.x < W && q.y < H) ? Previous[q.y*W + q.x] : 0u;
    }
    GroupMemoryBarrierWithGroupSync();
    if (p.x >= W || p.y >= H) return;
    // Two 16-bit lanes fit the maximum per-channel sum of 129 * 255.
    uint2 sums = 0;
    for (uint j=0; j<=2*Radius; j++)
    {
        uint packed = Tile[base + j*step];
        sums += uint2(packed & 0x00ff00ffu, (packed >> 8) & 255u);
    }
    uint n = vertical ? min(p.y,Radius)+min(H-1-p.y,Radius)+1
                      : min(p.x,Radius)+min(W-1-p.x,Radius)+1;
    uint3 result = uint3(sums.x & 65535u, sums.y, sums.x >> 16) / n;
    uint idx = p.y*W + p.x;
    if (finish)
    {
        uint src = Original[idx];
        Output[idx] = (src & 0xff000000u) | Pack(min(255u, RGB(src) + result));
    }
    else Output[idx] = Pack(result);
}
[numthreads(16,16,1)]
void Horizontal(uint3 p:SV_DispatchThreadID, uint3 local:SV_GroupThreadID)
{ Blur(p.xy, local.xy, false, false); }
[numthreads(16,16,1)]
void Vertical(uint3 p:SV_DispatchThreadID, uint3 local:SV_GroupThreadID)
{ Blur(p.xy, local.xy, true, false); }
[numthreads(16,16,1)]
void Finish(uint3 p:SV_DispatchThreadID, uint3 local:SV_GroupThreadID)
{ Blur(p.xy, local.xy, true, true); }
""";
}
