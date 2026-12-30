# Ensures the pinned SigLIP 2 ONNX vision tower, text tower, and SentencePiece tokenizer are present for a Temno
# build or publish folder. Caches downloads under tools/siglip/ (gitignored). Does not commit weights.
#
# Upstream model: google/siglip2-base-patch16-256 (Apache-2.0, revision 3f9f96cb90da5dbc758b01813f2f6f1aee24c1ab).
# ONNX conversion: onnx-community/siglip2-base-patch16-256-ONNX at one fixed Hugging Face commit, never a moving branch.
# Every copy is verified against the pinned byte length and SHA-256 before use; the same pin is enforced by
# scripts/lib/app-payload.ps1 (build-msix.ps1 / build-zip.ps1) and recorded in SiglipModelStore.
#
# Usage:
#   .\scripts\ensure-siglip-model.ps1
#   .\scripts\ensure-siglip-model.ps1 -DestDir artifacts\app\TemnoPro\siglip

param(
    [string]$DestDir = ""
)

$ErrorActionPreference = "Stop"
$repoRoot = Split-Path -Parent $PSScriptRoot
# onnx-community/siglip2-base-patch16-256-ONNX fixed commit; LFS objects are verified by exact length + SHA-256.
$revision = "d1114256522a37ffa257a0a58017348ab0058db2"

# Vision tower (kept as top-level variables checked by OnnxSiglipImageTowerTests).
$fileName = "siglip2-base-patch16-256.onnx"
$remotePath = "onnx/vision_model_q4.onnx"
$pinnedBytes = 63451786
$pinnedSha256 = "712064DAE0CCE3FB4C94497C7DFD65D11F4AD34EADAFE09442208474068CF777"

# Paired text tower + SentencePiece BPE tokenizer (free-text visual search out of the box).
$textFileName = "siglip2-base-patch16-256-text.onnx"
$textRemotePath = "onnx/text_model_int8.onnx"
$textPinnedBytes = 283438275
$textPinnedSha256 = "6F59B39D880C413042314B79302B74D0DD93B273CAF8FBFDB1EB2DF61A7FEFD4"

$tokenizerFileName = "siglip2-tokenizer.model"
$tokenizerRemotePath = "tokenizer.model"
$tokenizerPinnedBytes = 4241003
$tokenizerPinnedSha256 = "61A7B147390C64585D6C3543DD6FC636906C9AF3865A5548F27F31AEE1D4C8E2"

$cacheDir = Join-Path $repoRoot "tools\siglip"
if (-not $DestDir) {
    $DestDir = $cacheDir
}

$assets = @(
    @{ Name = $fileName;          Remote = $remotePath;          Bytes = $pinnedBytes;          Sha256 = $pinnedSha256;          Label = "SigLIP 2 vision ONNX (~60.5 MiB)" },
    @{ Name = $textFileName;      Remote = $textRemotePath;      Bytes = $textPinnedBytes;      Sha256 = $textPinnedSha256;      Label = "SigLIP 2 text ONNX (~270.3 MiB)" },
    @{ Name = $tokenizerFileName; Remote = $tokenizerRemotePath; Bytes = $tokenizerPinnedBytes; Sha256 = $tokenizerPinnedSha256; Label = "SigLIP 2 tokenizer (~4.0 MiB)" }
)

function Get-AssetProblem([string]$path, [long]$expectedBytes, [string]$expectedSha) {
    if (-not (Test-Path -LiteralPath $path)) { return "it is missing" }
    $length = (Get-Item -LiteralPath $path).Length
    if ($length -ne $expectedBytes) { return "it is $length bytes, not the pinned $expectedBytes" }
    $actual = (Get-FileHash -LiteralPath $path -Algorithm SHA256).Hash.ToUpperInvariant()
    if ($actual -ne $expectedSha) { return "its SHA-256 is $actual, not the pinned $expectedSha" }
    return $null
}

function Assert-PinnedAsset([string]$path, [long]$expectedBytes, [string]$expectedSha, [string]$label) {
    $problem = Get-AssetProblem $path $expectedBytes $expectedSha
    if ($problem) {
        throw "Refusing $label at $path`: $problem. Delete the file and run this script again to fetch the pinned file."
    }
}

New-Item -ItemType Directory -Path $DestDir -Force | Out-Null

foreach ($asset in $assets) {
    $cacheFile = Join-Path $cacheDir $asset.Name
    $destFile  = Join-Path $DestDir $asset.Name
    $url       = "https://huggingface.co/onnx-community/siglip2-base-patch16-256-ONNX/resolve/$revision/$($asset.Remote)"

    if (Test-Path -LiteralPath $destFile) {
        Assert-PinnedAsset $destFile $asset.Bytes $asset.Sha256 $asset.Label
        Write-Host "$($asset.Label) already present and pinned: $destFile" -ForegroundColor DarkGray
        continue
    }

    if (Test-Path -LiteralPath $cacheFile) {
        Assert-PinnedAsset $cacheFile $asset.Bytes $asset.Sha256 $asset.Label
    }
    else {
        New-Item -ItemType Directory -Path $cacheDir -Force | Out-Null
        $tmp = "$cacheFile.tmp"
        Write-Host "Downloading $($asset.Label) (Apache-2.0)..." -ForegroundColor Cyan
        Write-Host "  $url"
        try {
            & curl.exe -L --fail --retry 3 --retry-delay 2 -o $tmp $url
            if ($LASTEXITCODE -ne 0) { throw "curl exited $LASTEXITCODE" }
        }
        catch {
            if (Test-Path -LiteralPath $tmp) { Remove-Item -LiteralPath $tmp -Force }
            throw "Failed to download $($asset.Name). Copy the pinned file to $cacheFile and run this script again. $_"
        }
        $problem = Get-AssetProblem $tmp $asset.Bytes $asset.Sha256
        if ($problem) {
            Remove-Item -LiteralPath $tmp -Force
            throw "Refusing the downloaded $($asset.Label): $problem. Nothing was kept."
        }
        Move-Item -Force -LiteralPath $tmp -Destination $cacheFile
    }

    $destFull  = [IO.Path]::GetFullPath($destFile)
    $cacheFull = [IO.Path]::GetFullPath($cacheFile)
    if (-not $destFull.Equals($cacheFull, [StringComparison]::OrdinalIgnoreCase)) {
        Copy-Item -LiteralPath $cacheFile -Destination $destFile -Force
    }

    Assert-PinnedAsset $destFile $asset.Bytes $asset.Sha256 $asset.Label
    Write-Host "$($asset.Label) (pinned): $destFile" -ForegroundColor Green
}
