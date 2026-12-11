#requires -Version 7.0
[CmdletBinding()]
param(
    [string]$CdnRoot,
    [string]$DotNetSdkVersion='11.0.100',
    [string]$SigningKey,
    [string]$AndroidKeyStore,
    [string]$WslDistribution='Ubuntu',
    [switch]$AcceptAndroidSdkLicenses
)
$ErrorActionPreference='Stop'
& (Join-Path $PSScriptRoot 'release.ps1') -Channel beta -SkipTests @PSBoundParameters
