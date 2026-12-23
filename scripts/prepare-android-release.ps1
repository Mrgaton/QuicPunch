#requires -Version 7.0
[CmdletBinding()]
param(
    [ValidatePattern('^\d+\.\d+\.\d+(?:-[a-zA-Z0-9.-]+)?$')]
    [string]$DotNetSdkVersion = '11.0.100',
    [switch]$AcceptAndroidSdkLicenses
)

$ErrorActionPreference = 'Stop'
$repo = Split-Path -Parent $PSScriptRoot
# Fuera del repositorio: son varios GB que se pueden volver a descargar y no deben sincronizarse.
$tools = Join-Path ([IO.Path]::GetTempPath()) 'QuicPunch/release-dependencies'
$sdk = Join-Path $tools 'android-sdk'
$jdk = Join-Path $tools 'android-jdk'
$project = Join-Path $repo 'QuicNet.AndroidApp/QuicNet.AndroidApp.csproj'

New-Item -ItemType Directory -Path $tools -Force | Out-Null
@{
    sdk = @{ version = $DotNetSdkVersion; rollForward = 'disable'; allowPrerelease = $true }
} | ConvertTo-Json | Set-Content -LiteralPath (Join-Path $tools 'global.json')

Push-Location -LiteralPath $tools
try {
    & dotnet build $project -t:InstallAndroidDependencies "-p:AndroidSdkDirectory=$sdk" `
        "-p:JavaSdkDirectory=$jdk" "-p:AcceptAndroidSDKLicenses=$($AcceptAndroidSdkLicenses.IsPresent)" `
        -p:AndroidDependencyInstallationTimeout=20 -v:minimal | Out-Host
    if ($LASTEXITCODE -ne 0) { throw 'No se pudieron preparar las herramientas de Android.' }
} finally {
    Pop-Location
}

$java = if ($IsWindows) { 'bin/java.exe' } else { 'bin/java' }
if (!(Test-Path -LiteralPath (Join-Path $jdk $java) -PathType Leaf) -or
    !(Get-ChildItem -LiteralPath (Join-Path $sdk 'build-tools') -Recurse -Filter 'apksigner.jar' -ErrorAction SilentlyContinue)) {
    throw 'El SDK o JDK de Android está incompleto. Para autorizar la instalación del SDK, usa -AcceptAndroidSdkLicenses.'
}

& (Join-Path $repo 'QuicNet.AndroidApp/prepare-tor-android.ps1') -Abi arm64-v8a | Out-Host
@{ AndroidSdkDirectory = $sdk; JavaSdkDirectory = $jdk }
