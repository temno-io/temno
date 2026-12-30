# Fetch the fixed MIT-licensed Silero VAD v6.3 model only at build time.
param([string]$DestDir = "")

$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'lib\app-payload.ps1')
$revision = '63d4a2a7bfce8cd9bb39ed8fa0afcb5236d73e01'
$url = "https://raw.githubusercontent.com/snakers4/silero-vad/$revision/src/silero_vad/data/silero_vad.onnx"
$cache = Join-Path (Split-Path -Parent $PSScriptRoot) "tools/$sileroPackageEntry"
$directory = Split-Path -Parent $cache
if (!$DestDir) { $DestDir = $directory }
$target = Join-Path $DestDir (Split-Path -Leaf $cache)

if (!(Test-Path -LiteralPath $target)) {
    New-Item -ItemType Directory -Force -Path $directory, $DestDir | Out-Null
    if (!(Test-Path -LiteralPath $cache)) {
        $tmp = "$cache.$([guid]::NewGuid()).tmp"
        try {
            & curl.exe -fsSL --retry 3 --retry-delay 2 -o $tmp $url
            if ($LASTEXITCODE -ne 0) { throw "Failed to download Silero VAD (curl $LASTEXITCODE)." }
            Assert-TemnoSileroModelFile -Path $tmp | Out-Null
            Move-Item -LiteralPath $tmp -Destination $cache -Force
        }
        finally {
            if (Test-Path -LiteralPath $tmp) { Remove-Item -LiteralPath $tmp -Force }
        }
    }
    if (!(Test-Path -LiteralPath $target)) {
        Assert-TemnoSileroModelFile -Path $cache | Out-Null
        Copy-Item -LiteralPath $cache -Destination $target
    }
}
Assert-TemnoSileroModelFile -Path $target | Out-Null
Write-Host "Silero VAD verified: $target" -ForegroundColor DarkGray
exit 0
