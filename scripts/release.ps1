#requires -Version 7.0
[CmdletBinding()]
param(
    [ValidateSet('stable','beta')][string]$Channel='stable',
    [string]$CdnRoot,
    [string]$DotNetSdkVersion='11.0.100',
    [string]$LinuxDotNetSdkVersion,
    [string]$SigningKey,
    [string]$AndroidKeyStore,
    [string]$WslDistribution='Ubuntu',
    [switch]$AcceptAndroidSdkLicenses,
    [switch]$ReplaceBridge,
    [switch]$SkipTests
)
$ErrorActionPreference='Stop'
$repo=Split-Path $PSScriptRoot -Parent
Set-Location -LiteralPath $repo
Import-Module (Join-Path $PSScriptRoot 'CdnDiscovery.psm1') -Force
Import-Module (Join-Path $PSScriptRoot 'ReleaseSecrets.psm1') -Force
Import-Module (Join-Path $PSScriptRoot 'ReleasePostQuantum.psm1') -Force
$Channel=$Channel.ToLowerInvariant()
if(!$IsWindows){throw 'Esta utilidad publica las tres plataformas desde Windows con Ubuntu en WSL.'}
$cdn=Resolve-CdnRoot -ExplicitPath $CdnRoot
if (!(Test-ReleaseAnchor)) { throw 'Falta el ancla ML-DSA-65.' }
$null=Get-ReleaseMlDsaKey -CdnRoot $cdn
$feeds=@(Get-ReleaseFeeds $cdn)
$bridge=(Test-ReleaseBridgeNeeded $feeds $Channel) -or $ReplaceBridge
if(!$SigningKey){
    $SigningKey=Get-DefaultReleaseSigningKeyPath
    if(!(Test-Path -LiteralPath $SigningKey)){$SigningKey=Join-Path $env:USERPROFILE '.quicnet-release-backup/release-private.pem'}
}
if(!$AndroidKeyStore){
    $AndroidKeyStore=Get-DefaultAndroidSigningKeyStorePath
    if(!(Test-Path -LiteralPath $AndroidKeyStore)){$AndroidKeyStore=Join-Path $env:USERPROFILE '.quicnet-release-backup/android-release.keystore'}
}
foreach($path in @($SigningKey,$AndroidKeyStore)){if(!(Test-Path -LiteralPath $path -PathType Leaf)){throw "Falta una identidad de firma existente: $path. Consulta doc/deployment/auto-updates.md."}}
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
function Run-Checked([string]$Command,[string[]]$Arguments){
    & $Command @Arguments
    if($LASTEXITCODE -ne 0){throw "$Command falló ($LASTEXITCODE). No se publicará la versión."}
}
if (!$SkipTests) {
    Run-Checked pwsh @('-NoProfile','-File',(Join-Path $PSScriptRoot 'test.ps1'),'-Tests','updates','-Configuration','Release')
    Run-Checked npm.cmd @('run','test:web')
    Run-Checked npm.cmd @('run','test:browser')
}
$androidTools = & (Join-Path $PSScriptRoot 'prepare-android-release.ps1') -DotNetSdkVersion $DotNetSdkVersion -AcceptAndroidSdkLicenses:$AcceptAndroidSdkLicenses
$mediaScript = (& wsl.exe -d $WslDistribution --exec wslpath -a (Join-Path $PSScriptRoot 'package-native-media-source.sh'))
if ($LASTEXITCODE -ne 0 -or !$mediaScript) { throw 'No se pudo localizar el empaquetador de fuentes multimedia en WSL.' }
Run-Checked wsl.exe @('-d',$WslDistribution,'--exec','bash',$mediaScript.Trim())
& (Join-Path $PSScriptRoot 'publish-updates.ps1') -Version $version -Build $build -Channel $Channel `
    -WithLinux -WslDistribution $WslDistribution -LocalOnly -Bridge:$bridge -ReplaceBridge:$ReplaceBridge -CdnRoot $cdn -DotNetSdkVersion $DotNetSdkVersion `
    -LinuxDotNetSdkVersion $LinuxDotNetSdkVersion -SigningKey $SigningKey -AndroidKeyStore $AndroidKeyStore -SkipTests:$SkipTests @androidTools
$distribution=Join-Path $repo ".artifacts/releases/$release/cdn"
& (Join-Path $PSScriptRoot 'publish-prepared-updates.ps1') -Distribution $distribution -CdnRoot $cdn -Channel $Channel -RequireAllPlatforms -ReplaceBridge:$ReplaceBridge
if (!$SkipTests) { & (Join-Path $PSScriptRoot 'verify-published-release.ps1') -Version $version -Build $build -Channel $Channel -Bridge:$bridge }
Write-Host "Publicación completada: $version (Build $build), $Channel."
