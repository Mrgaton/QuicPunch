#requires -Version 7.0
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$Apk,
    [Parameter(Mandatory)][string]$ZipAlign,
    [ValidateSet('android-arm64', 'android-x64')][string]$RuntimeIdentifier = 'android-arm64'
)

$ErrorActionPreference = 'Stop'
$repo = Split-Path $PSScriptRoot -Parent
$apkPath = (Resolve-Path -LiteralPath $Apk).Path
$zipAlignPath = (Resolve-Path -LiteralPath $ZipAlign).Path
if ($RuntimeIdentifier -eq 'android-arm64') {
    $abi = 'arm64-v8a'
    $machine = 183
    $native = 'QuicPunch.AndroidProbe/native/arm64-v8a'
} else {
    $abi = 'x86_64'
    $machine = 62
    $native = 'QuicPunch.AndroidProbe/bin/native/x86_64'
}

function Get-EntrySha256($Entry) {
    $stream = $Entry.Open()
    try { [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($stream)) }
    finally { $stream.Dispose() }
}

function Confirm-ElfPageSize($Entry, [int]$ExpectedMachine) {
    $inputStream = $Entry.Open()
    $buffer = [IO.MemoryStream]::new()
    try {
        $inputStream.CopyTo($buffer)
        $bytes = $buffer.GetBuffer()
        if ($buffer.Length -lt 64 -or [BitConverter]::ToUInt32($bytes, 0) -ne 0x464C457F -or
            $bytes[4] -ne 2 -or $bytes[5] -ne 1 -or [BitConverter]::ToUInt16($bytes, 18) -ne $ExpectedMachine) {
            throw "Invalid ELF64 architecture in $($Entry.FullName)."
        }

        $tableOffset = [BitConverter]::ToUInt64($bytes, 32)
        $entrySize = [BitConverter]::ToUInt16($bytes, 54)
        $entryCount = [BitConverter]::ToUInt16($bytes, 56)
        if ($tableOffset -lt 64 -or $tableOffset -gt $buffer.Length -or $entrySize -lt 56 -or
            $entrySize * $entryCount -gt $buffer.Length - $tableOffset) {
            throw "Invalid ELF program headers in $($Entry.FullName)."
        }

        $loadCount = 0
        for ($index = 0; $index -lt $entryCount; $index++) {
            $header = [int]($tableOffset + $index * $entrySize)
            if ([BitConverter]::ToUInt32($bytes, $header) -ne 1) { continue }
            $loadCount++
            $fileOffset = [BitConverter]::ToUInt64($bytes, $header + 8)
            $address = [BitConverter]::ToUInt64($bytes, $header + 16)
            $alignment = [BitConverter]::ToUInt64($bytes, $header + 48)
            if ($alignment -lt 16384 -or $fileOffset % 16384 -ne $address % 16384) {
                throw "Unaligned 16 KiB ELF LOAD segment in $($Entry.FullName)."
            }
        }
        if (!$loadCount) { throw "Missing ELF LOAD segments in $($Entry.FullName)." }
    } finally {
        $buffer.Dispose()
        $inputStream.Dispose()
    }
}

$manifestPath = Join-Path $repo "$native/native-provenance.json"
$manifest = Get-Content -LiteralPath $manifestPath -Raw | ConvertFrom-Json
$libraryNames = @('libmsquic.so', 'libqp_transport.so', 'libqp_probe.so')
if ($manifest.rid -cne $RuntimeIdentifier -or $manifest.files.Count -ne $libraryNames.Count -or
    (Compare-Object ($libraryNames | Sort-Object) ($manifest.files.name | Sort-Object) -CaseSensitive)) {
    throw "Unexpected libraries in the native manifest for $RuntimeIdentifier."
}

$archive = [IO.Compression.ZipFile]::OpenRead($apkPath)
try {
    $manifestEntries = @($archive.Entries | Where-Object Name -CEQ 'native-provenance.json')
    if ($manifestEntries.Count -ne 1 -or $manifestEntries[0].FullName -cne 'assets/Assets/native-provenance.json' -or
        (Get-EntrySha256 $manifestEntries[0]) -cne (Get-FileHash -LiteralPath $manifestPath -Algorithm SHA256).Hash) {
        throw "The APK native manifest differs from the verified build for $RuntimeIdentifier."
    }

    $libraries = @{}
    foreach ($entry in $archive.Entries | Where-Object FullName -CLike 'lib/*.so') {
        if ($entry.FullName -cne "lib/$abi/$($entry.Name)" -or $libraries.ContainsKey($entry.Name)) {
            throw "Unexpected native library in $RuntimeIdentifier APK: $($entry.FullName)."
        }
        $libraries.Add($entry.Name, $entry)
        Confirm-ElfPageSize $entry $machine
    }

    foreach ($file in $manifest.files) {
        $entry = $libraries[$file.name]
        if (!$entry -or (Get-EntrySha256 $entry) -ine $file.sha256) {
            throw "The APK library $($file.name) differs from its native manifest."
        }
    }
    foreach ($name in @('libnettt_media.so', 'libavcodec.so', 'libavutil.so', 'libswscale.so')) {
        if (!$libraries.ContainsKey($name)) { throw "The APK is missing $name for $RuntimeIdentifier." }
    }
    $torLock = Get-Content -LiteralPath (Join-Path $repo 'QuicPunch.AndroidProbe/tor-runtime.lock.json') -Raw | ConvertFrom-Json
    if (!$libraries['libtor.so'] -or (Get-EntrySha256 $libraries['libtor.so']) -ine $torLock.librarySha256.$abi) {
        throw "The APK does not include pinned Tor $($torLock.version) for $RuntimeIdentifier."
    }
    if (!$libraries['liblyrebird.so'] -or (Get-EntrySha256 $libraries['liblyrebird.so']) -ine $torLock.lyrebirdSha256.$abi) {
        throw "The APK does not include pinned Lyrebird $($torLock.expertBundleVersion) for $RuntimeIdentifier."
    }
    foreach ($name in 'pt_config.json', 'lyrebird-license.txt') {
        if (!$archive.GetEntry("assets/tor/$name")) { throw "The APK is missing the Tor bridge asset $name." }
    }
} finally { $archive.Dispose() }

& $zipAlignPath -c -P 16 4 $apkPath
if ($LASTEXITCODE -ne 0) { throw 'APK 16 KiB ZIP alignment check failed.' }
Write-Host "Verified $RuntimeIdentifier APK: $($libraries.Count) ELF libraries, native provenance and 16 KiB ZIP alignment."
