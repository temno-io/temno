# Ensures the pinned SigLIP 2 vision-only ONNX image tower is present for a Temno build or publish folder.
# Caches the download under tools/siglip/ (gitignored). Does not commit weights.
#
# Upstream model: google/siglip2-base-patch16-256 (Apache-2.0, revision 3f9f96cb90da5dbc758b01813f2f6f1aee24c1ab).
# ONNX conversion: onnx-community/siglip2-base-patch16-256-ONNX (onnx/vision_model_q4.onnx) at one fixed Hugging Face
# commit, never a moving branch. Every copy is verified against the pinned byte length and SHA-256 before use; the same
# pin is enforced by scripts/lib/app-payload.ps1 (build-msix.ps1) and recorded in SiglipModelStore.
#
# Usage:
#   .\scripts\ensure-siglip-model.ps1
#   .\scripts\ensure-siglip-model.ps1 -DestDir artifacts\app\TemnoPro\siglip

param(
    [string]$DestDir = ""
)

$ErrorActionPreference = "Stop"
$repoRoot = Split-Path -Parent $PSScriptRoot
$fileName = "siglip2-base-patch16-256.onnx"
# onnx-community/siglip2-base-patch16-256-ONNX fixed commit; onnx/vision_model_q4.onnx LFS object is the pinned hash.
$revision = "d1114256522a37ffa257a0a58017348ab0058db2"
$remotePath = "onnx/vision_model_q4.onnx"
$url = "https://huggingface.co/onnx-community/siglip2-base-patch16-256-ONNX/resolve/$revision/$remotePath"
$pinnedBytes = 63451786
$pinnedSha256 = "712064DAE0CCE3FB4C94497C7DFD65D11F4AD34EADAFE09442208474068CF777"
$cacheDir = Join-Path $repoRoot "tools\siglip"
$cacheFile = Join-Path $cacheDir $fileName

if (-not $DestDir) {
    $DestDir = $cacheDir
}

# Null when the file is the pinned model; otherwise why it is not.
function Get-ModelProblem([string]$path) {
    if (-not (Test-Path -LiteralPath $path)) { return "it is missing" }
    $length = (Get-Item -LiteralPath $path).Length
    if ($length -ne $pinnedBytes) { return "it is $length bytes, not the pinned $pinnedBytes" }
    $actual = (Get-FileHash -LiteralPath $path -Algorithm SHA256).Hash.ToUpperInvariant()
    if ($actual -ne $pinnedSha256) { return "its SHA-256 is $actual, not the pinned $pinnedSha256" }
    return $null
}

function Assert-PinnedModel([string]$path) {
    $problem = Get-ModelProblem $path
    if ($problem) {
        throw "Refusing the SigLIP 2 model at $path`: $problem. Delete the file and run this script again to fetch the pinned model."
    }
}

New-Item -ItemType Directory -Path $DestDir -Force | Out-Null
$destFile = Join-Path $DestDir $fileName

if (Test-Path -LiteralPath $destFile) {
    Assert-PinnedModel $destFile
    Write-Host "SigLIP 2 model already present and pinned: $destFile" -ForegroundColor DarkGray
    exit 0
}

if (Test-Path -LiteralPath $cacheFile) {
    Assert-PinnedModel $cacheFile
}
else {
    New-Item -ItemType Directory -Path $cacheDir -Force | Out-Null
    $tmp = "$cacheFile.tmp"
    Write-Host "Downloading the pinned SigLIP 2 vision-only ONNX model (~60.5 MiB, Apache-2.0)..." -ForegroundColor Cyan
    Write-Host "  $url"
    try {
        & curl.exe -L --fail --retry 3 --retry-delay 2 -o $tmp $url
        if ($LASTEXITCODE -ne 0) { throw "curl exited $LASTEXITCODE" }
    }
    catch {
        if (Test-Path -LiteralPath $tmp) { Remove-Item -LiteralPath $tmp -Force }
        throw "Failed to download $fileName. Copy the pinned file to $cacheFile and run this script again. $_"
    }
    $problem = Get-ModelProblem $tmp
    if ($problem) {
        Remove-Item -LiteralPath $tmp -Force
        throw "Refusing the downloaded SigLIP 2 model: $problem. Nothing was kept."
    }
    Move-Item -Force -LiteralPath $tmp -Destination $cacheFile
}

$destFull = [IO.Path]::GetFullPath($destFile)
$cacheFull = [IO.Path]::GetFullPath($cacheFile)
if (-not $destFull.Equals($cacheFull, [StringComparison]::OrdinalIgnoreCase)) {
    Copy-Item -LiteralPath $cacheFile -Destination $destFile -Force
}

Assert-PinnedModel $destFile
Write-Host "SigLIP 2 model (pinned): $destFile" -ForegroundColor Green
