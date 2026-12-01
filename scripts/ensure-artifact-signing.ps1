# Pins Microsoft's Artifact Signing plugin for SignTool (WP-266): the NuGet package
# Microsoft.ArtifactSigning.Client 1.0.146, published 2026-10-07. SignTool loads its
# bin\x64\Azure.CodeSigning.Dlib.dll with /dlib; the plugin needs the .NET 8 runtime.
# The package hash is the SHA-512 nuget.org publishes in the package's catalog entry:
# https://api.nuget.org/v3/catalog0/data/2026.10.08.00.58.56/microsoft.artifactsigning.client.1.0.146.json
#
# Every file in bin\x64 is checked against that package on every run, not only the native plugin: SignTool loads
# Azure.CodeSigning.Dlib.dll, which loads the managed assemblies beside it, and they choose the Azure credential
# (WP-266 T1 review, 2026-12-01). -VerifyOnly checks a folder and never downloads or extracts.
#
# Usage:
#   .\scripts\ensure-artifact-signing.ps1
#   .\scripts\ensure-artifact-signing.ps1 -DestDir <folder holding x64\> -VerifyOnly

[CmdletBinding()]
param(
    [string]$DestDir = "",

    [switch]$VerifyOnly
)

$ErrorActionPreference = "Stop"

$Version = "1.0.146"
$PackageUrl = "https://api.nuget.org/v3-flatcontainer/microsoft.artifactsigning.client/$Version/microsoft.artifactsigning.client.$Version.nupkg"
$PackageSha512 = "FC6D211BF543212EA9B16DB76F9B7557F3912209F43D500EB468FDC3E8643E602E238A5E9A97F0956E741361AD1EC727CFDFB9433DE16C2E2671BEDE8F6627D4"
$PackageBytes = 14650069
$DlibSha256 = "123FA0C50341777D8E5B1414DF52F39A1F2C7AB4A9F716ABF6310069A6CB8A19"

$repoRoot = Split-Path -Parent $PSScriptRoot
if (-not $DestDir) {
    $DestDir = Join-Path $repoRoot "tools\artifact-signing\$Version"
}
$DestDir = [System.IO.Path]::GetFullPath($DestDir)
$binDir = Join-Path $DestDir "x64"
$dlibPath = Join-Path $binDir "Azure.CodeSigning.Dlib.dll"
$cacheDir = Join-Path $repoRoot "tools\artifact-signing\cache"
$packagePath = Join-Path $cacheDir "microsoft.artifactsigning.client.$Version.nupkg"

function Get-TemnoHash([string]$Path, [string]$Algorithm) {
    return (Get-FileHash -LiteralPath $Path -Algorithm $Algorithm).Hash.ToUpperInvariant()
}

function Assert-TemnoMicrosoftSigned([string]$Path) {
    $signature = Get-AuthenticodeSignature -LiteralPath $Path
    if ($signature.Status -ne 'Valid') {
        throw "'$Path' has Authenticode status $($signature.Status), not Valid."
    }
    if ($signature.SignerCertificate.Subject -notmatch '(^|, )O=Microsoft Corporation(,|$)') {
        throw "'$Path' is signed by '$($signature.SignerCertificate.Subject)', not Microsoft Corporation."
    }
}

function Assert-TemnoArtifactSigningPackage {
    New-Item -ItemType Directory -Path $cacheDir -Force | Out-Null
    $packageReady = (Test-Path -LiteralPath $packagePath) -and ((Get-TemnoHash $packagePath SHA512) -eq $PackageSha512)
    if (-not $packageReady) {
        if ($VerifyOnly) { throw "The pinned Artifact Signing package is not cached at '$packagePath'; run scripts\ensure-artifact-signing.ps1 once." }
        if (Test-Path -LiteralPath $packagePath) { Remove-Item -LiteralPath $packagePath -Force }
        $tmp = "$packagePath.tmp"
        Write-Host "Downloading Microsoft.ArtifactSigning.Client $Version (~14 MB)..." -ForegroundColor Cyan
        Write-Host "  $PackageUrl"
        try {
            & curl.exe -L --fail --retry 3 --retry-delay 2 -o $tmp $PackageUrl
            if ($LASTEXITCODE -ne 0) { throw "curl exited $LASTEXITCODE" }
            Move-Item -LiteralPath $tmp -Destination $packagePath -Force
        }
        catch {
            if (Test-Path -LiteralPath $tmp) { Remove-Item -LiteralPath $tmp -Force }
            throw "Failed to download the Artifact Signing package. $_"
        }
        if ((Get-Item -LiteralPath $packagePath).Length -ne $PackageBytes) {
            throw "The Artifact Signing package is $((Get-Item -LiteralPath $packagePath).Length) bytes; expected $PackageBytes."
        }
        $actual = Get-TemnoHash $packagePath SHA512
        if ($actual -ne $PackageSha512) {
            throw "The Artifact Signing package has SHA-512 $actual; expected $PackageSha512."
        }
    }
}

# What differs between bin\x64 and the package's bin/x64: a file missing, changed (SHA-256) or not in the package.
function Get-TemnoPluginDifferences([string]$Folder) {
    Add-Type -AssemblyName System.IO.Compression.FileSystem
    $expected = @{}
    $archive = [System.IO.Compression.ZipFile]::OpenRead($packagePath)
    try {
        foreach ($entry in @($archive.Entries | Where-Object { $_.FullName -like 'bin/x64/*' -and $_.Name })) {
            $stream = $entry.Open()
            $sha = [System.Security.Cryptography.SHA256]::Create()
            try { $expected[$entry.Name.ToLowerInvariant()] = [System.BitConverter]::ToString($sha.ComputeHash($stream)).Replace('-', '') }
            finally { $sha.Dispose(); $stream.Dispose() }
        }
    }
    finally { $archive.Dispose() }
    if ($expected.Count -eq 0) { throw "The Artifact Signing package has no bin/x64 files." }

    $differences = @()
    $present = @{}
    if (Test-Path -LiteralPath $Folder) {
        foreach ($file in @(Get-ChildItem -LiteralPath $Folder -Recurse -Force | Where-Object { -not $_.PSIsContainer })) {
            $key = $file.FullName.Substring($Folder.Length).TrimStart('\', '/').ToLowerInvariant()
            $present[$key] = $true
            if (-not $expected.ContainsKey($key)) { $differences += "not in the package: $key"; continue }
            if ((Get-TemnoHash $file.FullName SHA256) -ne $expected[$key]) { $differences += "changed: $key" }
        }
    }
    foreach ($key in $expected.Keys) { if (-not $present.ContainsKey($key)) { $differences += "missing: $key" } }
    return , $differences
}

function Install-TemnoArtifactSigningPackage {
    if (Test-Path -LiteralPath $DestDir) { Remove-Item -LiteralPath $DestDir -Recurse -Force }
    New-Item -ItemType Directory -Path $binDir -Force | Out-Null
    Add-Type -AssemblyName System.IO.Compression.FileSystem
    $archive = [System.IO.Compression.ZipFile]::OpenRead($packagePath)
    try {
        $entries = @($archive.Entries | Where-Object { $_.FullName -like 'bin/x64/*' -and $_.Name })
        if ($entries.Count -eq 0) { throw "The Artifact Signing package has no bin/x64 files." }
        foreach ($entry in $entries) {
            $target = Join-Path $binDir $entry.Name
            [System.IO.Compression.ZipFileExtensions]::ExtractToFile($entry, $target, $true)
        }
        foreach ($name in @('LICENSE.md', 'docs/README.md', 'metadata.sample.json')) {
            $entry = $archive.Entries | Where-Object { $_.FullName -eq $name } | Select-Object -First 1
            if ($null -ne $entry) {
                [System.IO.Compression.ZipFileExtensions]::ExtractToFile($entry, (Join-Path $DestDir ([System.IO.Path]::GetFileName($name))), $true)
            }
        }
    }
    finally {
        $archive.Dispose()
    }
}

Assert-TemnoArtifactSigningPackage
$differences = Get-TemnoPluginDifferences $binDir
if ($differences.Count -gt 0) {
    if ($VerifyOnly) {
        throw "The Artifact Signing plugin in '$binDir' is not the pinned package: $($differences -join '; ')."
    }
    Install-TemnoArtifactSigningPackage
    $differences = Get-TemnoPluginDifferences $binDir
    if ($differences.Count -gt 0) {
        throw "The extracted Artifact Signing plugin does not match its package: $($differences -join '; ')."
    }
}

if (-not (Test-Path -LiteralPath $dlibPath)) { throw "The Artifact Signing package has no bin/x64/Azure.CodeSigning.Dlib.dll." }
$dlibHash = Get-TemnoHash $dlibPath SHA256
if ($dlibHash -ne $DlibSha256) {
    throw "Azure.CodeSigning.Dlib.dll has SHA-256 $dlibHash; expected $DlibSha256."
}
Assert-TemnoMicrosoftSigned $dlibPath

Write-Host "Artifact Signing plugin verified: Microsoft.ArtifactSigning.Client $Version" -ForegroundColor Green
Write-Host "  $dlibPath" -ForegroundColor DarkGray

[pscustomobject]@{
    Version = $Version
    DlibPath = $dlibPath
    DlibSha256 = $dlibHash
    PackageSha512 = $PackageSha512
}
