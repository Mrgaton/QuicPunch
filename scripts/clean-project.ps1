#requires -Version 5.1
<#
.SYNOPSIS
Elimina archivos regenerables del proyecto y muestra el espacio recuperado.
.EXAMPLE
.\scripts\clean-project.ps1 -WhatIf
.EXAMPLE
.\scripts\clean-project.ps1
.NOTES
Cierra Visual Studio y las aplicaciones del proyecto antes de limpiar.
Elimina .artifacts y carpetas .codex-* que solo contienen bin/obj.
Si .artifacts es un enlace a %TEMP%\QuicPunch, vacia su destino y conserva el enlace.
Estas carpetas solo deben contener archivos temporales o regenerables.
Conserva artifacts, backups, precached,
bibliotecas nativas, datos de la aplicacion y caches globales de NuGet/SDK.
La siguiente compilacion regenerara bin/obj y puede necesitar Internet.
#>
[CmdletBinding(SupportsShouldProcess = $true, ConfirmImpact = 'Medium')]
param()

$ErrorActionPreference = 'Stop'
$root = [IO.Path]::GetFullPath((Split-Path -Parent $PSScriptRoot))
$rootPrefix = $root + [IO.Path]::DirectorySeparatorChar
$targets = New-Object 'System.Collections.Generic.List[string]'
$pending = New-Object 'System.Collections.Generic.Stack[string]'
$pending.Push($root)

# Las reglas de seleccion se mantienen aqui; las validaciones de borrado van aparte.
$preservedDirectories = @('.git', '.codex', 'artifacts', 'backups', 'precached',
    'NativeBuild', 'node_modules', 'runtimes', 'native')
$buildDirectories = @('bin', 'obj')
$cacheDirectories = @('.vs', '.codex-build', '.artifacts', 'TestResults',
    'BenchmarkDotNet.Artifacts', '__pycache__', '.pytest_cache', '.ruff_cache')

function Get-CleanupAction([IO.DirectoryInfo] $Directory) {
    if (($Directory.Attributes -band [IO.FileAttributes]::ReparsePoint) -or
        $Directory.Name -in $preservedDirectories -or
        $Directory.Name -like '*.backup' -or
        (Test-Path -LiteralPath (Join-Path $Directory.FullName '.git'))) { return 'Preserve' }

    if ($Directory.Name -in $buildDirectories -or $Directory.Name -in $cacheDirectories) {
        return 'Remove'
    }
    if ($Directory.Name -like '.codex-*') {
        $unknown = @(Get-ChildItem -LiteralPath $Directory.FullName -Force | Where-Object {
            -not $_.PSIsContainer -or $_.Name -notin $buildDirectories
        })
        if ($unknown.Count -eq 0) { return 'Remove' }
        Write-Warning "Se conserva la carpeta con contenido no reconocido: $($Directory.FullName)"
        return 'Preserve'
    }
    return 'Inspect'
}

function Assert-LocalPath([string] $Path) {
    $fullPath = [IO.Path]::GetFullPath($Path)
    if (-not $fullPath.StartsWith($rootPrefix, [StringComparison]::OrdinalIgnoreCase)) {
        throw "Ruta fuera del proyecto: $Path"
    }
    # No atravesar enlaces simbolicos ni junctions, tampoco en los padres.
    $current = $fullPath
    while ($current) {
        $item = Get-Item -LiteralPath $current -Force
        if ($item.Attributes -band [IO.FileAttributes]::ReparsePoint) {
            throw "Se conserva la ruta porque contiene un enlace: $current"
        }
        $current = Split-Path -Parent $current
    }
}

function Get-LocalSize([string] $Path) {
    $directories = New-Object 'System.Collections.Generic.Stack[string]'
    $directories.Push($Path)
    [long] $bytes = 0
    while ($directories.Count -gt 0) {
        foreach ($item in Get-ChildItem -LiteralPath $directories.Pop() -Force) {
            if ($item.Attributes -band [IO.FileAttributes]::ReparsePoint) {
                throw "Se conserva la carpeta porque contiene un enlace: $($item.FullName)"
            }
            if ($item.PSIsContainer) { $directories.Push($item.FullName) }
            else { $bytes += $item.Length }
        }
    }
    return $bytes
}

# No usar git clean: los archivos ignorados tambien pueden ser datos importantes.
# Proteger cualquier archivo versionado que aparezca dentro de una carpeta candidata.
$tracked = @()
if (Test-Path -LiteralPath (Join-Path $root '.git')) {
    $tracked = @(& git -C $root -c core.quotepath=false ls-files)
    if ($LASTEXITCODE -ne 0) { throw 'No se pudieron consultar los archivos versionados.' }
}

while ($pending.Count -gt 0) {
    $directory = $pending.Pop()
    $children = @(Get-ChildItem -LiteralPath $directory -Force)
    foreach ($child in $children) {
        if (-not $child.PSIsContainer) { continue }
        switch (Get-CleanupAction $child) {
            'Remove' { $targets.Add($child.FullName) }
            'Inspect' { $pending.Push($child.FullName) }
        }
    }
}

# .artifacts puede ser un enlace a %TEMP% (use-local-artifacts.ps1): se vacia el destino y queda el enlace.
# Solo se acepta un destino dentro de %TEMP%\QuicPunch; cualquier otro enlace se conserva.
$linked = $null
$link = Get-Item -LiteralPath (Join-Path $root '.artifacts') -Force -ErrorAction SilentlyContinue
if ($link -and ($link.Attributes -band [IO.FileAttributes]::ReparsePoint)) {
    $destination = [string]($link.Target | Select-Object -First 1)
    $allowed = [IO.Path]::GetFullPath((Join-Path ([IO.Path]::GetTempPath()) 'QuicPunch')) + [IO.Path]::DirectorySeparatorChar
    if ($destination -and (Test-Path -LiteralPath $destination) -and
        [IO.Path]::GetFullPath($destination).StartsWith($allowed, [StringComparison]::OrdinalIgnoreCase)) {
        $linked = [IO.Path]::GetFullPath($destination)
        $targets.Add($linked)
    }
}

[long] $selectedBytes = 0
[long] $removedBytes = 0
$failures = 0
foreach ($target in ($targets | Sort-Object)) {
    try {
        $isLinked = $target -eq $linked
        if ($isLinked) { $relative = '.artifacts' }
        else {
            Assert-LocalPath $target
            $relative = $target.Substring($rootPrefix.Length)
        }
        # Una copia antigua recuperada no debe perder su unica clave por accidente.
        if ((Split-Path -Leaf $relative) -eq '.artifacts' -and
            (Test-Path -LiteralPath (Join-Path $target 'update-signing/private.pem'))) {
            throw 'Hay una clave antigua recuperada en update-signing/private.pem. Trasladala a la ubicacion permanente indicada en doc/deployment/auto-updates.md antes de limpiar.'
        }
        $gitPrefix = $relative.Replace('\', '/') + '/'
        if (@($tracked | Where-Object {
            $_.StartsWith($gitPrefix, [StringComparison]::OrdinalIgnoreCase)
        }).Count -gt 0) {
            throw "Contiene archivos versionados: $relative"
        }
        $bytes = Get-LocalSize $target
        $selectedBytes += $bytes
        Write-Host ('{0,10:N2} MB  {1}' -f ($bytes / 1MB), $relative)
        if ($PSCmdlet.ShouldProcess($target, 'Eliminar carpeta regenerable')) {
            # Volver a validar justo antes de la eliminacion recursiva.
            if (-not $isLinked) { Assert-LocalPath $target }
            # Continuar con los archivos libres aunque otro este bloqueado.
            $removalErrors = @()
            $doomed = @(if ($isLinked) { (Get-ChildItem -LiteralPath $target -Force).FullName } else { $target })
            $doomed | Where-Object { $_ } | Remove-Item -Recurse -Force -ErrorAction SilentlyContinue -ErrorVariable removalErrors
            $remainingBytes = if (Test-Path -LiteralPath $target) { Get-LocalSize $target } else { 0 }
            $removedBytes += [Math]::Max([long]0, [long]($bytes - $remainingBytes))
            if ($removalErrors.Count -gt 0) {
                throw "$($removalErrors.Count) errores de eliminacion. Primero: $($removalErrors[0].Exception.Message)"
            }
        }
    }
    catch {
        $failures++
        Write-Warning "No se ha podido limpiar ${target}: $($_.Exception.Message)"
    }
}

Write-Host ('Espacio seleccionado: {0:N2} MB. Eliminado: {1:N2} MB.' -f
    ($selectedBytes / 1MB), ($removedBytes / 1MB))
if ($WhatIfPreference) { Write-Host 'Vista previa: no se ha eliminado ningun archivo.' }
if ($failures -gt 0) {
    throw "No se pudieron limpiar $failures carpetas. Revisa los avisos anteriores."
}
