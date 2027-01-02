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
    [switch]$Resume,
    # No confirma en git la versión y los puentes nativos que escribe la publicación.
    [switch]$NoCommit
)
$ErrorActionPreference='Stop'
$repo=Split-Path $PSScriptRoot -Parent
Import-Module (Join-Path $PSScriptRoot 'ReleaseWorktree.psm1') -Force
if($IsWindows -and (Test-ReleasePathTooLong $repo)){
    $short=New-ShortReleasePath $repo
    Write-Host "La ruta del repositorio es demasiado larga para compilar: se publica a través de $short."
    try { & (Join-Path $short 'scripts/release.ps1') @PSBoundParameters } finally { Remove-ShortReleasePath $short }
    return
}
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
$propsPath=Join-Path $repo 'Release.props'
$propsBefore=$null
$resumeHint="pwsh -NoProfile -File scripts/$(if($Channel -eq 'beta'){'release-beta.ps1'}else{'release.ps1'}) -Resume$(if($ReplaceBridge){' -ReplaceBridge'})$(if($SkipLinux){' -SkipLinux'})"
# Lo que antes había que hacer a mano tras publicar: comprobar el CDN público y resumir el resultado.
function Complete-Publication([string]$Version,[long]$Build,[bool]$Bridge) {
    Start-ReleasePhase 'Comprobar lo publicado'
    $verified=& (Join-Path $PSScriptRoot 'verify-published-release.ps1') -Version $Version -Build $Build -Channel $Channel -Bridge:$Bridge -Quick:$SkipTests
    $commit=$null
    if(!$NoCommit){
        # La versión ya está publicada: un fallo al confirmar no la convierte en fallida.
        try { $commit=Save-ReleaseCommit -Repository $repo -Version $Version -Build $Build -Channel $Channel }
        catch { Write-Warning "Publicado, pero sin confirmar en git: $($_.Exception.Message)" }
    }
    $summary=[ordered]@{
        commit=$commit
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
    if($commit){Write-Host "  Confirmado en la rama $(git -C $repo branch --show-current), sin subir: $commit"}
    if($summary.changedFiles.Count){Write-Host "  Escritos durante la publicación y sin confirmar: $($summary.changedFiles -join ', ')"}
    Write-Host "  Archivos sin confirmar en total: $($summary.uncommitted)$(if($SkipTests){'. No se ejecutaron pruebas.'})"
}
# Un corte de red al subir no obliga a repetir nada a mano: se reintenta con los mismos paquetes.
function Publish-Prepared($Prepared) {
    for($attempt=1;;$attempt++){
        try {
            if(!(Test-ReleaseActivated -Prepared $Prepared -CdnRoot $cdn -Channel $Channel)){
                Start-ReleasePhase 'Comprobar antes de subir'
                & (Join-Path $PSScriptRoot 'publish-prepared-updates.ps1') -Distribution $Prepared.Distribution -CdnRoot $cdn -Channel $Channel -RequireAllPlatforms:(!$SkipLinux) -ReplaceBridge:$ReplaceBridge
            }
            return
        } catch {
            if($attempt -ge 3){throw}
            Write-Warning "La subida ha fallado (intento $attempt de 3): $($_.Exception.Message) Se reintenta en $(30*$attempt) s."
            Start-Sleep -Seconds (30*$attempt)
        }
    }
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
    Publish-Prepared $prepared
    $published=@(Get-ReleaseFeeds $cdn) | Where-Object Name -eq $feedName
    Complete-Publication $prepared.Version $prepared.Build ($published.Manifest.legacyBridge -eq $true)
    return
}
Start-ReleasePhase 'Comprobaciones previas'
$mainCheckout=Get-MainCheckout $repo
if($mainCheckout){
    $copied=@(Copy-ReleaseLocalInputs $mainCheckout $repo)
    if($copied){Write-Host "Copia de trabajo: traídos de $mainCheckout $($copied.Count) archivo(s) que git ignora."}
}
if(!(Test-Path -LiteralPath (Join-Path $repo '.env'))){Write-Warning 'No hay .env: la aplicación se compila sin la clave de registros.'}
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
$androidTools = & (Join-Path $PSScriptRoot 'prepare-android-release.ps1') -DotNetSdkVersion $DotNetSdkVersion -AcceptAndroidSdkLicenses:$AcceptAndroidSdkLicenses -WslDistribution $WslDistribution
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
# publish-updates escribe la versión antes de compilar: si no llega a preparar paquetes, se deshace.
$propsBefore=[IO.File]::ReadAllBytes($propsPath)
& (Join-Path $PSScriptRoot 'publish-updates.ps1') -Version $version -Build $build -Channel $Channel `
    -WithLinux:(!$SkipLinux) -WithLinuxArm64:$WithLinuxArm64 -WslDistribution $WslDistribution -LocalOnly -Bridge:$bridge -ReplaceBridge:$ReplaceBridge -CdnRoot $cdn -DotNetSdkVersion $DotNetSdkVersion `
    -LinuxDotNetSdkVersion $LinuxDotNetSdkVersion -SigningKey $SigningKey -AndroidKeyStore $AndroidKeyStore -SkipTests:$SkipTests @androidTools
$distribution=Join-Path $repo ".artifacts/releases/$release/cdn"
Publish-Prepared (Find-PreparedRelease -Releases (Join-Path $repo '.artifacts/releases') -Channel $Channel -Feed (Get-ReleaseFeedName $Channel))
Complete-Publication $version $build $bridge
} catch {
    $message=$_.Exception.Message
    if($propsBefore -and !$distribution){[IO.File]::WriteAllBytes($propsPath,$propsBefore)}
    if($distribution){$message+="`nLos paquetes ya están preparados. Reanuda sin recompilar (sube lo que falte y lo comprueba):`n  $resumeHint"}
    Complete-ReleaseStatus failed $message
    throw $message
}
