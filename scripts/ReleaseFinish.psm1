# Final de una publicación: encontrar los paquetes ya preparados para reanudarla, activarlos sin
# recompilar y resumir lo publicado, para no tener que hacerlo a mano después de cada versión.
Import-Module (Join-Path $PSScriptRoot 'ReleasePostQuantum.psm1')

# El último intento del canal, siempre que llegara a firmar sus paquetes. Nunca uno anterior:
# reanudar una versión vieja daría por publicada la que falló.
function Find-PreparedRelease {
    param(
        [Parameter(Mandatory)][string]$Releases,
        [Parameter(Mandatory)][ValidateSet('stable','beta')][string]$Channel,
        [Parameter(Mandatory)][string]$Feed
    )
    $pattern = '^(\d+\.\d+\.\d+)-(\d+)' + $(if ($Channel -eq 'beta') { '-beta' }) + '$'
    $attempts = @(Get-ChildItem -LiteralPath $Releases -Directory -ErrorAction SilentlyContinue | ForEach-Object {
            if ($_.Name -match $pattern) {
                [pscustomobject]@{ Version = $Matches[1]; Build = [long]$Matches[2]; Name = $_.Name
                    Distribution = Join-Path $_.FullName 'cdn' }
            }
        } | Sort-Object Build -Descending)
    if (!$attempts.Count) { throw "No hay ninguna publicación $Channel que reanudar en $Releases." }
    $latest = $attempts[0]
    if (!(Test-Path -LiteralPath (Join-Path $latest.Distribution $Feed) -PathType Leaf)) {
        throw "$($latest.Name) no llegó a preparar sus paquetes: publica de nuevo sin -Resume."
    }
    return $latest
}

# Dice si el canal ya sirve ese mismo manifiesto: el intento anterior llegó a activarlo, el publicador
# lo rechazaría como repetido y como mucho falta copiar la página. Con $false hay que publicar: lo hace
# el script que llama, porque el publicador recarga módulos y no puede lanzarse desde dentro de uno.
function Test-ReleaseActivated {
    param(
        [Parameter(Mandatory)]$Prepared,
        [Parameter(Mandatory)][string]$CdnRoot,
        [Parameter(Mandatory)][ValidateSet('stable','beta')][string]$Channel
    )
    $feed = Get-ReleaseFeedName $Channel
    $manifest = Join-Path $Prepared.Distribution $feed
    $hash = (Get-FileHash -LiteralPath $manifest).Hash
    $envelope = Get-Content -LiteralPath $manifest -Raw | ConvertFrom-Json
    $bridge = ([Text.Encoding]::UTF8.GetString([Convert]::FromBase64String($envelope.payload)) | ConvertFrom-Json).legacyBridge -eq $true
    $feeds = @(Get-ReleaseFeeds $CdnRoot)
    $active = ($feeds | Where-Object Name -eq $feed).Hash -ceq $hash
    # Un puente a medias (ruta nueva sí, antigua no) lo completa el propio publicador.
    if ($active -and $bridge) {
        $active = ($feeds | Where-Object Name -eq (Get-ReleaseFeedName $Channel -Legacy)).Hash -ceq $hash
    }
    if (!$active) { return $false }
    Write-Host "El canal $Channel ya anuncia $($Prepared.Name): no se vuelve a subir."
    # La página es común a los dos canales: no se pisa la de una versión posterior.
    if (@($feeds | Where-Object { $_.Manifest.build -gt $Prepared.Build }).Count) { return $true }
    $page = Join-Path $Prepared.Distribution 'index.html'
    $published = Join-Path $CdnRoot 'index.html'
    if (!(Test-Path -LiteralPath $published) -or (Get-FileHash -LiteralPath $published).Hash -cne (Get-FileHash -LiteralPath $page).Hash) {
        Copy-Item -LiteralPath $page -Destination $published -Force
        Write-Host 'Faltaba la página de descargas: copiada.'
    }
    return $true
}

# Archivos sin confirmar que se han escrito desde que empezó la publicación (versión y puentes nativos).
function Get-ReleaseChangedFiles {
    param([Parameter(Mandatory)][string]$Repository, [Parameter(Mandatory)][DateTime]$Since)
    foreach ($line in @(git -C $Repository -c core.quotepath=off status --porcelain --untracked-files=all 2>$null)) {
        $path = ($line.Substring(3) -split ' -> ')[-1].Trim('"')
        $file = Join-Path $Repository $path
        if ((Test-Path -LiteralPath $file -PathType Leaf) -and [IO.File]::GetLastWriteTimeUtc($file) -ge $Since.ToUniversalTime()) { $path }
    }
}

# Confirma lo que salió en la publicación y quedó escrito en el repositorio: la versión y los puentes
# nativos recompilados. Nada más, y nunca lo sube. Devuelve el mensaje, o $null si no había qué confirmar.
function Save-ReleaseCommit {
    param([Parameter(Mandatory)][string]$Repository, [Parameter(Mandatory)][string]$Version,
        [Parameter(Mandatory)][long]$Build, [Parameter(Mandatory)][ValidateSet('stable','beta')][string]$Channel)
    # Sin rama, el commit quedaría suelto.
    $null = git -C $Repository symbolic-ref -q HEAD
    if ($LASTEXITCODE -ne 0) { return $null }
    [xml]$props = Get-Content -LiteralPath (Join-Path $Repository 'Release.props')
    if ($props.SelectSingleNode('/Project/PropertyGroup/ReleaseVersion').InnerText -cne $Version -or
        [long]$props.SelectSingleNode('/Project/PropertyGroup/ReleaseNumber').InnerText -ne $Build) { return $null }
    $paths = @(git -C $Repository -c core.quotepath=off diff --name-only HEAD -- Release.props QuicPunch/runtimes)
    if (!$paths) { return $null }
    $message = "$(if ($Channel -eq 'beta') { 'Beta' } else { 'Versión' }) $Version ($Build)"
    if ($paths -match '^QuicPunch/runtimes/') { $message += ', con los puentes nativos que incluye' }
    # Con las rutas detrás de --, lo que ya estuviera preparado para otro commit no entra en este.
    git -C $Repository commit --quiet -m $message -- @paths
    if ($LASTEXITCODE -ne 0) { throw "git no pudo confirmar $($paths -join ', ')." }
    return $message
}

Export-ModuleMember -Function Find-PreparedRelease, Test-ReleaseActivated, Get-ReleaseChangedFiles, Save-ReleaseCommit
