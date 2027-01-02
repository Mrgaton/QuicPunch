#requires -Version 7.0
[CmdletBinding()]
param(
    [Parameter(Mandatory)][ValidateSet('win-x64','linux-x64','linux-arm64')][string]$Platform,
    [Parameter(Mandatory)][string]$Version,
    [Parameter(Mandatory)][long]$Build,
    [ValidateSet('stable','beta')][string]$Channel='stable',
    [string]$OutputDirectory,
    [string]$DotNetSdkVersion='11.0.100',
    [switch]$SkipTests
)
$ErrorActionPreference='Stop'
if (($Platform -eq 'win-x64') -ne $IsWindows) { throw 'Native AOT debe compilarse en el sistema de destino. Usa Windows/WSL o importa una distribución firmada del otro equipo.' }
$linux=$Platform -ne 'win-x64'
$repo=Split-Path $PSScriptRoot -Parent
Import-Module (Join-Path $PSScriptRoot 'ReleaseArchitecture.psm1') -Force
if ($linux) { $ffmpegName=Get-ReleaseFileName "ffmpeg-$Platform" }
& (Join-Path $PSScriptRoot 'use-local-artifacts.ps1')
if (!$OutputDirectory) { $OutputDirectory=Join-Path $repo ".artifacts/releases/$Version-$Build$(if($Channel -eq 'beta'){'-beta'})/$(Get-ReleaseFolder $Platform)" }
$OutputDirectory=[IO.Path]::GetFullPath($OutputDirectory)
$work=Split-Path $OutputDirectory -Parent
$native=Join-Path $work "native-$Platform"
$dependencies=Join-Path $work "dependencies-$Platform"
$sdkHost=Join-Path $work "sdk-host-$Platform"
New-Item -ItemType Directory -Force $native,$sdkHost | Out-Null
[IO.File]::WriteAllText((Join-Path $sdkHost 'global.json'),(@{sdk=@{version=$DotNetSdkVersion;rollForward='disable';allowPrerelease=$true}}|ConvertTo-Json))
$common=@("-p:ReleaseVersion=$Version","-p:ReleaseNumber=$Build","-p:ReleaseChannel=$Channel","-p:BaseOutputPath=bin/updates/",'-p:NuGetAudit=false')
# ARM64 se compila en cruzado desde x64: las bibliotecas nativas no son las del equipo.
if($linux){$common+="-p:QuicNativeRid=$Platform"}
function Run-DotNet([string[]]$Arguments) {
    Push-Location $sdkHost
    try { & dotnet @Arguments; if($LASTEXITCODE -ne 0){throw "dotnet falló ($LASTEXITCODE)."} } finally {Pop-Location}
}
$project=Join-Path $repo 'QuicNet/QuicNet.csproj'
if($linux){
    & bash (Join-Path $repo 'scripts/build-native-media.sh') $Platform
    if($LASTEXITCODE -ne 0){throw 'No se pudo compilar el visor FFmpeg de Linux.'}
    & bash (Join-Path $repo 'scripts/build-linux-ffmpeg.sh') $OutputDirectory ($Platform -replace '^linux-')
    if($LASTEXITCODE -ne 0){throw 'No se pudo compilar o verificar el paquete FFmpeg para el usuario.'}
}
Run-DotNet (@('publish',$project,'-r',$Platform,'-c','Release','--self-contained','true','-p:PublishAot=false','-o',$dependencies,'-v','minimal')+$common)
$names=if($Platform -eq 'win-x64'){@('msquic.dll','qp_transport.dll','e_sqlite3.dll','Photino.Native.dll','WebView2Loader.dll','wintun.dll','nettt_media.dll','avcodec-62.dll','avfilter-11.dll','avutil-60.dll','swscale-9.dll','libwinpthread-1.dll')}else{@('libmsquic.so','libqp_transport.so','libe_sqlite3.so','Photino.Native.so','libnettt_media.so','libavcodec.so.62','libavutil.so.60','libswscale.so.9','libnuma.so.1','quicnet-screencast')}
foreach($name in $names){Copy-Item -LiteralPath (Join-Path $dependencies $name) -Destination (Join-Path $native $name) -Force}
if($linux){
    Copy-Item -LiteralPath (Join-Path $OutputDirectory $ffmpegName) -Destination (Join-Path $native 'ffmpeg') -Force
    # Una biblioteca de otra arquitectura solo se notaría al abrir el programa en el equipo de destino.
    foreach($name in $names+'ffmpeg'){Assert-LinuxArchitecture (Join-Path $native $name) $Platform}
}
$nativeManifest = Join-Path $native 'native-provenance.json'
Copy-Item -LiteralPath (Join-Path $dependencies 'native-provenance.json') -Destination $nativeManifest -Force
$nativeQuic = Get-Content -LiteralPath $nativeManifest -Raw | ConvertFrom-Json
if ($nativeQuic.rid -cne $Platform) { throw 'La plataforma del manifiesto nativo no coincide con el destino.' }
Run-DotNet (@('publish',$project,'-r',$Platform,'-c','Release','-p:PublishAot=true',"-p:NativeBundleDirectory=$native",
    '-o',$OutputDirectory,'-v','minimal')+$common)
$binary=Join-Path $OutputDirectory $(if($Platform -eq 'win-x64'){'QuicNet.exe'}else{'QuicNet'})
if ($Platform -eq 'win-x64') {
    $stream=[IO.File]::OpenRead($binary)
    try {
        $pe=[System.Reflection.PortableExecutable.PEReader]::new($stream)
        try {
            if ($pe.PEHeaders.PEHeader.Subsystem -ne [System.Reflection.PortableExecutable.Subsystem]::WindowsGui) {
                throw 'El ejecutable de distribución no debe abrir una consola.'
            }
        } finally { $pe.Dispose() }
    } finally { $stream.Dispose() }
}
if($linux){
    Assert-LinuxArchitecture $binary $Platform
    if(!(Test-RunsHere $Platform)){throw 'Este equipo no puede ejecutar ARM64 para comprobar la distribución. Registra qemu-user en binfmt (qemu-user-static).'}
}
if((& $binary --version |Select-Object -Last 1) -cne "$Version ($Build) AOT=True"){throw 'Identidad del binario incorrecta.'}
$anchorHash=(Get-FileHash -LiteralPath (Join-Path $repo 'QuicNet.Shared/Updates/release-mldsa65.der')).Hash
if((& $binary --version --update-anchor | Select-Object -Last 1) -cne $anchorHash){throw 'El binario AOT no incorpora el ancla ML-DSA-65 de publicación.'}
if((& $binary --version --channel |Select-Object -Last 1) -cne $Channel){throw 'Canal del binario incorrecto.'}
if((& $binary --version --temporary | Out-String).TrimEnd() -cne 'quicnet-temporary-v1'){throw 'El binario no reconoce el modo de sesión temporal.'}
if (!$SkipTests) {
$smoke=Join-Path $work "single-file-test-$Platform"
New-Item -ItemType Directory -Force $smoke |Out-Null
$test=Join-Path $smoke ([IO.Path]::GetFileName($binary))
Copy-Item -LiteralPath $binary -Destination $test -Force
$emulated=$Platform -eq 'linux-arm64' -and [Runtime.InteropServices.RuntimeInformation]::OSArchitecture -ne 'Arm64'
if($emulated){
    # qemu-user no admite una opción de red que MsQuic necesita. El ejecutable que se prueba es el mismo que se publica.
    $shim=Join-Path $smoke 'qemu-dontfrag.so'
    & aarch64-linux-gnu-gcc -shared -fPIC -O2 (Join-Path $PSScriptRoot 'qemu-dontfrag.c') -o $shim -ldl
    if($LASTEXITCODE -ne 0){throw 'No se pudo compilar la ayuda del emulador ARM64.'}
    $env:QEMU_SET_ENV="LD_PRELOAD=$shim"
}
try { & $test --release-smoke-test | Out-Host } finally { if($emulated){Remove-Item Env:QEMU_SET_ENV} }
if($LASTEXITCODE -ne 0){throw 'La distribución Native AOT no superó la prueba aislada.'}
}
$identity=@{updateAnchor=$anchorHash;platform=$Platform;version=$Version;build=$Build;channel=$Channel;sha256=(Get-FileHash -LiteralPath $binary -Algorithm SHA256).Hash.ToLowerInvariant();nativeQuic=$nativeQuic}
if ($linux) {
    $identity.ffmpegSha256=(Get-FileHash -LiteralPath (Join-Path $OutputDirectory $ffmpegName)).Hash.ToLowerInvariant()
    $identity.ffmpegSourceSha256=(Get-FileHash -LiteralPath (Join-Path $OutputDirectory 'ffmpeg-linux-source.tar.gz')).Hash.ToLowerInvariant()
}
[IO.File]::WriteAllText((Join-Path $OutputDirectory 'build-info.json'),($identity|ConvertTo-Json -Depth 5 -Compress))
Write-Host "Binario verificado: $binary"
