# Fases, tiempos y estado de una publicación. El estado se guarda en un JSON para que quien espera
# (una persona o un agente) sepa en qué punto va sin interrumpir ni leer toda la salida.

$script:StatusVariable = 'QUICNET_RELEASE_STATUS'

function Read-ReleaseStatus {
    $path = [Environment]::GetEnvironmentVariable($script:StatusVariable)
    if (!$path -or !(Test-Path -LiteralPath $path)) { return $null }
    return Get-Content -LiteralPath $path -Raw | ConvertFrom-Json -AsHashtable -DateKind String
}

function Write-ReleaseStatusFile($Status) {
    $path = [Environment]::GetEnvironmentVariable($script:StatusVariable)
    $Status.updated = [DateTimeOffset]::Now.ToString('o')
    # Replace atomically: a reader must never see a half-written file.
    $temporary = "$path.tmp"
    [IO.File]::WriteAllText($temporary, ($Status | ConvertTo-Json -Depth 5))
    [IO.File]::Move($temporary, $path, $true)
}

function Close-ReleasePhase($Status) {
    $phase = $Status.phases | Select-Object -Last 1
    if ($phase -and $null -eq $phase.seconds) {
        $phase.seconds = [Math]::Round(([DateTimeOffset]::Now - [DateTimeOffset]::Parse($phase.started)).TotalSeconds, 1)
    }
}

function Start-ReleaseStatus([Parameter(Mandatory)][string]$Path) {
    [IO.Directory]::CreateDirectory((Split-Path $Path -Parent)) | Out-Null
    [Environment]::SetEnvironmentVariable($script:StatusVariable, $Path)
    Write-ReleaseStatusFile ([ordered]@{ state = 'running'; release = $null; detail = $null; error = $null
        started = [DateTimeOffset]::Now.ToString('o'); updated = $null; phases = @() })
}

# Scripts that can also run on their own call these; without a status file they only print.
function Start-ReleasePhase([Parameter(Mandatory)][string]$Name) {
    Write-Host ("==> [{0:HH:mm:ss}] {1}" -f [DateTime]::Now, $Name)
    $status = Read-ReleaseStatus
    if (!$status) { return }
    Close-ReleasePhase $status
    $status.phases = @($status.phases) + @([ordered]@{ name = $Name; started = [DateTimeOffset]::Now.ToString('o'); seconds = $null })
    $status.detail = $null
    Write-ReleaseStatusFile $status
}

function Set-ReleaseStatus([string]$Release, [string]$Detail) {
    $status = Read-ReleaseStatus
    if (!$status) { return }
    if ($Release) { $status.release = $Release }
    if ($Detail) { $status.detail = $Detail }
    Write-ReleaseStatusFile $status
}

function Complete-ReleaseStatus([ValidateSet('published','failed','checked')][string]$State, [string]$ErrorMessage) {
    $status = Read-ReleaseStatus
    if (!$status) { return }
    Close-ReleasePhase $status
    $status.state = $State
    if ($ErrorMessage) { $status.error = $ErrorMessage }
    else { $status.detail = $null }
    Write-ReleaseStatusFile $status
    Write-Host ''
    foreach ($phase in $status.phases) { Write-Host ("  {0,7:N1} s  {1}" -f $phase.seconds, $phase.name) }
    Write-Host ("  {0,7:N1} s  total ({1})" -f ([DateTimeOffset]::Now - [DateTimeOffset]::Parse($status.started)).TotalSeconds, $State)
    [Environment]::SetEnvironmentVariable($script:StatusVariable, $null)
}

# A copy that reports how far it is: a large package over a network drive can take minutes.
function Copy-ReleaseFile([Parameter(Mandatory)][string]$Source, [Parameter(Mandatory)][string]$Destination) {
    $length = (Get-Item -LiteralPath $Source).Length
    if ($length -lt 4MB) { [IO.File]::Copy($Source, $Destination, $true); return }
    $name = [IO.Path]::GetFileName($Source)
    $clock = [Diagnostics.Stopwatch]::StartNew()
    $reported = 0.0
    Write-Host ("    subiendo {0} ({1:N0} MB)" -f $name, ($length / 1MB))
    $reader = [IO.File]::OpenRead($Source)
    try {
        $writer = [IO.File]::Create($Destination)
        try {
            $buffer = [byte[]]::new(1MB)
            [long]$done = 0
            while (($read = $reader.Read($buffer, 0, $buffer.Length)) -gt 0) {
                $writer.Write($buffer, 0, $read)
                $done += $read
                if ($clock.Elapsed.TotalSeconds - $reported -ge 10) {
                    $reported = $clock.Elapsed.TotalSeconds
                    $text = "{0}: {1:N0} de {2:N0} MB, {3:N1} MB/s" -f $name, ($done / 1MB), ($length / 1MB), ($done / 1MB / $reported)
                    Write-Host "      $text"
                    Set-ReleaseStatus -Detail $text
                }
            }
        } finally { $writer.Dispose() }
    } finally { $reader.Dispose() }
    Write-Host ("      copiado en {0:N0} s" -f $clock.Elapsed.TotalSeconds)
    Set-ReleaseStatus -Detail ("{0} copiado; verificando" -f $name)
}

# Reads a file once and returns every digest the publisher compares. Reading a package back from a
# network drive costs as much as uploading it, so it must not be done once per digest.
function Read-ReleaseDigests([Parameter(Mandatory)][string]$Path) {
    $name = [IO.Path]::GetFileName($Path) -replace '\.[0-9a-f]{32}\.partial$'
    $hashes = @([Security.Cryptography.IncrementalHash]::CreateHash('SHA256'))
    # Without SHA-3 in the operating system the caller computes it with OpenSSL.
    if ([Security.Cryptography.SHA3_384]::IsSupported) { $hashes += [Security.Cryptography.IncrementalHash]::CreateHash('SHA3-384') }
    $clock = [Diagnostics.Stopwatch]::StartNew()
    $reported = 0.0
    $reader = [IO.File]::OpenRead($Path)
    try {
        $buffer = [byte[]]::new(1MB)
        [long]$done = 0
        while (($read = $reader.Read($buffer, 0, $buffer.Length)) -gt 0) {
            foreach ($hash in $hashes) { $hash.AppendData($buffer, 0, $read) }
            $done += $read
            if ($clock.Elapsed.TotalSeconds - $reported -ge 10) {
                $reported = $clock.Elapsed.TotalSeconds
                $text = "verificando {0}: {1:N0} de {2:N0} MB" -f $name, ($done / 1MB), ($reader.Length / 1MB)
                Write-Host "      $text"
                Set-ReleaseStatus -Detail $text
            }
        }
        $values = @($hashes | ForEach-Object { [Convert]::ToHexString($_.GetHashAndReset()).ToLowerInvariant() })
        return [pscustomobject]@{ Length = $done; Sha256 = $values[0]; Sha3_384 = $values.Count -gt 1 ? $values[1] : $null }
    } finally {
        $reader.Dispose()
        foreach ($hash in $hashes) { $hash.Dispose() }
    }
}

Export-ModuleMember -Function Start-ReleaseStatus, Start-ReleasePhase, Set-ReleaseStatus, Complete-ReleaseStatus, Copy-ReleaseFile, Read-ReleaseDigests
