using System.Diagnostics;
using System.Text;
using Temno.Core.IO;
using Temno.Media.Hardware;

namespace Temno.Media.Compositing;

/// <summary>Which path produced a rendered frame.</summary>
public enum CompositorPath
{
    /// <summary><see cref="CpuCompositor"/> — the reference implementation and the fallback.</summary>
    Cpu,

    /// <summary><see cref="GpuCompositor"/> — D3D11 compute.</summary>
    Gpu,

    /// <summary>Single-layer 1:1 opaque passthrough in <see cref="Playback.TimelineFrameRenderer"/>.</summary>
    Passthrough,
}

/// <summary>
/// The user and the log must both be able to tell which compositor ran. A silent
/// fallback to the CPU path is the failure this exists to prevent — before this, nothing in the
/// product reported <see cref="Hardware.HardwareCapabilities"/> at all, so a machine with no D3D11
/// simply ran slower with no way to find out why.
/// <para>
/// Counters are per-process and advance once per rendered frame (GPU composite, CPU reference, or
/// single-layer 1:1 opaque passthrough). Transitions — the first selection, and every change of
/// path or reason — are written to <see cref="LogPath"/>; steady state writes nothing, so a long
/// export costs one line, not one line per frame.
/// </para>
/// </summary>
public static class CompositorDiagnostics
{
    private const long MaxLogBytes = 256 * 1024;

    private static readonly object Gate = new();
    private static long _gpuFrames;
    private static long _cpuFrames;
    private static long _passthroughFrames;
    private static string? _lastTransition;
    private static bool _logDisabled;

    /// <summary>The path that rendered the most recent frame, or null before the first frame.</summary>
    public static CompositorPath? LastPath { get; private set; }

    /// <summary>
    /// Adapter description when <see cref="LastPath"/> is <see cref="CompositorPath.Gpu"/>;
    /// otherwise why the CPU or passthrough path ran.
    /// </summary>
    public static string? LastDetail { get; private set; }

    /// <summary>
    /// Set when a GPU render was attempted and did not complete, with the diagnostic reason. Distinct from
    /// <see cref="LastDetail"/>: a machine with no GPU has a detail and no fallback reason, while a
    /// device lost mid-export has both. Never cleared — a fallback that happened once is worth
    /// reporting after the path recovers.
    /// </summary>
    public static string? LastFallbackReason { get; private set; }

    /// <summary>Frames composited on the GPU path this process.</summary>
    public static long GpuFrames { get { lock (Gate) return _gpuFrames; } }

    /// <summary>Frames composited on the CPU reference path this process.</summary>
    public static long CpuFrames { get { lock (Gate) return _cpuFrames; } }

    /// <summary>Single-layer 1:1 opaque frames returned directly via passthrough this process.</summary>
    public static long PassthroughFrames { get { lock (Gate) return _passthroughFrames; } }

    /// <summary>
    /// Raised on a transition only, with the same text written to the log.
    /// </summary>
    public static event Action<string>? Transition;

    /// <summary>
    /// Raised whenever any frame counter advances (GPU, CPU, or passthrough), so live UI surfaces
    /// such as Settings can refresh counters even during steady-state playback or exports without
    /// adding steady-state log writes.
    /// </summary>
    public static event Action? ActivityChanged;

    /// <summary>Append-only transition log, shared with other processes and attributed per line.</summary>
    public static string LogPath { get; } = Path.Combine(UserDataRoots.LocalAppDataRoot, "logs", "compositor.log");

    /// <summary>One line for a status row: which paths have rendered frames, and whether a fallback occurred.</summary>
    public static string Summary
    {
        get
        {
            lock (Gate)
            {
                if (LastPath is null)
                    return "No frame composited yet.";

                // Activity, not identity: the selection line beside this one already names the path
                // and the adapter, and repeating them here read as a stutter in the Settings pane.
                var sb = new StringBuilder();
                if (_passthroughFrames > 0 && _gpuFrames == 0 && _cpuFrames == 0)
                {
                    sb.Append(_passthroughFrames)
                      .Append(_passthroughFrames == 1 ? " frame" : " frames")
                      .Append(" direct passthrough (0 composited on GPU, 0 on CPU reference).");
                }
                else
                {
                    sb.Append(_gpuFrames).Append(_gpuFrames == 1 ? " frame" : " frames")
                      .Append(" composited on the GPU path, ").Append(_cpuFrames)
                      .Append(" on the CPU reference");
                    if (_passthroughFrames > 0)
                        sb.Append(", ").Append(_passthroughFrames).Append(" direct passthrough");
                    sb.Append('.');
                }

                // Only the fallback reason is added: it is the one thing the selection line beside
                // this cannot know, because it describes what was chosen, not what went wrong after.
                // Raw hex HRESULTs stay in compositor.log; user-facing Summary shows plain wording.
                if (!string.IsNullOrEmpty(LastFallbackReason))
                    sb.Append(" Fell back at least once: ")
                      .Append(HardwareCapabilities.SanitizeUserDiagnostic(LastFallbackReason));
                return sb.ToString();
            }
        }
    }

    // If the optional fused pass fails, the normal render still owns the frame counters.
    internal static void RecordFallback(string reason)
    {
        lock (Gate) LastFallbackReason = reason;
        Write("compositor=dissolve fallback: " + reason);
    }

    internal static void RecordPassthrough(string? detail = null)
        => RecordFrame(CompositorPath.Passthrough, detail ?? "single-layer 1:1 opaque passthrough");

    internal static void RecordFrame(CompositorPath path, string? detail, string? fallbackReason = null)
    {
        string? transition = null;
        lock (Gate)
        {
            switch (path)
            {
                case CompositorPath.Gpu: _gpuFrames++; break;
                case CompositorPath.Passthrough: _passthroughFrames++; break;
                default: _cpuFrames++; break;
            }
            if (fallbackReason is { Length: > 0 }) LastFallbackReason = fallbackReason;

            var key = path + "|" + detail + "|" + fallbackReason;
            LastPath = path;
            LastDetail = detail;
            if (!string.Equals(key, _lastTransition, StringComparison.Ordinal))
            {
                _lastTransition = key;
                transition = Describe(path, detail, fallbackReason);
            }
        }

        if (transition is not null)
        {
            Write(transition);
            Transition?.Invoke(transition);
        }

        ActivityChanged?.Invoke();
    }

    /// <summary>Test seam: counters and the transition memo are process-global by design.</summary>
    internal static void ResetForTests()
    {
        lock (Gate)
        {
            _gpuFrames = 0;
            _cpuFrames = 0;
            _passthroughFrames = 0;
            _lastTransition = null;
            LastPath = null;
            LastDetail = null;
            LastFallbackReason = null;
        }
    }

    private static string Describe(CompositorPath path, string? detail, string? fallbackReason)
    {
        var sb = new StringBuilder();
        sb.Append(path switch
        {
            CompositorPath.Gpu => "compositor=gpu",
            CompositorPath.Passthrough => "compositor=passthrough",
            _ => "compositor=cpu",
        });
        if (!string.IsNullOrEmpty(detail)) sb.Append("; detail=").Append(detail);
        if (!string.IsNullOrEmpty(fallbackReason)) sb.Append("; fallback=").Append(fallbackReason);
        return sb.ToString();
    }

    private static void Write(string message)
    {
        if (_logDisabled) return;
        try
        {
            var directory = Path.GetDirectoryName(LogPath)!;
            Directory.CreateDirectory(directory);
            if (File.Exists(LogPath) && new FileInfo(LogPath).Length > MaxLogBytes)
                File.Delete(LogPath);

            using var process = Process.GetCurrentProcess();
            File.AppendAllText(
                LogPath,
                $"{DateTime.UtcNow:yyyy-MM-ddTHH:mm:ss.fffZ} {process.ProcessName}({process.Id}) {message}{Environment.NewLine}");
        }
        catch
        {
            // Diagnostics must never be able to fail a render. One failure disables the sink for the
            // process rather than retrying a locked or read-only path on every transition.
            _logDisabled = true;
        }
    }
}
