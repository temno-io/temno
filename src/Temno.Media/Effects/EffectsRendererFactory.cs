using Temno.Media.Compositing;
using Temno.Media.Hardware;

namespace Temno.Media.Effects;

/// <summary>
/// Builds the active effects renderer for preview and export.
/// <para>
/// Like <see cref="CompositorFactory"/>, the production <see cref="Create()"/> seam deliberately
/// takes no <see cref="HardwareAccelerationMode"/>: that enum carries the hardware-encoder toggle,
/// and keying effects on it caused preview (GPU) and export (CPU when hardware encoding was off)
/// to diverge by ±1 LSB on color effects.
/// </para>
/// </summary>
public static class EffectsRendererFactory
{
    /// <summary>Optional process-wide override: <c>gpu</c>/<c>hardware</c> or <c>cpu</c>/<c>software</c>.</summary>
    public const string OverrideVariable = "TEMNO_EFFECTS_RENDERER";

    /// <summary>
    /// The one process-wide effects renderer every production preview and export path uses.
    /// Honors <see cref="OverrideVariable"/> (falling back to <see cref="CompositorFactory.OverrideVariable"/>)
    /// and otherwise enables GPU color effects whenever <see cref="HardwareCapabilities.CanGpuColorEffects"/> holds.
    /// </summary>
    public static IFrameEffectsRenderer Create()
        => CreateForCapabilities(
            HardwareCapabilities.Probe(),
            Environment.GetEnvironmentVariable(OverrideVariable),
            Environment.GetEnvironmentVariable(CompositorFactory.OverrideVariable));

    /// <summary>
    /// Explicit mode override for isolated unit tests and benchmarks. Production preview/export
    /// call sites resolve through parameterless <see cref="Create()"/> so they cannot diverge.
    /// </summary>
    public static IFrameEffectsRenderer Create(HardwareAccelerationMode mode)
    {
        if (mode == HardwareAccelerationMode.Software)
            return new CpuEffectsRenderer();

        var caps = HardwareCapabilities.Probe();
        if (!caps.CanGpuColorEffects)
            return new CpuEffectsRenderer();

        return new GpuEffectsRenderer(new CpuEffectsRenderer(), caps);
    }

    internal static IFrameEffectsRenderer CreateForCapabilities(
        HardwareCapabilities caps,
        string? effectsOverride = null,
        string? compositorOverride = null)
    {
        var forced = !string.IsNullOrWhiteSpace(effectsOverride) ? effectsOverride : compositorOverride;
        if (IsCpuOverride(forced))
            return new CpuEffectsRenderer();

        if (IsGpuOverride(forced))
            return caps.D3D11ComputeAvailable
                ? new GpuEffectsRenderer(new CpuEffectsRenderer(), caps)
                : new CpuEffectsRenderer();

        return caps.CanGpuColorEffects
            ? new GpuEffectsRenderer(new CpuEffectsRenderer(), caps)
            : new CpuEffectsRenderer();
    }

    private static bool IsCpuOverride(string? value)
        => string.Equals(value, "cpu", StringComparison.OrdinalIgnoreCase)
           || string.Equals(value, "software", StringComparison.OrdinalIgnoreCase);

    private static bool IsGpuOverride(string? value)
        => string.Equals(value, "gpu", StringComparison.OrdinalIgnoreCase)
           || string.Equals(value, "hardware", StringComparison.OrdinalIgnoreCase);
}
