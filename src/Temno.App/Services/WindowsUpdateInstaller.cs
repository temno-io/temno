using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using Temno.Core.Account;
using Temno.Core.Updates;
using Temno.Environments;

namespace Temno.App.Services;

public sealed record UpdateInstallOutcome(bool Installed, string Message, bool RelaunchScheduled = false);

/// <summary>
/// Checks a package against the installed app (WP-356), then asks Windows to install it. Nothing reaches
/// <c>Add-AppxPackage</c> without passing <see cref="UpdatePackageSignature.Verify"/>. A build from source installs nothing
/// (WP-402): it is told to merge the release instead, so it never meets the wrong-publisher refusal.
/// The installer PowerShell runs outside this MSIX package's runtime identity (<see cref="BreakawayProcess"/>), so
/// <c>Add-AppxPackage -ForceApplicationShutdown</c> closes Temno without terminating the helper that reopens the
/// updated app once installation finishes.
/// </summary>
public static class WindowsUpdateInstaller
{
    private const int ErrorSuccess = 0;
    private const int ErrorInsufficientBuffer = 122;

    public static async Task<UpdateInstallOutcome> InstallAsync(
        string packagePath,
        string? feedVersion,
        IProgress<UpdateInstallProgress>? progress = null,
        CancellationToken cancellationToken = default,
        bool deletePackageAfterInstall = false,
        bool packageWasDownloaded = false)
    {
        if (!BuildProvenance.Current.IsOfficial)
            return new UpdateInstallOutcome(false, UpdateChannelCopy.SourceBuildRelease(feedVersion));

        if (string.IsNullOrWhiteSpace(packagePath) || !File.Exists(packagePath))
            return new UpdateInstallOutcome(false, "The update package file was not found.");

        // No surface offers an install to a copy that runs from a folder (WP-451); this is the backstop.
        var expected = InstalledIdentity();
        if (expected is null || RegisteredFromFolder())
            return new UpdateInstallOutcome(false, UpdateChannelCopy.FolderBuildRelease(feedVersion));

        progress?.Report(UpdateInstallProgress.Verifying(packageWasDownloaded));
        // Windows' signature check hashes the whole package, hundreds of megabytes, so it runs off the UI thread.
        var check = await Task.Run(
            () => UpdatePackageSignature.Verify(packagePath, expected, feedVersion),
            cancellationToken).ConfigureAwait(false);
        if (!check.Accepted)
        {
            return new UpdateInstallOutcome(
                false,
                UpdateChannelCopy.Refused(check.Refusal, HostedEndpoints.BuildEnvironment, check.Detail));
        }

        var aumid = InstalledAppUserModelId();
        var relaunch = aumid is not null;
        progress?.Report(UpdateInstallProgress.Installing(
            packageWasDownloaded,
            windowsPercent: null,
            relaunchScheduled: relaunch));
        var command = UpdateInstallPlan.BuildInstallScript(
            forceApplicationShutdown: true,
            relaunchAfterInstall: relaunch);
        var encoded = Convert.ToBase64String(Encoding.Unicode.GetBytes(command));
        var powershell = Path.Combine(
            Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe");

        // Data, never script text: see UpdateInstallPlan.BuildInstallScript.
        var envOverrides = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase)
        {
            [UpdateInstallPlan.PackagePathVariable] = packagePath,
            [UpdateInstallPlan.AppUserModelIdVariable] = aumid,
            [UpdateInstallPlan.ParentProcessIdVariable] = Environment.ProcessId.ToString(CultureInfo.InvariantCulture),
            [UpdateInstallPlan.DeletePackageVariable] = deletePackageAfterInstall ? "1" : "0",
        };

        using var process = BreakawayProcess.Start(
            powershell,
            "-NoProfile -NonInteractive -EncodedCommand " + encoded,
            Environment.SystemDirectory,
            envOverrides);

        var stdoutLines = new List<string>();
        var installedSignaled = false;
        var stderrTask = process.StandardError.ReadToEndAsync(cancellationToken);

        while (true)
        {
            var line = await process.StandardOutput.ReadLineAsync(cancellationToken).ConfigureAwait(false);
            if (line is null)
                break;
            if (UpdateInstallProgress.TryParseInstallerProgress(line, out var installPercent))
            {
                progress?.Report(UpdateInstallProgress.Installing(
                    packageWasDownloaded,
                    windowsPercent: installPercent,
                    relaunchScheduled: relaunch));
                continue;
            }
            stdoutLines.Add(line);
            if (string.Equals(line.Trim(), "INSTALLED", StringComparison.Ordinal))
            {
                installedSignaled = true;
                if (relaunch)
                    progress?.Report(UpdateInstallProgress.Restarting());
                break;
            }
        }

        if (installedSignaled)
        {
            // Disposing process closes the stderr pipe; observe any resulting exception so it never reaches CrashLog.
            _ = stderrTask.ContinueWith(static t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted);
            var version = string.IsNullOrWhiteSpace(feedVersion) ? "the update" : feedVersion.Trim();
            return new UpdateInstallOutcome(true, "Installed " + version + ".", RelaunchScheduled: relaunch);
        }

        await Task.WhenAll(stderrTask, process.WaitForExitAsync(cancellationToken)).ConfigureAwait(false);
        var exitCode = process.GetExitCode();
        var stdout = string.Join(Environment.NewLine, stdoutLines).Trim();
        var stderr = (await stderrTask.ConfigureAwait(false)).Trim();
        if (exitCode == 0 && stdout.Contains("INSTALLED", StringComparison.Ordinal))
        {
            if (relaunch)
                progress?.Report(UpdateInstallProgress.Restarting());
            var version = string.IsNullOrWhiteSpace(feedVersion) ? "the update" : feedVersion.Trim();
            return new UpdateInstallOutcome(true, "Installed " + version + ".", RelaunchScheduled: relaunch);
        }

        var detail = stdout.StartsWith("FAILED:", StringComparison.Ordinal)
            ? stdout["FAILED:".Length..].Trim()
            : FirstDetail(stderr, stdout);
        if (string.IsNullOrWhiteSpace(detail) || detail.Contains("CLIXML", StringComparison.Ordinal))
            detail = "Windows did not install the package (exit " + exitCode + ").";
        if (LooksLikeTrustFailure(detail))
        {
            var honesty = UpdateChannelCopy.SideloadHonestyFor(HostedEndpoints.BuildEnvironment);
            if (honesty.Length > 0)
                detail += "\n" + honesty;
        }
        return new UpdateInstallOutcome(false, UpdateChannelCopy.InstallFailedFor(HostedEndpoints.BuildEnvironment, detail));
    }

    /// <summary>
    /// The running packaged app's Application User Model ID (<c>PackageFamilyName!AppId</c>), used to reopen the
    /// updated app after <c>Add-AppxPackage</c> finishes. Null outside a package or if invalid.
    /// </summary>
    public static string? InstalledAppUserModelId()
    {
        uint length = 0;
        var rc = GetCurrentApplicationUserModelId(ref length, null);
        if (rc == ErrorInsufficientBuffer && length > 1)
        {
            var buffer = new char[length];
            rc = GetCurrentApplicationUserModelId(ref length, buffer);
            if (rc == ErrorSuccess && length > 1)
            {
                var aumid = new string(buffer, 0, (int)length - 1).TrimEnd('\0');
                if (UpdateInstallPlan.IsValidAppUserModelId(aumid))
                    return aumid;
            }
        }

        try
        {
            var family = Windows.ApplicationModel.Package.Current.Id.FamilyName;
            if (!string.IsNullOrWhiteSpace(family))
            {
                var fallback = family + "!App";
                if (UpdateInstallPlan.IsValidAppUserModelId(fallback))
                    return fallback;
            }
        }
        catch (InvalidOperationException)
        {
            // No package identity in an unpackaged build.
        }

        return null;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetCurrentApplicationUserModelId(
        ref uint applicationUserModelIdLength,
        [Out] char[]? applicationUserModelId);

    /// <summary>
    /// The running package as Windows records it: an update must be this app, from this publisher, and newer.
    /// Null when this copy has no package identity (a build folder), which cannot take an update.
    /// </summary>
    public static UpdateExpectation? InstalledIdentity()
    {
        try
        {
            var id = Windows.ApplicationModel.Package.Current.Id;
            var version = id.Version;
            if (string.IsNullOrEmpty(id.Name) || string.IsNullOrEmpty(id.Publisher))
                return null;
            return new UpdateExpectation(
                id.Name,
                id.Publisher,
                new Version(version.Major, version.Minor, version.Build, version.Revision));
        }
        catch (InvalidOperationException)
        {
            return null;
        }
    }

    /// <summary>
    /// True when Windows installed this copy from a package, the only kind a release's package can replace. False for a
    /// build folder, which is what the zip from the release page is, and for a copy registered from a folder (WP-451).
    /// </summary>
    public static bool InstalledFromPackage()
        => InstalledIdentity() is not null && !RegisteredFromFolder();

    /// <summary>
    /// A copy Windows registered from a folder (Developer Mode), as scripts/install-app.ps1 installs Temno and
    /// Temno-Dev. A package installed over it would replace that registration, and install-app.ps1 refuses to touch
    /// an app installed another way, so the folder's own script updates it (WP-375).
    /// </summary>
    private static bool RegisteredFromFolder()
    {
        try
        {
            return Windows.ApplicationModel.Package.Current.IsDevelopmentMode;
        }
        catch (InvalidOperationException)
        {
            return false;
        }
    }

    private static string FirstDetail(string stderr, string stdout)
    {
        var detail = string.IsNullOrWhiteSpace(stderr) ? stdout : stderr;
        detail = detail.Trim();
        return detail.Length <= 600 ? detail : detail[..600] + "…";
    }

    private static bool LooksLikeTrustFailure(string text)
        => text.Contains("certificate", StringComparison.OrdinalIgnoreCase)
           || text.Contains("0x800B0109", StringComparison.OrdinalIgnoreCase)
           || text.Contains("not trusted", StringComparison.OrdinalIgnoreCase)
           || text.Contains("SmartScreen", StringComparison.OrdinalIgnoreCase);
}
