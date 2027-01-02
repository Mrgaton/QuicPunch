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
    # Publica solo Windows y Android. Los clientes Linux del canal no se actualizan hasta la siguiente versión con Linux.
    [switch]$SkipLinux,
    # Añade Linux ARM64, compilado en cruzado en WSL. Es opcional: una versión sin él no afecta a las demás plataformas.
    [switch]$WithLinuxArm64,
    # Comprueba requisitos y versión siguiente sin compilar ni publicar.
    [switch]$CheckOnly,
    # Termina el último intento con los paquetes ya preparados: sube lo que falte y lo comprueba.
    [switch]$Resume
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
Import-Module (Join-Path $PSScriptRoot 'ReleaseFinish.psm1') -Force
$Channel=$Channel.ToLowerInvariant()
if(!$IsWindows){throw 'Esta utilidad publica las tres plataformas desde Windows con Ubuntu en WSL.'}
$statusPath=Join-Path $repo '.artifacts/release-status.json'
Start-ReleaseStatus $statusPath
$started=[DateTime]::UtcNow
$distribution=$null
$resumeHint="pwsh -NoProfile -File scripts/$(if($Channel -eq 'beta'){'release-beta.ps1'}else{'release.ps1'}) -Resume$(if($ReplaceBridge){' -ReplaceBridge'})$(if($SkipLinux){' -SkipLinux'})"
# Lo que antes había que hacer a mano tras publicar: comprobar el CDN público y resumir el resultado.
function Complete-Publication([string]$Version,[long]$Build,[bool]$Bridge) {
    Start-ReleasePhase 'Comprobar lo publicado'
    $verified=& (Join-Path $PSScriptRoot 'verify-published-release.ps1') -Version $Version -Build $Build -Channel $Channel -Bridge:$Bridge -Quick:$SkipTests
    $summary=[ordered]@{
        packagesMB=$verified.Packages
        changedFiles=@(Get-ReleaseChangedFiles $repo $started)
        uncommitted=@(git status --porcelain 2>$null).Count
        check=$verified.Check
        page=$verified.Page
    }
    Set-ReleaseStatus -Summary $summary
    Complete-ReleaseStatus published
    Write-Host "Publicación completada: $Version (Build $Build), $Channel. Comprobación $($summary.check) de $($summary.page)"
    Write-Host ("  Paquetes (MB comprimidos): " + (($summary.packagesMB.GetEnumerator() | ForEach-Object { "$($_.Key) $($_.Value)" }) -join ', '))
    if($summary.changedFiles.Count){Write-Host "  Escritos durante la publicación y sin confirmar: $($summary.changedFiles -join ', ')"}
    Write-Host "  Archivos sin confirmar en total: $($summary.uncommitted)$(if($SkipTests){'. No se ejecutaron pruebas.'})"
}
try {
if($Resume){
    Start-ReleasePhase 'Reanudar lo preparado'
    $cdn=Resolve-CdnRoot -ExplicitPath $CdnRoot
    $feedName=Get-ReleaseFeedName $Channel
    $prepared=Find-PreparedRelease -Releases (Join-Path $repo '.artifacts/releases') -Channel $Channel -Feed $feedName
    Set-ReleaseStatus -Release $prepared.Name
    $distribution=$prepared.Distribution
    if($CheckOnly){Write-Host "Se reanudaría $($prepared.Name) en $cdn";Complete-ReleaseStatus checked;return}
    if(!(Test-ReleaseActivated -Prepared $prepared -CdnRoot $cdn -Channel $Channel)){
        Start-ReleasePhase 'Comprobar antes de subir'
        & (Join-Path $PSScriptRoot 'publish-prepared-updates.ps1') -Distribution $distribution -CdnRoot $cdn -Channel $Channel -RequireAllPlatforms:(!$SkipLinux) -ReplaceBridge:$ReplaceBridge
    }
    $published=@(Get-ReleaseFeeds $cdn) | Where-Object Name -eq $feedName
    Complete-Publication $prepared.Version $prepared.Build ($published.Manifest.legacyBridge -eq $true)
    return
}
Start-ReleasePhase 'Comprobaciones previas'
$check=Test-ReleasePrerequisites -DotNetSdkVersion $DotNetSdkVersion -LinuxDotNetSdkVersion $LinuxDotNetSdkVersion `
    -WslDistribution $WslDistribution -CdnRoot $CdnRoot -AcceptAndroidSdkLicenses:$AcceptAndroidSdkLicenses -SkipLinux:$SkipLinux -WithLinuxArm64:$WithLinuxArm64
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
if($WithLinuxArm64 -and $SkipLinux){throw 'Elige entre -WithLinuxArm64 y -SkipLinux.'}
if($bridge -and $SkipLinux){throw 'El puente necesita las tres plataformas: publica sin -SkipLinux.'}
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
Write-Host "SDK: Windows $DotNetSdkVersion$(if(!$SkipLinux){", Linux $LinuxDotNetSdkVersion"})"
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
# The same inputs give the same archive: reusing it needs no WSL and lets the upload link the previous copy.
$mediaArchive=Join-Path $repo '.artifacts/native-media-source.tar.gz'
$mediaStamp="$mediaArchive.inputs"
$mediaInputs=Get-ReleaseInputsFingerprint $repo @('native/media','scripts/build-native-media.sh','scripts/package-native-media-source.sh')
if ((Test-Path -LiteralPath $mediaArchive) -and (Test-Path -LiteralPath $mediaStamp) -and
    (Get-Content -LiteralPath $mediaStamp -Raw).Trim() -ceq $mediaInputs) {
    Write-Host 'Sin cambios desde la última vez.'
} else {
    $mediaScript = (& wsl.exe -d $WslDistribution --exec wslpath -a (Join-Path $PSScriptRoot 'package-native-media-source.sh'))
    if ($LASTEXITCODE -ne 0 -or !$mediaScript) { throw 'No se pudo localizar el empaquetador de fuentes multimedia en WSL.' }
    Run-Checked wsl.exe @('-d',$WslDistribution,'--exec','bash',$mediaScript.Trim())
    Set-Content -LiteralPath $mediaStamp -Value $mediaInputs
}
& (Join-Path $PSScriptRoot 'publish-updates.ps1') -Version $version -Build $build -Channel $Channel `
    -WithLinux:(!$SkipLinux) -WithLinuxArm64:$WithLinuxArm64 -WslDistribution $WslDistribution -LocalOnly -Bridge:$bridge -ReplaceBridge:$ReplaceBridge -CdnRoot $cdn -DotNetSdkVersion $DotNetSdkVersion `
    -LinuxDotNetSdkVersion $LinuxDotNetSdkVersion -SigningKey $SigningKey -AndroidKeyStore $AndroidKeyStore -SkipTests:$SkipTests @androidTools
$distribution=Join-Path $repo ".artifacts/releases/$release/cdn"
Start-ReleasePhase 'Comprobar antes de subir'
& (Join-Path $PSScriptRoot 'publish-prepared-updates.ps1') -Distribution $distribution -CdnRoot $cdn -Channel $Channel -RequireAllPlatforms:(!$SkipLinux) -ReplaceBridge:$ReplaceBridge
Complete-Publication $version $build $bridge
} catch {
    $message=$_.Exception.Message
    if($distribution){$message+="`nLos paquetes ya están preparados. Reanuda sin recompilar (sube lo que falte y lo comprueba):`n  $resumeHint"}
    Complete-ReleaseStatus failed $message
    throw $message
}
