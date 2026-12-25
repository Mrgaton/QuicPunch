#requires -Version 7.0
# Construye la imagen del relé para x64 y ARM64 y la sube a ghcr.io con la cuenta activa de gh. Los relés instalados la
# recogen solos en unas horas. Sube antes el <Version> de QuicNet.Relay.csproj: una versión publicada no se sustituye.
#   ./scripts/publish-relay-image.ps1 [-CheckOnly] [-Image localhost:5055/relay]
[CmdletBinding()]
param([string]$Image, [switch]$CheckOnly)
$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot -Parent
$version = ([xml](Get-Content (Join-Path $root 'QuicNet.Relay/QuicNet.Relay.csproj') -Raw)).Project.PropertyGroup.Version | Where-Object { $_ } | Select-Object -First 1
if ($version -notmatch '^\d+\.\d+\.\d+$') { throw 'QuicNet.Relay.csproj no tiene una versión válida.' }
docker info --format '{{.ServerVersion}}' *> $null
if ($LASTEXITCODE) { throw 'Docker no está en marcha.' }

$loggedIn = $false
try {
    if (!$Image) {
        $account = gh api user --jq .login
        if ($LASTEXITCODE) { throw 'Inicia sesión con: gh auth login' }
        $scopes = (gh api -i user | Select-String '^X-Oauth-Scopes:').ToString()
        if ($scopes -notmatch 'write:packages') { throw "A la sesión de $account le falta el permiso para publicar imágenes. Concédelo con: gh auth refresh -h github.com -s write:packages" }
        $Image = "ghcr.io/$($account.ToLowerInvariant())/quicnet-relay"
        $config = Join-Path $(if ($env:DOCKER_CONFIG) { $env:DOCKER_CONFIG } else { Join-Path $HOME '.docker' }) 'config.json'
        $before = (Test-Path $config) -and (Get-Content $config -Raw | ConvertFrom-Json -AsHashtable).auths.Keys -contains 'ghcr.io'
        if (!$before) {
            gh auth token | docker login ghcr.io -u $account --password-stdin *> $null
            if ($LASTEXITCODE) { throw 'ghcr.io no aceptó la sesión de gh.' }
            $loggedIn = $true
        }
    }
    docker buildx imagetools inspect "${Image}:$version" *> $null
    if (!$LASTEXITCODE) { throw "La versión $version ya está publicada. Aumenta <Version> en QuicNet.Relay.csproj." }
    Write-Host "$Image $version"
    if ($CheckOnly) { return }
    # Sin certificado de procedencia: describe el equipo que la construyó.
    docker buildx build --platform linux/amd64,linux/arm64 --provenance=false --sbom=false --build-arg "VERSION=$version" -f (Join-Path $root 'QuicNet.Relay/Dockerfile') `
        -t "${Image}:$version" -t "${Image}:$($version -replace '\.\d+$')" -t "${Image}:latest" --push $root
    if ($LASTEXITCODE) { throw 'No se pudo construir o subir la imagen.' }
    $platforms = (docker buildx imagetools inspect --raw "${Image}:latest" | ConvertFrom-Json).manifests.platform.architecture | Sort-Object
    if ("$platforms" -ne 'amd64 arm64') { throw "La imagen publicada no tiene las dos arquitecturas: $platforms" }
    Write-Host "Publicada: ${Image}:$version ($($platforms -join ', '))"
}
finally { if ($loggedIn) { docker logout ghcr.io *> $null } }
