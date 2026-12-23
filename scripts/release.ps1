#requires -Version 7.0
[CmdletBinding()]
param(
    [ValidateSet('stable','beta')][string]$Channel='stable',
    [string]$CdnRoot,
    [string]$DotNetSdkVersion,
    [string]$LinuxDotNetSdkVersion,
    [string]$SigningKey,
    [string]$AndroidKeyStore,
    [string]$WslDistribution='Ubuntu',
    [switch]$AcceptAndroidSdkLicenses,
    [switch]$ReplaceBridge,
    [switch]$SkipTests,
    # Comprueba requisitos y versión siguiente sin compilar ni publicar.
    [switch]$CheckOnly
)
$ErrorActionPreference='Stop'
$repo=Split-Path $PSScriptRoot -Parent
& (Join-Path $PSScriptRoot 'use-local-artifacts.ps1')
Set-Location -LiteralPath $repo
Import-Module (Join-Path $PSScriptRoot 'CdnDiscovery.psm1') -Force
Import-Module (Join-Path $PSScriptRoot 'ReleaseSecrets.psm1') -Force
Import-Module (Join-Path $PSScriptRoot 'ReleasePostQuantum.psm1') -Force
Import-Module (Join-Path $PSScriptRoot 'ReleaseProgress.psm1') -Force
Import-Module (Join-Path $PSScriptRoot 'ReleaseToolchain.psm1') -Force
$Channel=$Channel.ToLowerInvariant()
if(!$IsWindows){throw 'Esta utilidad publica las tres plataformas desde Windows con Ubuntu en WSL.'}
$statusPath=Join-Path $repo '.artifacts/release-status.json'
Start-ReleaseStatus $statusPath
$distribution=$null
try {
Start-ReleasePhase 'Comprobaciones previas'
$check=Test-ReleasePrerequisites -DotNetSdkVersion $DotNetSdkVersion -LinuxDotNetSdkVersion $LinuxDotNetSdkVersion `
    -WslDistribution $WslDistribution -CdnRoot $CdnRoot -AcceptAndroidSdkLicenses:$AcceptAndroidSdkLicenses
if (!(Test-ReleaseAnchor)) { $check.Problems.Add('Falta el ancla ML-DSA-65.') }
if(!$SigningKey){
    $SigningKey=Get-DefaultReleaseSigningKeyPath
    if(!(Test-Path -LiteralPath $SigningKey)){$SigningKey=Join-Path $env:USERPROFILE '.quicnet-release-backup/release-private.pem'}
}
if(!$AndroidKeyStore){
    $AndroidKeyStore=Get-DefaultAndroidSigningKeyStorePath
    if(!(Test-Path -LiteralPath $AndroidKeyStore)){$AndroidKeyStore=Join-Path $env:USERPROFILE '.quicnet-release-backup/android-release.keystore'}
}
foreach($path in @($SigningKey,$AndroidKeyStore)){if(!(Test-Path -LiteralPath $path -PathType Leaf)){$check.Problems.Add("Falta una identidad de firma existente: $path. Consulta doc/deployment/auto-updates.md.")}}
if($check.Problems.Count){throw ("No se puede publicar:`n - " + ($check.Problems -join "`n - "))}
$cdn=$check.Cdn
$DotNetSdkVersion=$check.Sdk
$LinuxDotNetSdkVersion=$check.LinuxSdk
$null=Get-ReleaseMlDsaKey -CdnRoot $cdn
$feeds=@(Get-ReleaseFeeds $cdn)
$bridge=(Test-ReleaseBridgeNeeded $feeds $Channel) -or $ReplaceBridge
[xml]$props=Get-Content -LiteralPath (Join-Path $repo 'Release.props')
$version=[version]$props.SelectSingleNode('/Project/PropertyGroup/ReleaseVersion').InnerText
$build=[long]$props.SelectSingleNode('/Project/PropertyGroup/ReleaseNumber').InnerText
foreach ($feed in $feeds) {
    $item=$feed.Manifest
    if([version]$item.version -gt $version){$version=[version]$item.version}
    $build=[Math]::Max($build,[long]$item.build)
}
$version="$( $version.Major ).$( $version.Minor ).$( $version.Build + 1 )"
$build++
$release="$version-$build$(if($Channel -eq 'beta'){'-beta'})"
Write-Host "Preparando $release ($Channel) para $cdn"
Write-Host "SDK: Windows $DotNetSdkVersion, Linux $LinuxDotNetSdkVersion"
Set-ReleaseStatus -Release $release
$uncommitted=@(git status --porcelain 2>$null).Count
if($uncommitted){Write-Host "Aviso: se compila la carpeta tal como está, con $uncommitted archivo(s) sin confirmar."}
if($CheckOnly){Complete-ReleaseStatus checked; return}
function Run-Checked([string]$Command,[string[]]$Arguments){
    & $Command @Arguments
    if($LASTEXITCODE -ne 0){throw "$Command falló ($LASTEXITCODE). No se publicará la versión."}
}
if (!$SkipTests) {
    Start-ReleasePhase 'Pruebas'
    Run-Checked pwsh @('-NoProfile','-File',(Join-Path $PSScriptRoot 'test.ps1'),'-Tests','updates','-Configuration','Release')
    Run-Checked npm.cmd @('run','test:web')
    Run-Checked npm.cmd @('run','test:browser')
}
Start-ReleasePhase 'Herramientas de Android'
$androidTools = & (Join-Path $PSScriptRoot 'prepare-android-release.ps1') -DotNetSdkVersion $DotNetSdkVersion -AcceptAndroidSdkLicenses:$AcceptAndroidSdkLicenses
Start-ReleasePhase 'Fuentes multimedia'
$mediaScript = (& wsl.exe -d $WslDistribution --exec wslpath -a (Join-Path $PSScriptRoot 'package-native-media-source.sh'))
if ($LASTEXITCODE -ne 0 -or !$mediaScript) { throw 'No se pudo localizar el empaquetador de fuentes multimedia en WSL.' }
Run-Checked wsl.exe @('-d',$WslDistribution,'--exec','bash',$mediaScript.Trim())
& (Join-Path $PSScriptRoot 'publish-updates.ps1') -Version $version -Build $build -Channel $Channel `
    -WithLinux -WslDistribution $WslDistribution -LocalOnly -Bridge:$bridge -ReplaceBridge:$ReplaceBridge -CdnRoot $cdn -DotNetSdkVersion $DotNetSdkVersion `
    -LinuxDotNetSdkVersion $LinuxDotNetSdkVersion -SigningKey $SigningKey -AndroidKeyStore $AndroidKeyStore -SkipTests:$SkipTests @androidTools
$distribution=Join-Path $repo ".artifacts/releases/$release/cdn"
Start-ReleasePhase 'Subir al CDN y activar'
& (Join-Path $PSScriptRoot 'publish-prepared-updates.ps1') -Distribution $distribution -CdnRoot $cdn -Channel $Channel -RequireAllPlatforms -ReplaceBridge:$ReplaceBridge
if (!$SkipTests) {
    Start-ReleasePhase 'Comprobar lo publicado'
    & (Join-Path $PSScriptRoot 'verify-published-release.ps1') -Version $version -Build $build -Channel $Channel -Bridge:$bridge
}
Complete-ReleaseStatus published
Write-Host "Publicación completada: $version (Build $build), $Channel."
} catch {
    $message=$_.Exception.Message
    if($distribution){$message+="`nLos paquetes ya están preparados. Comprueba el manifiesto del canal y reanuda sin recompilar:`n  pwsh -NoProfile -File scripts/publish-prepared-updates.ps1 -Distribution `"$distribution`" -CdnRoot `"$cdn`" -Channel $Channel -RequireAllPlatforms"}
    Complete-ReleaseStatus failed $message
    throw $message
}
