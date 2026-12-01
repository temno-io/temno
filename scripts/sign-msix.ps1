# Signs a previously validated MSIX package: with an explicit PFX or certificate-store thumbprint for local
# install tests, or with -ArtifactSigning, the owner-run release step (WP-266, docs/MSIX_RELEASE.md).
[CmdletBinding()]
param(
    [Parameter(Mandatory)]
    [string]$PackagePath,

    [string]$CertificatePath,

    [AllowNull()]
    [string]$CertificatePassword,

    [string]$CertificateThumbprint,

    [ValidateSet('CurrentUser', 'LocalMachine')]
    [string]$CertificateStore = 'CurrentUser',

    [string]$TimestampUrl,

    # Release signing through Azure Artifact Signing. The certificate never leaves Microsoft's service.
    [switch]$ArtifactSigning,

    [string]$ArtifactSigningMetadata,

    [string]$ArtifactSigningDlib
)

$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'lib\msix-common.ps1')

# Artifact Signing certificates are valid for 72 hours, so a release signature must carry Microsoft's timestamp.
$artifactSigningTimestampUrl = 'http://timestamp.acs.microsoft.com'
# The plugin needs SignTool from Windows SDK 10.0.22621.755 or later, and does not work with the 20348 SDK.
$artifactSigningMinimumSignTool = [version]'10.0.22621.755'
# Every credential DefaultAzureCredential tries in the plugin. Only the owner's browser sign-in may stay enabled, so
# no stored login can sign a release without the owner (AGENTS.md sacred constraint 7).
$artifactSigningCredentials = @(
    'EnvironmentCredential',
    'ManagedIdentityCredential',
    'WorkloadIdentityCredential',
    'SharedTokenCacheCredential',
    'VisualStudioCredential',
    'VisualStudioCodeCredential',
    'AzureCliCredential',
    'AzurePowerShellCredential',
    'AzureDeveloperCliCredential',
    'InteractiveBrowserCredential'
)
# The development certificate's subject. A public certificate names the validated legal entity instead.
$developmentPublisher = 'CN=Temno'
# The only fields release metadata may hold, spelled exactly. TenantId is read here and never passed to the plugin.
$artifactSigningMetadataFields = @('Endpoint', 'CodeSigningAccountName', 'CertificateProfileName', 'TenantId', 'ExcludeCredentials')

function Test-TemnoPublisherMatch {
    [CmdletBinding()]
    param(
        [Parameter(Mandatory)]
        [string]$Subject,

        [Parameter(Mandatory)]
        [string]$Publisher
    )

    # Compared as decoded distinguished names, so CN="Wright Solutions Development, LLC", O=... matches however each
    # side spaces its separators; the order of the parts still counts. X500DistinguishedName.Name only echoes its input.
    $flags = [System.Security.Cryptography.X509Certificates.X500DistinguishedNameFlags]::None
    try {
        $subjectName = [System.Security.Cryptography.X509Certificates.X500DistinguishedName]::new($Subject).Decode($flags)
        $publisherName = [System.Security.Cryptography.X509Certificates.X500DistinguishedName]::new($Publisher).Decode($flags)
    }
    catch {
        return $false
    }

    return [string]::Equals($subjectName, $publisherName, [System.StringComparison]::OrdinalIgnoreCase)
}

function Get-TemnoSigningCertificate {
    [CmdletBinding()]
    param(
        [string]$PfxPath,

        [AllowNull()]
        [string]$PfxPassword,

        [string]$Thumbprint,

        [ValidateSet('CurrentUser', 'LocalMachine')]
        [string]$Store
    )

    if (-not [string]::IsNullOrWhiteSpace($PfxPath)) {
        if ([string]::IsNullOrEmpty($PfxPassword)) {
            return [System.Security.Cryptography.X509Certificates.X509Certificate2]::new($PfxPath)
        }

        return [System.Security.Cryptography.X509Certificates.X509Certificate2]::new($PfxPath, $PfxPassword)
    }

    $certificatePath = "Cert:\$Store\My\$Thumbprint"
    if (-not (Test-Path -LiteralPath $certificatePath)) {
        throw "Certificate '$Thumbprint' was not found in $Store\\My."
    }

    return Get-Item -LiteralPath $certificatePath
}

function Assert-TemnoSigningCertificate {
    [CmdletBinding()]
    param(
        [Parameter(Mandatory)]
        [System.Security.Cryptography.X509Certificates.X509Certificate2]$Certificate,

        [Parameter(Mandatory)]
        [psobject]$Manifest
    )

    if (-not $Certificate.HasPrivateKey) {
        throw "Certificate '$($Certificate.Thumbprint)' does not have an accessible private key."
    }

    if (-not (Test-TemnoPublisherMatch -Subject $Certificate.Subject -Publisher $Manifest.Publisher)) {
        throw "Certificate subject '$($Certificate.Subject)' must exactly match MSIX publisher '$($Manifest.Publisher)'."
    }

    $now = [DateTime]::UtcNow
    if ($Certificate.NotBefore.ToUniversalTime() -gt $now -or $Certificate.NotAfter.ToUniversalTime() -lt $now) {
        throw "Certificate '$($Certificate.Thumbprint)' is not valid at the current time."
    }

    $enhancedKeyUsage = $Certificate.Extensions |
        Where-Object { $_ -is [System.Security.Cryptography.X509Certificates.X509EnhancedKeyUsageExtension] } |
        Select-Object -First 1
    if ($null -ne $enhancedKeyUsage) {
        $codeSigningOid = '1.3.6.1.5.5.7.3.3'
        $hasCodeSigningUsage = $false
        foreach ($usage in $enhancedKeyUsage.EnhancedKeyUsages) {
            if ($usage.Value -eq $codeSigningOid) {
                $hasCodeSigningUsage = $true
                break
            }
        }

        if (-not $hasCodeSigningUsage) {
            throw "Certificate '$($Certificate.Thumbprint)' does not permit code signing."
        }
    }
}

function Read-TemnoArtifactSigningMetadata {
    [CmdletBinding()]
    param(
        [Parameter(Mandatory)]
        [string]$Path
    )

    $resolvedPath = (Resolve-Path -LiteralPath $Path -ErrorAction Stop).Path
    $metadata = Get-Content -LiteralPath $resolvedPath -Raw | ConvertFrom-Json
    # Exact names only (PowerShell ignores case; the plugin does not), and nothing else: the plugin also reads fields
    # such as AccessToken, which would sign with a stored token and skip the owner's sign-in (WP-266 T1 review).
    $names = @($metadata.PSObject.Properties | ForEach-Object { $_.Name })
    $unknown = @($names | Where-Object { $artifactSigningMetadataFields -cnotcontains $_ })
    if ($unknown.Count -gt 0) {
        throw "Artifact Signing metadata '$resolvedPath' has fields this release step does not allow: $($unknown -join ', '). Allowed, spelled exactly: $($artifactSigningMetadataFields -join ', ')."
    }
    foreach ($field in @('Endpoint', 'CodeSigningAccountName', 'CertificateProfileName')) {
        if ($names -cnotcontains $field -or [string]::IsNullOrWhiteSpace([string]$metadata.$field)) {
            throw "Artifact Signing metadata '$resolvedPath' has no $field."
        }
    }

    $endpoint = Assert-TemnoHttpsUri -Value $metadata.Endpoint -Label 'Artifact Signing Endpoint'
    if (-not $endpoint.Host.EndsWith('.codesigning.azure.net', [System.StringComparison]::OrdinalIgnoreCase)) {
        throw "Artifact Signing Endpoint '$($metadata.Endpoint)' is not a codesigning.azure.net region endpoint."
    }

    # The directory that holds the signing account. Without it the browser sign-in goes to /common, and a Microsoft
    # account lands in the consumer tenant, where the signing account does not exist (WP-266, 2026-12-01). The
    # plugin's metadata has no tenant field; SignTool gets it as AZURE_TENANT_ID.
    $tenantId = if ($names -ccontains 'TenantId') { [string]$metadata.TenantId } else { '' }
    $parsedTenant = [guid]::Empty
    if (-not [guid]::TryParseExact($tenantId, 'D', [ref]$parsedTenant) -or $parsedTenant -eq [guid]::Empty) {
        throw "Artifact Signing metadata '$resolvedPath' needs TenantId, the directory (tenant) ID that holds account '$($metadata.CodeSigningAccountName)', as a GUID."
    }

    $excluded = @()
    if ($names -ccontains 'ExcludeCredentials') {
        $excluded = @($metadata.ExcludeCredentials | ForEach-Object { [string]$_ })
    }
    $strange = @($excluded | Where-Object { $artifactSigningCredentials -cnotcontains $_ })
    if ($strange.Count -gt 0) {
        throw "Artifact Signing metadata '$resolvedPath' excludes credentials the plugin does not name: $($strange -join ', '). Spell each exactly: $($artifactSigningCredentials -join ', ')."
    }
    $enabled = @($artifactSigningCredentials | Where-Object { $excluded -cnotcontains $_ })
    $unattended = @($enabled | Where-Object { $_ -ne 'InteractiveBrowserCredential' })
    if ($unattended.Count -gt 0) {
        throw "Artifact Signing metadata '$resolvedPath' allows sign-ins that need no owner: $($unattended -join ', '). Add them to ExcludeCredentials; a release is signed only through the owner's browser sign-in."
    }

    return [pscustomobject]@{
        Path = $resolvedPath
        Endpoint = $endpoint.AbsoluteUri
        AccountName = [string]$metadata.CodeSigningAccountName
        ProfileName = [string]$metadata.CertificateProfileName
        TenantId = $parsedTenant.ToString('D')
        # What SignTool hands the plugin: the checked values, rewritten, never the file as given.
        PluginJson = ([ordered]@{
                Endpoint = [string]$metadata.Endpoint
                CodeSigningAccountName = [string]$metadata.CodeSigningAccountName
                CertificateProfileName = [string]$metadata.CertificateProfileName
                ExcludeCredentials = [string[]]@($excluded | Sort-Object -Unique)
            } | ConvertTo-Json)
    }
}

function Assert-TemnoArtifactSigningSignTool {
    [CmdletBinding()]
    param(
        [Parameter(Mandatory)]
        [string]$Path
    )

    $info = [System.Diagnostics.FileVersionInfo]::GetVersionInfo($Path)
    $version = [version]::new($info.FileMajorPart, $info.FileMinorPart, $info.FileBuildPart, $info.FilePrivatePart)
    if ($version -lt $artifactSigningMinimumSignTool -or $version.Build -eq 20348) {
        throw "SignTool '$Path' is $version. Artifact Signing needs SignTool $artifactSigningMinimumSignTool or later, and not the 20348 SDK."
    }
}

$hasCertificateParameter = $PSBoundParameters.ContainsKey('CertificatePath') -or
    $PSBoundParameters.ContainsKey('CertificatePassword') -or
    $PSBoundParameters.ContainsKey('CertificateThumbprint')

if ($ArtifactSigning) {
    if ($hasCertificateParameter) {
        throw 'ArtifactSigning signs with the certificate profile named in its metadata. Do not pass a certificate with it.'
    }

    if (-not [string]::IsNullOrWhiteSpace($TimestampUrl) -and $TimestampUrl.TrimEnd('/') -ine $artifactSigningTimestampUrl) {
        throw "ArtifactSigning timestamps with $artifactSigningTimestampUrl, Microsoft's timestamp authority for these certificates."
    }

    $TimestampUrl = $artifactSigningTimestampUrl
    if ([string]::IsNullOrWhiteSpace($ArtifactSigningMetadata)) {
        $ArtifactSigningMetadata = Join-Path $PSScriptRoot 'artifact-signing.json'
    }

    $metadata = Read-TemnoArtifactSigningMetadata -Path $ArtifactSigningMetadata
}
else {
    if (-not [string]::IsNullOrWhiteSpace($ArtifactSigningMetadata) -or -not [string]::IsNullOrWhiteSpace($ArtifactSigningDlib)) {
        throw 'ArtifactSigningMetadata and ArtifactSigningDlib are only valid with -ArtifactSigning.'
    }

    $CertificatePath = Get-TemnoEnvironmentValue -ExplicitValue $CertificatePath -EnvironmentVariable 'TEMNO_MSIX_CERTIFICATE_PATH'
    $CertificateThumbprint = Get-TemnoEnvironmentValue -ExplicitValue $CertificateThumbprint -EnvironmentVariable 'TEMNO_MSIX_CERTIFICATE_THUMBPRINT'
    $TimestampUrl = Get-TemnoEnvironmentValue -ExplicitValue $TimestampUrl -EnvironmentVariable 'TEMNO_MSIX_TIMESTAMP_URL'
    if (-not $PSBoundParameters.ContainsKey('CertificatePassword')) {
        $CertificatePassword = Get-TemnoEnvironmentValue -EnvironmentVariable 'TEMNO_MSIX_CERTIFICATE_PASSWORD'
    }

    $hasCertificatePath = -not [string]::IsNullOrWhiteSpace($CertificatePath)
    $hasCertificateThumbprint = -not [string]::IsNullOrWhiteSpace($CertificateThumbprint)
    if ($hasCertificatePath -eq $hasCertificateThumbprint) {
        throw 'Specify exactly one of CertificatePath (PFX), CertificateThumbprint (certificate store) or -ArtifactSigning.'
    }

    if (-not [string]::IsNullOrEmpty($CertificatePassword) -and -not $hasCertificatePath) {
        throw 'CertificatePassword is only valid with CertificatePath (a PFX file).'
    }

    if ($hasCertificatePath) {
        $CertificatePath = (Resolve-Path -LiteralPath $CertificatePath -ErrorAction Stop).Path
        if ([System.IO.Path]::GetExtension($CertificatePath) -ine '.pfx') {
            throw "CertificatePath '$CertificatePath' must point to a .pfx file."
        }
    }
    else {
        $CertificateThumbprint = $CertificateThumbprint -replace '\s', ''
        if ($CertificateThumbprint -notmatch '^[A-Fa-f0-9]{40}$') {
            throw 'CertificateThumbprint must be a 40-character SHA-1 thumbprint.'
        }
    }

    if (-not [string]::IsNullOrWhiteSpace($TimestampUrl)) {
        Assert-TemnoHttpsUri -Value $TimestampUrl -Label 'TimestampUrl' | Out-Null
    }
}

$package = Get-TemnoMsixPackageDetails -PackagePath $PackagePath
Assert-TemnoAppxManifestInfo -Manifest $package.Manifest -RequireResolvedApplicationTokens
& (Join-Path $PSScriptRoot 'verify-msix-package.ps1') -PackagePath $package.PackagePath -RequireUnsigned | Out-Null

$signTool = Resolve-TemnoSignTool
$certificate = $null
# Not $certificateThumbprint: PowerShell names ignore case, so that is the [string] parameter, where $null becomes ''
# and the store path loses the thumbprint it was given (WP-266, 2026-12-01).
$validatedThumbprint = $null
$pluginMetadataPath = $null
try {
    if ($ArtifactSigning) {
        if ([string]::Equals($package.Manifest.Publisher.Trim(), $developmentPublisher, [System.StringComparison]::OrdinalIgnoreCase)) {
            throw "The package publisher is the development publisher '$developmentPublisher'. Set Package.appxmanifest's Publisher to the subject of the Artifact Signing certificate before a release build (WP-266)."
        }
        # Only Temno itself is release-signed: its locked name, publisher and display names (WP-266 T1 review).
        Assert-TemnoLockedMsixIdentity -Manifest $package.Manifest

        Assert-TemnoArtifactSigningSignTool -Path $signTool
        if ([string]::IsNullOrWhiteSpace($ArtifactSigningDlib)) {
            $ArtifactSigningDlib = (& (Join-Path $PSScriptRoot 'ensure-artifact-signing.ps1')).DlibPath
        }
        else {
            # Another copy is accepted only when every file beside it is the pinned package's, byte for byte.
            $ArtifactSigningDlib = (Resolve-Path -LiteralPath $ArtifactSigningDlib -ErrorAction Stop).Path
            $pluginFolder = Split-Path -Parent $ArtifactSigningDlib
            if ((Split-Path -Leaf $ArtifactSigningDlib) -ne 'Azure.CodeSigning.Dlib.dll' -or (Split-Path -Leaf $pluginFolder) -ne 'x64') {
                throw "ArtifactSigningDlib must be an x64\Azure.CodeSigning.Dlib.dll from the pinned Microsoft.ArtifactSigning.Client package."
            }
            & (Join-Path $PSScriptRoot 'ensure-artifact-signing.ps1') -DestDir (Split-Path -Parent $pluginFolder) -VerifyOnly | Out-Null
        }
        $pluginMetadataPath = Join-Path ([System.IO.Path]::GetTempPath()) ("temno-artifact-signing-" + [Guid]::NewGuid().ToString('N') + '.json')
        [System.IO.File]::WriteAllText($pluginMetadataPath, $metadata.PluginJson, (New-Object System.Text.UTF8Encoding($false)))

        Write-Host "Artifact Signing: account '$($metadata.AccountName)', profile '$($metadata.ProfileName)' at $($metadata.Endpoint), directory $($metadata.TenantId). Windows asks for three signatures per MSIX (two catalogs it builds while signing, then the package), and the plugin asks for a browser sign-in for each: sign in as the owner all three times." -ForegroundColor Cyan
        $signArguments = @(
            'sign', '/v', '/debug', '/fd', 'SHA256',
            '/tr', $TimestampUrl, '/td', 'SHA256',
            '/dlib', $ArtifactSigningDlib,
            '/dmdf', $pluginMetadataPath,
            $package.PackagePath
        )
    }
    else {
        # A local certificate signs Temno-Dev and test packages, never Temno itself: a release is signed only through
        # Artifact Signing (WP-266 T1 review).
        if ([string]::Equals($package.Manifest.IdentityName, (Get-TemnoLockedMsixIdentity).IdentityName, [System.StringComparison]::OrdinalIgnoreCase)) {
            throw "'$($package.Manifest.IdentityName)' is Temno's release identity, which is signed only with -ArtifactSigning. A local certificate signs Temno-Dev (io.temno.windows.dev)."
        }
        $certificate = Get-TemnoSigningCertificate -PfxPath $CertificatePath -PfxPassword $CertificatePassword -Thumbprint $CertificateThumbprint -Store $CertificateStore
        $validatedThumbprint = $certificate.Thumbprint
        Assert-TemnoSigningCertificate -Certificate $certificate -Manifest $package.Manifest

        $signArguments = @('sign', '/fd', 'SHA256', '/v')
        if ($hasCertificatePath) {
            # Without /a, SignTool fails on ambiguous PFX contents instead of silently choosing a different certificate.
            $signArguments += '/f', $CertificatePath
            if (-not [string]::IsNullOrEmpty($CertificatePassword)) {
                $signArguments += '/p', $CertificatePassword
            }
        }
        else {
            if ($CertificateStore -eq 'LocalMachine') {
                $signArguments += '/sm'
            }

            $signArguments += '/sha1', $CertificateThumbprint
        }

        if (-not [string]::IsNullOrWhiteSpace($TimestampUrl)) {
            $signArguments += '/tr', $TimestampUrl, '/td', 'SHA256'
        }

        $signArguments += $package.PackagePath
    }

    # The plugin's browser sign-in reads its tenant from AZURE_TENANT_ID. The other Azure.Identity variables that
    # would move the sign-in elsewhere or change which credentials run are cleared for this one call.
    $signEnvironment = @{}
    if ($ArtifactSigning) {
        foreach ($name in @('AZURE_TENANT_ID', 'AZURE_AUTHORITY_HOST', 'AZURE_ADDITIONALLY_ALLOWED_TENANTS', 'AZURE_TOKEN_CREDENTIALS')) {
            $signEnvironment[$name] = [System.Environment]::GetEnvironmentVariable($name, 'Process')
            [System.Environment]::SetEnvironmentVariable($name, $null, 'Process')
        }
        [System.Environment]::SetEnvironmentVariable('AZURE_TENANT_ID', $metadata.TenantId, 'Process')
    }
    try {
        & $signTool @signArguments
        $signExit = $LASTEXITCODE
    }
    finally {
        foreach ($name in $signEnvironment.Keys) {
            [System.Environment]::SetEnvironmentVariable($name, $signEnvironment[$name], 'Process')
        }
    }
    if ($signExit -ne 0) {
        throw "SignTool failed to sign '$($package.PackagePath)' (exit code $signExit)."
    }

    $actualSigner = Get-TemnoMsixSignatureInfo -PackagePath $package.PackagePath
    if ($null -ne $validatedThumbprint -and
        -not [string]::Equals($actualSigner.Thumbprint, $validatedThumbprint, [System.StringComparison]::OrdinalIgnoreCase)) {
        throw "SignTool signed '$($package.PackagePath)' with certificate '$($actualSigner.Thumbprint)', not the validated certificate '$validatedThumbprint'."
    }

    if (-not (Test-TemnoPublisherMatch -Subject $actualSigner.Subject -Publisher $package.Manifest.Publisher)) {
        throw "The package signature subject '$($actualSigner.Subject)' does not match publisher '$($package.Manifest.Publisher)'."
    }

    $timestamped = $null -ne (Get-AuthenticodeSignature -LiteralPath $package.PackagePath).TimeStamperCertificate
    if ($ArtifactSigning -and -not $timestamped) {
        throw "'$($package.PackagePath)' was signed without a timestamp, so its signature stops verifying when the 72-hour certificate expires."
    }

    $verifyArguments = @('verify', '/pa', '/v', $package.PackagePath)
    & $signTool @verifyArguments
    if ($LASTEXITCODE -ne 0) {
        throw "SignTool failed to verify '$($package.PackagePath)' with Authenticode policy (exit code $LASTEXITCODE)."
    }
}
finally {
    if ($null -ne $certificate) {
        $certificate.Dispose()
    }
    if ($pluginMetadataPath -and (Test-Path -LiteralPath $pluginMetadataPath)) {
        Remove-Item -LiteralPath $pluginMetadataPath -Force
    }
}

$result = [pscustomobject]@{
    PackagePath = $package.PackagePath
    SignedWith = if ($ArtifactSigning) { 'ArtifactSigning' } else { 'Certificate' }
    Thumbprint = $actualSigner.Thumbprint
    Subject = $actualSigner.Subject
    Publisher = $package.Manifest.Publisher
    Timestamped = $timestamped
}

Write-Host "Signed and verified: $($result.PackagePath)" -ForegroundColor Green
Write-Host "Signer: $($result.Subject) ($($result.Thumbprint))" -ForegroundColor DarkGray
return $result
