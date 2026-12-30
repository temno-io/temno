using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using Temno.Core.Models;
using Temno.Media.Export;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.DXGI;

namespace Temno.Media.Hardware;

/// <summary>
/// Detected GPU / encoder capabilities. Probe is cached, bounded by a timeout on D3D11 device
/// creation, and never throws for missing or unresponsive hardware.
/// </summary>
public sealed partial class HardwareCapabilities
{
    /// <summary>
    /// Minimum Direct3D feature level required by our <c>cs_5_0</c> compute shaders
    /// (<see cref="Compositing.GpuCompositor"/> and <see cref="Effects.GpuEffectsRenderer"/>).
    /// </summary>
    public const FeatureLevel RequiredComputeFeatureLevel = FeatureLevel.Level_11_0;

    /// <summary>Upper bound for a single D3D11 hardware probe before degrading to software.</summary>
    public static readonly TimeSpan DefaultD3D11ProbeTimeout = TimeSpan.FromSeconds(5);

    private static readonly object Gate = new();
    private static HardwareCapabilities? _cached;
    private static Task<HardwareCapabilities>? _inFlight;
    private static long _generation;

    internal readonly record struct D3D11ProbeResult(
        bool Available,
        FeatureLevel? FeatureLevel,
        string? AdapterDescription,
        bool IsSoftwareAdapter,
        string? Error,
        bool TimedOut = false);

    /// <summary>Test seam: replaces native D3D11 creation inside <see cref="ProbeD3D11Bounded"/>.</summary>
    internal static Func<D3D11ProbeResult>? D3D11ProbeOverride { get; set; }

    /// <summary>Test seam: overrides <see cref="DefaultD3D11ProbeTimeout"/>.</summary>
    internal static TimeSpan D3D11ProbeTimeout { get; set; } = DefaultD3D11ProbeTimeout;

    public bool IsWindows { get; init; }
    public bool D3D11Available { get; init; }
    public FeatureLevel? D3D11FeatureLevel { get; init; }
    public bool D3D11IsSoftwareAdapter { get; init; }
    public bool D3D11TimedOut { get; init; }
    public string? D3D11AdapterDescription { get; init; }
    public string? D3D11Error { get; init; }

    public bool NvencH264 { get; init; }
    public bool NvencHevc { get; init; }
    public bool LibX264 { get; init; }
    public bool LibX265 { get; init; }
    public bool ProRes { get; init; }

    public IReadOnlyList<string> AvailableEncoders { get; init; } = [];

    public bool CanHardwareEncode(VideoCodec codec) => codec switch
    {
        VideoCodec.H264 => NvencH264,
        VideoCodec.H265 or VideoCodec.HevcHdr => NvencHevc,
        _ => false,
    };

    /// <summary>
    /// True when Windows exposed a D3D11 device meeting <see cref="RequiredComputeFeatureLevel"/>
    /// (required for <c>cs_5_0</c> compute shaders), regardless of whether the adapter is hardware or WARP.
    /// </summary>
    public bool D3D11ComputeAvailable =>
        IsWindows
        && D3D11Available
        && D3D11FeatureLevel is { } level
        && level >= RequiredComputeFeatureLevel;

    /// <summary>
    /// True when a hardware (non-WARP) D3D11 adapter meets <see cref="RequiredComputeFeatureLevel"/>
    /// for GPU compositing.
    /// </summary>
    public bool CanGpuComposite => D3D11ComputeAvailable && !D3D11IsSoftwareAdapter;

    /// <summary>
    /// True when a hardware (non-WARP) D3D11 adapter meets <see cref="RequiredComputeFeatureLevel"/>
    /// for GPU color effects.
    /// </summary>
    public bool CanGpuColorEffects => CanGpuComposite;

    /// <summary>
    /// Plain-language reason why GPU compositing/effects are unavailable on this machine,
    /// suitable for user-facing Settings copy (never includes raw hex <c>HRESULT</c> codes).
    /// </summary>
    public string DescribeUserUnavailableReason()
    {
        if (!IsWindows)
            return "Direct3D 11 is only available on Windows";
        if (D3D11TimedOut)
            return "graphics driver did not respond in time";
        if (D3D11Available && !D3D11ComputeAvailable)
            return "GPU does not support Direct3D 11.0 compute shaders";
        if (D3D11Available && D3D11IsSoftwareAdapter)
            return "no hardware Direct3D 11 GPU detected";
        if (CanGpuComposite)
            return "";

        return MapErrorToUserReason(D3D11Error);
    }

    public string Summary
    {
        get
        {
            var sb = new StringBuilder();
            sb.Append("os=").Append(IsWindows ? "windows" : "other");
            sb.Append("; d3d11=").Append(D3D11Available ? "yes" : "no");
            if (D3D11FeatureLevel is { } level)
                sb.Append("; fl=").Append(FormatFeatureLevel(level));
            if (D3D11IsSoftwareAdapter)
                sb.Append("; sw_adapter=yes");
            if (D3D11TimedOut)
                sb.Append("; timeout=yes");
            if (D3D11AdapterDescription is { Length: > 0 } desc)
                sb.Append(" (").Append(desc).Append(')');
            if (D3D11Error is { Length: > 0 })
                sb.Append(" [").Append(D3D11Error).Append(']');
            sb.Append("; nvenc_h264=").Append(NvencH264 ? "yes" : "no");
            sb.Append("; nvenc_hevc=").Append(NvencHevc ? "yes" : "no");
            sb.Append("; libx264=").Append(LibX264 ? "yes" : "no");
            sb.Append("; libx265=").Append(LibX265 ? "yes" : "no");
            return sb.ToString();
        }
    }

    /// <summary>
    /// Returns the cached capabilities without blocking or probing. Safe on the UI thread.
    /// </summary>
    public static bool TryGetCached(out HardwareCapabilities? cached)
    {
        lock (Gate)
        {
            cached = _cached;
            return cached is not null;
        }
    }

    public static HardwareCapabilities Probe(bool forceRefresh = false)
        => ProbeAsync(forceRefresh).GetAwaiter().GetResult();

    /// <summary>
    /// Asynchronous capability probe that coalesces concurrent callers without holding a lock
    /// across native D3D11 creation or FFmpeg process spawning.
    /// </summary>
    public static Task<HardwareCapabilities> ProbeAsync(bool forceRefresh = false)
    {
        lock (Gate)
        {
            if (!forceRefresh && _cached is not null)
                return Task.FromResult(_cached);

            if (!forceRefresh && _inFlight is not null)
                return _inFlight;

            var gen = forceRefresh ? ++_generation : _generation;
            var tcs = new TaskCompletionSource<HardwareCapabilities>(TaskCreationOptions.RunContinuationsAsynchronously);
            var task = tcs.Task;
            _inFlight = task;

            _ = Task.Run(() =>
            {
                HardwareCapabilities result;
                try
                {
                    result = ProbeCore();
                }
                catch (Exception ex)
                {
                    result = new HardwareCapabilities
                    {
                        IsWindows = RuntimeInformation.IsOSPlatform(OSPlatform.Windows),
                        D3D11Available = false,
                        D3D11Error = ex.GetType().Name + ": " + ex.Message,
                    };
                }

                lock (Gate)
                {
                    if (_generation == gen)
                        _cached = result;
                    if (ReferenceEquals(_inFlight, task))
                        _inFlight = null;
                }

                tcs.TrySetResult(result);
            });

            return task;
        }
    }

    public static void ResetCache()
    {
        lock (Gate)
        {
            _generation++;
            _cached = null;
            _inFlight = null;
        }
        FfmpegEncoderCapabilities.ResetCache();
    }

    private static HardwareCapabilities ProbeCore()
    {
        var isWindows = RuntimeInformation.IsOSPlatform(OSPlatform.Windows);
        D3D11ProbeResult d3dResult;

        if (isWindows)
        {
            var timeout = D3D11ProbeTimeout > TimeSpan.Zero ? D3D11ProbeTimeout : DefaultD3D11ProbeTimeout;
            d3dResult = ProbeD3D11Bounded(timeout);
        }
        else
        {
            d3dResult = new D3D11ProbeResult(
                Available: false,
                FeatureLevel: null,
                AdapterDescription: null,
                IsSoftwareAdapter: false,
                Error: "non-windows");
        }

        // Ensure encoder set is populated.
        _ = FfmpegEncoderCapabilities.IsEncoderAvailable("libx264");

        return new HardwareCapabilities
        {
            IsWindows = isWindows,
            D3D11Available = d3dResult.Available,
            D3D11FeatureLevel = d3dResult.FeatureLevel,
            D3D11AdapterDescription = d3dResult.AdapterDescription,
            D3D11IsSoftwareAdapter = d3dResult.IsSoftwareAdapter,
            D3D11TimedOut = d3dResult.TimedOut,
            D3D11Error = d3dResult.Error,
            NvencH264 = FfmpegEncoderCapabilities.IsEncoderAvailable("h264_nvenc"),
            NvencHevc = FfmpegEncoderCapabilities.IsEncoderAvailable("hevc_nvenc"),
            LibX264 = FfmpegEncoderCapabilities.IsEncoderAvailable("libx264"),
            LibX265 = FfmpegEncoderCapabilities.IsEncoderAvailable("libx265"),
            ProRes = FfmpegEncoderCapabilities.IsEncoderAvailable("prores_ks")
                     || FfmpegEncoderCapabilities.IsEncoderAvailable("prores"),
            AvailableEncoders = CollectEncoders(),
        };
    }

    /// <summary>
    /// Runs native D3D11 device creation on a dedicated background thread with a bounded wait so a
    /// wedged driver cannot hang every compositor/encoder query or starve the .NET ThreadPool.
    /// </summary>
    private static D3D11ProbeResult ProbeD3D11Bounded(TimeSpan timeout)
    {
        var probeFunc = D3D11ProbeOverride ?? ProbeD3D11Native;
        var tcs = new TaskCompletionSource<D3D11ProbeResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var worker = new Thread(() =>
        {
            try
            {
                tcs.TrySetResult(probeFunc());
            }
            catch (Exception ex)
            {
                tcs.TrySetResult(new D3D11ProbeResult(
                    Available: false,
                    FeatureLevel: null,
                    AdapterDescription: null,
                    IsSoftwareAdapter: false,
                    Error: ex.GetType().Name + ": " + ex.Message));
            }
        })
        {
            IsBackground = true,
            Name = "Temno.D3D11Probe",
        };
        worker.Start();

        if (tcs.Task.Wait(timeout))
            return tcs.Task.Result;

        return new D3D11ProbeResult(
            Available: false,
            FeatureLevel: null,
            AdapterDescription: null,
            IsSoftwareAdapter: false,
            Error: $"D3D11 hardware probe timed out after {FormatTimeout(timeout)}",
            TimedOut: true);
    }

    private static D3D11ProbeResult ProbeD3D11Native()
    {
        ID3D11Device? device = null;
        ID3D11DeviceContext? context = null;
        try
        {
            var result = D3D11.D3D11CreateDevice(
                null,
                DriverType.Hardware,
                DeviceCreationFlags.BgraSupport,
                [FeatureLevel.Level_11_1, FeatureLevel.Level_11_0, FeatureLevel.Level_10_1, FeatureLevel.Level_10_0],
                out device,
                out context);

            // Older D3D11.0-only runtimes reject Level_11_1 with E_INVALIDARG (0x80070057); retry from 11_0.
            if (!result.Success && result.Code == unchecked((int)0x80070057))
            {
                result = D3D11.D3D11CreateDevice(
                    null,
                    DriverType.Hardware,
                    DeviceCreationFlags.BgraSupport,
                    [FeatureLevel.Level_11_0, FeatureLevel.Level_10_1, FeatureLevel.Level_10_0],
                    out device,
                    out context);
            }

            if (result.Success && device is not null)
            {
                var featureLevel = device.FeatureLevel;
                string? adapter = null;
                var isSoftwareAdapter = false;
                try
                {
                    using var dxgi = device.QueryInterface<IDXGIDevice>();
                    using var adapterObj = dxgi.GetAdapter();
                    using var adapter1 = adapterObj.QueryInterfaceOrNull<IDXGIAdapter1>();
                    if (adapter1 is not null)
                    {
                        var desc1 = adapter1.Description1;
                        adapter = desc1.Description?.Trim();
                        isSoftwareAdapter = (desc1.Flags & AdapterFlags.Software) != 0
                            || (desc1.VendorId == 0x1414 && desc1.DeviceId == 0x8c);
                    }
                    else
                    {
                        var desc = adapterObj.Description;
                        adapter = desc.Description?.Trim();
                        isSoftwareAdapter = desc.VendorId == 0x1414 && desc.DeviceId == 0x8c;
                    }
                }
                catch
                {
                    adapter = "D3D11 device";
                }

                string? error = null;
                if (featureLevel < RequiredComputeFeatureLevel)
                    error = $"D3D11 feature level {FormatFeatureLevel(featureLevel)} is below {FormatFeatureLevel(RequiredComputeFeatureLevel)} required for compute shaders";
                else if (isSoftwareAdapter)
                    error = $"D3D11 software adapter ({adapter ?? "WARP"})";

                return new D3D11ProbeResult(
                    Available: true,
                    FeatureLevel: featureLevel,
                    AdapterDescription: adapter,
                    IsSoftwareAdapter: isSoftwareAdapter,
                    Error: error);
            }

            return new D3D11ProbeResult(
                Available: false,
                FeatureLevel: null,
                AdapterDescription: null,
                IsSoftwareAdapter: false,
                Error: result.ToString());
        }
        catch (Exception ex)
        {
            return new D3D11ProbeResult(
                Available: false,
                FeatureLevel: null,
                AdapterDescription: null,
                IsSoftwareAdapter: false,
                Error: ex.GetType().Name + ": " + ex.Message);
        }
        finally
        {
            context?.Dispose();
            device?.Dispose();
        }
    }

    internal static string FormatFeatureLevel(FeatureLevel level) => level switch
    {
        FeatureLevel.Level_12_2 => "12.2",
        FeatureLevel.Level_12_1 => "12.1",
        FeatureLevel.Level_12_0 => "12.0",
        FeatureLevel.Level_11_1 => "11.1",
        FeatureLevel.Level_11_0 => "11.0",
        FeatureLevel.Level_10_1 => "10.1",
        FeatureLevel.Level_10_0 => "10.0",
        FeatureLevel.Level_9_3 => "9.3",
        FeatureLevel.Level_9_2 => "9.2",
        FeatureLevel.Level_9_1 => "9.1",
        _ => level.ToString(),
    };

    /// <summary>
    /// Converts a diagnostic D3D11 error (which may contain raw hex HRESULTs or CLR exception types)
    /// into plain user-facing wording for Settings. Full diagnostic codes stay in logs only.
    /// </summary>
    internal static string SanitizeUserDiagnostic(string? diagnostic)
    {
        if (string.IsNullOrWhiteSpace(diagnostic))
            return "a graphics device error occurred";

        if (ContainsAny(diagnostic, "887A0005", "DXGI_ERROR_DEVICE_REMOVED"))
            return "graphics device was removed";
        if (ContainsAny(diagnostic, "887A0006", "DXGI_ERROR_DEVICE_HUNG"))
            return "graphics driver stopped responding";
        if (ContainsAny(diagnostic, "887A0007", "DXGI_ERROR_DEVICE_RESET"))
            return "graphics driver was reset";
        if (ContainsAny(diagnostic, "887A0004", "DXGI_ERROR_UNSUPPORTED", "887A0002", "DXGI_ERROR_NOT_FOUND"))
            return "no compatible Direct3D 11 GPU found";
        if (ContainsAny(diagnostic, "8007000E", "E_OUTOFMEMORY", "OutOfMemoryException"))
            return "graphics memory was exhausted";
        if (diagnostic.Contains("timed out", StringComparison.OrdinalIgnoreCase))
            return "graphics driver did not respond in time";

        if (HexCodeRegex().IsMatch(diagnostic)
            || diagnostic.Contains("HRESULT", StringComparison.OrdinalIgnoreCase)
            || diagnostic.Contains("SharpGenException", StringComparison.OrdinalIgnoreCase)
            || diagnostic.Contains("Exception:", StringComparison.Ordinal))
        {
            return "a graphics device error occurred (see compositor.log)";
        }

        return diagnostic.Trim();
    }

    private static string MapErrorToUserReason(string? error)
    {
        if (string.IsNullOrWhiteSpace(error))
            return "no compatible Direct3D 11 GPU found";

        if (ContainsAny(error, "887A0004", "DXGI_ERROR_UNSUPPORTED", "887A0002", "DXGI_ERROR_NOT_FOUND"))
            return "no compatible Direct3D 11 GPU found";
        if (ContainsAny(error, "887A0005", "887A0006", "887A0007", "DEVICE_REMOVED", "DEVICE_HUNG", "DEVICE_RESET"))
            return "graphics driver was reset or unavailable";
        if (error.Contains("timed out", StringComparison.OrdinalIgnoreCase))
            return "graphics driver did not respond in time";
        if (error.Contains("non-windows", StringComparison.OrdinalIgnoreCase))
            return "Direct3D 11 is only available on Windows";

        return "Direct3D 11 hardware device unavailable";
    }

    private static bool ContainsAny(string text, params string[] needles)
    {
        foreach (var needle in needles)
        {
            if (text.Contains(needle, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    private static string FormatTimeout(TimeSpan timeout)
        => timeout.TotalSeconds >= 1 && Math.Abs(timeout.TotalSeconds - Math.Round(timeout.TotalSeconds)) < 0.01
            ? $"{(int)Math.Round(timeout.TotalSeconds)}s"
            : $"{(int)Math.Ceiling(timeout.TotalMilliseconds)}ms";

    [GeneratedRegex(@"0x[0-9A-Fa-f]{4,}", RegexOptions.CultureInvariant)]
    private static partial Regex HexCodeRegex();

    private static List<string> CollectEncoders()
    {
        var names = new[]
        {
            "libx264", "libopenh264", "h264_nvenc", "h264_qsv", "h264_amf",
            "libx265", "hevc_nvenc", "hevc_qsv", "hevc_amf", "prores_ks", "prores",
        };
        return names.Where(FfmpegEncoderCapabilities.IsEncoderAvailable).ToList();
    }
}

/// <summary>How export/preview should choose between software and hardware paths.</summary>
public enum HardwareAccelerationMode
{
    /// <summary>CPU effects + software-first encoders (default, deterministic).</summary>
    Software,

    /// <summary>Use D3D11 color effects when available; fall back to CPU. Prefer NVENC when present.</summary>
    PreferHardware,

    /// <summary>Require hardware where possible; still fall back to CPU for unsupported effect types.</summary>
    ForceHardwareWhereAvailable,
}
