namespace Temno.Core.Updates;

/// <summary>
/// Where a feed's <c>appInstallerUrl</c> points, and the PowerShell that installs a local file.
/// Only an <c>.msix</c> becomes an install: over https from an online feed, or a local file from a local feed.
/// Remote URLs are downloaded first. Empty, http, network-share and non-package URLs never become an install.
/// </summary>
public sealed class UpdateInstallPlan
{
    public required Uri Source { get; init; }
    public string? LocalPath { get; init; }

    public bool IsLocalFile => LocalPath is not null;

    public static bool TryCreate(UpdateCheckResult result, out UpdateInstallPlan? plan, out string? error)
        => TryCreate(result.AppInstallerUrl, result.FeedIsLocal, out plan, out error);

    public static bool TryCreate(string? url, bool feedIsLocal, out UpdateInstallPlan? plan, out string? error)
    {
        plan = null;
        error = null;
        if (string.IsNullOrWhiteSpace(url))
        {
            error = UpdateChannelCopy.NoPackageUrl;
            return false;
        }

        var trimmed = url.Trim();
        if (UpdateChecker.IsNetworkPath(trimmed))
        {
            error = UpdateChannelCopy.NetworkShare;
            return false;
        }

        Uri source;
        string? local = null;
        string extensionSource;

        if (UpdateChecker.TryResolveLocalFeedPath(trimmed, out var localPath))
        {
            if (!feedIsLocal)
            {
                error = UpdateChannelCopy.OnlineFeedLocalPackage;
                return false;
            }

            try
            {
                local = Path.GetFullPath(localPath);
                source = new Uri(local);
            }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException or UriFormatException)
            {
                error = "Could not install the update: the package path is not a usable file path.";
                return false;
            }
            extensionSource = local;
        }
        else if (Uri.TryCreate(trimmed, UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttps)
        {
            source = uri;
            extensionSource = Uri.UnescapeDataString(uri.AbsolutePath);
        }
        else if (Uri.TryCreate(trimmed, UriKind.Absolute, out var http) && http.Scheme == Uri.UriSchemeHttp)
        {
            error = UpdateChannelCopy.HttpsOnly;
            return false;
        }
        else
        {
            error = "Could not install the update: the package must be an https address or a local file.";
            return false;
        }

        if (!Path.GetExtension(extensionSource).Equals(".msix", StringComparison.OrdinalIgnoreCase))
        {
            error = UpdateChannelCopy.MsixOnly;
            return false;
        }

        plan = new UpdateInstallPlan
        {
            Source = source,
            LocalPath = local,
        };
        return true;
    }

    /// <summary>The environment variable the install statement reads the package path from.</summary>
    public const string PackagePathVariable = "TEMNO_UPDATE_PACKAGE";

    /// <summary>The environment variable carrying the packaged app's AUMID (<c>PackageFamilyName!AppId</c>) to reopen.</summary>
    public const string AppUserModelIdVariable = "TEMNO_UPDATE_AUMID";

    /// <summary>The environment variable carrying the updating app's PID so relaunch waits for clean exit.</summary>
    public const string ParentProcessIdVariable = "TEMNO_UPDATE_PARENT_PID";

    /// <summary>Set to <c>1</c> when the updater should delete a downloaded package after installation completes.</summary>
    public const string DeletePackageVariable = "TEMNO_UPDATE_DELETE_PACKAGE";

    /// <summary>
    /// One <c>Add-AppxPackage</c> statement. The path is never part of the script: PowerShell reads it from
    /// <see cref="PackagePathVariable"/>, so no character in a file name can end a quoted string. PowerShell also
    /// treats the curly quotes U+2018 to U+201B as quotes, and WP-356's review ended a quoted path with one.
    /// </summary>
    public static string PowerShell(bool forceApplicationShutdown)
    {
        var statement = "Add-AppxPackage -Path $env:" + PackagePathVariable;
        if (forceApplicationShutdown)
            statement += " -ForceApplicationShutdown";
        return statement;
    }

    /// <summary>
    /// True when <paramref name="appUserModelId"/> has the exact packaged form
    /// <c>&lt;PackageName&gt;_&lt;PublisherId&gt;!&lt;AppId&gt;</c> with safe ASCII characters only.
    /// </summary>
    public static bool IsValidAppUserModelId(string? appUserModelId)
    {
        if (string.IsNullOrWhiteSpace(appUserModelId))
            return false;

        var bang = appUserModelId.IndexOf('!');
        if (bang <= 0 || bang != appUserModelId.LastIndexOf('!') || bang == appUserModelId.Length - 1)
            return false;

        var family = appUserModelId.AsSpan(0, bang);
        var appId = appUserModelId.AsSpan(bang + 1);

        var underscore = family.LastIndexOf('_');
        if (underscore <= 0 || underscore == family.Length - 1)
            return false;

        var packageName = family[..underscore];
        var publisherId = family[(underscore + 1)..];

        return IsAsciiPackageName(packageName)
            && IsAsciiAlphaNumeric(publisherId)
            && IsAsciiAppId(appId);
    }

    /// <summary>
    /// Builds the full Windows PowerShell script that installs the verified <c>.msix</c>, optionally deletes a
    /// downloaded package file, waits for the old app process to finish exiting, and reopens the installed app.
    /// Every dynamic value is read from environment variables rather than interpolated into script text.
    /// </summary>
    public static string BuildInstallScript(bool forceApplicationShutdown, bool relaunchAfterInstall)
    {
        var statement = PowerShell(forceApplicationShutdown);
        var script =
            "$ProgressPreference = 'SilentlyContinue'\r\n" +
            "$ErrorActionPreference = 'Stop'\r\n" +
            "$ps = $null\r\n" +
            "try {\r\n" +
            "    $ps = [PowerShell]::Create()\r\n" +
            "    [void]$ps.AddScript('$ProgressPreference = ''Continue''; $ErrorActionPreference = ''Stop''; " + statement + "')\r\n" +
            "    $ar = $ps.BeginInvoke()\r\n" +
            "    $seen = 0\r\n" +
            "    $lastPct = -1\r\n" +
            "    while ($true) {\r\n" +
            "        $done = $ar.AsyncWaitHandle.WaitOne(100)\r\n" +
            "        while ($seen -lt $ps.Streams.Progress.Count) {\r\n" +
            "            try { $rec = $ps.Streams.Progress[$seen] } catch { break }\r\n" +
            "            $seen++\r\n" +
            "            if ($null -ne $rec -and $rec.PercentComplete -ge 0 -and $rec.PercentComplete -le 100 -and (-not ($rec.StatusDescription -match 'Error')) -and $rec.PercentComplete -ne $lastPct) {\r\n" +
            "                $lastPct = $rec.PercentComplete\r\n" +
            "                try { [Console]::Out.WriteLine('" + UpdateInstallProgress.InstallerProgressPrefix + "' + $lastPct); [Console]::Out.Flush() } catch { }\r\n" +
            "            }\r\n" +
            "        }\r\n" +
            "        if ($done) { break }\r\n" +
            "    }\r\n" +
            "    [void]$ps.EndInvoke($ar)\r\n" +
            "    if ($ps.HadErrors -and $ps.Streams.Error.Count -gt 0) {\r\n" +
            "        throw $ps.Streams.Error[0].Exception\r\n" +
            "    }\r\n" +
            "} catch {\r\n" +
            "    $ex = if ($ps -and $ps.Streams.Error.Count -gt 0 -and $ps.Streams.Error[0].Exception) {\r\n" +
            "        $ps.Streams.Error[0].Exception\r\n" +
            "    } elseif ($_.Exception.InnerException) {\r\n" +
            "        $_.Exception.InnerException\r\n" +
            "    } else {\r\n" +
            "        $_.Exception\r\n" +
            "    }\r\n" +
            "    if ($ex -is [System.Management.Automation.ActionPreferenceStopException] -and $ex.ErrorRecord -and $ex.ErrorRecord.Exception) {\r\n" +
            "        $ex = $ex.ErrorRecord.Exception\r\n" +
            "    }\r\n" +
            "    try { [Console]::Out.WriteLine('FAILED: ' + $ex.Message); [Console]::Out.Flush() } catch { }\r\n" +
            "    exit 1\r\n" +
            "} finally {\r\n" +
            "    if ($ps) { $ps.Dispose() }\r\n" +
            "}\r\n" +
            "try { [Console]::Out.WriteLine('INSTALLED'); [Console]::Out.Flush() } catch { }\r\n";

        if (relaunchAfterInstall)
        {
            script +=
                "$aumid = $env:" + AppUserModelIdVariable + "\r\n" +
                "if ($aumid -and $aumid -match '^[A-Za-z0-9.\\-]+_[A-Za-z0-9]+![A-Za-z0-9._\\-]+$') {\r\n" +
                "    $parentPid = 0\r\n" +
                "    if ([int]::TryParse($env:" + ParentProcessIdVariable + ", [ref]$parentPid) -and $parentPid -gt 0) {\r\n" +
                "        try {\r\n" +
                "            $parent = Get-Process -Id $parentPid -ErrorAction SilentlyContinue\r\n" +
                "            if ($parent -and $parent.ProcessName -ieq 'Temno.App') { [void]$parent.WaitForExit(15000) }\r\n" +
                "        } catch { }\r\n" +
                "    }\r\n" +
                "    $parentStillRunning = $false\r\n" +
                "    if ($parentPid -gt 0) {\r\n" +
                "        try {\r\n" +
                "            $parent = Get-Process -Id $parentPid -ErrorAction SilentlyContinue\r\n" +
                "            $parentStillRunning = $null -ne $parent -and $parent.ProcessName -ieq 'Temno.App'\r\n" +
                "        } catch { }\r\n" +
                "    }\r\n" +
                "    if (-not $parentStillRunning) {\r\n" +
                "        $family = ($aumid -split '!', 2)[0]\r\n" +
                "        $sep = $family.LastIndexOf('_')\r\n" +
                "        $pkgName = if ($sep -gt 0) { $family.Substring(0, $sep) } else { $null }\r\n" +
                "        $installDir = $null\r\n" +
                "        try {\r\n" +
                "            $pkg = if ($pkgName) {\r\n" +
                "                Get-AppxPackage -Name $pkgName | Where-Object { $_.PackageFamilyName -ceq $family } | Select-Object -First 1\r\n" +
                "            } else {\r\n" +
                "                Get-AppxPackage | Where-Object { $_.PackageFamilyName -ceq $family } | Select-Object -First 1\r\n" +
                "            }\r\n" +
                "            if ($pkg) { $installDir = $pkg.InstallLocation }\r\n" +
                "        } catch { }\r\n" +
                "        $explorer = Join-Path $env:SystemRoot 'explorer.exe'\r\n" +
                "        $target = 'shell:AppsFolder\\' + $aumid\r\n" +
                "        for ($attempt = 0; $attempt -lt 2; $attempt++) {\r\n" +
                "            try { Start-Process -FilePath $explorer -ArgumentList $target } catch { }\r\n" +
                "            if (-not $installDir) { break }\r\n" +
                "            $prefix = $installDir.TrimEnd('\\') + '\\'\r\n" +
                "            $started = $false\r\n" +
                "            for ($poll = 0; $poll -lt 32; $poll++) {\r\n" +
                "                Start-Sleep -Milliseconds 250\r\n" +
                "                try {\r\n" +
                "                    foreach ($proc in @(Get-Process -Name 'Temno.App' -ErrorAction SilentlyContinue)) {\r\n" +
                "                        try {\r\n" +
                "                            if ($proc.Id -ne $parentPid -and $proc.Path -and $proc.Path.StartsWith($prefix, [StringComparison]::OrdinalIgnoreCase)) {\r\n" +
                "                                $started = $true\r\n" +
                "                                break\r\n" +
                "                            }\r\n" +
                "                        } catch { }\r\n" +
                "                    }\r\n" +
                "                } catch { }\r\n" +
                "                if ($started) { break }\r\n" +
                "            }\r\n" +
                "            if ($started) { break }\r\n" +
                "        }\r\n" +
                "    }\r\n" +
                "}\r\n";
        }

        script +=
            "if ($env:" + DeletePackageVariable + " -eq '1' -and $env:" + PackagePathVariable + ") {\r\n" +
            "    for ($i = 0; $i -lt 10; $i++) {\r\n" +
            "        try {\r\n" +
            "            if (Test-Path -LiteralPath $env:" + PackagePathVariable + ") {\r\n" +
            "                Remove-Item -LiteralPath $env:" + PackagePathVariable + " -Force -ErrorAction Stop\r\n" +
            "            }\r\n" +
            "            break\r\n" +
            "        } catch {\r\n" +
            "            Start-Sleep -Milliseconds 300\r\n" +
            "        }\r\n" +
            "    }\r\n" +
            "}\r\n";

        return script;
    }

    /// <summary>
    /// Builds a sorted, double-NUL-terminated UTF-16 environment block suitable for Win32
    /// <c>CreateProcessW</c> with <c>CREATE_UNICODE_ENVIRONMENT</c>.
    /// </summary>
    public static string BuildEnvironmentBlock(
        IReadOnlyDictionary<string, string?> baseEnvironment,
        IReadOnlyDictionary<string, string?> overrides)
    {
        ArgumentNullException.ThrowIfNull(baseEnvironment);
        ArgumentNullException.ThrowIfNull(overrides);

        var merged = new SortedDictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (key, value) in baseEnvironment)
        {
            if (IsValidEnvironmentEntry(key, value))
                merged[key] = value!;
        }

        foreach (var (key, value) in overrides)
        {
            if (string.IsNullOrEmpty(key) || key.IndexOf('\0') >= 0)
                throw new ArgumentException("Environment variable name is invalid.", nameof(overrides));
            if (value is null)
            {
                merged.Remove(key);
                continue;
            }
            if (value.IndexOf('\0') >= 0)
                throw new ArgumentException("Environment variable value cannot contain NUL characters.", nameof(overrides));
            if (key.IndexOf('=') > 0 || key == "=")
                throw new ArgumentException("Environment variable name cannot contain '='.", nameof(overrides));
            merged[key] = value;
        }

        var builder = new System.Text.StringBuilder();
        foreach (var (key, value) in merged)
        {
            builder.Append(key);
            builder.Append('=');
            builder.Append(value);
            builder.Append('\0');
        }
        if (builder.Length == 0)
            builder.Append('\0');
        builder.Append('\0');
        return builder.ToString();
    }

    private static bool IsValidEnvironmentEntry(string key, string? value)
        => !string.IsNullOrEmpty(key)
           && value is not null
           && key.IndexOf('\0') < 0
           && value.IndexOf('\0') < 0
           && (key.IndexOf('=') < 0 || (key[0] == '=' && key.Length > 1 && key.IndexOf('=', 1) < 0));

    private static bool IsAsciiPackageName(ReadOnlySpan<char> value)
    {
        if (value.IsEmpty)
            return false;
        foreach (var c in value)
        {
            if (!IsAsciiLetterOrDigit(c) && c is not ('.' or '-'))
                return false;
        }
        return true;
    }

    private static bool IsAsciiAlphaNumeric(ReadOnlySpan<char> value)
    {
        if (value.IsEmpty)
            return false;
        foreach (var c in value)
        {
            if (!IsAsciiLetterOrDigit(c))
                return false;
        }
        return true;
    }

    private static bool IsAsciiAppId(ReadOnlySpan<char> value)
    {
        if (value.IsEmpty)
            return false;
        foreach (var c in value)
        {
            if (!IsAsciiLetterOrDigit(c) && c is not ('.' or '-' or '_'))
                return false;
        }
        return true;
    }

    private static bool IsAsciiLetterOrDigit(char c)
        => (c >= 'A' && c <= 'Z') || (c >= 'a' && c <= 'z') || (c >= '0' && c <= '9');
}
