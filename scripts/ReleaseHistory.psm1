#requires -Version 7.0
# versions-v2.json: los manifiestos firmados de las versiones que se pueden elegir y fijar en la aplicación.
# No necesita claves privadas: copia sobres ya firmados y la aplicación verifica cada uno por separado.
$ErrorActionPreference = 'Stop'
# Sin -Force: recargarlo desde un módulo se lo quitaría a quien lo llama.
Import-Module (Join-Path $PSScriptRoot 'ReleasePostQuantum.psm1')

$script:indexName = 'versions-v2.json'
$script:oldestPinnableBuild = 50
$script:maximumReleases = 40

function Read-HistoryEnvelope([string]$Text, [Security.Cryptography.RSA]$Rsa) {
    $file = [IO.Path]::GetTempFileName()
    try {
        [IO.File]::WriteAllText($file, $Text, [Text.UTF8Encoding]::new($false))
        $envelope = $Text | ConvertFrom-Json
        $channel = ([Text.Encoding]::UTF8.GetString([Convert]::FromBase64String($envelope.payload)) | ConvertFrom-Json).channel
        if ($channel -cnotin 'stable', 'beta') { throw 'Manifiesto sin canal.' }
        # Sin -Historical: se exige la doble firma, igual que hace la aplicación.
        return (Read-ReleaseManifest $file $Rsa $channel).Manifest
    } finally { [IO.File]::Delete($file) }
}

# Una versión cuya aplicación ya no está en el CDN no se puede ofrecer. Los componentes auxiliares
# (FFmpeg) no impiden instalarla: las publicaciones antiguas no los conservan todos.
function Test-HistoryPackages([string]$CdnRoot, $Manifest) {
    foreach ($entry in $Manifest.artifacts.PSObject.Properties | Where-Object Name -cnotlike 'ffmpeg-*') {
        $package = $entry.Value.compressed
        if (!$package -or $package.url -cnotmatch '^releases/[A-Za-z0-9._-]+/[A-Za-z0-9._-]+$' -or $package.url.Contains('..')) { return $false }
        $file = Get-Item -LiteralPath (Join-Path $CdnRoot $package.url) -ErrorAction SilentlyContinue
        if (!$file -or $file.Length -ne $package.size) { return $false }
    }
    return $true
}

# Reúne el índice anterior, los canales publicados y los manifiestos indicados. Quien llama tiene el
# bloqueo de publicación del CDN.
function Update-ReleaseHistory {
    param(
        [Parameter(Mandatory)][string]$CdnRoot,
        [Parameter(Mandatory)][Security.Cryptography.RSA]$Rsa,
        [string[]]$Manifests = @()
    )
    $index = Join-Path $CdnRoot $script:indexName
    $candidates = [Collections.Generic.List[object]]::new()
    # Los indicados a mano deben ser válidos; lo que ya había en el CDN se descarta con un aviso.
    foreach ($path in $Manifests) { $candidates.Add(@{ Text = [IO.File]::ReadAllText($path); Source = $path; Required = $true }) }
    foreach ($name in 'latest-v2.json', 'latest-v2-beta.json', 'latest-beta.json') {
        $path = Join-Path $CdnRoot $name
        if ([IO.File]::Exists($path)) { $candidates.Add(@{ Text = [IO.File]::ReadAllText($path); Source = $name; Required = $false }) }
    }
    if ([IO.File]::Exists($index)) {
        try {
            $document = [Text.Json.JsonDocument]::Parse([IO.File]::ReadAllText($index))
            try {
                foreach ($entry in $document.RootElement.GetProperty('releases').EnumerateArray()) {
                    $candidates.Add(@{ Text = $entry.GetRawText(); Source = $script:indexName; Required = $false })
                }
            } finally { $document.Dispose() }
        } catch { Write-Warning "No se pudo leer $($script:indexName); se reconstruye con los canales publicados." }
    }
    $releases = @{}
    foreach ($candidate in $candidates) {
        try {
            $manifest = Read-HistoryEnvelope $candidate.Text $Rsa
            $key = "$($manifest.build)-$($manifest.channel)"
            if ($releases.ContainsKey($key)) { continue }
            if ($manifest.build -lt $script:oldestPinnableBuild) { throw "La compilación $($manifest.build) es anterior a la primera que se puede elegir." }
            if (!(Test-HistoryPackages $CdnRoot $manifest)) { throw "Faltan en el CDN paquetes de $($manifest.version) ($($manifest.build))." }
            $releases[$key] = @{ Build = [long]$manifest.build; Text = $candidate.Text.Trim(); Version = $manifest.version; Channel = $manifest.channel }
        } catch {
            if ($candidate.Required) { throw "No se puede añadir $($candidate.Source): $($_.Exception.Message)" }
            # El canal estable anterior a la doble firma no se indexa, y no es un problema.
            Write-Verbose "Se omite $($candidate.Source): $($_.Exception.Message)"
        }
    }
    $kept = @($releases.Values | Sort-Object { $_.Build } -Descending | Select-Object -First $script:maximumReleases)
    $json = '{"schema":1,"releases":[' + (($kept | ForEach-Object { $_.Text }) -join ',') + ']}'
    $temporary = $index + '.' + [guid]::NewGuid().ToString('N') + '.partial'
    try {
        [IO.File]::WriteAllText($temporary, $json, [Text.UTF8Encoding]::new($false))
        [IO.File]::Move($temporary, $index, $true)
    } finally { [IO.File]::Delete($temporary) }
    return $kept
}

Export-ModuleMember -Function Update-ReleaseHistory
