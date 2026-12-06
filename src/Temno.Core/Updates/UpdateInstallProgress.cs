using System.Globalization;

namespace Temno.Core.Updates;

/// <summary>The active stage of an in-app Temno update installation.</summary>
public enum UpdateInstallStage
{
    Checking,
    Downloading,
    Verifying,
    Installing,
    Restarting,
}

/// <summary>
/// Structured progress reported during an in-app update download, package check, and Windows installation.
/// Pure data and formatting so both the install dialog and Settings → Updates stay consistent and testable.
/// </summary>
public sealed record UpdateInstallProgress
{
    public const string InstallerProgressPrefix = "PROGRESS:";

    public required UpdateInstallStage Stage { get; init; }

    /// <summary>Primary stage heading shown above the loading bar.</summary>
    public required string Label { get; init; }

    /// <summary>Secondary step or byte-count detail shown below the loading bar.</summary>
    public string Detail { get; init; } = "";

    /// <summary>Progress fraction in [0, 1] for the active stage, or null when indeterminate.</summary>
    public double? Fraction { get; init; }

    public long? BytesReceived { get; init; }

    public long? TotalBytes { get; init; }

    public bool IsIndeterminate => Fraction is null;

    /// <summary>Rounded whole percentage in [0, 100], or null when indeterminate.</summary>
    public int? Percent => Fraction is double value
        ? (int)Math.Round(Math.Clamp(value, 0.0, 1.0) * 100.0, MidpointRounding.AwayFromZero)
        : null;

    public static UpdateInstallProgress Checking()
        => new()
        {
            Stage = UpdateInstallStage.Checking,
            Label = "Checking for updates…",
        };

    public static UpdateInstallProgress Initial(bool isLocalFile)
        => isLocalFile ? Verifying(downloaded: false) : Downloading(0, null);

    public static UpdateInstallProgress Downloading(long bytesReceived, long? totalBytes)
    {
        var received = Math.Max(0L, bytesReceived);
        if (totalBytes is > 0 && received <= totalBytes.Value)
        {
            var total = totalBytes.Value;
            return new UpdateInstallProgress
            {
                Stage = UpdateInstallStage.Downloading,
                Label = "Downloading update…",
                Detail = $"Step 1 of 3 · {FormatByteSize(received)} of {FormatByteSize(total)}",
                Fraction = Math.Clamp((double)received / total, 0.0, 1.0),
                BytesReceived = received,
                TotalBytes = total,
            };
        }

        return new UpdateInstallProgress
        {
            Stage = UpdateInstallStage.Downloading,
            Label = "Downloading update…",
            Detail = received > 0
                ? $"Step 1 of 3 · {FormatByteSize(received)} downloaded"
                : "Step 1 of 3 · Starting download",
            Fraction = null,
            BytesReceived = received,
            TotalBytes = null,
        };
    }

    public static UpdateInstallProgress Verifying(bool downloaded)
        => new()
        {
            Stage = UpdateInstallStage.Verifying,
            Label = "Verifying update…",
            Detail = downloaded
                ? "Step 2 of 3 · Checking the update package"
                : "Step 1 of 2 · Checking the update package",
            Fraction = null,
        };

    public static UpdateInstallProgress Installing(
        bool downloaded,
        int? windowsPercent = null,
        bool relaunchScheduled = false)
    {
        var step = downloaded ? "Step 3 of 3" : "Step 2 of 2";
        var hint = relaunchScheduled ? "Temno will reopen automatically" : "Applying the update";
        double? fraction = windowsPercent is int pct
            ? Math.Clamp(pct, 0, 100) / 100.0
            : null;
        return new UpdateInstallProgress
        {
            Stage = UpdateInstallStage.Installing,
            Label = "Installing update…",
            Detail = $"{step} · {hint}",
            Fraction = fraction,
        };
    }

    public static UpdateInstallProgress Restarting()
        => new()
        {
            Stage = UpdateInstallStage.Restarting,
            Label = "Restarting Temno…",
            Detail = "Opening the updated version",
            Fraction = 1.0,
        };

    /// <summary>
    /// Parses a <c>PROGRESS:&lt;0..100&gt;</c> line emitted on stdout by the breakaway install script.
    /// </summary>
    public static bool TryParseInstallerProgress(string? line, out int percent)
    {
        percent = 0;
        if (string.IsNullOrWhiteSpace(line))
            return false;
        var span = line.AsSpan().Trim();
        if (!span.StartsWith(InstallerProgressPrefix, StringComparison.Ordinal))
            return false;
        var rest = span[InstallerProgressPrefix.Length..].Trim();
        if (!int.TryParse(rest, NumberStyles.None, CultureInfo.InvariantCulture, out var parsed)
            || parsed is < 0 or > 100)
        {
            return false;
        }

        percent = parsed;
        return true;
    }

    public static string FormatByteSize(long bytes)
    {
        var value = Math.Max(0L, bytes);
        if (value < 1024L)
            return string.Create(CultureInfo.InvariantCulture, $"{value} B");
        if (value < 1024L * 1024L)
            return string.Create(CultureInfo.InvariantCulture, $"{value / 1024.0:0.#} KB");
        if (value < 1024L * 1024L * 1024L)
            return string.Create(CultureInfo.InvariantCulture, $"{value / (1024.0 * 1024.0):0.0} MB");
        return string.Create(CultureInfo.InvariantCulture, $"{value / (1024.0 * 1024.0 * 1024.0):0.00} GB");
    }
}
