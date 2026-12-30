# What an app package must carry, checked on the finished archive (shared currently).
# An MSIX and Temno-win-x64.zip are both ZIP archives with the app at their root, so build-msix.ps1 and
# build-zip.ps1 run the same checks: the pinned Whisper model, the pinned FFmpeg and nothing beside it, the notices,
# and the Visual C++ runtime for every import. Dot-source it after lib\msix-common.ps1 and
# lib\temno-environment.ps1; it is strict-mode clean, as they are.

# The same pin is in scripts/ensure-whisper-model.ps1 and in the app (WhisperModelStore); the Core tests
# read these two lines and compare.
$whisperModelBytes = 147964211
$whisperModelSha256 = 'A03779C86DF3323075F5E796CB2CE5029F00EC8869EEE3FDFB897AFE36C6D002'
$whisperPackageEntry = 'whisper/ggml-base.en.bin'

# Silero VAD v6.3. Both build entry points and the download script verify the same bytes.
$sileroModelBytes = 2204103
$sileroModelSha256 = 'F6F4407B41E05E277E7F5CFD9B9AE957B1DFE763C6076A934734C0B448E09B31'
$sileroPackageEntry = 'silero/silero_vad.onnx'

function Assert-TemnoSileroStream([IO.Stream]$Stream, [long]$Bytes) {
    if ($Bytes -ne $sileroModelBytes) { throw "Silero VAD length $Bytes, expected $sileroModelBytes." }
    $hash = [Security.Cryptography.SHA256]::Create()
    try { $actual = [BitConverter]::ToString($hash.ComputeHash($Stream)).Replace('-', '') }
    finally { $hash.Dispose() }
    if ($actual -ne $sileroModelSha256) { throw "Silero VAD SHA-256 $actual, expected $sileroModelSha256." }
    return [pscustomobject]@{ Bytes = $Bytes; Sha256 = $actual }
}

function Assert-TemnoSileroModelFile([string]$Path) {
    $stream = [IO.File]::OpenRead((Get-Item -LiteralPath $Path -ErrorAction Stop).FullName)
    try { Assert-TemnoSileroStream $stream $stream.Length }
    finally { $stream.Dispose() }
}

function Assert-TemnoSileroPackageEntry([string]$PackagePath) {
    Add-Type -AssemblyName System.IO.Compression.FileSystem
    $archive = [IO.Compression.ZipFile]::OpenRead($PackagePath)
    try {
        $entries = @($archive.Entries | Where-Object { $_.FullName.Replace('\', '/') -ieq $sileroPackageEntry })
        if ($entries.Count -ne 1) { throw "Expected one $sileroPackageEntry in $PackagePath." }
        $stream = $entries[0].Open()
        try { Assert-TemnoSileroStream $stream $entries[0].Length }
        finally { $stream.Dispose() }
    }
    finally { $archive.Dispose() }
}

# SigLIP 2 ONNX vision tower, text tower, and SentencePiece BPE tokenizer (onnx-community/siglip2-base-patch16-256-ONNX,
# derived from Apache-2.0 google/siglip2-base-patch16-256). Same pins in scripts/ensure-siglip-model.ps1 and SiglipModelStore.
$siglipModelBytes = 63451786
$siglipModelSha256 = '712064DAE0CCE3FB4C94497C7DFD65D11F4AD34EADAFE09442208474068CF777'
$siglipPackageEntry = 'siglip/siglip2-base-patch16-256.onnx'

$siglipTextModelBytes = 283438275
$siglipTextModelSha256 = '6F59B39D880C413042314B79302B74D0DD93B273CAF8FBFDB1EB2DF61A7FEFD4'
$siglipTextPackageEntry = 'siglip/siglip2-base-patch16-256-text.onnx'

$siglipTokenizerBytes = 4241003
$siglipTokenizerSha256 = '61A7B147390C64585D6C3543DD6FC636906C9AF3865A5548F27F31AEE1D4C8E2'
$siglipTokenizerPackageEntry = 'siglip/siglip2-tokenizer.model'

function Assert-TemnoPinnedAssetFile {
    param(
        [Parameter(Mandatory)] [string]$Path,
        [Parameter(Mandatory)] [string]$Label,
        [Parameter(Mandatory)] [long]$ExpectedBytes,
        [Parameter(Mandatory)] [string]$ExpectedSha256
    )

    $file = Get-Item -LiteralPath $Path -ErrorAction Stop
    if ($file.Length -ne $ExpectedBytes) {
        throw "$Label '$Path' is $($file.Length) bytes; expected $ExpectedBytes bytes."
    }

    $actualSha256 = (Get-FileHash -LiteralPath $file.FullName -Algorithm SHA256).Hash
    if ($actualSha256 -ne $ExpectedSha256) {
        throw "$Label '$Path' has SHA-256 $actualSha256; expected $ExpectedSha256. Delete the cached file and rerun the build to fetch the pinned payload."
    }

    return [pscustomobject]@{
        Path = $file.FullName
        Bytes = $file.Length
        Sha256 = $actualSha256
    }
}

function Assert-TemnoSiglipModelFile {
    [CmdletBinding()]
    param(
        [Parameter(Mandatory)]
        [string]$Path
    )

    $vision = Assert-TemnoPinnedAssetFile -Path $Path -Label 'SigLIP 2 vision model' -ExpectedBytes $siglipModelBytes -ExpectedSha256 $siglipModelSha256
    $dir = Split-Path -Parent $vision.Path
    $text = Assert-TemnoPinnedAssetFile -Path (Join-Path $dir 'siglip2-base-patch16-256-text.onnx') -Label 'SigLIP 2 text model' -ExpectedBytes $siglipTextModelBytes -ExpectedSha256 $siglipTextModelSha256
    $tokenizer = Assert-TemnoPinnedAssetFile -Path (Join-Path $dir 'siglip2-tokenizer.model') -Label 'SigLIP 2 tokenizer' -ExpectedBytes $siglipTokenizerBytes -ExpectedSha256 $siglipTokenizerSha256

    return [pscustomobject]@{
        Path = $vision.Path
        Bytes = $vision.Bytes
        Sha256 = $vision.Sha256
        TextBytes = $text.Bytes
        TextSha256 = $text.Sha256
        TokenizerBytes = $tokenizer.Bytes
        TokenizerSha256 = $tokenizer.Sha256
    }
}

function Assert-TemnoSiglipPackageEntry {
    [CmdletBinding()]
    param(
        [Parameter(Mandatory)]
        [string]$PackagePath
    )

    $required = @(
        @{ Key = 'Vision';    Entry = $siglipPackageEntry;          Label = 'SigLIP 2 vision model'; Bytes = $siglipModelBytes;     Sha256 = $siglipModelSha256 },
        @{ Key = 'Text';      Entry = $siglipTextPackageEntry;      Label = 'SigLIP 2 text model';   Bytes = $siglipTextModelBytes; Sha256 = $siglipTextModelSha256 },
        @{ Key = 'Tokenizer'; Entry = $siglipTokenizerPackageEntry; Label = 'SigLIP 2 tokenizer';    Bytes = $siglipTokenizerBytes; Sha256 = $siglipTokenizerSha256 }
    )

    $verified = @{}
    Add-Type -AssemblyName System.IO.Compression.FileSystem
    $archive = [System.IO.Compression.ZipFile]::OpenRead($PackagePath)
    try {
        foreach ($item in $required) {
            $entry = $archive.Entries |
                Where-Object { $_.FullName.Replace('\', '/') -ieq $item.Entry } |
                Select-Object -First 1
            if ($null -eq $entry) {
                throw "Package '$PackagePath' does not contain $($item.Entry)."
            }
            if ($entry.Length -ne $item.Bytes) {
                throw "Packaged $($item.Label) is $($entry.Length) bytes; expected $($item.Bytes) bytes."
            }

            $stream = $entry.Open()
            $sha256 = [System.Security.Cryptography.SHA256]::Create()
            try {
                $actualSha256 = [BitConverter]::ToString($sha256.ComputeHash($stream)).Replace('-', '')
            }
            finally {
                $sha256.Dispose()
                $stream.Dispose()
            }

            if ($actualSha256 -ne $item.Sha256) {
                throw "Packaged $($item.Label) has SHA-256 $actualSha256; expected $($item.Sha256)."
            }

            $verified[$item.Key] = [pscustomobject]@{
                Entry = $item.Entry
                Bytes = $entry.Length
                Sha256 = $actualSha256
            }
        }
    }
    finally {
        $archive.Dispose()
    }

    return [pscustomobject]@{
        Entry = $verified['Vision'].Entry
        Bytes = $verified['Vision'].Bytes
        Sha256 = $verified['Vision'].Sha256
        TextBytes = $verified['Text'].Bytes
        TextSha256 = $verified['Text'].Sha256
        TokenizerBytes = $verified['Tokenizer'].Bytes
        TokenizerSha256 = $verified['Tokenizer'].Sha256
    }
}

function Assert-TemnoWhisperModelFile {
    [CmdletBinding()]
    param(
        [Parameter(Mandatory)]
        [string]$Path
    )

    $model = Get-Item -LiteralPath $Path -ErrorAction Stop
    if ($model.Length -ne $whisperModelBytes) {
        throw "Whisper model '$Path' is $($model.Length) bytes; expected $whisperModelBytes bytes."
    }

    $actualSha256 = (Get-FileHash -LiteralPath $model.FullName -Algorithm SHA256).Hash
    if ($actualSha256 -ne $whisperModelSha256) {
        throw "Whisper model '$Path' has SHA-256 $actualSha256; expected $whisperModelSha256. Delete the cached file and rerun the build to fetch the pinned payload."
    }

    return [pscustomobject]@{
        Path = $model.FullName
        Bytes = $model.Length
        Sha256 = $actualSha256
    }
}

function Assert-TemnoWhisperPackageEntry {
    [CmdletBinding()]
    param(
        [Parameter(Mandatory)]
        [string]$PackagePath
    )

    Add-Type -AssemblyName System.IO.Compression.FileSystem
    $archive = [System.IO.Compression.ZipFile]::OpenRead($PackagePath)
    try {
        $entry = $archive.Entries |
            Where-Object { $_.FullName.Replace('\', '/') -ieq $whisperPackageEntry } |
            Select-Object -First 1
        if ($null -eq $entry) {
            throw "Package '$PackagePath' does not contain $whisperPackageEntry."
        }
        if ($entry.Length -ne $whisperModelBytes) {
            throw "Packaged Whisper model is $($entry.Length) bytes; expected $whisperModelBytes bytes."
        }

        $stream = $entry.Open()
        $sha256 = [System.Security.Cryptography.SHA256]::Create()
        try {
            $actualSha256 = [BitConverter]::ToString($sha256.ComputeHash($stream)).Replace('-', '')
        }
        finally {
            $sha256.Dispose()
            $stream.Dispose()
        }
    }
    finally {
        $archive.Dispose()
    }

    if ($actualSha256 -ne $whisperModelSha256) {
        throw "Packaged Whisper model has SHA-256 $actualSha256; expected $whisperModelSha256."
    }

    return [pscustomobject]@{
        Entry = $whisperPackageEntry
        Bytes = $entry.Length
        Sha256 = $actualSha256
    }
}

function Get-TemnoMsixEntry {
    param(
        [Parameter(Mandatory)]
        [System.IO.Compression.ZipArchive]$Archive,

        [Parameter(Mandatory)]
        [string]$EntryName
    )

    $normalized = $EntryName.Replace('\', '/')
    return $Archive.Entries |
        Where-Object { $_.FullName.Replace('\', '/') -ieq $normalized } |
        Select-Object -First 1
}

function Get-TemnoMsixEntrySha256 {
    param(
        [Parameter(Mandatory)]
        [System.IO.Compression.ZipArchiveEntry]$Entry
    )

    $stream = $Entry.Open()
    $sha256 = [System.Security.Cryptography.SHA256]::Create()
    try {
        return [BitConverter]::ToString($sha256.ComputeHash($stream)).Replace('-', '')
    }
    finally {
        $sha256.Dispose()
        $stream.Dispose()
    }
}

function Assert-TemnoFfmpegPackage {
    param(
        [Parameter(Mandatory)]
        [string]$PackagePath,

        [Parameter(Mandatory)]
        $Pin
    )

    Add-Type -AssemblyName System.IO.Compression.FileSystem
    $archive = [System.IO.Compression.ZipFile]::OpenRead($PackagePath)
    try {
        foreach ($file in $Pin.Files) {
            $entry = Get-TemnoMsixEntry -Archive $archive -EntryName $file.Entry
            if ($null -eq $entry) {
                throw "Package '$PackagePath' does not contain $($file.Entry)."
            }

            $actual = Get-TemnoMsixEntrySha256 -Entry $entry
            if ($actual -ne $file.Sha256) {
                throw "Packaged $($file.Entry) has SHA-256 $actual; expected $($file.Sha256)."
            }
        }

        # Windows loads a DLL from ffmpeg.exe's own folder before System32 for most imports, so an
        # extra file there runs inside FFmpeg. The folder holds the pinned files and nothing else.
        $pinned = @($Pin.Files | ForEach-Object { $_.Entry.ToLowerInvariant() })
        $extra = @($archive.Entries | ForEach-Object { [System.Uri]::UnescapeDataString($_.FullName).Replace('\', '/') } |
            Where-Object { $_ -like 'ffmpeg/*' -and $_.ToLowerInvariant() -notin $pinned })
        if ($extra.Count -gt 0) {
            throw "Package '$PackagePath' carries unpinned files in ffmpeg/: $($extra -join ', ')."
        }

        $configure = Get-TemnoMsixEntry -Archive $archive -EntryName 'ffmpeg/configure.txt'
        $configureText = Read-TemnoMsixEntryText -Entry $configure
        foreach ($flag in @('--enable-gpl', '--enable-libx264', '--enable-libx265', '--disable-network', '--disable-protocols')) {
            if ($configureText -notlike "*$flag*") {
                throw "Packaged ffmpeg/configure.txt is missing $flag."
            }
        }
        if ($configureText -like '*--enable-nonfree*') {
            throw 'Packaged ffmpeg/configure.txt is a nonfree build.'
        }

        $source = Get-TemnoMsixEntry -Archive $archive -EntryName 'ffmpeg/source.txt'
        $sourceText = Read-TemnoMsixEntryText -Entry $source
        if ($sourceText -notlike "*$($Pin.SourceCommit)*") {
            throw "Packaged ffmpeg/source.txt does not name commit $($Pin.SourceCommit)."
        }
    }
    finally {
        $archive.Dispose()
    }
}

function Read-TemnoMsixEntryText {
    param(
        [Parameter(Mandatory)]
        [System.IO.Compression.ZipArchiveEntry]$Entry
    )

    $stream = $Entry.Open()
    try {
        $reader = New-Object System.IO.StreamReader($stream, [System.Text.Encoding]::UTF8, $true, 1024, $true)
        try { return $reader.ReadToEnd() }
        finally { $reader.Dispose() }
    }
    finally {
        $stream.Dispose()
    }
}

function Test-TemnoVcRuntimeDllName {
    param([Parameter(Mandatory)][string]$Name)
    $file = [System.IO.Path]::GetFileName($Name)
    return $file -match '^(?i)(vcruntime140(_\d+)?|msvcp140(_\d+|_atomic_wait|_codecvt_ids)?|vcomp140|concrt140|vccorlib140|msvcr1\d\d)\.dll$'
}

function Get-TemnoPeImportedDlls {
    param(
        [Parameter(Mandatory)][System.IO.Stream]$Stream,
        [Parameter(Mandatory)][long]$Length
    )
    if (-not ('Temno.Packaging.PeImports' -as [type])) {
        Add-Type -TypeDefinition @'
using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
namespace Temno.Packaging {
  public static class PeImports {
    public static string[] Read(Stream stream, long length) {
      if (length < 64) return new string[0];
      var cap = (int)Math.Min(length, 32L * 1024 * 1024);
      var cache = new byte[cap];
      var filled = 0;
      byte[] Take(int offset, int count) {
        var need = offset + count;
        if (need > cache.Length) throw new InvalidDataException("Import data is past the scanned prefix.");
        while (filled < need) {
          var read = stream.Read(cache, filled, need - filled);
          if (read <= 0) throw new EndOfStreamException();
          filled += read;
        }
        var slice = new byte[count];
        Buffer.BlockCopy(cache, offset, slice, 0, count);
        return slice;
      }
      int U16(byte[] b, int o) { return b[o] | (b[o + 1] << 8); }
      uint U32(byte[] b, int o) { return (uint)(b[o] | (b[o + 1] << 8) | (b[o + 2] << 16) | (b[o + 3] << 24)); }
      var dos = Take(0, 64);
      if (dos[0] != 0x4D || dos[1] != 0x5A) return new string[0];
      var lfanew = (int)U32(dos, 0x3C);
      if (lfanew <= 0 || lfanew + 24 > length) return new string[0];
      var pe = Take(lfanew, 24);
      if (pe[0] != 0x50 || pe[1] != 0x45) return new string[0];
      var sectionCount = U16(pe, 6);
      var optionalSize = U16(pe, 20);
      var optional = Take(lfanew + 24, optionalSize);
      var magic = U16(optional, 0);
      var dirOffset = magic == 0x20B ? 112 : 96;
      if (optional.Length < dirOffset + 16) return new string[0];
      var importRva = U32(optional, dirOffset + 8);
      var importSize = U32(optional, dirOffset + 12);
      if (importRva == 0) return new string[0];
      var sectionStart = lfanew + 24 + optionalSize;
      var va = new uint[sectionCount];
      var vsz = new uint[sectionCount];
      var raw = new uint[sectionCount];
      var rawSize = new uint[sectionCount];
      for (var i = 0; i < sectionCount; i++) {
        var row = Take(sectionStart + (i * 40), 40);
        vsz[i] = U32(row, 8);
        va[i] = U32(row, 12);
        rawSize[i] = U32(row, 16);
        raw[i] = U32(row, 20);
      }
      int Rva(uint rva) {
        for (var i = 0; i < sectionCount; i++) {
          var span = Math.Max(vsz[i], rawSize[i]);
          if (rva >= va[i] && rva < va[i] + span) return (int)(raw[i] + (rva - va[i]));
        }
        return -1;
      }
      var count = importSize >= 20 ? Math.Min((int)(importSize / 20), 256) : 64;
      var names = new List<string>();
      for (var i = 0; i < count; i++) {
        var desc = Rva(importRva + (uint)(i * 20));
        if (desc < 0 || desc + 20 > cap) break;
        var row = Take(desc, 20);
        var nameRva = U32(row, 12);
        if (nameRva == 0 && U32(row, 0) == 0 && U32(row, 16) == 0) break;
        var name = Rva(nameRva);
        if (name < 0 || name >= cap) continue;
        var bytes = new List<byte>();
        for (var n = 0; n < 260 && name + n < cap; n++) {
          var one = Take(name + n, 1)[0];
          if (one == 0) break;
          bytes.Add(one);
        }
        if (bytes.Count > 0) names.Add(Encoding.ASCII.GetString(bytes.ToArray()));
      }
      return names.ToArray();
    }
  }
}
'@
    }
    return @([Temno.Packaging.PeImports]::Read($Stream, $Length))
}

# ONNX Runtime crashes with msvcp140 older than 14.40. The five app-local DLLs come from the
# build machine's Visual C++ 2015-2022/2026 redistributable (System32). Rather than pinning one
# workstation's patch build (which breaks CI runners and other Windows PCs whenever Microsoft
# updates the redistributable), every staged and packaged DLL must be a valid Microsoft-signed
# x64 binary of the 14.x series at or above 14.40.0 whose OriginalFilename matches, and the
# built package must carry the exact bytes staged for that build.
$script:TemnoVcRuntimeFiles = @(
    'vcruntime140.dll',
    'vcruntime140_1.dll',
    'msvcp140.dll',
    'msvcp140_1.dll',
    'vcomp140.dll'
)
$script:TemnoVcRuntimeCrtFiles = @(
    'vcruntime140.dll',
    'vcruntime140_1.dll',
    'msvcp140.dll',
    'msvcp140_1.dll'
)
$script:TemnoVcRuntimeFloor = [version]'14.40.0.0'
$script:TemnoPeMachineAmd64 = 0x8664

function Get-TemnoPeMachine {
    param([Parameter(Mandatory)][string]$Path)

    $stream = [System.IO.File]::OpenRead($Path)
    try {
        if ($stream.Length -lt 64) { return 0 }
        $reader = New-Object System.IO.BinaryReader($stream)
        try {
            $dos = $reader.ReadBytes(64)
            if ($dos.Length -ne 64 -or $dos[0] -ne 0x4D -or $dos[1] -ne 0x5A) { return 0 }
            $peOffset = [BitConverter]::ToInt32($dos, 0x3C)
            if ($peOffset -lt 64 -or ($peOffset + 6) -gt $stream.Length) { return 0 }
            [void]$stream.Seek($peOffset, [System.IO.SeekOrigin]::Begin)
            $pe = $reader.ReadBytes(6)
            if ($pe.Length -ne 6 -or $pe[0] -ne 0x50 -or $pe[1] -ne 0x45 -or $pe[2] -ne 0 -or $pe[3] -ne 0) { return 0 }
            return [int][BitConverter]::ToUInt16($pe, 4)
        }
        finally {
            $reader.Dispose()
        }
    }
    finally {
        $stream.Dispose()
    }
}

function Get-TemnoX500RdnValues {
    param(
        [Parameter(Mandatory)][System.Security.Cryptography.X509Certificates.X500DistinguishedName]$Name,
        [Parameter(Mandatory)][string]$Oid,
        [Parameter(Mandatory)][string]$Prefix
    )

    $values = New-Object 'System.Collections.Generic.List[string]'
    if ($Name.PSObject.Methods.Name -contains 'EnumerateRelativeDistinguishedNames') {
        foreach ($rdn in $Name.EnumerateRelativeDistinguishedNames()) {
            if ($rdn.HasMultipleElements) { continue }
            if ($rdn.GetSingleElementType().Value -ceq $Oid) {
                $value = $rdn.GetSingleElementValue()
                if ($null -ne $value) { [void]$values.Add($value) }
            }
        }
        return , $values.ToArray()
    }

    foreach ($line in ($Name.Format($true) -split "`r?`n")) {
        $trimmed = $line.Trim()
        if ($trimmed.StartsWith("$Prefix=", [StringComparison]::Ordinal)) {
            [void]$values.Add($trimmed.Substring($Prefix.Length + 1).Trim('"'))
        }
    }
    return , $values.ToArray()
}

function Assert-TemnoVcRuntimeFile {
    param(
        [Parameter(Mandatory)][string]$Path,
        [Parameter(Mandatory)][string]$ExpectedName
    )

    if (-not (Test-Path -LiteralPath $Path -PathType Leaf)) {
        throw "VC++ runtime '$Path' does not exist."
    }

    $machine = Get-TemnoPeMachine -Path $Path
    if ($machine -ne $script:TemnoPeMachineAmd64) {
        $hex = ('0x{0:X4}' -f $machine)
        throw "VC++ runtime $ExpectedName ('$Path') is not an x64 PE image (machine $hex)."
    }

    $info = [System.Diagnostics.FileVersionInfo]::GetVersionInfo($Path)
    $parsed = [version]::new($info.FileMajorPart, $info.FileMinorPart, $info.FileBuildPart, $info.FilePrivatePart)
    if ($parsed.Major -ne 14 -or $parsed -lt $script:TemnoVcRuntimeFloor) {
        throw "VC++ runtime $ExpectedName is '$($info.FileVersion)' ($parsed). ONNX Runtime requires Microsoft VC++ 14.x at or above 14.40.0."
    }

    if ([string]::IsNullOrWhiteSpace($info.OriginalFilename) -or $info.OriginalFilename -ine $ExpectedName) {
        throw "VC++ runtime $ExpectedName ('$Path') has OriginalFilename '$($info.OriginalFilename)'; expected '$ExpectedName'."
    }

    $sig = Get-AuthenticodeSignature -LiteralPath $Path
    if ($null -eq $sig -or $sig.Status -ne 'Valid') {
        $status = if ($null -eq $sig) { 'Missing' } else { "$($sig.Status): $($sig.StatusMessage)" }
        throw "VC++ runtime $ExpectedName ('$Path') failed Authenticode verification ($status)."
    }
    if ($sig.SignatureType -notin @('Authenticode', 'Catalog')) {
        throw "VC++ runtime $ExpectedName ('$Path') has unsupported signature type '$($sig.SignatureType)'."
    }
    if ($null -eq $sig.SignerCertificate) {
        throw "VC++ runtime $ExpectedName ('$Path') signature carries no signer certificate."
    }

    $subjectOrgs = @(Get-TemnoX500RdnValues -Name $sig.SignerCertificate.SubjectName -Oid '2.5.4.10' -Prefix 'O')
    $subjectCns = @(Get-TemnoX500RdnValues -Name $sig.SignerCertificate.SubjectName -Oid '2.5.4.3' -Prefix 'CN')
    $issuerOrgs = @(Get-TemnoX500RdnValues -Name $sig.SignerCertificate.IssuerName -Oid '2.5.4.10' -Prefix 'O')
    if ($subjectOrgs.Count -ne 1 -or $subjectOrgs[0] -cne 'Microsoft Corporation' -or
        $subjectCns.Count -ne 1 -or $subjectCns[0] -cnotmatch '^Microsoft(\b| )' -or
        $issuerOrgs.Count -ne 1 -or $issuerOrgs[0] -cne 'Microsoft Corporation') {
        throw "VC++ runtime $ExpectedName ('$Path') is not signed by Microsoft Corporation (subject: '$($sig.SignerCertificate.Subject)'; issuer: '$($sig.SignerCertificate.Issuer)')."
    }

    $hash = (Get-FileHash -LiteralPath $Path -Algorithm SHA256).Hash
    return [pscustomobject]@{
        Name = $ExpectedName
        Version = $parsed.ToString()
        ParsedVersion = $parsed
        Sha256 = $hash
    }
}

function Assert-TemnoVcRuntimeSetConsistent {
    param([Parameter(Mandatory)][hashtable]$CheckedFiles)

    $crtPairs = @($script:TemnoVcRuntimeCrtFiles | ForEach-Object {
        $v = $CheckedFiles[$_].ParsedVersion
        "$($v.Major).$($v.Minor)"
    } | Sort-Object -Unique)
    if ($crtPairs.Count -ne 1) {
        $detail = @($script:TemnoVcRuntimeCrtFiles | ForEach-Object { "$_=$($CheckedFiles[$_].Version)" }) -join ', '
        throw "VC++ CRT runtime DLLs disagree on minor version ($detail)."
    }

    $distinctVersions = @($script:TemnoVcRuntimeFiles | ForEach-Object { $CheckedFiles[$_].Version } | Sort-Object -Unique)
    $hashes = [ordered]@{}
    foreach ($name in $script:TemnoVcRuntimeFiles) {
        $hashes[$name] = $CheckedFiles[$name].Sha256
    }

    return [pscustomobject]@{
        Version = ($distinctVersions -join ', ')
        Files = $hashes
    }
}

function Assert-TemnoVcRuntimePackaged {
    param(
        [Parameter(Mandatory)][string]$PackagePath,
        [System.Collections.IDictionary]$ExpectedHashes = $null
    )

    Add-Type -AssemblyName System.IO.Compression.FileSystem
    $extractDir = Join-Path ([System.IO.Path]::GetTempPath()) ('temno-vcruntime-verify-' + [Guid]::NewGuid().ToString('N'))
    $archive = [System.IO.Compression.ZipFile]::OpenRead($PackagePath)
    try {
        $present = New-Object 'System.Collections.Generic.HashSet[string]' ([StringComparer]::OrdinalIgnoreCase)
        foreach ($entry in $archive.Entries) {
            $normalized = $entry.FullName.Replace('\', '/')
            if ($normalized -notlike '*/*' -and (Test-TemnoVcRuntimeDllName $normalized)) {
                [void]$present.Add($normalized)
            }
        }

        New-Item -ItemType Directory -Path $extractDir -Force | Out-Null
        $checked = @{}
        foreach ($name in $script:TemnoVcRuntimeFiles) {
            $matches = @($archive.Entries | Where-Object { (Get-TemnoZipEntryExtractedName -FullName $_.FullName) -ieq $name })
            if ($matches.Count -eq 0) {
                throw "Package '$PackagePath' does not contain required VC++ runtime $name."
            }
            if ($matches.Count -gt 1 -or $matches[0].FullName -ine $name) {
                throw "Package '$PackagePath' must contain exactly one root entry for VC++ runtime $name."
            }

            $extractedPath = Join-Path $extractDir $name
            $entryStream = $matches[0].Open()
            try {
                $fileStream = [System.IO.File]::Open($extractedPath, [System.IO.FileMode]::CreateNew, [System.IO.FileAccess]::Write, [System.IO.FileShare]::None)
                try { $entryStream.CopyTo($fileStream) }
                finally { $fileStream.Dispose() }
            }
            finally {
                $entryStream.Dispose()
            }

            $info = Assert-TemnoVcRuntimeFile -Path $extractedPath -ExpectedName $name
            if ($null -ne $ExpectedHashes) {
                if (-not $ExpectedHashes.Contains($name)) {
                    throw "Expected VC++ runtime hash manifest is missing $name."
                }
                if ($info.Sha256 -ne $ExpectedHashes[$name]) {
                    throw "Packaged $name SHA-256 is $($info.Sha256); staged file was $($ExpectedHashes[$name])."
                }
            }
            $checked[$name] = $info
        }

        $manifest = Assert-TemnoVcRuntimeSetConsistent -CheckedFiles $checked

        $missing = New-Object System.Collections.Generic.List[string]
        foreach ($entry in @($archive.Entries)) {
            $file = [System.IO.Path]::GetFileName($entry.FullName)
            if ($file -notmatch '\.(dll|exe)$') { continue }
            $stream = $entry.Open()
            try {
                $imports = @(Get-TemnoPeImportedDlls -Stream $stream -Length $entry.Length)
            }
            catch {
                throw "Could not read imports of packaged '$($entry.FullName)': $($_.Exception.Message)"
            }
            finally { $stream.Dispose() }
            foreach ($import in $imports) {
                if ((Test-TemnoVcRuntimeDllName $import) -and -not $present.Contains([System.IO.Path]::GetFileName($import))) {
                    $missing.Add("$($entry.FullName) imports $import")
                }
            }
        }
        if ($missing.Count -gt 0) {
            throw "Package '$PackagePath' imports Visual C++ runtime DLLs it does not contain:`n$($missing -join "`n")"
        }

        return $manifest
    }
    finally {
        $archive.Dispose()
        if (Test-Path -LiteralPath $extractDir) {
            Remove-Item -LiteralPath $extractDir -Recurse -Force -ErrorAction SilentlyContinue
        }
    }
}

function Copy-TemnoVcRuntime {
    param(
        [Parameter(Mandatory)][string]$Destination,
        # Optional source directory override for offline tests; defaults to System32.
        [string]$SourceDirectory
    )

    if ([string]::IsNullOrWhiteSpace($SourceDirectory)) {
        $SourceDirectory = Join-Path $env:SystemRoot 'System32'
    }

    $staging = Join-Path ([System.IO.Path]::GetTempPath()) ('temno-vcruntime-stage-' + [Guid]::NewGuid().ToString('N'))
    New-Item -ItemType Directory -Path $staging -Force | Out-Null
    try {
        $checked = @{}
        foreach ($name in $script:TemnoVcRuntimeFiles) {
            $source = Join-Path $SourceDirectory $name
            if (-not (Test-Path -LiteralPath $source -PathType Leaf)) {
                throw "VC++ runtime '$source' is not on this machine, so the package cannot bundle it. Install the Microsoft Visual C++ Redistributable (x64) (14.40 or newer)."
            }
            $stagedFile = Join-Path $staging $name
            Copy-Item -LiteralPath $source -Destination $stagedFile -Force
            $checked[$name] = Assert-TemnoVcRuntimeFile -Path $stagedFile -ExpectedName $name
        }

        $manifest = Assert-TemnoVcRuntimeSetConsistent -CheckedFiles $checked
        New-Item -ItemType Directory -Path $Destination -Force | Out-Null
        foreach ($name in $script:TemnoVcRuntimeFiles) {
            Copy-Item -LiteralPath (Join-Path $staging $name) -Destination (Join-Path $Destination $name) -Force
        }
        return $manifest
    }
    finally {
        if (Test-Path -LiteralPath $staging) {
            Remove-Item -LiteralPath $staging -Recurse -Force -ErrorAction SilentlyContinue
        }
    }
}

function Assert-TemnoPackageRootNotices {
    param(
        [Parameter(Mandatory)]
        [string]$PackagePath,

        [Parameter(Mandatory)]
        [string]$RepoRoot,

        # The FFmpeg package's FFMPEG-SOURCE-NOTICES.md, which its build file places beside the app.
        [Parameter(Mandatory)]
        [string]$FfmpegNoticesPath
    )

    $expectedFiles = [ordered]@{}
    foreach ($name in 'THIRD-PARTY-NOTICES.md', 'LICENSE', 'NOTICE') { $expectedFiles[$name] = Join-Path $RepoRoot $name }
    $expectedFiles['FFMPEG-SOURCE-NOTICES.md'] = $FfmpegNoticesPath
    $names = @($expectedFiles.Keys)
    Add-Type -AssemblyName System.IO.Compression.FileSystem
    $archive = [System.IO.Compression.ZipFile]::OpenRead($PackagePath)
    try {
        foreach ($name in $names) {
            $entry = Get-TemnoMsixEntry -Archive $archive -EntryName $name
            if ($null -eq $entry) {
                throw "Package '$PackagePath' does not contain $name."
            }

            $expected = (Get-FileHash -LiteralPath $expectedFiles[$name] -Algorithm SHA256).Hash
            $actual = Get-TemnoMsixEntrySha256 -Entry $entry
            if ($actual -ne $expected) {
                throw "Packaged $name has SHA-256 $actual; expected $($expectedFiles[$name])'s $expected."
            }
        }
    }
    finally {
        $archive.Dispose()
    }
}

# The restored FFmpeg package's FFMPEG-SOURCE-NOTICES.md, which the package root must carry unchanged.
function Get-TemnoFfmpegNoticesPath {
    param(
        # What ensure-ffmpeg.ps1 returns.
        [Parameter(Mandatory)]
        $Pin
    )

    $globalPackages = @(& dotnet nuget locals global-packages --list) | Where-Object { $_ -match '^global-packages:' } | Select-Object -First 1
    if (-not $globalPackages) { throw 'dotnet nuget locals did not name the global packages folder.' }
    $notices = [System.IO.Path]::Combine(($globalPackages -replace '^global-packages:\s*', '').Trim(),
        $Pin.PackageId.ToLowerInvariant(), $Pin.PackageVersion.ToLowerInvariant(), 'FFMPEG-SOURCE-NOTICES.md')
    if (-not (Test-Path -LiteralPath $notices)) {
        throw "$($Pin.PackageId) $($Pin.PackageVersion) is not restored with FFMPEG-SOURCE-NOTICES.md ($notices)."
    }

    return $notices
}

# What the app in a ZIP was built as, read from the Temno.Core.dll at its root: its environment, its official-build
# stamp and the version it compares the update feed with. An MSIX's environment goes through
# Assert-TemnoArtifactEnvironment, which reads the same entry; a .zip there is a service package with a stamp file.
function Get-TemnoAppZipStamp {
    param(
        [Parameter(Mandatory)]
        [string]$PackagePath
    )

    Add-Type -AssemblyName System.IO.Compression.FileSystem
    $archive = [System.IO.Compression.ZipFile]::OpenRead($PackagePath)
    try {
        # Every entry an extractor could write to the root's Temno.Core.dll counts, however it is spelled.
        $entries = @($archive.Entries | Where-Object { (Get-TemnoZipEntryExtractedName -FullName $_.FullName) -ieq 'Temno.Core.dll' })
        if ($entries.Count -ne 1 -or $entries[0].FullName -cne 'Temno.Core.dll') {
            $found = @($entries | ForEach-Object { "'$($_.FullName)'" }) -join ', '
            throw "Package '$PackagePath' must carry exactly one Temno.Core.dll, at its root (found: $(if ($found) { $found } else { 'none' }))."
        }

        $bytes = Read-TemnoZipEntryBytes -Entry $entries[0]
    }
    finally {
        $archive.Dispose()
    }

    $source = "$PackagePath!Temno.Core.dll"
    $environment = Read-TemnoAssemblyEnvironment -Bytes $bytes -Source $source
    if ($null -ne $environment.Problem) { throw $environment.Problem }
    $official = Get-TemnoAssemblyMetadataValues -Bytes $bytes -Key 'TemnoOfficialBuild' -Source $source
    $version = Get-TemnoAssemblyMetadataValues -Bytes $bytes -Key 'TemnoAppVersion' -Source $source
    return [pscustomobject]@{
        Environment = $environment.Environment
        # Official only for the value true, as BuildProvenance reads it.
        Official = ($official.Count -eq 1 -and "$($official[0])".Trim() -ieq 'true')
        Version = $(if ($version.Count -eq 1) { "$($version[0])".Trim() } else { '' })
    }
}
