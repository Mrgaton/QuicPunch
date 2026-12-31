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

function Set-ReleaseStatus([string]$Release, [string]$Detail, [object]$Summary) {
    $status = Read-ReleaseStatus
    if (!$status) { return }
    if ($Release) { $status.release = $Release }
    if ($Detail) { $status.detail = $Detail }
    if ($Summary) { $status.summary = $Summary }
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

# Runs in its own runspace: one upload, read back before it takes its final name. The share is reached through
# a tunnel where each write waits for the server, so large writes (which the NFS client splits and pipelines)
# and several files at once are what keep the link busy.
$script:Transfer = {
    param($File, $Progress)
    $ErrorActionPreference = 'Stop'
    $name = [IO.Path]::GetFileName($File.Destination)
    function Read-All([string]$Path) {
        $hashes = @([Security.Cryptography.IncrementalHash]::CreateHash('SHA256'))
        if ([Security.Cryptography.SHA3_384]::IsSupported) { $hashes += [Security.Cryptography.IncrementalHash]::CreateHash('SHA3-384') }
        $reader = [IO.File]::OpenRead($Path)
        try {
            $buffer = [byte[]]::new(4MB)
            [long]$done = 0
            while (($read = $reader.Read($buffer, 0, $buffer.Length)) -gt 0) {
                foreach ($hash in $hashes) { $hash.AppendData($buffer, 0, $read) }
                $done += $read
            }
            $values = @($hashes | ForEach-Object { [Convert]::ToHexString($_.GetHashAndReset()).ToLowerInvariant() })
            return [pscustomobject]@{ Length = $done; Sha256 = $values[0]; Sha3_384 = $values.Count -gt 1 ? $values[1] : $null }
        } finally {
            $reader.Dispose()
            foreach ($hash in $hashes) { $hash.Dispose() }
        }
    }
    $expected = (Get-FileHash -LiteralPath $File.Source).Hash
    $length = (Get-Item -LiteralPath $File.Source).Length
    [IO.Directory]::CreateDirectory((Split-Path $File.Destination -Parent)) | Out-Null
    for ($attempt = 1; ; $attempt++) {
        $temporary = $File.Destination + '.' + [guid]::NewGuid().ToString('N') + '.partial'
        $clock = [Diagnostics.Stopwatch]::StartNew()
        try {
            $linked = $false
            # An identical file of an earlier release costs one request as a hard link instead of an upload.
            if ($attempt -eq 1 -and $File.Previous) {
                try { New-Item -ItemType HardLink -Path $temporary -Target $File.Previous | Out-Null; $linked = $true } catch { }
            }
            if (!$linked) {
                $reader = [IO.File]::OpenRead($File.Source)
                try {
                    $writer = [IO.FileStream]::new($temporary, [IO.FileMode]::CreateNew, [IO.FileAccess]::Write, [IO.FileShare]::None, 1)
                    try {
                        $buffer = [byte[]]::new([Math]::Max(1, [Math]::Min(16MB, $length)))
                        [long]$done = 0
                        while (($read = $reader.ReadAtLeast($buffer, $buffer.Length, $false)) -gt 0) {
                            $writer.Write($buffer, 0, $read)
                            $done += $read
                            $Progress[$name] = $done
                        }
                    } finally { $writer.Dispose() }
                } finally { $reader.Dispose() }
            }
            $digests = Read-All $temporary
            if ($digests.Sha256 -ine $expected) { throw "La copia del CDN no coincide: $name" }
            [IO.File]::Move($temporary, $File.Destination, $true)
            $Progress[$name] = $length
            return [pscustomobject]@{ Destination = $File.Destination; Digests = $digests; Linked = $linked
                Seconds = $clock.Elapsed.TotalSeconds; Length = $length }
        } catch {
            # A dropped tunnel or a busy share usually answers again a few seconds later.
            if ($attempt -ge 4) { throw }
            Write-Warning "$name, intento $attempt fallido: $($_.Exception.Message)"
            $Progress[$name] = 0
            Start-Sleep -Seconds (5 * $attempt)
        } finally { [IO.File]::Delete($temporary) }
    }
}

# Uploads several files at once. Each entry has Source, Destination and optionally Previous, a file already on
# the share that is expected to be identical. Returns the digests read back from the share.
function Send-ReleaseFiles {
    param([object[]]$Files, [int]$Parallel = 6)
    if (!$Files) { return @() }
    $progress = [hashtable]::Synchronized(@{})
    $total = [long]($Files | ForEach-Object { (Get-Item -LiteralPath $_.Source).Length } | Measure-Object -Sum).Sum
    Write-Host ("    subiendo {0} archivo(s), {1:N1} MB, hasta {2} a la vez" -f $Files.Count, ($total / 1MB), $Parallel)
    $clock = [Diagnostics.Stopwatch]::StartNew()
    # The largest first, so that the small ones fill the other slots while it goes.
    $jobs = @($Files | Sort-Object { (Get-Item -LiteralPath $_.Source).Length } -Descending |
        ForEach-Object { Start-ThreadJob -ThrottleLimit $Parallel -ArgumentList $_, $progress $script:Transfer })
    try {
        $reported = 0.0
        while ($jobs | Where-Object State -in 'NotStarted', 'Running') {
            Start-Sleep -Milliseconds 250
            if ($clock.Elapsed.TotalSeconds - $reported -lt 10) { continue }
            $reported = $clock.Elapsed.TotalSeconds
            $done = [long](@($progress.Values) | Measure-Object -Sum).Sum
            $text = "subido {0:N0} de {1:N0} MB, {2:N1} MB/s" -f ($done / 1MB), ($total / 1MB), ($done / 1MB / $reported)
            Write-Host "      $text"
            Set-ReleaseStatus -Detail $text
        }
        # Every job has finished, so a failure leaves no other upload half way.
        $results = @($jobs | Receive-Job -Wait -ErrorAction Stop)
    } finally { $jobs | Remove-Job -Force }
    foreach ($result in $results) {
        $how = if ($result.Linked) { 'enlazado, sin subir' } else { '{0:N0} s' -f $result.Seconds }
        if ($result.Length -ge 1MB) { Write-Host ("      {0} ({1:N1} MB): {2}" -f (Split-Path $result.Destination -Leaf), ($result.Length / 1MB), $how) }
    }
    Write-Host ("    subida verificada en {0:N0} s" -f $clock.Elapsed.TotalSeconds)
    return $results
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

Export-ModuleMember -Function Start-ReleaseStatus, Start-ReleasePhase, Set-ReleaseStatus, Complete-ReleaseStatus, Send-ReleaseFiles, Read-ReleaseDigests
