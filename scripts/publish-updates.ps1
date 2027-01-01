#requires -Version 7.0
[CmdletBinding()]
param(
    [ValidatePattern('^\d+\.\d+\.\d+$')][string]$Version,
    [ValidateRange(2, 2100000000)][long]$Build,
    [ValidateSet('stable', 'beta')][string]$Channel = 'stable',
    [string]$CdnRoot,
    [string[]]$Platforms,
    [string]$LinuxArtifact,
    [string]$LinuxArm64Artifact,
    [string]$WindowsArtifact,
    [switch]$WithLinux,
    # Añade el paquete opcional de Linux ARM64. Una versión sin él sigue siendo válida: esos equipos conservan la que tienen.
    [switch]$WithLinuxArm64,
    # En Linux, dónde se compila el escritorio: el contenedor Ubuntu 24.04 (compatible con otras distribuciones) o este mismo sistema.
    [ValidateSet('container','host')][string]$LinuxBuild,
    [string]$WslDistribution='Ubuntu',
    [string]$SigningKey,
    [string]$AndroidKeyStore,
    [string]$AndroidKeyAlias = 'androiddebugkey',
    [string]$DotNetSdkVersion = '11.0.100',
    [string]$LinuxDotNetSdkVersion,
    [string]$AndroidSdkDirectory,
    [string]$JavaSdkDirectory,
    [switch]$LocalOnly,
    [switch]$Bridge,
    [switch]$ReplaceBridge,
    [switch]$SkipBuild,
    [switch]$SkipTests
)
$ErrorActionPreference = 'Stop'
$Channel = $Channel.ToLowerInvariant()
$repo = Split-Path $PSScriptRoot -Parent
& (Join-Path $PSScriptRoot 'use-local-artifacts.ps1')
Set-Location -LiteralPath $repo
Import-Module (Join-Path $PSScriptRoot 'CdnDiscovery.psm1') -Force
Import-Module (Join-Path $PSScriptRoot 'ReleaseSecrets.psm1') -Force
Import-Module (Join-Path $PSScriptRoot 'ReleasePostQuantum.psm1') -Force
Import-Module (Join-Path $PSScriptRoot 'ReleaseProgress.psm1') -Force
Import-Module (Join-Path $PSScriptRoot 'ReleaseToolchain.psm1') -Force
Import-Module (Join-Path $PSScriptRoot 'ReleaseArchitecture.psm1') -Force
if (!(Test-ReleaseAnchor)) { throw 'Falta el ancla ML-DSA-65. No se puede preparar una publicación v2.' }
if (!$Platforms) { $Platforms=@($(if($IsWindows){'win-x64'}else{'linux-x64'}),'android-arm64') }
$Platforms=@($Platforms|ForEach-Object {$_.Split(',')}|Select-Object -Unique)
foreach($platform in $Platforms){if($platform -notin @('win-x64','linux-x64','linux-arm64','android-arm64')){throw "Plataforma desconocida: $platform"}}
if ($LinuxArtifact -and 'linux-x64' -notin $Platforms) {$Platforms+='linux-x64'}
if ($LinuxArm64Artifact -and 'linux-arm64' -notin $Platforms) {$Platforms+='linux-arm64'}
if ($WithLinuxArm64 -and !$IsWindows -and 'linux-arm64' -notin $Platforms) {$Platforms+='linux-arm64'}
if (!$LinuxBuild) {$LinuxBuild=if(Get-Command podman -ErrorAction SilentlyContinue){'container'}else{'host'}}
if ($WindowsArtifact -and 'win-x64' -notin $Platforms) {$Platforms+='win-x64'}
if (!$LocalOnly) { $CdnRoot=Resolve-CdnRoot -ExplicitPath $CdnRoot; Write-Host "CDN detectado: $CdnRoot" }
$anchorFile = Join-Path $repo 'QuicNet.Shared/Updates/release-mldsa65.der'
$anchorHash = (Get-FileHash -LiteralPath $anchorFile).Hash
$null=Get-ReleaseMlDsaKey -CdnRoot $CdnRoot
$feeds=@()
if ($CdnRoot) {
    $feeds=@(Get-ReleaseFeeds $CdnRoot)
    $needed=Test-ReleaseBridgeNeeded $feeds $Channel
    if ($Bridge -and !$needed -and !$ReplaceBridge) { throw 'El puente ya está congelado. Usa -ReplaceBridge para sustituirlo.' }
    $Bridge=$needed
}
if ($ReplaceBridge) { $Bridge=$true }
if ($Bridge -and ('android-arm64' -notin $Platforms -or 'win-x64' -notin $Platforms -or ('linux-x64' -notin $Platforms -and !$WithLinux))) {
    throw 'El puente requiere Windows, Linux y Android juntos.'
}
[xml]$currentProps=Get-Content -LiteralPath (Join-Path $repo 'Release.props')
$currentVersion=[version]$currentProps.SelectSingleNode('/Project/PropertyGroup/ReleaseVersion').InnerText
$currentBuild=[long]$currentProps.SelectSingleNode('/Project/PropertyGroup/ReleaseNumber').InnerText
# Data generation of the release: the application warns before going back to one with an older format.
$dataFormat=[int]$currentProps.SelectSingleNode('/Project/PropertyGroup/ReleaseDataFormat').InnerText
if (!$Build) {
    $published=$currentBuild
    foreach($feed in $feeds) {
        $item=$feed.Manifest
        $published=[Math]::Max($published,[long]$item.build)
        if([version]$item.version -gt $currentVersion){$currentVersion=[version]$item.version}
    }
    $Build=if($SkipBuild){$currentBuild}else{$published+1}
}
if (!$Version) {$Version=if($SkipBuild){$currentVersion.ToString()}else{"$($currentVersion.Major).$($currentVersion.Minor).$($currentVersion.Build+1)"}}
if (!$AndroidSdkDirectory) {$AndroidSdkDirectory=if($env:ANDROID_HOME){$env:ANDROID_HOME}elseif($IsWindows){Join-Path $env:LOCALAPPDATA 'Android/Sdk'}else{Join-Path $env:HOME 'Android/Sdk'}}
if (!$JavaSdkDirectory) {$JavaSdkDirectory=if($env:JAVA_HOME){$env:JAVA_HOME}elseif($IsWindows){Join-Path $env:LOCALAPPDATA 'Android/jdk-21'}else{'/usr/lib/jvm/java-21-openjdk-amd64'}}
if (!$SigningKey) { $SigningKey = Get-DefaultReleaseSigningKeyPath }
if (!$AndroidKeyStore) {
    $AndroidKeyStore = Get-DefaultAndroidSigningKeyStorePath
    if (!(Test-Path -LiteralPath $AndroidKeyStore)) {
        $AndroidKeyStore=if($IsWindows){Join-Path $env:LOCALAPPDATA 'Xamarin/Mono for Android/debug.keystore'}else{Join-Path $env:HOME '.android/debug.keystore'}
    }
}
$SigningKey = Resolve-PersistentReleaseSecretPath -Path $SigningKey -RepositoryRoot $repo -CdnRoot $CdnRoot
$AndroidKeyStore = Resolve-PersistentReleaseSecretPath -Path $AndroidKeyStore -RepositoryRoot $repo -CdnRoot $CdnRoot
if (!(Test-Path -LiteralPath $SigningKey)) { throw "Falta la clave privada de publicación: $SigningKey. Consulta doc/deployment/auto-updates.md." }
if ('android-arm64' -in $Platforms -and !(Test-Path -LiteralPath $AndroidKeyStore)) { throw 'Falta el keystore Android. Usa el MISMO que firmó la APK instalada.' }

$rsa = [Security.Cryptography.RSA]::Create()
$rsa.ImportFromPem([IO.File]::ReadAllText($SigningKey))
$public = [Security.Cryptography.RSA]::Create()
$public.ImportFromPem([IO.File]::ReadAllText((Join-Path $repo 'QuicNet.Shared/Updates/release-public.pem')))
if ($rsa.ExportSubjectPublicKeyInfoPem() -cne $public.ExportSubjectPublicKeyInfoPem()) { throw 'La clave privada no corresponde a la clave pública de los clientes.' }
$public.Dispose()

$releaseName = "$Version-$Build"
if ($Channel -eq 'beta') { $releaseName += '-beta' }
$manifestName = Get-ReleaseFeedName $Channel
$work = Join-Path $repo ".artifacts/releases/$releaseName"
$distribution = Join-Path $work 'cdn'
$native = Join-Path $work 'native'
$android = Join-Path $work 'android'
$releaseDir = Join-Path $distribution "releases/$releaseName"
New-Item -ItemType Directory -Force $releaseDir, $native | Out-Null
$linuxJob=$null
$wslBuilds=@()
if($IsWindows -and $WithLinux -and !$LinuxArtifact) {
    $LinuxArtifact=Join-Path $work 'linux'
    $wslBuilds+=@{Version=$Version;Build=$Build;Channel=$Channel;Distribution=$WslDistribution;OutputDirectory=$LinuxArtifact}
    if('linux-x64' -notin $Platforms){$Platforms+='linux-x64'}
}
if($IsWindows -and $WithLinuxArm64 -and !$LinuxArm64Artifact) {
    $LinuxArm64Artifact=Join-Path $work 'linux-arm64'
    $wslBuilds+=@{Version=$Version;Build=$Build;Channel=$Channel;Distribution=$WslDistribution;OutputDirectory=$LinuxArm64Artifact;Platform='linux-arm64'}
    if('linux-arm64' -notin $Platforms){$Platforms+='linux-arm64'}
}
# Carpetas ya compiladas en otro equipo o en WSL; las demás se compilan aquí.
$imported=@{'win-x64'=$WindowsArtifact;'linux-x64'=$LinuxArtifact;'linux-arm64'=$LinuxArm64Artifact}
if($wslBuilds) {
    if (!$SkipBuild) {
        Start-ReleasePhase 'Copiar las fuentes a WSL'
        foreach($item in $wslBuilds) {
            New-Item -ItemType Directory -Force $item.OutputDirectory | Out-Null
            $item.DotNetSdkVersion=($LinuxDotNetSdkVersion ? $LinuxDotNetSdkVersion : $DotNetSdkVersion)
            $item.SkipTests=[bool]$SkipTests
        }
        $linuxMarker=Join-Path $wslBuilds[0].OutputDirectory '.sources-copied'
        Remove-Item -LiteralPath $linuxMarker -Force -ErrorAction SilentlyContinue
        $linuxLog=Join-Path $work 'linux-build.log'
        # Linux compiles its own copy of the sources inside WSL, so it can run beside the Windows builds.
        # Both architectures share the source caches in WSL: one after the other.
        $linuxJob=Start-ThreadJob -ArgumentList (Join-Path $PSScriptRoot 'build-linux-wsl.ps1'),$wslBuilds,$linuxLog {
            param($script,$builds,$log)
            $ErrorActionPreference='Stop'
            & { foreach($arguments in $builds) { & $script @arguments } } *>&1 | Out-File -LiteralPath $log
        }
        while (!(Test-Path -LiteralPath $linuxMarker) -and $linuxJob.State -in 'NotStarted','Running') { Start-Sleep -Milliseconds 500 }
        Write-Host "Linux se compila en paralelo. Registro: $linuxLog"
    }
}
$androidJob=$null
$androidLog=Join-Path $work 'android-build.log'
try {
$sdkHost = Join-Path $work 'sdk-host'
New-Item -ItemType Directory -Force $sdkHost | Out-Null
[IO.File]::WriteAllText((Join-Path $sdkHost 'global.json'), (@{sdk=@{version=$DotNetSdkVersion;rollForward='disable';allowPrerelease=$true}} | ConvertTo-Json))
function Invoke-DotNet([string[]]$Arguments) {
    # Keep the selected SDK/workloads stable even when Visual Studio installs a newer preview.
    $Arguments = @($Arguments | ForEach-Object { if ($_.EndsWith('.csproj')) { Join-Path $repo $_ } else { $_ } })
    Push-Location -LiteralPath $sdkHost
    try {
    & dotnet @Arguments
    if ($LASTEXITCODE -ne 0) { throw "dotnet falló ($LASTEXITCODE). No se publica el manifiesto." }
    } finally { Pop-Location }
}

if (!$SkipBuild) {
    [xml]$props = Get-Content -LiteralPath 'Release.props'
    $props.SelectSingleNode('/Project/PropertyGroup/ReleaseVersion').InnerText = $Version
    $props.SelectSingleNode('/Project/PropertyGroup/ReleaseNumber').InnerText = [string]$Build
    $props.Save((Join-Path $repo 'Release.props'))
    $common = @("-p:ReleaseVersion=$Version", "-p:ReleaseNumber=$Build", "-p:ReleaseChannel=$Channel", "-p:BaseOutputPath=bin/updates/", '-p:NuGetAudit=false')
    $androidArguments=$null
    if('android-arm64' -in $Platforms) {
        # Existing installations are debug-signed: preserve this identity by default.
        # For a custom production key, set QUICNET_ANDROID_STORE_PASS / QUICNET_ANDROID_KEY_PASS.
        if (!$env:QUICNET_ANDROID_STORE_PASS) { $env:QUICNET_ANDROID_STORE_PASS = 'android' }
        if (!$env:QUICNET_ANDROID_KEY_PASS) { $env:QUICNET_ANDROID_KEY_PASS = $env:QUICNET_ANDROID_STORE_PASS }
        $androidArguments = @('-c', 'Release',
            "-p:AndroidSdkDirectory=$AndroidSdkDirectory", "-p:JavaSdkDirectory=$JavaSdkDirectory",
            '-p:AndroidKeyStore=true', "-p:AndroidSigningKeyStore=$AndroidKeyStore", "-p:AndroidSigningKeyAlias=$AndroidKeyAlias",
            '-p:AndroidSigningStorePass=env:QUICNET_ANDROID_STORE_PASS', '-p:AndroidSigningKeyPass=env:QUICNET_ANDROID_KEY_PASS',
            '-p:AndroidPackageFormats=apk', '-o', $android, '-v', 'minimal') + $common
        # Windows and Android share obj/ folders, so to build both at once Android uses its own copy of the sources.
        if($IsWindows -and 'win-x64' -in $Platforms -and !$WindowsArtifact) {
            Start-ReleasePhase 'Copiar las fuentes para Android'
            $sources=Join-Path $repo '.artifacts/android-source'
            Copy-AndroidSources $repo $sources
            $arguments=@('publish',(Join-Path $sources 'QuicNet.AndroidApp/QuicNet.AndroidApp.csproj'),
                "-p:CoreLogsEnvFile=$(Join-Path $repo '.env')") + $androidArguments
            $androidJob=Start-ThreadJob -ArgumentList $sdkHost,$arguments,$androidLog {
                param($directory,$arguments,$log)
                Set-Location -LiteralPath $directory
                & dotnet @arguments *> $log
                if($LASTEXITCODE -ne 0){throw "dotnet falló ($LASTEXITCODE)."}
            }
            Write-Host "Android se compila en paralelo. Registro: $androidLog"
        }
    }
    foreach($platform in @('win-x64','linux-x64','linux-arm64')) {
        if($platform -notin $Platforms){continue}
        if($imported[$platform]){continue}
        if(($platform -eq 'win-x64') -ne $IsWindows){throw "Para $platform importa su carpeta Native AOT con -WindowsArtifact, -LinuxArtifact o -LinuxArm64Artifact. Native AOT se compila en el sistema de destino."}
        $folder=Get-ReleaseFolder $platform
        $output=Join-Path $work $folder
        Start-ReleasePhase "Compilar $platform"
        if($IsLinux -and $LinuxBuild -eq 'container') {
            # The published packages must run on any distribution with the glibc of Ubuntu 24.04 or newer.
            $arguments=@((Join-Path $PSScriptRoot 'build-linux-container.sh'),($platform -replace '^linux-'),'run','--','pwsh','-NoProfile','-File','scripts/build-desktop-release.ps1',
                '-Platform',$platform,'-Version',$Version,'-Build',[string]$Build,'-Channel',$Channel,'-OutputDirectory',"/output/$folder",'-DotNetSdkVersion',$DotNetSdkVersion)
            if($SkipTests){$arguments+='-SkipTests'}
            $previousOutput=$env:QUICNET_LINUX_OUTPUT
            $env:QUICNET_LINUX_OUTPUT=$work
            try { & bash @arguments | Out-Host } finally { $env:QUICNET_LINUX_OUTPUT=$previousOutput }
            if($LASTEXITCODE -ne 0){throw "Falló la compilación de $platform en el contenedor."}
            continue
        }
        & (Join-Path $PSScriptRoot 'build-desktop-release.ps1') -Platform $platform -Version $Version -Build $Build -Channel $Channel -OutputDirectory $output -DotNetSdkVersion $DotNetSdkVersion -SkipTests:$SkipTests
    }
    if($androidJob) {
        Start-ReleasePhase 'Esperar a Android'
        try { Receive-Job $androidJob -Wait -ErrorAction Stop | Out-Host }
        catch {
            Get-Content -LiteralPath $androidLog -Tail 60 -ErrorAction SilentlyContinue | Out-Host
            throw "Falló la compilación Android: $($_.Exception.Message) Registro completo: $androidLog"
        }
    } elseif($androidArguments) {
        Start-ReleasePhase 'Compilar android-arm64'
        Invoke-DotNet (@('publish', 'QuicNet.AndroidApp/QuicNet.AndroidApp.csproj') + $androidArguments)
    }
}
if($linuxJob) {
    Start-ReleasePhase 'Esperar a Linux'
    try { Receive-Job $linuxJob -Wait -ErrorAction Stop | Out-Host }
    catch {
        Get-Content -LiteralPath $linuxLog -Tail 60 -ErrorAction SilentlyContinue | Out-Host
        throw "Falló la compilación Linux: $($_.Exception.Message) Registro completo: $linuxLog"
    }
}
} finally { if($linuxJob){Remove-Job $linuxJob -Force}; if($androidJob){Remove-Job $androidJob -Force} }
Start-ReleasePhase 'Verificar y comprimir'
# Build the compressor once: `dotnet run` would check it again for every package.
Invoke-DotNet @('build','QuicNet.ReleaseTools/QuicNet.ReleaseTools.csproj','-c','Release','-v','quiet','-nologo') | Out-Host
$compressor=@(Invoke-DotNet @('msbuild','QuicNet.ReleaseTools/QuicNet.ReleaseTools.csproj','-getProperty:TargetPath','-p:Configuration=Release','-nologo'))[-1]
$pending=[Collections.Generic.List[object]]::new()
$artifacts=[ordered]@{}
$cachedArtifacts=$null
$cachedManifest=Join-Path $distribution $manifestName
if(Test-Path -LiteralPath $cachedManifest){
    $cachedEnvelope=Get-Content -LiteralPath $cachedManifest -Raw|ConvertFrom-Json
    $cachedPayload=[Convert]::FromBase64String($cachedEnvelope.payload)
    if($rsa.VerifyData($cachedPayload,[Convert]::FromBase64String($cachedEnvelope.signature),[Security.Cryptography.HashAlgorithmName]::SHA256,[Security.Cryptography.RSASignaturePadding]::Pkcs1)){
        Assert-ReleaseEnvelope -Payload $cachedPayload -Envelope $cachedEnvelope
        $cached=[Text.Encoding]::UTF8.GetString($cachedPayload)|ConvertFrom-Json
        if($cached.version -ceq $Version -and $cached.build -eq $Build -and $cached.channel -ceq $Channel){$cachedArtifacts=$cached.artifacts}
    }
}
foreach($platform in $Platforms) {
    $fileName=Get-ReleaseFileName $platform
    $dir=$null; $info=$null; $compression=$null
    if($platform -eq 'android-arm64') {
        $apk=Get-ChildItem -LiteralPath $android -Recurse -Filter '*-Signed.apk'|Select-Object -First 1
        if(!$apk){throw 'Falta la APK firmada.'}
        $aaptName=if($IsWindows){'aapt.exe'}else{'aapt'}
        $aapt=Get-ChildItem -LiteralPath (Join-Path $AndroidSdkDirectory 'build-tools') -Recurse -Filter $aaptName|Sort-Object FullName -Descending|Select-Object -First 1
        if(!$aapt){throw 'No se encuentra aapt para verificar la APK.'}
        $zipAlign=Join-Path $aapt.DirectoryName $(if($IsWindows){'zipalign.exe'}else{'zipalign'})
        & (Join-Path $PSScriptRoot 'verify-android-apk.ps1') -Apk $apk.FullName -ZipAlign $zipAlign
        $apkIdentity=(& $aapt.FullName dump badging $apk.FullName|Select-Object -First 1)
        $apkVersion=if($Channel -eq 'beta'){"$Version-beta"}else{$Version}
        if($LASTEXITCODE -ne 0 -or $apkIdentity -notmatch "name='org.quicpunch.androidprobe'.*versionCode='$Build'.*versionName='$([regex]::Escape($apkVersion))'"){throw "Identidad de APK incorrecta: $apkIdentity"}
        $apksigner=Get-ChildItem -LiteralPath (Join-Path $AndroidSdkDirectory 'build-tools') -Recurse -Filter 'apksigner.jar'|Sort-Object FullName -Descending|Select-Object -First 1
        $java=Join-Path $JavaSdkDirectory "bin/$(if($IsWindows){'java.exe'}else{'java'})"
        $certificate=& $java -jar $apksigner.FullName verify --print-certs $apk.FullName
        if($LASTEXITCODE -ne 0){throw 'Firma de APK inválida.'}
        $expected=(Get-Content -LiteralPath (Join-Path $repo 'QuicNet.AndroidApp/signing-certificate.sha256') -Raw).Trim()
        if(($certificate|Where-Object {$_ -match 'certificate SHA-256 digest:'}) -notmatch [regex]::Escape($expected)){throw 'La clave Android no coincide con las instalaciones existentes. Importa el keystore original; no se publica.'}
        $package=[IO.Compression.ZipFile]::OpenRead($apk.FullName)
        try {
            $anchorEntry=$package.GetEntry('assets/release-mldsa65.der')
            if (!$anchorEntry) { throw 'Falta el ancla ML-DSA-65 en la APK.' }
            $anchorStream=$anchorEntry.Open()
            try { $apkAnchor=[Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($anchorStream)) }
            finally { $anchorStream.Dispose() }
            if ($apkAnchor -cne $anchorHash) { throw 'La APK contiene otra ancla de publicación.' }
            if($package.GetEntry('lib/arm64-v8a/libnettt_test_pattern.so')){throw 'La APK de publicación contiene el generador de pruebas Debug.'}
            foreach($library in @('libnettt_media.so','libavcodec.so','libavutil.so','libswscale.so')) {
                $entry=$package.GetEntry("lib/arm64-v8a/$library")
                if(!$entry){throw "La APK no incluye $library."}
                $input=$entry.Open()
                try {$actual=[Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($input))} finally {$input.Dispose()}
                $expectedLibrary=(Get-FileHash -LiteralPath (Join-Path $repo "QuicPunch.AndroidProbe/native/arm64-v8a/$library") -Algorithm SHA256).Hash
                if($actual -cne $expectedLibrary){throw "La APK contiene una biblioteca multimedia desactualizada: $library."}
            }
        } finally {$package.Dispose()}
        Write-Host 'APK verificada: firma original y cuatro bibliotecas multimedia actuales, sin generador Debug.'
        $source=$apk.FullName
    } else {
        $dir=$imported[$platform] ? $imported[$platform] : (Join-Path $work (Get-ReleaseFolder $platform))
        $source=Join-Path $dir $(if($platform -eq 'win-x64'){'QuicNet.exe'}else{'QuicNet'})
        $info=Get-Content -LiteralPath (Join-Path $dir 'build-info.json') -Raw|ConvertFrom-Json
        if($info.updateAnchor -cne $anchorHash -or $info.platform -cne $platform -or $info.version -cne $Version -or $info.build -ne $Build -or $info.channel -cne $Channel -or $info.sha256 -ine (Get-FileHash -LiteralPath $source -Algorithm SHA256).Hash){throw "Artefacto importado incorrecto: $source"}
        if($platform -ne 'win-x64'){Assert-LinuxArchitecture $source $platform}
        if(Test-RunsHere $platform){
            if((& $source --version --update-anchor | Select-Object -Last 1) -cne $anchorHash){throw 'El ejecutable contiene otra ancla de publicación.'}
            if((& $source --version|Select-Object -Last 1) -cne "$Version ($Build) AOT=True"){throw 'Identidad del binario incorrecta.'}
            if (!$SkipTests) {
                & $source --release-smoke-test | Out-Host
                if($LASTEXITCODE -ne 0){throw 'Falló la prueba funcional Native AOT.'}
            }
        }
    }
    $destination=Join-Path $releaseDir $fileName
    Copy-Item -LiteralPath $source -Destination $destination -Force
    $file=Get-Item -LiteralPath $destination
    $zstd=$destination+'.zst'
    $rawHash=(Get-FileHash -LiteralPath $destination -Algorithm SHA256).Hash.ToLowerInvariant()
    $cached=if($cachedArtifacts){$cachedArtifacts.$platform}else{$null}
    $reuse=$cached -and $cached.sha256 -ceq $rawHash -and $cached.compressed.algorithm -ceq 'zstd' -and $cached.compressed.windowLog -eq 27 -and (Test-Path -LiteralPath $zstd) -and (Get-Item -LiteralPath $zstd).Length -eq $cached.compressed.size
    if($reuse){$reuse=(Get-FileHash -LiteralPath $zstd -Algorithm SHA256).Hash -ieq $cached.compressed.sha256}
    if(!$reuse){
        # Level 19 takes long on 100 MB packages; they do not depend on each other.
        # The APK is already a compressed archive: level 19 spends ten seconds to save 0.3 % of it.
        $level=if($platform -eq 'android-arm64'){9}else{19}
        $compression=Start-ThreadJob -ArgumentList $compressor,$destination,$zstd,$level {
            param($tool,$source,$target,$level)
            & dotnet $tool compress $source $target $level
            if($LASTEXITCODE -ne 0){throw "No se pudo comprimir $source."}
        }
    }
    $pending.Add([pscustomobject]@{Platform=$platform;FileName=$fileName;Destination=$destination;Zstd=$zstd;Job=$compression;Directory=$dir;Info=$info})
}
foreach($item in $pending) {
    if($item.Job){$item.Job | Receive-Job -Wait -AutoRemoveJob -ErrorAction Stop | Out-Host}
}
foreach($item in $pending) {
    $platform=$item.Platform; $fileName=$item.FileName; $destination=$item.Destination; $zstd=$item.Zstd; $dir=$item.Directory; $info=$item.Info
    $file=Get-Item -LiteralPath $destination
    $packed=Get-Item -LiteralPath $zstd
    $artifacts[$platform]=[ordered]@{url="releases/$releaseName/$fileName";sha256=(Get-FileHash -LiteralPath $destination -Algorithm SHA256).Hash.ToLowerInvariant();size=$file.Length;compressed=[ordered]@{algorithm='zstd';url="releases/$releaseName/$fileName.zst";sha256=(Get-FileHash -LiteralPath $zstd -Algorithm SHA256).Hash.ToLowerInvariant();size=$packed.Length;windowLog=27}}
    if ($platform -like 'linux-*') {
        $mediaName=Get-ReleaseFileName "ffmpeg-$platform"
        $mediaSourceName='ffmpeg-linux-source.tar.gz'
        $publishedSourceName=Get-FfmpegSourceName $platform
        $mediaBinary=Join-Path $dir $mediaName
        $mediaSources=Join-Path $dir $mediaSourceName
        if ($info.ffmpegSha256 -ine (Get-FileHash -LiteralPath $mediaBinary).Hash -or
            $info.ffmpegSourceSha256 -ine (Get-FileHash -LiteralPath $mediaSources).Hash) { throw 'El FFmpeg preparado o sus fuentes no coinciden con build-info.json.' }
        Assert-LinuxArchitecture $mediaBinary $platform
        Copy-Item -LiteralPath $mediaBinary -Destination $releaseDir -Force
        Copy-Item -LiteralPath $mediaSources -Destination (Join-Path $releaseDir $publishedSourceName) -Force
        $mediaFile=Get-Item -LiteralPath (Join-Path $releaseDir $mediaName)
        if ($mediaFile.Length -le 0 -or $mediaFile.Length -gt 64MB) { throw 'Tamaño del paquete FFmpeg inválido.' }
        $mediaZstd=$mediaFile.FullName+'.zst'
        & dotnet $compressor compress $mediaFile.FullName $mediaZstd
        if($LASTEXITCODE -ne 0){throw "No se pudo comprimir $mediaName."}
        $artifacts["ffmpeg-$platform"]=[ordered]@{
            url="releases/$releaseName/$mediaName"; sha256=$info.ffmpegSha256; size=$mediaFile.Length
            compressed=[ordered]@{algorithm='zstd';url="releases/$releaseName/$mediaName.zst";sha256=(Get-FileHash -LiteralPath $mediaZstd -Algorithm SHA256).Hash.ToLowerInvariant();size=(Get-Item -LiteralPath $mediaZstd).Length;windowLog=27}
            source=[ordered]@{url="releases/$releaseName/$publishedSourceName"; sha256=$info.ffmpegSourceSha256; size=(Get-Item -LiteralPath $mediaSources).Length}
        }
    }
}
Start-ReleasePhase 'Firmar y preparar la página'
$webSource=Join-Path $repo 'scripts/download-page'
Copy-Item -LiteralPath (Join-Path $webSource 'index.html') -Destination (Join-Path $distribution 'index.html') -Force
Copy-Item -LiteralPath (Join-Path $repo 'QuicNet.Shared/Updates/release-public.pem') -Destination (Join-Path $distribution 'release-public.pem') -Force
$pages=@('index.html','versiones-anteriores.html')
Copy-Item -LiteralPath (Join-Path $webSource 'versiones-anteriores.html') -Destination $distribution -Force
$webAssets=@(Get-ChildItem -LiteralPath $webSource -Recurse -File | Where-Object { $_.Name -notin $pages -and $_.Extension -ne '.md' } | Sort-Object FullName)
$assetFingerprint=($webAssets | ForEach-Object { [IO.Path]::GetRelativePath($webSource,$_.FullName).Replace('\','/') + ':' + (Get-FileHash -LiteralPath $_.FullName -Algorithm SHA256).Hash }) -join "`n"
$anchorText = [Convert]::ToBase64String([IO.File]::ReadAllBytes($anchorFile))
$assetFingerprint += $anchorText
$assetHash=[Convert]::ToHexString([Security.Cryptography.SHA256]::HashData([Text.Encoding]::UTF8.GetBytes($assetFingerprint))).Substring(0,12)
$assetPrefix="web-assets/$releaseName-$assetHash"
foreach($asset in $webAssets){
    $relative=[IO.Path]::GetRelativePath($webSource,$asset.FullName)
    $target=Join-Path (Join-Path $distribution $assetPrefix) $relative
    New-Item -ItemType Directory -Force (Split-Path $target -Parent)|Out-Null
    Copy-Item -LiteralPath $asset.FullName -Destination $target -Force
    if ($asset.Name -eq 'download.js') {
        [IO.File]::WriteAllText($target,[IO.File]::ReadAllText($target).Replace('__RELEASE_MLDSA65__',$anchorText),[Text.UTF8Encoding]::new($false))
    }
}
foreach ($page in $pages) {
    $pageFile=Join-Path $distribution $page
    [IO.File]::WriteAllText($pageFile,[IO.File]::ReadAllText($pageFile).Replace('__ASSET_PREFIX__',$assetPrefix),[Text.UTF8Encoding]::new($false))
}
$document = [ordered]@{ schema = 1; channel = $Channel; version = $Version; build = $Build;
    signaturePolicy = 'rsa+mldsa65-v2'; legacyBridge = [bool]$Bridge;
    publishedAt = [DateTimeOffset]::UtcNow.ToString('O'); dataFormat = $dataFormat; artifacts = $artifacts }
foreach ($artifact in $artifacts.Values) {
    foreach ($variant in @($artifact,$artifact.compressed,$artifact.source)) {
        if ($variant) { $variant.sha3_384 = Get-ReleaseSha384 (Join-Path $distribution $variant.url) }
    }
}
$payload = [Text.Encoding]::UTF8.GetBytes(($document | ConvertTo-Json -Depth 8 -Compress))
$signature = $rsa.SignData($payload, [Security.Cryptography.HashAlgorithmName]::SHA256, [Security.Cryptography.RSASignaturePadding]::Pkcs1)
$rsa.Dispose()
$signed = [ordered]@{ payload = [Convert]::ToBase64String($payload); signature = [Convert]::ToBase64String($signature) }
$signed.mlDsa65 = Invoke-ReleaseMlDsa -Payload $payload -Sign -CdnRoot $CdnRoot
$envelope = $signed | ConvertTo-Json -Compress
[IO.File]::WriteAllText((Join-Path $distribution $manifestName), $envelope, [Text.UTF8Encoding]::new($false))
$mediaSource = Join-Path $repo '.artifacts/native-media-source.tar.gz'
if (!(Test-Path -LiteralPath $mediaSource)) { throw 'Falta native-media-source.tar.gz. Ejecuta scripts/package-native-media-source.sh antes de publicar las bibliotecas FFmpeg.' }
Copy-Item -LiteralPath $mediaSource -Destination (Join-Path $releaseDir 'native-media-source.tar.gz') -Force
Copy-Item -LiteralPath (Join-Path $repo 'native/media/NOTICE.txt') -Destination (Join-Path $releaseDir 'NATIVE-MEDIA-NOTICE.txt') -Force
Write-Host "Distribución lista: $distribution"
if ($LocalOnly) { Write-Host 'Solo preparación local: no se ha escrito en el CDN.'; return }

# A single activation path handles direct publication and resuming a prepared release.
& (Join-Path $PSScriptRoot 'publish-prepared-updates.ps1') -Distribution $distribution -CdnRoot $CdnRoot -Channel $Channel -ReplaceBridge:$ReplaceBridge
