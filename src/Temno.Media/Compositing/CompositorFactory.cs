using Temno.Media.Hardware;

namespace Temno.Media.Compositing;

/// <summary>
/// The one place a compositor is chosen. Preview and export used to be byte-identical
/// because both wrote <c>new CpuCompositor()</c> by hand; with a second implementation that
/// construction no longer holds, so it moves up one level: every production render path resolves
/// through here.
/// <para>
/// <b>This deliberately takes no <see cref="HardwareAccelerationMode"/>.</b> That enum is the
/// <i>encoder</i> preference, and preview and export do not agree on it: preview resolves
/// process-wide while export passes the user's saved "Prefer hardware encoding" setting. Keying
/// the compositor on it would mean that turning off hardware <i>encoding</i> silently put preview
/// and export on <i>different compositors</i> — precisely the divergence R1 exists to prevent.
/// Compositing is not encoding, so it gets one process-wide answer that every call site receives.
/// </para>
/// </summary>
public static class CompositorFactory
{
    /// <summary>Overrides the choice without a rebuild: <c>gpu</c> or <c>cpu</c>.</summary>
    public const string OverrideVariable = "TEMNO_COMPOSITOR";

    private readonly record struct Selection(bool UseGpu, string Description);

    /// <summary>
    /// The compositor every render path in the product uses. <see cref="GpuCompositor"/> when the
    /// runtime capability check confirms a compute-capable hardware D3D11 adapter (or an explicit
    /// <c>TEMNO_COMPOSITOR=gpu</c> override finds a compute-capable device), otherwise the
    /// reference path — and <see cref="GpuCompositor"/> itself still falls back per frame if the
    /// device fails later.
    /// </summary>
    public static ICompositor Create()
        => CreateForCapabilities(
            HardwareCapabilities.Probe(),
            Environment.GetEnvironmentVariable(OverrideVariable));

    /// <summary>
    /// Transparent-canvas compositor for caption preview overlays and preset gallery tiles
    /// (zero-alpha backdrop instead of opaque black). Lives on the factory so every production
    /// render path still resolves through <see cref="CompositorFactory"/>.
    /// </summary>
    public static ICompositor CreateTransparent() => new CpuCompositor(transparentCanvas: true);

    /// <summary>
    /// What <see cref="Create"/> would pick and why, for the Settings row — answerable before a
    /// frame has been rendered, which <see cref="CompositorDiagnostics.Summary"/> is not.
    /// </summary>
    public static string DescribeSelection()
    {
        var forced = Environment.GetEnvironmentVariable(OverrideVariable);
        if (string.Equals(forced, "cpu", StringComparison.OrdinalIgnoreCase))
            return $"CPU reference — forced by {OverrideVariable}=cpu";

        return Select(HardwareCapabilities.Probe(), forced).Description;
    }

    /// <summary>
    /// Non-blocking cache lookup for UI surfaces: returns true when the selection can be answered
    /// immediately without triggering a D3D11 or FFmpeg probe.
    /// </summary>
    public static bool TryDescribeSelectionCached(out string description)
    {
        var forced = Environment.GetEnvironmentVariable(OverrideVariable);
        if (string.Equals(forced, "cpu", StringComparison.OrdinalIgnoreCase))
        {
            description = $"CPU reference — forced by {OverrideVariable}=cpu";
            return true;
        }

        if (HardwareCapabilities.TryGetCached(out var cached) && cached is not null)
        {
            description = Select(cached, forced).Description;
            return true;
        }

        description = "";
        return false;
    }

    /// <summary>
    /// Async version of <see cref="DescribeSelection"/> so UI surfaces such as Settings never block
    /// the dispatcher thread on first open while probing D3D11 or FFmpeg encoders.
    /// </summary>
    public static async Task<string> DescribeSelectionAsync()
    {
        var forced = Environment.GetEnvironmentVariable(OverrideVariable);
        if (string.Equals(forced, "cpu", StringComparison.OrdinalIgnoreCase))
            return $"CPU reference — forced by {OverrideVariable}=cpu";

        var caps = await HardwareCapabilities.ProbeAsync().ConfigureAwait(false);
        return Select(caps, forced).Description;
    }

    internal static ICompositor CreateForCapabilities(HardwareCapabilities caps, string? forcedOverride = null)
    {
        var selection = Select(caps, forcedOverride);
        return selection.UseGpu
            ? new GpuCompositor(new CpuCompositor(), caps)
            : new ReportedReferenceCompositor(selection.Description);
    }

    internal static string DescribeSelection(HardwareCapabilities caps, string? forcedOverride = null)
        => Select(caps, forcedOverride).Description;

    private static Selection Select(HardwareCapabilities caps, string? forced)
    {
        if (string.Equals(forced, "cpu", StringComparison.OrdinalIgnoreCase))
            return new Selection(false, $"CPU reference — forced by {OverrideVariable}=cpu");

        var forcedGpu = string.Equals(forced, "gpu", StringComparison.OrdinalIgnoreCase);
        var gpuAvailable = forcedGpu
            ? GpuCompositor.IsCapable(caps)
            : caps.CanGpuComposite && GpuCompositor.IsCapable(caps);

        if (!gpuAvailable)
        {
            var reason = caps.DescribeUserUnavailableReason();
            return new Selection(
                false,
                string.IsNullOrEmpty(reason)
                    ? "CPU reference — Direct3D 11 hardware device unavailable"
                    : $"CPU reference — {reason}");
        }

        return new Selection(
            true,
            "GPU (D3D11)" + (caps.D3D11AdapterDescription is { Length: > 0 } a ? $" — {a}" : ""));
    }

    /// <summary>
    /// <see cref="CpuCompositor"/> with the one thing it cannot report about itself: that it is what
    /// ran. <see cref="GpuCompositor"/> records both of its outcomes, so without this the CPU path
    /// would be the only one invisible to Scope 4 — Settings would read "No frame composited yet"
    /// through an entire export, and the log would hold nothing. It is a decorator rather than a
    /// call inside <see cref="CpuCompositor"/> because the
    /// reference implementation used by the parity tests must stay free of process-global state.
    /// </summary>
    private sealed class ReportedReferenceCompositor(string reason) : ICompositor
    {
        private readonly CpuCompositor _inner = new();

        public VideoFrame Render(IReadOnlyList<CompositorLayer> layers, int outputWidth, int outputHeight)
        {
            var frame = _inner.Render(layers, outputWidth, outputHeight);
            CompositorDiagnostics.RecordFrame(CompositorPath.Cpu, reason);
            return frame;
        }
    }
}
