#requires -Version 7.0
$ErrorActionPreference='Stop'
$root=Join-Path ([IO.Path]::GetTempPath()) ('quicnet-prepared-test-'+[guid]::NewGuid().ToString('N'))
$distribution=Join-Path $root 'distribution';$cdn=Join-Path $root 'cdn'
New-Item -ItemType Directory -Force $distribution,$cdn|Out-Null
$rsa=[Security.Cryptography.RSA]::Create(2048)
try {
    # Run an isolated copy with disposable keys. OpenSSL pkeyutl cannot read a
    # key from standard input, so the fixture lives in the temporary root.
    $scripts=Join-Path $root 'scripts'
    $updates=Join-Path $root 'QuicNet.Shared/Updates'
    New-Item -ItemType Directory -Force $scripts,$updates|Out-Null
    foreach ($file in 'publish-prepared-updates.ps1','ReleasePostQuantum.psm1','ReleaseArchitecture.psm1','ReleaseSecrets.psm1','CdnDiscovery.psm1','ReleaseProgress.psm1','ReleaseHistory.psm1','add-version-history.ps1') {
        Copy-Item -LiteralPath (Join-Path $PSScriptRoot $file) -Destination $scripts
    }
    Import-Module (Join-Path $scripts 'ReleasePostQuantum.psm1') -Force
    $openssl=Get-ReleaseOpenSsl
    $privateFixture=Join-Path $root 'fixture-private.pem'
    & $openssl genpkey -algorithm ML-DSA-65 -out $privateFixture
    $anchor=Join-Path $updates 'release-mldsa65.der'
    & $openssl pkey -in $privateFixture -pubout -outform DER -out $anchor
    if ($LASTEXITCODE) {throw 'Failed generating fixture'}
    $public=Join-Path $updates 'release-public.pem'
    [IO.File]::WriteAllText($public,$rsa.ExportSubjectPublicKeyInfoPem())
    Copy-Item -LiteralPath $public -Destination $distribution
    function Write-Manifest($document,$path,[switch]$Legacy) {
        $payload=[Text.Encoding]::UTF8.GetBytes(($document | ConvertTo-Json -Depth 10 -Compress))
        $envelope=@{payload=[Convert]::ToBase64String($payload);signature=[Convert]::ToBase64String($rsa.SignData($payload,[Security.Cryptography.HashAlgorithmName]::SHA256,[Security.Cryptography.RSASignaturePadding]::Pkcs1))}
        if (!$Legacy) {
            $inputFile=Join-Path $root 'payload'
            $signatureFile=Join-Path $root 'signature'
            [IO.File]::WriteAllBytes($inputFile,$payload)
            & $openssl pkeyutl -sign -rawin -inkey $privateFixture -in $inputFile -out $signatureFile
            if ($LASTEXITCODE) {throw 'Failed signing fixture'}
            $envelope.mlDsa65=[Convert]::ToBase64String([IO.File]::ReadAllBytes($signatureFile))
        }
        [IO.File]::WriteAllText($path,($envelope|ConvertTo-Json -Compress))
    }
    function New-Variant($url) {
        $file=Join-Path $distribution $url
        [IO.File]::WriteAllBytes($file,[byte[]](1,2,3,4))
        return @{url=$url;size=4;sha256=(Get-FileHash $file).Hash;sha3_384=Get-ReleaseSha384 $file}
    }
    function Prepare([long]$Build,[switch]$UnsafeUrl,[switch]$Bridge,[switch]$Incomplete,[string[]]$Arm64) {
        $name="9.0.0-$Build-beta"
        $prefix="releases/$name"
        $directory=Join-Path $distribution $prefix
        $assets="web-assets/$name-abc"
        New-Item -ItemType Directory -Force $directory,(Join-Path $distribution $assets)|Out-Null
        $artifacts=@{}
        foreach($platform in @('win-x64','android-arm64','linux-x64','ffmpeg-linux-x64')+$Arm64 | Where-Object {$_}){
            if ($Incomplete -and $platform -eq 'android-arm64') {continue}
            $ext=switch($platform){'win-x64'{'exe'}'android-arm64'{'apk'}default{'bin'}}
            $url="$prefix/QuicNet-$platform.$ext"
            $item=New-Variant $url
            if($platform -eq 'ffmpeg-linux-x64'){$item.source=New-Variant "$prefix/ffmpeg-linux-source.tar.gz"}
            if($platform -eq 'ffmpeg-linux-arm64'){$item.source=New-Variant "$prefix/ffmpeg-linux-arm64-source.tar.gz"}
            $item.compressed=New-Variant "$url.zst";$item.compressed.algorithm='zstd';$item.compressed.windowLog=27
            $artifacts[$platform]=$item
        }
        if($UnsafeUrl){$artifacts['win-x64'].url='../escape.exe'}
        Write-Manifest @{schema=1;channel='beta';version='9.0.0';build=$Build;signaturePolicy='rsa+mldsa65-v2';legacyBridge=[bool]$Bridge;artifacts=$artifacts} $prepared
        [IO.File]::WriteAllText((Join-Path $distribution 'index.html'),('<script src="'+$assets+'/download.js"></script>'))
        [IO.File]::WriteAllText((Join-Path $distribution 'versiones-anteriores.html'),'previous versions')
        [IO.File]::WriteAllText((Join-Path $distribution "$assets/download.js"),[Convert]::ToBase64String([IO.File]::ReadAllBytes($anchor)))
        [IO.File]::WriteAllText((Join-Path $distribution 'latest.json'),'must never be copied')
        [IO.File]::WriteAllText((Join-Path $directory 'CHANGELOG.md'),'private')
    }
    function Publish([switch]$ReplaceBridge) {& (Join-Path $scripts 'publish-prepared-updates.ps1') -Distribution $distribution -CdnRoot $cdn -Channel beta -RequireAllPlatforms -ReplaceBridge:$ReplaceBridge}
    function Reject([scriptblock]$Action) { $rejected=$false;try{& $Action|Out-Null}catch{$rejected=$true};if(!$rejected){throw 'La publicación inválida se aceptó.'} }
    $prepared=Join-Path $distribution 'latest-v2-beta.json'
    $old=Join-Path $cdn 'latest-beta.json'
    $stable=Join-Path $cdn 'latest.json'
    $current=Join-Path $cdn 'latest-v2-beta.json'
    Write-Manifest @{schema=1;version='8.0.0';build=99} $stable -Legacy
    Write-Manifest @{schema=1;version='8.0.0';build=98;channel='beta'} $old -Legacy
    $stableHash=(Get-FileHash $stable).Hash
    Prepare 100 -Bridge -Incomplete; Reject {Publish}
    Prepare 100 -Bridge -UnsafeUrl; Reject {Publish}
    Prepare 100 -Bridge
    $valid=[IO.File]::ReadAllBytes($prepared)
    $envelope=Get-Content $prepared -Raw|ConvertFrom-Json
    $envelope.mlDsa65=$null
    $envelope|ConvertTo-Json -Compress|Set-Content $prepared
    Reject {Publish}
    [IO.File]::WriteAllBytes($prepared,$valid)
    foreach($name in 'QuicNet-win-x64.exe','ffmpeg-linux-source.tar.gz','QuicNet-android-arm64.apk.zst'){
        $file=Join-Path $distribution "releases/9.0.0-100-beta/$name"
        [IO.File]::WriteAllText($file,'tampered');Reject {Publish}
        [IO.File]::WriteAllBytes($file,[byte[]](1,2,3,4))
    }
    if(Test-Path $current){throw 'Activated incomplete bridge'}
    $prior=[IO.File]::ReadAllBytes($old)
    Publish
    $frozen=(Get-FileHash $prepared).Hash
    $published=Join-Path $cdn 'releases/9.0.0-100-beta'
    $uploaded=(Get-ChildItem $published -File | ForEach-Object Name | Sort-Object) -join ' '
    if($uploaded -cne 'ffmpeg-linux-source.tar.gz QuicNet-android-arm64.apk.zst QuicNet-ffmpeg-linux-x64.bin.zst QuicNet-linux-x64.bin.zst QuicNet-win-x64.exe.zst'){throw "Uploaded files other than the compressed packages: $uploaded"}
    if((Get-FileHash $old).Hash -ne $frozen -or (Get-FileHash $current).Hash -ne $frozen){throw 'Bridge bytes changed'}
    Reject {Publish}
    [IO.File]::WriteAllBytes($old,$prior)
    Prepare 101; Reject {Publish}
    Prepare 100 -Bridge
    [IO.File]::WriteAllBytes($prepared,$valid)
    Publish
    Prepare 101 -Bridge;Reject {Publish}
    Prepare 101
    $future=Join-Path $cdn 'releases/9.0.0-101-beta'
    New-Item -ItemType Directory -Force $future|Out-Null
    $conflict=Join-Path $future 'QuicNet-win-x64.exe.zst'
    [IO.File]::WriteAllText($conflict,'immutable-conflict');Reject {Publish}
    [IO.File]::WriteAllBytes($conflict,[byte[]](1,2,3,4))
    Publish
    if((Get-FileHash $current).Hash -ne (Get-FileHash $prepared).Hash -or (Get-FileHash $old).Hash -ne $frozen -or
       (Get-FileHash $stable).Hash -ne $stableHash -or (Test-Path (Join-Path $future 'CHANGELOG.md'))){throw 'Channel isolation failure'}
    Prepare 100;Reject {Publish}
    $prior=[IO.File]::ReadAllBytes($old)
    Prepare 102;Reject {Publish -ReplaceBridge}
    Prepare 99 -Bridge;Reject {Publish -ReplaceBridge}
    Prepare 102 -Bridge;Reject {Publish}
    Publish -ReplaceBridge
    $replacement=(Get-FileHash $prepared).Hash
    if((Get-FileHash $old).Hash -ne $replacement -or (Get-FileHash $current).Hash -ne $replacement){throw 'Bridge was not replaced'}
    # An interruption after the v2 feed resumes with the same envelope.
    [IO.File]::WriteAllBytes($old,$prior)
    $log=Publish 6>&1 | Out-String
    if((Get-FileHash $old).Hash -ne $replacement){throw 'Bridge replacement was not resumed'}
    if($log -notmatch 'ya está en el CDN'){throw 'Resuming uploaded again what was already there'}
    if(Get-ChildItem $cdn -Recurse -Filter *.partial){throw 'Partial files were left behind'}
    Prepare 103;Publish
    if((Get-FileHash $old).Hash -ne $replacement -or (Get-FileHash $stable).Hash -ne $stableHash){throw 'Replaced bridge is not frozen'}
    # ARM64 is an added platform: complete it is published with its own sources; half of it is refused.
    Prepare 104 -Arm64 'linux-arm64';Reject {Publish}
    Remove-Item -LiteralPath (Join-Path $distribution 'releases/9.0.0-104-beta') -Recurse
    Prepare 104 -Arm64 'linux-arm64','ffmpeg-linux-arm64'
    $sources=Join-Path $distribution 'releases/9.0.0-104-beta/ffmpeg-linux-arm64-source.tar.gz'
    [IO.File]::WriteAllText($sources,'tampered');Reject {Publish}
    [IO.File]::WriteAllBytes($sources,[byte[]](1,2,3,4))
    Publish
    $uploaded=(Get-ChildItem (Join-Path $cdn 'releases/9.0.0-104-beta') -File | ForEach-Object Name | Sort-Object) -join ' '
    if($uploaded -cne 'ffmpeg-linux-arm64-source.tar.gz ffmpeg-linux-source.tar.gz QuicNet-android-arm64.apk.zst QuicNet-ffmpeg-linux-arm64.bin.zst QuicNet-ffmpeg-linux-x64.bin.zst QuicNet-linux-arm64.bin.zst QuicNet-linux-x64.bin.zst QuicNet-win-x64.exe.zst'){throw "Unexpected ARM64 release files: $uploaded"}
    # The version list keeps every published release that can still be downloaded.
    function Get-History {
        @((Get-Content (Join-Path $cdn 'versions-v2.json') -Raw | ConvertFrom-Json).releases |
            ForEach-Object { ([Text.Encoding]::UTF8.GetString([Convert]::FromBase64String($_.payload)) | ConvertFrom-Json).build }) -join ' '
    }
    if((Get-History) -cne '104 103 102 101 100'){throw "Unexpected version list: $(Get-History)"}
    function Add-History($path) {& (Join-Path $scripts 'add-version-history.ps1') -Manifests $path -CdnRoot $cdn -PublicKeyPath $public}
    # Backfilling an older release kept by the publisher, and refusing what cannot be downloaded or verified.
    $index=Join-Path $cdn 'versions-v2.json'
    $kept=Join-Path $root 'kept.json'
    $variant=@{url='releases/9.0.0-100-beta/QuicNet-win-x64.exe';size=4;compressed=@{url='releases/9.0.0-100-beta/QuicNet-win-x64.exe.zst';size=4}}
    Write-Manifest @{schema=1;channel='beta';version='9.0.0';build=60;signaturePolicy='rsa+mldsa65-v2';artifacts=@{'win-x64'=$variant}} $kept
    Add-History $kept
    if((Get-History) -cne '104 103 102 101 100 60'){throw "The kept release was not added: $(Get-History)"}
    $before=(Get-FileHash $index).Hash
    Write-Manifest @{schema=1;channel='beta';version='9.0.0';build=61;artifacts=@{'win-x64'=$variant}} $kept -Legacy
    Reject {Add-History $kept}
    $variant.compressed.url='releases/9.0.0-61-beta/QuicNet-win-x64.exe.zst'
    Write-Manifest @{schema=1;channel='beta';version='9.0.0';build=61;signaturePolicy='rsa+mldsa65-v2';artifacts=@{'win-x64'=$variant}} $kept
    Reject {Add-History $kept}
    if((Get-FileHash $index).Hash -cne $before){throw 'A rejected release changed the version list'}
    # Deleted packages leave the list.
    Remove-Item -LiteralPath (Join-Path $cdn 'releases/9.0.0-101-beta') -Recurse
    Add-History (Join-Path $cdn 'latest-v2-beta.json')
    if((Get-History) -cne '104 103 102 100 60'){throw "A release without packages is still listed: $(Get-History)"}
    Write-Host 'PASS optional Linux ARM64, isolated bridge, explicit replacement, resumption, integrity, channel isolation, frozen legacy feed and rollback protection.'
} finally {
    $rsa.Dispose();$resolved=[IO.Path]::GetFullPath($root)
    if(!$resolved.StartsWith([IO.Path]::GetFullPath([IO.Path]::GetTempPath()))){throw 'Directorio temporal fuera del espacio esperado.'}
    Remove-Item -LiteralPath $resolved -Recurse -Force
}
