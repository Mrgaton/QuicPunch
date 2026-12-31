param([ValidateSet('arm64-v8a', 'x86_64')][string]$Abi = 'arm64-v8a')

$ErrorActionPreference = 'Stop'
Import-Module (Join-Path $PSScriptRoot '../scripts/SecureDownload.psm1')

# Guardian Project publishes Android independently of the desktop Expert Bundle.
$torLock = Get-Content -LiteralPath (Join-Path $PSScriptRoot 'tor-runtime.lock.json') -Raw | ConvertFrom-Json
$version = $torLock.version
$uri = "https://repo.maven.apache.org/maven2/info/guardianproject/tor-android/$version/tor-android-$version.aar"
$archive = Join-Path ([IO.Path]::GetTempPath()) ("quicpunch-tor-" + [guid]::NewGuid().ToString('N') + '.aar')
$nativeDirectory = if ($Abi -eq 'x86_64') { 'bin/native' } else { 'native' }
$destination = Join-Path $PSScriptRoot "../QuicPunch.AndroidProbe/$nativeDirectory/$Abi/libtor.so"

# The executable is pinned by hash: one already prepared is the same one a new download would give.
if ((Test-Path -LiteralPath $destination) -and (Get-FileHash -LiteralPath $destination -Algorithm SHA256).Hash -ieq $torLock.librarySha256.$Abi) {
    Write-Host "Tor $version for Android $Abi is already prepared."
} else {
    try {
        Invoke-SecureDownload -Uri $uri -OutFile $archive
        if ((Get-FileHash -LiteralPath $archive -Algorithm SHA256).Hash -ine $torLock.archiveSha256) {
            throw 'Tor Android archive SHA-256 verification failed.'
        }
        Add-Type -AssemblyName System.IO.Compression.FileSystem
        $zip = [IO.Compression.ZipFile]::OpenRead($archive)
        try {
            $entry = $zip.GetEntry("jni/$Abi/libtor.so")
            if ($null -eq $entry) { throw "Tor Android archive has no $Abi executable." }
            $binary = $entry.Open()
            try {
                if ([Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($binary)) -ine $torLock.librarySha256.$Abi) {
                    throw "Tor Android executable SHA-256 verification failed for $Abi."
                }
            } finally { $binary.Dispose() }
            [IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($destination)) | Out-Null
            [IO.Compression.ZipFileExtensions]::ExtractToFile($entry, $destination, $true)
        }
        finally { $zip.Dispose() }
        Write-Host "Tor $version for Android $Abi prepared at $destination"
    }
    finally {
        if (Test-Path -LiteralPath $archive) { Remove-Item -LiteralPath $archive }
    }
}

$bundleVersion = $torLock.expertBundleVersion
$bundleArch = if ($Abi -eq 'arm64-v8a') { 'aarch64' } else { 'x86_64' }
$bridgeDirectory = Join-Path $PSScriptRoot "obj/tor-runtime/$Abi"
[IO.Directory]::CreateDirectory($bridgeDirectory) | Out-Null
$bundleFile = "tor-expert-bundle-android-$bundleArch-$bundleVersion.tar.gz"
$bundle = Join-Path $bridgeDirectory $bundleFile
if (!(Test-Path -LiteralPath $bundle) -or (Get-FileHash -LiteralPath $bundle -Algorithm SHA256).Hash -ine $torLock.expertBundleSha256.$Abi) {
    Invoke-SecureDownload -Uri "https://archive.torproject.org/tor-package-archive/torbrowser/$bundleVersion/$bundleFile" -OutFile $bundle
}
if ((Get-FileHash -LiteralPath $bundle -Algorithm SHA256).Hash -ine $torLock.expertBundleSha256.$Abi) {
    throw "Tor Expert Bundle SHA-256 verification failed for $Abi."
}
# Git for Windows ships a GNU tar that reads "C:" as a remote host; use the system one.
$tar = if ($env:OS -eq 'Windows_NT') { Join-Path $env:SystemRoot 'System32/tar.exe' } else { 'tar' }
& $tar -xf $bundle -C $bridgeDirectory tor/pluggable_transports/lyrebird tor/pluggable_transports/pt_config.json docs/lyrebird.txt
if ($LASTEXITCODE -ne 0) { throw "Could not extract Android Tor bridges for $Abi." }
$lyrebird = Join-Path $bridgeDirectory 'tor/pluggable_transports/lyrebird'
if ((Get-FileHash -LiteralPath $lyrebird -Algorithm SHA256).Hash -ine $torLock.lyrebirdSha256.$Abi) {
    throw "Lyrebird executable SHA-256 verification failed for $Abi."
}
Copy-Item -LiteralPath $lyrebird -Destination (Join-Path $bridgeDirectory 'liblyrebird.so') -Force
Write-Host "Tor bridges from Expert Bundle $bundleVersion prepared for Android $Abi."
