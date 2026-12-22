#requires -Version 7.0
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$Distribution,
    [string]$CdnRoot,
    [ValidateSet('stable','beta')][string]$Channel='stable',
    [string]$PublicKeyPath=(Join-Path (Split-Path $PSScriptRoot -Parent) 'QuicNet.Shared/Updates/release-public.pem'),
    [switch]$RequireAllPlatforms,
    [switch]$ReplaceBridge
)
$ErrorActionPreference='Stop'
Import-Module (Join-Path $PSScriptRoot 'CdnDiscovery.psm1') -Force
Import-Module (Join-Path $PSScriptRoot 'ReleasePostQuantum.psm1') -Force
Import-Module (Join-Path $PSScriptRoot 'ReleaseProgress.psm1') -Force
$Distribution=[IO.Path]::GetFullPath($Distribution)
$cdn=Resolve-CdnRoot -ExplicitPath $CdnRoot
$Channel=$Channel.ToLowerInvariant()
$feed=Get-ReleaseFeedName $Channel
$legacyFeed=Get-ReleaseFeedName $Channel -Legacy
$lock=$null
$rsa=[Security.Cryptography.RSA]::Create()
try {
    $rsa.ImportFromPem([IO.File]::ReadAllText($PublicKeyPath))
    function Assert-File([string]$Path,$Metadata) {
        Assert-ReleaseDigest $Path $Metadata
        if($Metadata.size -le 0 -or $Metadata.size -gt 512MB -or $Metadata.sha256 -notmatch '^[a-fA-F0-9]{64}$' -or !(Test-Path -LiteralPath $Path -PathType Leaf) -or
            (Get-Item -LiteralPath $Path).Length -ne $Metadata.size -or (Get-FileHash -LiteralPath $Path -Algorithm SHA256).Hash -ine $Metadata.sha256){throw "Tamaño/hash incorrecto: $Path"}
    }
    $manifestPath=Join-Path $Distribution $feed
    $signed=Read-ReleaseManifest $manifestPath $rsa $Channel
    $manifest=$signed.Manifest
    $bridge=$manifest.legacyBridge -eq $true
    if($manifest.schema -ne 1 -or $manifest.channel -cne $Channel -or $manifest.version -notmatch '^\d+\.\d+\.\d+$' -or $manifest.build -lt 2){throw 'Identidad de manifiesto inválida.'}
    $releaseName="$($manifest.version)-$($manifest.build)$(if($Channel -eq 'beta'){'-beta'})"
    $releaseRelative="releases/$releaseName"
    $releaseDir=Join-Path $Distribution $releaseRelative
    $entries=@($manifest.artifacts.PSObject.Properties)
    if(!$entries.Count){throw 'No hay artefactos.'}
    if ($RequireAllPlatforms -or $bridge) {
        foreach ($required in @('win-x64','linux-x64','android-arm64','ffmpeg-linux-x64')) {
            if ($required -cnotin $entries.Name) { throw "Falta la plataforma obligatoria: $required." }
        }
    }
    foreach($entry in $entries) {
        $file=switch -CaseSensitive ($entry.Name){'win-x64'{'QuicNet-win-x64.exe'}'linux-x64'{'QuicNet-linux-x64.bin'}'android-arm64'{'QuicNet-android-arm64.apk'}'ffmpeg-linux-x64'{'QuicNet-ffmpeg-linux-x64.bin'}default{throw 'Plataforma desconocida.'}}
        $artifact=$entry.Value
        if ($entry.Name -ceq 'ffmpeg-linux-x64') {
            if ($artifact.url -cne "$releaseRelative/$file" -or $artifact.size -gt 64MB -or
                $artifact.source.url -cne "$releaseRelative/ffmpeg-linux-source.tar.gz") { throw 'Ruta o tamaño del paquete FFmpeg inválido.' }
            Assert-File (Join-Path $Distribution $artifact.url) $artifact
            Assert-File (Join-Path $Distribution $artifact.source.url) $artifact.source
            continue
        }
        if($artifact.url -cne "$releaseRelative/$file" -or $artifact.compressed.url -cne "$releaseRelative/$file.zst" -or
            $artifact.compressed.algorithm -cne 'zstd' -or $artifact.compressed.windowLog -lt 10 -or $artifact.compressed.windowLog -gt 27){throw 'Ruta o compresión de artefacto inválida.'}
        Assert-File (Join-Path $Distribution $artifact.url) $artifact
        Assert-File (Join-Path $Distribution $artifact.compressed.url) $artifact.compressed
    }
    # Serialize both channels. A half-activated bridge can only be completed
    # with its exact original envelope, never by re-signing the same build.
    $lock=[IO.FileStream]::new((Join-Path $cdn '.quicnet-publish.lock'),[IO.FileMode]::OpenOrCreate,
        [IO.FileAccess]::ReadWrite,[IO.FileShare]::None,1,[IO.FileOptions]::DeleteOnClose)
    $feeds=@(Get-ReleaseFeeds $cdn $PublicKeyPath)
    $current=$feeds | Where-Object Name -eq $feed
    $old=$feeds | Where-Object Name -eq $legacyFeed
    if ($ReplaceBridge -and !$bridge) { throw 'Para reemplazar el puente hace falta una distribución preparada como puente.' }
    $resume=$bridge -and $current.Hash -ceq $signed.Hash -and $old.Hash -cne $signed.Hash
    foreach ($other in $feeds | Where-Object { !$_.Legacy -and $_.Channel -ne $Channel }) {
        $null=Test-ReleaseBridgeNeeded $feeds $other.Channel
    }
    if (!$resume) {
        $needed=Test-ReleaseBridgeNeeded $feeds $Channel
        # Moving the frozen legacy feed to a newer bridge is always an explicit decision.
        if ($bridge -ne $needed -and !($bridge -and $ReplaceBridge)) {
            throw 'El canal ya tiene un puente, o necesita uno primero. Usa -ReplaceBridge solo para sustituir el puente publicado.'
        }
    }
    foreach ($previous in $feeds) {
        if ($resume -and $previous.Name -eq $feed) { continue }
        if ($manifest.build -le $previous.Manifest.build) { throw "Build debe superar el publicado en $($previous.Name)." }
    }
    $remoteRelease=Join-Path $cdn $releaseRelative
    foreach($file in Get-ChildItem -LiteralPath $releaseDir -File | Where-Object Extension -NE '.md') {
        $existing=Join-Path $remoteRelease $file.Name
        if((Test-Path -LiteralPath $existing) -and (Get-FileHash -LiteralPath $existing).Hash -ne (Get-FileHash -LiteralPath $file.FullName).Hash){throw "Artefacto inmutable distinto: $existing"}
    }
    function Copy-Verified([string]$Source,[string]$Destination) {
        [IO.Directory]::CreateDirectory((Split-Path $Destination -Parent))|Out-Null
        $temporary=$Destination+'.'+[guid]::NewGuid().ToString('N')+'.partial'
        Copy-ReleaseFile $Source $temporary
        if((Get-FileHash -LiteralPath $Source).Hash -ne (Get-FileHash -LiteralPath $temporary).Hash){throw 'La copia del CDN no coincide.'}
        [IO.File]::Move($temporary,$Destination,$true)
    }
    foreach($file in Get-ChildItem -LiteralPath $releaseDir -File | Where-Object Extension -NE '.md'){Copy-Verified $file.FullName (Join-Path $remoteRelease $file.Name)}
    # Never infer a feed from the directory contents. Only copy the portal
    # files referenced by this version, including during interrupted uploads.
    $pageFile=Join-Path $Distribution 'index.html'
    $page=[IO.File]::ReadAllText($pageFile)
    $previousPage=Join-Path $Distribution 'versiones-anteriores.html'
    if (![IO.File]::Exists($previousPage)) { throw 'Falta la página de versiones anteriores.' }
    $assetMatch=[regex]::Match($page,'src="(web-assets/[a-zA-Z0-9.-]+)/download\.js"')
    if (!$assetMatch.Success -or !$assetMatch.Groups[1].Value.StartsWith("web-assets/$releaseName-")) {
        throw 'El portal no referencia los recursos de esta versión.'
    }
    $assetPrefix=$assetMatch.Groups[1].Value
    $assets=Join-Path $Distribution $assetPrefix
    $publicFile=Join-Path $Distribution 'release-public.pem'
    if ((Get-FileHash -LiteralPath $publicFile).Hash -cne (Get-FileHash -LiteralPath $PublicKeyPath).Hash) { throw 'El portal contiene otra clave RSA.' }
    $expectedAnchor=[Convert]::ToBase64String([IO.File]::ReadAllBytes((Join-Path (Split-Path $PSScriptRoot -Parent) 'QuicNet.Shared/Updates/release-mldsa65.der')))
    if (![IO.File]::ReadAllText((Join-Path $assets 'download.js')).Contains($expectedAnchor)) { throw 'Falta el ancla ML-DSA-65 del portal.' }
    foreach($file in Get-ChildItem -LiteralPath $assets -Recurse -File) {
        if ($file.Extension -notin @('.js','.css','.txt','.wasm','.svg','.png','.woff2')) { continue }
        $relative=[IO.Path]::GetRelativePath($Distribution,$file.FullName)
        Copy-Verified $file.FullName (Join-Path $cdn $relative)
    }
    Copy-Verified $publicFile (Join-Path $cdn 'release-public.pem')
    # The application links to this page, so it must exist before any feed is activated.
    Copy-Verified $previousPage (Join-Path $cdn 'versiones-anteriores.html')
    foreach($entry in $entries) {
        Assert-File (Join-Path $cdn $entry.Value.url) $entry.Value
        $companion=if ($entry.Name -ceq 'ffmpeg-linux-x64') {$entry.Value.source} else {$entry.Value.compressed}
        Assert-File (Join-Path $cdn $companion.url) $companion
    }
    function Activate-Feed([string]$Name) {
        $destination=Join-Path $cdn $Name
        $temporary=$destination+'.'+[guid]::NewGuid().ToString('N')+'.partial'
        try {
            [IO.File]::WriteAllBytes($temporary,$signed.Bytes)
            if ((Get-FileHash -LiteralPath $temporary).Hash -cne $signed.Hash) { throw 'El manifiesto copiado no coincide.' }
            [IO.File]::Move($temporary,$destination,$true)
        } finally { [IO.File]::Delete($temporary) }
    }
    if (!$resume) { Activate-Feed $feed }
    Copy-Verified $pageFile (Join-Path $cdn 'index.html')
    if ($bridge) { Activate-Feed $legacyFeed }
    Write-Host "Publicado $($manifest.version) ($($manifest.build)), canal $Channel; paquetes preparados, firma y hashes verificados."
} finally {if ($lock) { $lock.Dispose() }; $rsa.Dispose()}
