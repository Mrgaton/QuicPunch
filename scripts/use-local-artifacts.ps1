#requires -Version 5.1
<#
.SYNOPSIS
Deja el contenido de .artifacts fuera del repositorio.
.DESCRIPTION
En Windows, .artifacts pasa a ser un enlace (junction) a %TEMP%\QuicPunch\artifacts-<id>. Las rutas de
scripts y pruebas no cambian, pero nada se guarda en la carpeta sincronizada: Syncthing no sigue enlaces.
Se puede llamar las veces que haga falta. No hace nada en Linux ni en CI.
#>
[CmdletBinding()]
param([string] $Repository = (Split-Path -Parent $PSScriptRoot))

$ErrorActionPreference = 'Stop'
if ($env:OS -ne 'Windows_NT' -or $env:CI) { return }

$repo = [IO.Path]::GetFullPath($Repository).TrimEnd('\')
$link = Join-Path $repo '.artifacts'
$item = Get-Item -LiteralPath $link -Force -ErrorAction SilentlyContinue

if ($item -and ($item.Attributes -band [IO.FileAttributes]::ReparsePoint)) {
    # Windows puede vaciar %TEMP%: volver a crear el destino del enlace.
    $current = [string]($item.Target | Select-Object -First 1)
    if ($current -and !(Test-Path -LiteralPath $current)) { New-Item -ItemType Directory -Path $current -Force | Out-Null }
    return
}

# Un destino por copia del repositorio, para que dos clones no compartan ni se borren los archivos.
$sha = [Security.Cryptography.SHA256]::Create()
try { $hash = $sha.ComputeHash([Text.Encoding]::UTF8.GetBytes($repo.ToLowerInvariant())) } finally { $sha.Dispose() }
$id = [BitConverter]::ToString($hash, 0, 4).Replace('-', '').ToLowerInvariant()
$target = Join-Path ([IO.Path]::GetTempPath()) "QuicPunch\artifacts-$id"
New-Item -ItemType Directory -Path (Split-Path -Parent $target) -Force | Out-Null

if ($item) {
    # Todavia es una carpeta real: moverla entera. Si algo esta en uso se queda y se reintenta otro dia.
    try {
        if (Test-Path -LiteralPath $target) {
            if (Get-ChildItem -LiteralPath $target -Force) {
                Move-Item -LiteralPath $target -Destination "$target-anterior-$(Get-Date -Format 'yyyyMMdd-HHmmss')"
            } else { Remove-Item -LiteralPath $target }
        }
        if ([IO.Path]::GetPathRoot($link) -eq [IO.Path]::GetPathRoot($target)) { [IO.Directory]::Move($link, $target) }
        else { Move-Item -LiteralPath $link -Destination $target }
    }
    catch {
        Write-Warning ".artifacts sigue dentro del repositorio porque algo lo esta usando: $($_.Exception.Message)"
        return
    }
}

New-Item -ItemType Directory -Path $target -Force | Out-Null
New-Item -ItemType Junction -Path $link -Target $target | Out-Null
