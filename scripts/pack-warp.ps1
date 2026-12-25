<#
.SYNOPSIS
Crea los paquetes NuGet QuicNet.Warp y QuicNet.Warp.AddOn. No los publica en ningún servidor.

.NOTES
NuGet guarda en caché cada versión: tras cambiar el código, empaqueta con una versión nueva.
#>
[CmdletBinding()]
param(
    [ValidatePattern('^\d+\.\d+\.\d+(-[0-9A-Za-z.-]+)?$')]
    [string]$Version = '0.1.0',
    [string]$Output
)

$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot
if (-not $Output) { $Output = Join-Path $root 'bin/packages' }

foreach ($project in 'QuicNet.Warp', 'QuicNet.Warp.AddOn') {
    # ContinuousIntegrationBuild cambia las rutas locales por /_/ dentro de los ensamblados.
    dotnet pack (Join-Path $root $project) -c Release -o $Output -v quiet --nologo `
        "-p:Version=$Version" -p:ContinuousIntegrationBuild=true
    if ($LASTEXITCODE -ne 0) { throw "No se pudo empaquetar $project." }
}

Get-ChildItem $Output -Filter "QuicNet.Warp*.$Version.nupkg" | ForEach-Object { $_.FullName }
