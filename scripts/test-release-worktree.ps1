#requires -Version 7.0
# Publicación sin pasos manuales, con repositorios temporales: entradas de una copia de trabajo, camino
# corto para rutas largas y commit de la versión publicada. No toca este repositorio ni el CDN.
$ErrorActionPreference='Stop'
Import-Module (Join-Path $PSScriptRoot 'ReleaseWorktree.psm1') -Force
Import-Module (Join-Path $PSScriptRoot 'ReleaseFinish.psm1') -Force
$root=Join-Path ([IO.Path]::GetTempPath()) ('quicnet-worktree-test-'+[guid]::NewGuid().ToString('N'))
$main=Join-Path $root 'main'
$copy=Join-Path $root 'copia'
function Invoke-Git { & git -C $main @args; if($LASTEXITCODE -ne 0){throw "git $args"} }
function Write-File([string]$Path,[string]$Text) {
    [IO.Directory]::CreateDirectory((Split-Path $Path -Parent))|Out-Null
    [IO.File]::WriteAllText($Path,$Text)
}
function Assert($Condition,[string]$Message) { if(!$Condition){throw $Message} }
function Set-Version([string]$Version,[long]$Build) {
    Write-File (Join-Path $main 'Release.props') "<Project><PropertyGroup><ReleaseVersion>$Version</ReleaseVersion><ReleaseNumber>$Build</ReleaseNumber></PropertyGroup></Project>"
}
$link=$null
try {
    New-Item -ItemType Directory -Force $main|Out-Null
    Invoke-Git init --quiet --initial-branch=master
    Invoke-Git config user.name prueba
    Invoke-Git config user.email prueba@example.invalid
    Invoke-Git config commit.gpgsign false
    Write-File "$main/.gitignore" ".env`n*.so`nobj/`n"
    Write-File "$main/QuicPunch/runtimes/win-x64/native/qp_transport.dll" 'puente 1'
    Write-File "$main/otro.txt" 'sin tocar'
    Set-Version '1.0.0' 1
    Invoke-Git add -A
    Invoke-Git commit --quiet -m inicial
    Write-File "$main/.env" "SECRETO=no-se-copia`nCORE_LOGS_POST_KEY=clave-de-prueba`n"
    Write-File "$main/QuicPunch/runtimes/android-arm64/native/libmsquic.so" 'msquic'
    Write-File "$main/QuicPunch/obj/native/win-x64/verified.txt" 'marca'
    Invoke-Git worktree add --quiet $copy -b copia

    Assert ($null -eq (Get-MainCheckout $main)) 'La carpeta principal no es una copia de trabajo.'
    Assert ((Get-MainCheckout $copy) -eq [IO.Path]::GetFullPath($main)) 'No encontró la carpeta principal desde la copia.'
    $copied=@(Copy-ReleaseLocalInputs $main $copy)
    Assert ($copied.Count -eq 3) "Debía traer 3 archivos y trajo: $($copied -join ', ')"
    Assert ((Get-Content "$copy/.env") -ceq 'CORE_LOGS_POST_KEY=clave-de-prueba') 'De .env solo se copia la clave de registros.'
    Write-File "$copy/QuicPunch/runtimes/android-arm64/native/libmsquic.so" 'propio'
    Assert (!@(Copy-ReleaseLocalInputs $main $copy)) 'La segunda vez no hay nada que traer.'
    Assert ((Get-Content "$copy/QuicPunch/runtimes/android-arm64/native/libmsquic.so") -ceq 'propio') 'Pisó un archivo propio.'

    Assert (!(Test-ReleasePathTooLong 'C:\corta')) 'Una ruta corta no necesita enlace.'
    Assert (Test-ReleasePathTooLong ('C:\'+('a'*90))) 'Una ruta larga necesita enlace.'
    if($IsWindows){
        $link=New-ShortReleasePath $copy -Parent $root
        Assert (Test-Path "$link/otro.txt") 'El enlace no lleva a la copia.'
        Assert ((New-ShortReleasePath $copy -Parent $root) -eq $link) 'Debe reutilizar su enlace.'
        Remove-ShortReleasePath $link
        Assert (!(Test-Path $link)) 'El enlace sigue ahí.'
        Assert (Test-Path "$copy/otro.txt") 'Quitar el enlace borró el contenido.'
    }

    $commit={ Save-ReleaseCommit -Repository $main -Version '1.0.1' -Build 2 -Channel beta }
    Assert ($null -eq (& $commit)) 'Confirmó una versión que Release.props no tiene.'
    Set-Version '1.0.1' 2
    Write-File "$main/QuicPunch/runtimes/win-x64/native/qp_transport.dll" 'puente 2'
    Write-File "$main/otro.txt" 'cambio sin confirmar'
    Write-File "$main/preparado.txt" 'para otro commit'
    Invoke-Git add preparado.txt
    $message=& $commit
    Assert ($message -ceq 'Beta 1.0.1 (2), con los puentes nativos que incluye') "Mensaje inesperado: $message"
    $committed=@(Invoke-Git show --name-only --format= HEAD | Sort-Object)
    Assert (($committed -join ',') -ceq 'QuicPunch/runtimes/win-x64/native/qp_transport.dll,Release.props') "Confirmó: $($committed -join ', ')"
    $pending=@(Invoke-Git status --porcelain)
    Assert ($pending -contains ' M otro.txt' -and $pending -contains 'A  preparado.txt') 'Lo ajeno debe quedar como estaba.'
    Assert ($null -eq (& $commit)) 'No había nada más que confirmar.'
    Write-Host 'PASS: copia de trabajo, ruta corta y commit de la publicación.'
} finally {
    if($link){Remove-ShortReleasePath $link}
    if(Test-Path -LiteralPath $root){Remove-Item -LiteralPath $root -Recurse -Force}
}
