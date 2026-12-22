#requires -Version 7.0
[CmdletBinding()]param([Parameter(Mandatory)][string]$Version,[Parameter(Mandatory)][long]$Build,[ValidateSet('stable','beta')][string]$Channel='stable',[switch]$Bridge,[string]$BaseUrl='https://cdn.gato.ovh/QuicNet/')
$ErrorActionPreference='Stop'
Import-Module (Join-Path $PSScriptRoot 'SecureDownload.psm1')
$repo=Split-Path $PSScriptRoot -Parent
$release="$Version-$Build$(if($Channel -eq 'beta'){'-beta'})"
$directory=Join-Path $repo ".artifacts/releases/$release/http-verification"
New-Item -ItemType Directory -Force $directory|Out-Null
Import-Module (Join-Path $PSScriptRoot 'ReleasePostQuantum.psm1') -Force
$feed=Get-ReleaseFeedName $Channel
$base=[uri]$BaseUrl
if($base.Scheme -ne 'https'){throw 'La verificación pública requiere HTTPS.'}
$manifestFile=Join-Path $directory $feed
Invoke-SecureDownload -Uri ([uri]::new($base,($feed+'?check='+[DateTimeOffset]::UtcNow.ToUnixTimeSeconds()))) -OutFile $manifestFile -TimeoutSec 60
$rsa=[Security.Cryptography.RSA]::Create()
try {
    $rsa.ImportFromPem([IO.File]::ReadAllText((Join-Path $repo 'QuicNet.Shared/Updates/release-public.pem')))
    $signed=Read-ReleaseManifest $manifestFile $rsa $Channel
} finally { $rsa.Dispose() }
$manifest=$signed.Manifest
if($manifest.version -cne $Version -or $manifest.build -ne $Build -or ($Bridge -and !$manifest.legacyBridge)){throw 'El CDN no devuelve la release esperada.'}
if ($manifest.legacyBridge) {
    $old=Get-ReleaseFeedName $Channel -Legacy
    $legacyFile=Join-Path $directory $old
    Invoke-SecureDownload -Uri ([uri]::new($base,($old+'?check='+[DateTimeOffset]::UtcNow.ToUnixTimeSeconds()))) -OutFile $legacyFile -TimeoutSec 60
    if ((Get-FileHash -LiteralPath $legacyFile).Hash -cne $signed.Hash) { throw 'Las rutas del puente no devuelven los mismos bytes.' }
}
foreach($entry in $manifest.artifacts.PSObject.Properties){
    $artifact=$entry.Value
    $isFfmpeg=$entry.Name -ceq 'ffmpeg-linux-x64'
    $companion=if($isFfmpeg){$artifact.source}else{$artifact.compressed}
    foreach($variant in @($artifact,$companion)){
        if(!$variant -or !$variant.url){throw "Falta un archivo firmado para $($entry.Name)."}
        $url=[uri]::new($base,[string]$variant.url)
        if($url.Scheme -ne 'https' -or $url.Authority -ne $base.Authority -or !$url.AbsolutePath.StartsWith($base.AbsolutePath+"releases/$release/") -or $url.Query -or $url.Fragment){throw 'URL de artefacto insegura.'}
        $file=Join-Path $directory ([IO.Path]::GetFileName($url.AbsolutePath))
        Invoke-SecureDownload -Uri $url -OutFile $file -TimeoutSec 300
        Assert-ReleaseDigest $file $variant
        if((Get-Item -LiteralPath $file).Length -ne $variant.size -or (Get-FileHash -LiteralPath $file -Algorithm SHA256).Hash -ine $variant.sha256){throw "Tamaño/hash público incorrecto: $url"}
    }
    if($isFfmpeg){
        Write-Host 'VERIFIED ffmpeg-linux-x64: HTTPS, executable and corresponding-source sizes and hashes.'
        continue
    }
    $packed=Join-Path $directory ([IO.Path]::GetFileName($artifact.compressed.url))
    $unpacked=Join-Path $directory ([IO.Path]::GetFileName($artifact.url)+'.verified')
    & dotnet run --project (Join-Path $repo 'QuicNet.ReleaseTools/QuicNet.ReleaseTools.csproj') -c Release --no-build -- decompress $packed $unpacked ([string]$artifact.size)
    if($LASTEXITCODE -ne 0){throw "No se pudo descomprimir."}
    Assert-ReleaseDigest $unpacked $artifact
    if((Get-FileHash -LiteralPath $unpacked -Algorithm SHA256).Hash -ine $artifact.sha256){throw 'La descompresión pública no coincide.'}
    Write-Host "VERIFIED $($entry.Name): HTTPS, raw/Zstandard sizes and hashes, decompressed hash."
}
$page=Invoke-SecureDownload -Uri ([uri]::new($base,('index.html?check='+[DateTimeOffset]::UtcNow.ToUnixTimeSeconds()))) -TimeoutSec 60
if(!$page.Content.Contains('Descargar QuicNet')){throw 'Falta la página de descarga.'}
$scriptMatch=[regex]::Match($page.Content,'src="([^"]*download\.js[^"]*)"')
if(!$scriptMatch.Success){throw 'Falta el módulo de descarga.'}
$scriptPath=$scriptMatch.Groups[1].Value
$assetDirectory=$scriptPath.Substring(0,$scriptPath.LastIndexOf('/')+1)
foreach($asset in @($scriptPath,($assetDirectory+'decompress-worker.js'),($assetDirectory+'vendor/zstddec-0.3.1.js'),($assetDirectory+'vendor/release-crypto.js'))){
    $response=Invoke-SecureDownload -Uri ([uri]::new($base,$asset)) -TimeoutSec 60
    if($response.Headers['Content-Type'] -notmatch 'javascript|ecmascript'){throw "MIME JavaScript incorrecto para $asset"}
}
Write-Host "VERIFIED published $Version ($Build) $Channel, RSA + ML-DSA-65 signatures and download page."
