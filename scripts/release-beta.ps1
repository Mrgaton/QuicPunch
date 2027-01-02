#requires -Version 7.0
[CmdletBinding()]
param(
    [string]$CdnRoot,
    [string]$DotNetSdkVersion,
    [string]$LinuxDotNetSdkVersion,
    [string]$SigningKey,
    [string]$AndroidKeyStore,
    [string]$WslDistribution='Ubuntu',
    [switch]$AcceptAndroidSdkLicenses,
    [switch]$ReplaceBridge,
    [switch]$SkipLinux,
    [switch]$WithLinuxArm64,
    [switch]$CheckOnly,
    [switch]$Resume,
    [switch]$NoCommit
)
$ErrorActionPreference='Stop'
# Publicar una beta no pregunta nada. El dueño del repositorio acepta de forma permanente las licencias del
# SDK de Android, que hacen falta cuando hay que volver a descargarlo. Para no aceptarlas: -AcceptAndroidSdkLicenses:$false
if(!$PSBoundParameters.ContainsKey('AcceptAndroidSdkLicenses')){$PSBoundParameters.AcceptAndroidSdkLicenses=$true}
# Linux ARM64 se incluye si WSL está preparado para compilarlo.
if(!$PSBoundParameters.ContainsKey('WithLinuxArm64') -and !$SkipLinux -and !$Resume){
    Import-Module (Join-Path $PSScriptRoot 'ReleaseToolchain.psm1') -Force
    if(Test-LinuxArm64Ready $WslDistribution){$PSBoundParameters.WithLinuxArm64=$true}
    else{Write-Warning "Esta beta sale sin Linux ARM64: WSL ($WslDistribution) no está preparado (doc/deployment/auto-updates.md)."}
}
& (Join-Path $PSScriptRoot 'release.ps1') -Channel beta -SkipTests @PSBoundParameters
