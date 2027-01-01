#requires -Version 7
<#
.SYNOPSIS
Evita recompilar MsQuic/OpenSSL cuando los binarios nativos existentes ya estan verificados.
.DESCRIPTION
La marca obj/native/<rid>/verified.txt desaparece al limpiar obj y, sin ella, MSBuild repite toda la
compilacion nativa. El registro native-provenance.json que deja el compilador junto a los binarios
guarda los hashes de sus fuentes y de sus salidas: si todos coinciden con lo que hay en disco, se
vuelve a escribir la marca. Si algo difiere no hace nada y compila QuicPunch.NativeBuilder.
La llama QuicPunch.csproj antes de compilar.
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory)] [ValidateSet('win-x64', 'linux-x64', 'linux-arm64')] [string] $Rid,
    [string] $Repository = (Split-Path -Parent $PSScriptRoot)
)

$ErrorActionPreference = 'Stop'
$native = Join-Path $Repository "QuicPunch/runtimes/$Rid/native"
$provenance = Join-Path $native 'native-provenance.json'
$stamp = Join-Path $Repository "QuicPunch/obj/native/$Rid/verified.txt"
if (!(Test-Path -LiteralPath $provenance)) { return }

function Get-Sha256([byte[]] $Bytes) { [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($Bytes)) }

$manifest = Get-Content -LiteralPath $provenance -Raw | ConvertFrom-Json
$pin = Get-Content -LiteralPath (Join-Path $Repository 'QuicPunch.NativeBuilder/native-build.lock.json') -Raw | ConvertFrom-Json
if ($manifest.abi -ne 2 -or $manifest.rid -cne $Rid -or $manifest.msQuicCommit -cne $pin.msQuicCommit -or
    $manifest.openSslCommit -cne $pin.openSslCommit -or $manifest.openSslVersion -cne $pin.openSslVersion -or $manifest.opusVersion -cne $pin.opusVersion -or
    $manifest.tlsGroups -cne $pin.tlsGroups) { return }

$sources = @($manifest.inputs | ForEach-Object { Join-Path $Repository $_.name })
$binaries = @($manifest.files | ForEach-Object { Join-Path $native $_.name })
if ($sources.Count -eq 0 -or $binaries.Count -ne 2) { return }
if (@($sources + $binaries | Where-Object { !(Test-Path -LiteralPath $_ -PathType Leaf) }).Count) { return }

# Una marca mas reciente que todas las fuentes ya evita la compilacion: no hay nada que comprobar.
$newest = ($sources | ForEach-Object { [IO.File]::GetLastWriteTimeUtc($_) } | Measure-Object -Maximum).Maximum
if ((Test-Path -LiteralPath $stamp) -and [IO.File]::GetLastWriteTimeUtc($stamp) -gt $newest) { return }

foreach ($entry in $manifest.inputs) {
    # Mismo calculo que NativeBuildProvenance: texto UTF-8 con finales de linea LF.
    $text = [IO.File]::ReadAllText((Join-Path $Repository $entry.name)).Replace("`r`n", "`n")
    if ((Get-Sha256 ([Text.Encoding]::UTF8.GetBytes($text))) -cne $entry.sha256) { return }
}
$hashes = foreach ($entry in $manifest.files) {
    $hash = Get-Sha256 ([IO.File]::ReadAllBytes((Join-Path $native $entry.name)))
    if ($hash -cne $entry.sha256) { return }
    $hash
}

New-Item -ItemType Directory -Path (Split-Path -Parent $stamp) -Force | Out-Null
Set-Content -LiteralPath $stamp -Value $hashes
Write-Output "Librerias nativas de $Rid verificadas contra su registro: no se recompilan."
