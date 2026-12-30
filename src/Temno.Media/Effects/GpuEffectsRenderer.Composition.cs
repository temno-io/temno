using Temno.Core.Models;
using Temno.Media.Hardware;
using Vortice.Direct3D11;

namespace Temno.Media.Effects;

public sealed partial class GpuEffectsRenderer
{
    // The compositor serializes the shared immediate context. This instance holds its own
    // COM references and shader resources so its disposal cannot tear down the compositor.
    internal static GpuEffectsRenderer ForComposition(
        ID3D11Device device, ID3D11DeviceContext context, HardwareCapabilities caps)
    {
        var pass = new GpuEffectsRenderer(caps: caps) { _initAttempted = true };
        try
        {
            pass._device = device.QueryInterface<ID3D11Device>();
            pass._context = context.QueryInterface<ID3D11DeviceContext>();
            pass.CreateColorShader();
            return pass;
        }
        catch
        {
            pass.Dispose();
            throw;
        }
    }

    internal bool TryGradeCanvas(ID3D11ShaderResourceView canvas, ID3D11UnorderedAccessView target,
        int width, int height, IReadOnlyList<Effect> effects, int frame)
    {
        var plan = BuildPlan(effects, frame);
        if (plan.Ops.Count == 0) return false;
        DispatchColor(canvas, target, width, height, isBgra: false, plan);
        return true;
    }
}
