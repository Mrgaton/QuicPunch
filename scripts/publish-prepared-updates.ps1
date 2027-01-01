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
Import-Module (Join-Path $PSScriptRoot 'ReleaseArchitecture.psm1') -Force
Import-Module (Join-Path $PSScriptRoot 'ReleaseProgress.psm1') -Force
Import-Module (Join-Path $PSScriptRoot 'ReleaseHistory.psm1') -Force
$Distribution=[IO.Path]::GetFullPath($Distribution)
$cdn=Resolve-CdnRoot -ExplicitPath $CdnRoot
$Channel=$Channel.ToLowerInvariant()
$feed=Get-ReleaseFeedName $Channel
$legacyFeed=Get-ReleaseFeedName $Channel -Legacy
$lock=$null
$rsa=[Security.Cryptography.RSA]::Create()
try {
    $rsa.ImportFromPem([IO.File]::ReadAllText($PublicKeyPath))
    # Digests of files already read from the CDN. Under the lock nobody else writes there, so each
    # uploaded file is read back once and both digests are compared from that reading.
    $remote=@{}
    function Get-Digests([string]$Path) {
        $digests=Read-ReleaseDigests $Path
        if(!$digests.Sha3_384){$digests.Sha3_384=Get-ReleaseSha384 $Path}
        return $digests
    }
    function Assert-File([string]$Path,$Metadata) {
        if(!(Test-Path -LiteralPath $Path -PathType Leaf)){throw "Tamaño/hash incorrecto: $Path"}
        $actual=$remote[[IO.Path]::GetFullPath($Path)]
        if(!$actual){$actual=Get-Digests $Path}
        if($Metadata.sha3_384 -notmatch '^[0-9a-fA-F]{96}$' -or $actual.Sha3_384 -ine $Metadata.sha3_384){throw "El archivo no coincide con su SHA3-384 firmado: $Path"}
        if($Metadata.size -le 0 -or $Metadata.size -gt 512MB -or $Metadata.sha256 -notmatch '^[a-fA-F0-9]{64}$' -or
            $actual.Length -ne $Metadata.size -or $actual.Sha256 -ine $Metadata.sha256){throw "Tamaño/hash incorrecto: $Path"}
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
    # ARM64 is optional, but the application and its FFmpeg travel together.
    if (('linux-arm64' -cin $entries.Name) -ne ('ffmpeg-linux-arm64' -cin $entries.Name)) { throw 'Linux ARM64 necesita la aplicación y su FFmpeg.' }
    foreach($entry in $entries) {
        $file=Get-ReleaseFileName $entry.Name
        $artifact=$entry.Value
        if ($entry.Name -clike 'ffmpeg-*') {
            $sourceName=Get-FfmpegSourceName ($entry.Name -creplace '^ffmpeg-')
            if ($artifact.size -gt 64MB -or $artifact.source.url -cne "$releaseRelative/$sourceName") { throw 'Ruta o tamaño del paquete FFmpeg inválido.' }
            Assert-File (Join-Path $Distribution $artifact.source.url) $artifact.source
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
    # The CDN only stores the compressed packages: `url` identifies the original file, which every
    # consumer rebuilds from the .zst and checks against the signed size and hashes.
    $originals=@($entries | ForEach-Object { Split-Path $_.Value.url -Leaf })
    $uploads=@(Get-ChildItem -LiteralPath $releaseDir -File | Where-Object { $_.Extension -ne '.md' -and $_.Name -cnotin $originals })
    foreach($file in $uploads) {
        $existing=Join-Path $remoteRelease $file.Name
        if(!(Test-Path -LiteralPath $existing)){continue}
        $found=Get-Digests $existing
        if($found.Sha256 -ne (Get-FileHash -LiteralPath $file.FullName).Hash){throw "Artefacto inmutable distinto: $existing"}
        $remote[[IO.Path]::GetFullPath($existing)]=$found
    }
    # Copies are queued and sent together; all of them are in place and verified before any feed moves.
    $pending=[Collections.Generic.List[object]]::new()
    function Add-Upload([string]$Source,[string]$Destination,[string]$Previous) {
        $key=[IO.Path]::GetFullPath($Destination)
        # Resuming an interrupted upload: what already arrived intact is not sent again.
        if($remote[$key].Sha256 -ieq (Get-FileHash -LiteralPath $Source).Hash){Write-Host "    ya está en el CDN: $(Split-Path $Destination -Leaf)";return}
        $pending.Add([pscustomobject]@{Source=$Source;Destination=$key;Previous=$Previous})
    }
    function Send-Uploads {
        foreach($result in Send-ReleaseFiles $pending.ToArray()) {
            if(!$result.Digests.Sha3_384){$result.Digests.Sha3_384=Get-ReleaseSha384 $result.Destination}
            $remote[$result.Destination]=$result.Digests
        }
        $pending.Clear()
    }
    # Sources and notices rarely change between releases: an identical earlier file is linked, not uploaded.
    $earlier=@(Get-ChildItem -LiteralPath (Join-Path $cdn 'releases') -Directory -ErrorAction SilentlyContinue |
        Where-Object Name -ne $releaseName | Sort-Object LastWriteTimeUtc -Descending | Select-Object -First 3)
    function Find-Previous($File) {
        if($File.Extension -eq '.zst'){return $null}
        foreach($directory in $earlier) {
            $candidate=Get-Item -LiteralPath (Join-Path $directory.FullName $File.Name) -ErrorAction SilentlyContinue
            if($candidate -and $candidate.Length -eq $File.Length){return $candidate.FullName}
        }
    }
    foreach($file in $uploads){Add-Upload $file.FullName (Join-Path $remoteRelease $file.Name) (Find-Previous $file)}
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
        Add-Upload $file.FullName (Join-Path $cdn $relative)
    }
    Add-Upload $publicFile (Join-Path $cdn 'release-public.pem')
    # The application links to this page, so it must exist before any feed is activated.
    Add-Upload $previousPage (Join-Path $cdn 'versiones-anteriores.html')
    Start-ReleasePhase 'Subir al CDN y activar'
    Send-Uploads
    foreach($entry in $entries) {
        Assert-File (Join-Path $cdn $entry.Value.compressed.url) $entry.Value.compressed
        if ($entry.Name -clike 'ffmpeg-*') { Assert-File (Join-Path $cdn $entry.Value.source.url) $entry.Value.source }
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
    # The list of versions that the application can pin. It is a convenience: failing it never stops a release.
    function Save-History {
        try { $null=Update-ReleaseHistory -CdnRoot $cdn -Rsa $rsa }
        catch { Write-Warning "No se actualizó la lista de versiones: $($_.Exception.Message)" }
    }
    # Before the feeds move, so that the release they replace is kept.
    Save-History
    if (!$resume) { Activate-Feed $feed }
    Add-Upload $pageFile (Join-Path $cdn 'index.html')
    Send-Uploads
    if ($bridge) { Activate-Feed $legacyFeed }
    Save-History
    Write-Host "Publicado $($manifest.version) ($($manifest.build)), canal $Channel; paquetes preparados, firma y hashes verificados."
} finally {if ($lock) { $lock.Dispose() }; $rsa.Dispose()}
