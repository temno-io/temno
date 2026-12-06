using System.IO.Compression;
using System.Net;
using System.Net.Http;
using System.Text;
using Temno.Core.Updates;
using Temno.Environments;
using Xunit;

namespace Temno.Core.Tests;

public sealed class UpdateInstallTests
{
    [Fact]
    public void EmptyUrl_IsNotAnInstall()
    {
        Assert.False(UpdateInstallPlan.TryCreate("  ", feedIsLocal: false, out var plan, out var error));
        Assert.Null(plan);
        Assert.Equal(UpdateChannelCopy.NoPackageUrl, error);
    }

    [Fact]
    public void HttpsMsix_IsARemotePackage()
    {
        Assert.True(UpdateInstallPlan.TryCreate(
            "https://example.test/temno/Temno.App.msix?sig=1",
            feedIsLocal: false,
            out var plan,
            out var error));
        Assert.Null(error);
        Assert.NotNull(plan);
        Assert.False(plan!.IsLocalFile);
        Assert.Null(plan.LocalPath);
    }

    [Theory]
    [InlineData("https://example.test/Temno.App.appinstaller")]
    [InlineData("https://example.test/Temno.App.msixbundle")]
    public void AppInstaller_AndBundle_AreRefused(string url)
    {
        Assert.False(UpdateInstallPlan.TryCreate(url, feedIsLocal: false, out var plan, out var error));
        Assert.Null(plan);
        Assert.Equal(UpdateChannelCopy.MsixOnly, error);
    }

    [Theory]
    [InlineData("http://example.test/Temno.App.msix")]
    [InlineData("HTTP://example.test/Temno.App.msix")]
    public void HttpPackage_IsRefused(string url)
    {
        Assert.False(UpdateInstallPlan.TryCreate(url, feedIsLocal: true, out var plan, out var error));
        Assert.Null(plan);
        Assert.Equal(UpdateChannelCopy.HttpsOnly, error);
    }

    [Fact]
    public void RootedPath_FromALocalFeed_IsALocalPackage()
    {
        var path = Path.Combine(Path.GetTempPath(), "Temno.App.msix");
        Assert.True(UpdateInstallPlan.TryCreate(path, feedIsLocal: true, out var plan, out _));
        Assert.True(plan!.IsLocalFile);
        Assert.Equal(path, plan.LocalPath);
    }

    [Fact]
    public void RootedPath_FromAnOnlineFeed_IsRefused()
    {
        var path = Path.Combine(Path.GetTempPath(), "Temno.App.msix");
        Assert.False(UpdateInstallPlan.TryCreate(path, feedIsLocal: false, out var plan, out var error));
        Assert.Null(plan);
        Assert.Equal(UpdateChannelCopy.OnlineFeedLocalPackage, error);
        Assert.False(UpdateInstallPlan.TryCreate(new Uri(path).AbsoluteUri, feedIsLocal: false, out _, out error));
        Assert.Equal(UpdateChannelCopy.OnlineFeedLocalPackage, error);
    }

    [Theory]
    [InlineData(@"\\attacker.example\share\Temno.App.msix")]
    [InlineData("//attacker.example/share/Temno.App.msix")]
    [InlineData("file://attacker.example/share/Temno.App.msix")]
    [InlineData("file:///%2F%2Fattacker.example/share/Temno.App.msix")]
    [InlineData(@"\\?\C:\updates\Temno.App.msix")]
    public void NetworkShare_IsRefused_EvenFromALocalFeed(string url)
    {
        Assert.False(UpdateInstallPlan.TryCreate(url, feedIsLocal: true, out var plan, out var error));
        Assert.Null(plan);
        Assert.Equal(UpdateChannelCopy.NetworkShare, error);
    }

    [Fact]
    public void FileUri_IsDecodedOnce()
    {
        // Decoding twice turned %252F into a second slash, and so a share path (WP-356 review).
        Assert.True(UpdateInstallPlan.TryCreate(
            "file:///%252Fattacker.example/share/Temno.App.msix", feedIsLocal: true, out var odd, out _));
        Assert.Equal(Path.GetFullPath("/%2Fattacker.example/share/Temno.App.msix"), odd!.LocalPath);
        Assert.False(odd.LocalPath!.StartsWith(@"\\", StringComparison.Ordinal));

        var named = Path.Combine(Path.GetTempPath(), "Temno a%20b.msix");
        Assert.True(UpdateInstallPlan.TryCreate(new Uri(named).AbsoluteUri, feedIsLocal: true, out var plan, out _));
        Assert.Equal(named, plan!.LocalPath);
    }

    [Fact]
    public void InstallerFailure_InProduction_NamesNoCertificate()
    {
        const string windows = "Deployment failed: the certificate is not trusted (0x800B0109).";
        var production = UpdateChannelCopy.InstallFailedFor(TemnoEnvironment.Production, windows);
        Assert.Equal(UpdateChannelCopy.InstallFailed, production);
        foreach (var word in new[] { "sign", "certificate", "SmartScreen", "0x" })
            Assert.DoesNotContain(word, production, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("0x800B0109", UpdateChannelCopy.InstallFailedFor(TemnoEnvironment.Development, windows), StringComparison.Ordinal);
    }

    [Fact]
    public void Plan_FromACheckResult_UsesTheFeedsLocality()
    {
        var path = Path.Combine(Path.GetTempPath(), "Temno.App.msix");
        var local = new UpdateCheckResult { Kind = UpdateCheckKind.UpdateAvailable, AppInstallerUrl = path, FeedIsLocal = true };
        var online = new UpdateCheckResult { Kind = UpdateCheckKind.UpdateAvailable, AppInstallerUrl = path };
        Assert.True(UpdateInstallPlan.TryCreate(local, out _, out _));
        Assert.False(UpdateInstallPlan.TryCreate(online, out _, out _));
    }

    [Theory]
    [InlineData("https://example.test/notes.html")]
    [InlineData("javascript:alert(1)")]
    [InlineData("ftp://example.test/Temno.App.msix")]
    public void NonPackageUrl_IsRejected(string url)
    {
        Assert.False(UpdateInstallPlan.TryCreate(url, feedIsLocal: false, out var plan, out var error));
        Assert.Null(plan);
        Assert.False(string.IsNullOrWhiteSpace(error));
    }

    [Fact]
    public void PowerShell_ReadsThePathFromTheEnvironment_NeverFromTheScript()
    {
        Assert.Equal("Add-AppxPackage -Path $env:TEMNO_UPDATE_PACKAGE", UpdateInstallPlan.PowerShell(false));
        Assert.Equal(
            "Add-AppxPackage -Path $env:TEMNO_UPDATE_PACKAGE -ForceApplicationShutdown",
            UpdateInstallPlan.PowerShell(true));
    }

    [Theory]
    [InlineData("io.temno.windows_hgn91mm0339vp!App")]
    [InlineData("io.temno.windows.dev_frvrdnxhp5k0j!App")]
    [InlineData("Contoso.App-1_8wekyb3d8bbwe!App.Main_1")]
    public void AppUserModelId_AcceptsValidPackagedIds(string aumid)
    {
        Assert.True(UpdateInstallPlan.IsValidAppUserModelId(aumid));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("io.temno.windows_hgn91mm0339vp")]
    [InlineData("!App")]
    [InlineData("io.temno.windows_hgn91mm0339vp!")]
    [InlineData("io.temno.windows!App")]
    [InlineData("_hgn91mm0339vp!App")]
    [InlineData("io.temno.windows_!App")]
    [InlineData("io.temno.windows_hgn91mm0339vp!App!Extra")]
    [InlineData("io.temno.windows_hgn91mm0339vp!App; calc")]
    [InlineData("io.temno.windows_hgn91mm0339vp!App'$(calc)")]
    [InlineData("io.temno.windows_hgn91mm0339vp!App\u2019")]
    [InlineData("io.temno.windows_hgn91mm0339vp!App\\..\\cmd")]
    [InlineData("io.temno.windows_hgn91mm0339vp!App\n")]
    public void AppUserModelId_RejectsMalformedOrUnsafeValues(string? aumid)
    {
        Assert.False(UpdateInstallPlan.IsValidAppUserModelId(aumid));
    }

    [Fact]
    public void BuildInstallScript_ReadsAllDynamicValuesFromEnvironment_AndRelaunchesWhenRequested()
    {
        var withRelaunch = UpdateInstallPlan.BuildInstallScript(forceApplicationShutdown: true, relaunchAfterInstall: true);
        Assert.Contains("Add-AppxPackage -Path $env:TEMNO_UPDATE_PACKAGE -ForceApplicationShutdown", withRelaunch, StringComparison.Ordinal);
        Assert.Contains("$ps.Streams.Progress", withRelaunch, StringComparison.Ordinal);
        Assert.Contains(UpdateInstallProgress.InstallerProgressPrefix, withRelaunch, StringComparison.Ordinal);
        Assert.Contains("$env:TEMNO_UPDATE_AUMID", withRelaunch, StringComparison.Ordinal);
        Assert.Contains("$env:TEMNO_UPDATE_PARENT_PID", withRelaunch, StringComparison.Ordinal);
        Assert.Contains("$env:TEMNO_UPDATE_DELETE_PACKAGE", withRelaunch, StringComparison.Ordinal);
        Assert.Contains("shell:AppsFolder\\", withRelaunch, StringComparison.Ordinal);
        Assert.Contains("explorer.exe", withRelaunch, StringComparison.Ordinal);
        Assert.Contains("INSTALLED", withRelaunch, StringComparison.Ordinal);

        var withoutRelaunch = UpdateInstallPlan.BuildInstallScript(forceApplicationShutdown: true, relaunchAfterInstall: false);
        Assert.Contains("Add-AppxPackage -Path $env:TEMNO_UPDATE_PACKAGE -ForceApplicationShutdown", withoutRelaunch, StringComparison.Ordinal);
        Assert.DoesNotContain("shell:AppsFolder\\", withoutRelaunch, StringComparison.Ordinal);
        Assert.DoesNotContain("$env:TEMNO_UPDATE_AUMID", withoutRelaunch, StringComparison.Ordinal);
        Assert.Contains("$env:TEMNO_UPDATE_DELETE_PACKAGE", withoutRelaunch, StringComparison.Ordinal);
    }

    [Fact]
    public void BuildEnvironmentBlock_IsSortedDoubleNullTerminated_AndAppliesOverrides()
    {
        var baseEnv = new Dictionary<string, string?>
        {
            ["PATH"] = @"C:\Windows\System32",
            ["temno_update_aumid"] = "stale!App",
            ["KEEP"] = "yes",
        };
        var overrides = new Dictionary<string, string?>
        {
            [UpdateInstallPlan.PackagePathVariable] = @"C:\updates\pkg.msix",
            [UpdateInstallPlan.AppUserModelIdVariable] = null,
            ["ALPHA"] = "1",
        };

        var block = UpdateInstallPlan.BuildEnvironmentBlock(baseEnv, overrides);
        Assert.EndsWith("\0\0", block, StringComparison.Ordinal);

        var entries = block[..^2].Split('\0');
        Assert.Equal(
            new[]
            {
                "ALPHA=1",
                "KEEP=yes",
                @"PATH=C:\Windows\System32",
                @"TEMNO_UPDATE_PACKAGE=C:\updates\pkg.msix",
            },
            entries);
    }

    [Fact]
    public void BuildEnvironmentBlock_RejectsNulCharacters()
    {
        Assert.Throws<ArgumentException>(() => UpdateInstallPlan.BuildEnvironmentBlock(
            new Dictionary<string, string?>(),
            new Dictionary<string, string?> { ["BAD"] = "a\0b" }));
    }

    [Fact]
    public void Signature_RequiresTheAppxEntry()
    {
        var path = Path.Combine(Path.GetTempPath(), "temno-pkg-" + Guid.NewGuid().ToString("N") + ".msix");
        try
        {
            WriteZip(path, includeSignature: false);
            Assert.False(UpdatePackageSignature.HasAppxSignature(path));
            WriteZip(path, includeSignature: true);
            Assert.True(UpdatePackageSignature.HasAppxSignature(path));
        }
        finally
        {
            if (File.Exists(path))
                File.Delete(path);
        }
    }

    [Fact]
    public void HonestyCopy_NamesUnsignedSmartScreenAndNoPurchasedCertificate()
    {
        Assert.Contains("unsigned", UpdateChannelCopy.SideloadHonesty, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("SmartScreen", UpdateChannelCopy.SideloadHonesty, StringComparison.Ordinal);
        Assert.Contains("no purchased certificate", UpdateChannelCopy.SideloadHonesty, StringComparison.Ordinal);
        Assert.Contains("unsigned", UpdateChannelCopy.UnsignedBlocked, StringComparison.OrdinalIgnoreCase);
        // WP-375: development builds update from the development download host, so the copy no longer says there is no host.
        Assert.DoesNotContain("CDN", UpdateChannelCopy.SideloadHonesty, StringComparison.Ordinal);
        Assert.DoesNotContain("CDN", UpdateChannelCopy.UnsignedBlocked, StringComparison.Ordinal);
    }

    [Fact]
    public void ProductionHonesty_OmitsCertificateAndCdn()
    {
        var sideload = UpdateChannelCopy.SideloadHonestyFor(TemnoEnvironment.Production);
        var blocked = UpdateChannelCopy.UnsignedBlockedFor(TemnoEnvironment.Production);
        Assert.Equal("", sideload);
        Assert.DoesNotContain("SmartScreen", blocked, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("sign", blocked, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("certificate", blocked, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("CDN", blocked, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task LocalPackage_DoesNotCallHttp()
    {
        var path = Path.Combine(Path.GetTempPath(), "temno-pkg-" + Guid.NewGuid().ToString("N") + ".msix");
        var handler = new CountingHandler();
        try
        {
            await File.WriteAllBytesAsync(path, [1, 2, 3]);
            Assert.True(UpdateInstallPlan.TryCreate(path, feedIsLocal: true, out var plan, out _));
            var fetcher = new UpdatePackageFetcher(handler);
            var materialized = await fetcher.MaterializeAsync(plan!, Path.GetTempPath());
            Assert.Equal(path, materialized);
            Assert.Equal(0, handler.Calls);
        }
        finally
        {
            if (File.Exists(path))
                File.Delete(path);
        }
    }

    [Fact]
    public async Task RemotePackage_IsSaved()
    {
        var dir = Path.Combine(Path.GetTempPath(), "temno-upd-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var handler = new BodyHandler([9, 8, 7]);
        try
        {
            Assert.True(UpdateInstallPlan.TryCreate("https://example.test/Temno.App.msix", feedIsLocal: false, out var plan, out _));
            var fetcher = new UpdatePackageFetcher(handler);
            var materialized = await fetcher.MaterializeAsync(plan!, dir);
            Assert.Equal(new byte[] { 9, 8, 7 }, await File.ReadAllBytesAsync(materialized));
            Assert.Equal(1, handler.Calls);
        }
        finally
        {
            if (Directory.Exists(dir))
                Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public async Task RemotePackage_OverTheCap_LeavesNoFile()
    {
        var dir = Path.Combine(Path.GetTempPath(), "temno-upd-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            Assert.True(UpdateInstallPlan.TryCreate("https://example.test/Temno.App.msix", feedIsLocal: false, out var plan, out _));
            var fetcher = new UpdatePackageFetcher(new BodyHandler([1, 2, 3, 4, 5]), maxBytes: 4);
            var error = await Assert.ThrowsAsync<InvalidOperationException>(() => fetcher.MaterializeAsync(plan!, dir));
            Assert.Contains("4 GB", error.Message, StringComparison.Ordinal);
            Assert.Empty(Directory.GetFiles(dir));
        }
        finally
        {
            if (Directory.Exists(dir))
                Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public async Task RemotePackage_RedirectedToHttp_IsRefused_AndLeavesNoFile()
    {
        var dir = Path.Combine(Path.GetTempPath(), "temno-upd-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            Assert.True(UpdateInstallPlan.TryCreate("https://example.test/Temno.App.msix", feedIsLocal: false, out var plan, out _));
            var fetcher = new UpdatePackageFetcher(new BodyHandler([1, 2, 3], new Uri("http://example.test/Temno.App.msix")));
            var error = await Assert.ThrowsAsync<InvalidOperationException>(() => fetcher.MaterializeAsync(plan!, dir));
            Assert.Equal(UpdateChannelCopy.HttpsOnly, error.Message);
            Assert.Empty(Directory.GetFiles(dir));
        }
        finally
        {
            if (Directory.Exists(dir))
                Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public async Task RemotePackage_IsSavedUnderAnAppChosenName_NotTheUrls()
    {
        var dir = Path.Combine(Path.GetTempPath(), "temno-upd-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            // U+2019 and U+2018 are quotes to PowerShell; a URL may carry them in its file name.
            const string url = "https://example.test/Temno%E2%80%99%24(Write-Output%20x)%E2%80%98.msix";
            Assert.True(UpdateInstallPlan.TryCreate(url, feedIsLocal: false, out var plan, out _));
            var materialized = await new UpdatePackageFetcher(new BodyHandler([7])).MaterializeAsync(plan!, dir);
            Assert.Matches("^[0-9a-f]{32}\\.msix$", Path.GetFileName(materialized));
        }
        finally
        {
            if (Directory.Exists(dir))
                Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public async Task HttpPlan_IsNeverFetched()
    {
        var handler = new CountingHandler();
        var plan = new UpdateInstallPlan { Source = new Uri("http://example.test/Temno.App.msix") };
        var error = await Assert.ThrowsAsync<InvalidOperationException>(
            () => new UpdatePackageFetcher(handler).MaterializeAsync(plan, Path.GetTempPath()));
        Assert.Equal(UpdateChannelCopy.HttpsOnly, error.Message);
        Assert.Equal(0, handler.Calls);
    }

    [Fact]
    public void UpdateInstallProgress_StagesAndCopy_AreClearAndProductionSafe()
    {
        var samples = new[]
        {
            UpdateInstallProgress.Checking(),
            UpdateInstallProgress.Initial(isLocalFile: false),
            UpdateInstallProgress.Initial(isLocalFile: true),
            UpdateInstallProgress.Downloading(0, null),
            UpdateInstallProgress.Downloading(512, 1024),
            UpdateInstallProgress.Downloading(1500, 1024),
            UpdateInstallProgress.Downloading(2048, null),
            UpdateInstallProgress.Verifying(downloaded: true),
            UpdateInstallProgress.Verifying(downloaded: false),
            UpdateInstallProgress.Installing(downloaded: true, windowsPercent: null, relaunchScheduled: true),
            UpdateInstallProgress.Installing(downloaded: true, windowsPercent: 64, relaunchScheduled: true),
            UpdateInstallProgress.Installing(downloaded: false, windowsPercent: 140, relaunchScheduled: false),
            UpdateInstallProgress.Restarting(),
        };

        foreach (var sample in samples)
        {
            Assert.False(string.IsNullOrWhiteSpace(sample.Label));
            foreach (var forbidden in new[] { "sign", "certificate", "SmartScreen", "0x" })
            {
                Assert.DoesNotContain(forbidden, sample.Label, StringComparison.OrdinalIgnoreCase);
                Assert.DoesNotContain(forbidden, sample.Detail, StringComparison.OrdinalIgnoreCase);
            }
        }

        var half = UpdateInstallProgress.Downloading(512, 1024);
        Assert.False(half.IsIndeterminate);
        Assert.Equal(50, half.Percent);
        Assert.Contains("Step 1 of 3", half.Detail, StringComparison.Ordinal);
        Assert.Contains("512 B of 1 KB", half.Detail, StringComparison.Ordinal);

        // Oversized stream relative to a stale Content-Length falls back to indeterminate downloaded bytes.
        var overflow = UpdateInstallProgress.Downloading(1500, 1024);
        Assert.True(overflow.IsIndeterminate);
        Assert.Null(overflow.Percent);
        Assert.Contains("downloaded", overflow.Detail, StringComparison.Ordinal);

        var verifyingRemote = UpdateInstallProgress.Verifying(downloaded: true);
        Assert.True(verifyingRemote.IsIndeterminate);
        Assert.Contains("Step 2 of 3", verifyingRemote.Detail, StringComparison.Ordinal);

        var verifyingLocal = UpdateInstallProgress.Verifying(downloaded: false);
        Assert.Contains("Step 1 of 2", verifyingLocal.Detail, StringComparison.Ordinal);

        var installing = UpdateInstallProgress.Installing(downloaded: true, windowsPercent: 64, relaunchScheduled: true);
        Assert.False(installing.IsIndeterminate);
        Assert.Equal(64, installing.Percent);
        Assert.Contains("Step 3 of 3", installing.Detail, StringComparison.Ordinal);
        Assert.Contains("reopen", installing.Detail, StringComparison.OrdinalIgnoreCase);

        var clamped = UpdateInstallProgress.Installing(downloaded: false, windowsPercent: 140, relaunchScheduled: false);
        Assert.Equal(100, clamped.Percent);
        Assert.Contains("Step 2 of 2", clamped.Detail, StringComparison.Ordinal);

        var restarting = UpdateInstallProgress.Restarting();
        Assert.False(restarting.IsIndeterminate);
        Assert.Equal(100, restarting.Percent);
    }

    [Theory]
    [InlineData(0, "0 B")]
    [InlineData(-5, "0 B")]
    [InlineData(512, "512 B")]
    [InlineData(1024, "1 KB")]
    [InlineData(1536, "1.5 KB")]
    [InlineData(1024L * 1024 * 280, "280.0 MB")]
    [InlineData(1024L * 1024 * 1024 * 2, "2.00 GB")]
    public void FormatByteSize_FormatsReadableUnits(long bytes, string expected)
    {
        Assert.Equal(expected, UpdateInstallProgress.FormatByteSize(bytes));
    }

    [Theory]
    [InlineData("PROGRESS:0", true, 0)]
    [InlineData("PROGRESS:42", true, 42)]
    [InlineData("  PROGRESS:100  ", true, 100)]
    [InlineData("PROGRESS: 75", true, 75)]
    [InlineData("PROGRESS:-1", false, 0)]
    [InlineData("PROGRESS:101", false, 0)]
    [InlineData("PROGRESS:abc", false, 0)]
    [InlineData("PROGRESS:", false, 0)]
    [InlineData("INSTALLED", false, 0)]
    [InlineData("FAILED: nope", false, 0)]
    [InlineData("", false, 0)]
    [InlineData(null, false, 0)]
    public void TryParseInstallerProgress_ValidatesBoundsAndFormat(string? line, bool ok, int expected)
    {
        Assert.Equal(ok, UpdateInstallProgress.TryParseInstallerProgress(line, out var actual));
        Assert.Equal(expected, actual);
    }

    [Fact]
    public async Task RemotePackage_ReportsDownloadProgress_WhenContentLengthKnown()
    {
        var dir = Path.Combine(Path.GetTempPath(), "temno-upd-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var body = new byte[200_000];
        Array.Fill(body, (byte)0x5A);
        var reports = new List<UpdateInstallProgress>();
        try
        {
            Assert.True(UpdateInstallPlan.TryCreate("https://example.test/Temno.App.msix", feedIsLocal: false, out var plan, out _));
            var fetcher = new UpdatePackageFetcher(new BodyHandler(body));
            await fetcher.MaterializeAsync(plan!, dir, progress: new SyncProgress<UpdateInstallProgress>(reports.Add));

            Assert.NotEmpty(reports);
            Assert.All(reports, r => Assert.Equal(UpdateInstallStage.Downloading, r.Stage));
            Assert.Contains(reports, r => r.Percent == 0 && r.TotalBytes == body.Length);
            var last = reports[^1];
            Assert.False(last.IsIndeterminate);
            Assert.Equal(100, last.Percent);
            Assert.Equal(body.Length, last.BytesReceived);
            Assert.Equal(body.Length, last.TotalBytes);
        }
        finally
        {
            if (Directory.Exists(dir))
                Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public async Task RemotePackage_ReportsIndeterminateProgress_WhenContentLengthUnknown()
    {
        var dir = Path.Combine(Path.GetTempPath(), "temno-upd-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var body = new byte[4096];
        var reports = new List<UpdateInstallProgress>();
        try
        {
            Assert.True(UpdateInstallPlan.TryCreate("https://example.test/Temno.App.msix", feedIsLocal: false, out var plan, out _));
            var fetcher = new UpdatePackageFetcher(new UnknownLengthBodyHandler(body));
            await fetcher.MaterializeAsync(plan!, dir, progress: new SyncProgress<UpdateInstallProgress>(reports.Add));

            Assert.NotEmpty(reports);
            Assert.All(reports, r => Assert.True(r.IsIndeterminate));
            var last = reports[^1];
            Assert.Equal(body.Length, last.BytesReceived);
            Assert.Null(last.TotalBytes);
            Assert.Contains("4 KB downloaded", last.Detail, StringComparison.Ordinal);
        }
        finally
        {
            if (Directory.Exists(dir))
                Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public async Task LocalPackage_ReportsNoDownloadProgress()
    {
        var path = Path.Combine(Path.GetTempPath(), "temno-pkg-" + Guid.NewGuid().ToString("N") + ".msix");
        var reports = new List<UpdateInstallProgress>();
        try
        {
            await File.WriteAllBytesAsync(path, [1, 2, 3]);
            Assert.True(UpdateInstallPlan.TryCreate(path, feedIsLocal: true, out var plan, out _));
            await new UpdatePackageFetcher(new CountingHandler())
                .MaterializeAsync(plan!, Path.GetTempPath(), progress: new SyncProgress<UpdateInstallProgress>(reports.Add));
            Assert.Empty(reports);
        }
        finally
        {
            if (File.Exists(path))
                File.Delete(path);
        }
    }

    private static void WriteZip(string path, bool includeSignature)
    {
        if (File.Exists(path))
            File.Delete(path);
        using var archive = ZipFile.Open(path, ZipArchiveMode.Create);
        var manifest = archive.CreateEntry("AppxManifest.xml");
        using (var writer = new StreamWriter(manifest.Open()))
            writer.Write("<Package />");
        if (includeSignature)
        {
            var signature = archive.CreateEntry(UpdatePackageSignature.EntryName);
            using var writer = new StreamWriter(signature.Open());
            writer.Write("signed");
        }
    }

    private sealed class CountingHandler : HttpMessageHandler
    {
        public int Calls { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            Calls++;
            throw new InvalidOperationException("HTTP should not be called for a local package.");
        }
    }

    private sealed class BodyHandler : HttpMessageHandler
    {
        private readonly byte[] _body;
        private readonly Uri? _finalUri;

        public BodyHandler(byte[] body, Uri? finalUri = null)
        {
            _body = body;
            _finalUri = finalUri;
        }

        public int Calls { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            Calls++;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(_body),
                RequestMessage = _finalUri is null ? request : new HttpRequestMessage(HttpMethod.Get, _finalUri),
            });
        }
    }

    private sealed class UnknownLengthBodyHandler : HttpMessageHandler
    {
        private readonly byte[] _body;

        public UnknownLengthBodyHandler(byte[] body) => _body = body;

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new UnknownLengthContent(_body),
                RequestMessage = request,
            });
        }

        private sealed class UnknownLengthContent : HttpContent
        {
            private readonly byte[] _body;

            public UnknownLengthContent(byte[] body) => _body = body;

            protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context)
                => stream.WriteAsync(_body, 0, _body.Length);

            protected override bool TryComputeLength(out long length)
            {
                length = 0;
                return false;
            }
        }
    }

    private sealed class SyncProgress<T> : IProgress<T>
    {
        private readonly Action<T> _onReport;

        public SyncProgress(Action<T> onReport) => _onReport = onReport;

        public void Report(T value) => _onReport(value);
    }
}
