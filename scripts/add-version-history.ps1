#requires -Version 7.0
# Añade a versions-v2.json manifiestos firmados conservados de publicaciones anteriores, para poder
# elegirlas en la aplicación. No firma nada; sus paquetes deben seguir en el CDN.
#   ./scripts/add-version-history.ps1 -Manifests (Get-ChildItem .artifacts/releases/*/cdn/latest-v2-beta.json)
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string[]]$Manifests,
    [string]$CdnRoot,
    [string]$PublicKeyPath=(Join-Path (Split-Path $PSScriptRoot -Parent) 'QuicNet.Shared/Updates/release-public.pem')
)
$ErrorActionPreference='Stop'
Import-Module (Join-Path $PSScriptRoot 'CdnDiscovery.psm1') -Force
Import-Module (Join-Path $PSScriptRoot 'ReleasePostQuantum.psm1') -Force
Import-Module (Join-Path $PSScriptRoot 'ReleaseHistory.psm1') -Force
$cdn=Resolve-CdnRoot -ExplicitPath $CdnRoot
$rsa=[Security.Cryptography.RSA]::Create()
$lock=$null
try {
    $rsa.ImportFromPem([IO.File]::ReadAllText($PublicKeyPath))
    $lock=[IO.FileStream]::new((Join-Path $cdn '.quicnet-publish.lock'),[IO.FileMode]::OpenOrCreate,
        [IO.FileAccess]::ReadWrite,[IO.FileShare]::None,1,[IO.FileOptions]::DeleteOnClose)
    $releases=Update-ReleaseHistory -CdnRoot $cdn -Rsa $rsa -Manifests $Manifests
    $releases | ForEach-Object { Write-Host "$($_.Version) (compilación $($_.Build), $($_.Channel))" }
    Write-Host "versions-v2.json: $(@($releases).Count) versiones."
} finally {if ($lock) { $lock.Dispose() }; $rsa.Dispose()}
