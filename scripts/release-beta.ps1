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
    [switch]$Resume
)
$ErrorActionPreference='Stop'
& (Join-Path $PSScriptRoot 'release.ps1') -Channel beta -SkipTests @PSBoundParameters
