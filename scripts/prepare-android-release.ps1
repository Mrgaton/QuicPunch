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

Import-Module (Join-Path $PSScriptRoot 'ReleaseToolchain.psm1')
# InstallAndroidDependencies no repara un JDK al que le faltan programas: se borra entero para que lo baje de nuevo.
if (Test-Path -LiteralPath $jdk) {
    $missing = @(Get-MissingAndroidJdkFiles $jdk)
    if ($missing) {
        Write-Host "El JDK de Android está incompleto (falta $($missing -join ', ')). Se vuelve a descargar."
        Remove-Item -LiteralPath $jdk -Recurse -Force
    }
}

foreach ($folder in @(Get-BrokenAndroidSdkFolders $sdk)) {
    Write-Host "El SDK de Android está incompleto. Se repone $(Split-Path $folder -Leaf)."
    Remove-Item -LiteralPath $folder -Recurse -Force
}
# Reponer con descarga exige aceptar las licencias otra vez; las platform-tools ya instaladas en el equipo valen igual.
$platformTools = Join-Path $sdk 'platform-tools'
$installed = Join-Path ([Environment]::GetFolderPath('LocalApplicationData')) 'Android/Sdk/platform-tools'
$adb = if ($IsWindows) { 'adb.exe' } else { 'adb' }
if (!(Test-Path -LiteralPath $platformTools) -and (Test-Path -LiteralPath (Join-Path $installed $adb))) {
    New-Item -ItemType Directory -Path $sdk -Force | Out-Null
    Copy-Item -LiteralPath $installed -Destination $platformTools -Recurse
    # Sin este dato el instalador no reconoce la carpeta e intenta descargarla.
    $metadata = Join-Path $platformTools 'source.properties'
    if (!(Test-Path -LiteralPath $metadata) -and (@(& (Join-Path $platformTools $adb) --version) -join "`n") -cmatch '(?m)^Version (\d+\.\d+\.\d+)') {
        Set-Content -LiteralPath $metadata -Value "Pkg.Revision=$($Matches[1])`nPkg.Path=platform-tools"
    }
    Write-Host "platform-tools copiadas de $installed"
}

Push-Location -LiteralPath $tools
try {
    & dotnet build $project -t:InstallAndroidDependencies "-p:AndroidSdkDirectory=$sdk" `
        "-p:JavaSdkDirectory=$jdk" "-p:AcceptAndroidSDKLicenses=$($AcceptAndroidSdkLicenses.IsPresent)" `
        -p:AndroidDependencyInstallationTimeout=20 -v:minimal | Out-Host
    if ($LASTEXITCODE -ne 0) { throw 'No se pudieron preparar las herramientas de Android. Si pide aceptar las licencias del SDK, repite con -AcceptAndroidSdkLicenses.' }
} finally {
    Pop-Location
}

if (@(Get-MissingAndroidJdkFiles $jdk) -or @(Get-BrokenAndroidSdkFolders $sdk) -or
    !(Test-Path -LiteralPath (Join-Path $sdk 'platform-tools')) -or
    !(Get-ChildItem -LiteralPath (Join-Path $sdk 'build-tools') -Recurse -Filter 'apksigner.jar' -ErrorAction SilentlyContinue)) {
    throw 'El SDK o JDK de Android está incompleto. Para autorizar la instalación del SDK, usa -AcceptAndroidSdkLicenses.'
}

& (Join-Path $repo 'QuicNet.AndroidApp/prepare-tor-android.ps1') -Abi arm64-v8a | Out-Host
@{ AndroidSdkDirectory = $sdk; JavaSdkDirectory = $jdk }
