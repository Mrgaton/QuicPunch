#requires -Version 7.0
# Reanudación de una publicación con carpetas temporales: no toca el CDN ni las distribuciones reales.
$ErrorActionPreference='Stop'
Import-Module (Join-Path $PSScriptRoot 'ReleaseFinish.psm1') -Force
$root=Join-Path ([IO.Path]::GetTempPath()) ('quicnet-finish-test-'+[guid]::NewGuid().ToString('N'))
$feed='latest-v2-beta.json'
function New-Attempt([string]$Name,[switch]$Unprepared) {
    $directory=New-Item -ItemType Directory -Force (Join-Path $root "$Name/cdn")
    if(!$Unprepared){[IO.File]::WriteAllText((Join-Path $directory $feed),'{}')}
}
function Find { Find-PreparedRelease -Releases $root -Channel beta -Feed $feed }
function Assert-Rejected([string]$Pattern) {
    try { $null=Find } catch { if($_.Exception.Message -match $Pattern){return}; throw }
    throw "Se esperaba un rechazo: $Pattern"
}
try {
    New-Item -ItemType Directory -Force $root|Out-Null
    Assert-Rejected 'No hay ninguna'
    New-Attempt '1.0.9-9-beta'
    New-Attempt '1.0.10-10-beta'
    New-Attempt '1.0.11-11'
    $found=Find
    if($found.Build -ne 10 -or $found.Version -cne '1.0.10'){throw "Eligió $($found.Name): debe ser la beta más reciente, por número."}
    New-Attempt '1.0.11-12-beta' -Unprepared
    Assert-Rejected 'no llegó a preparar'
    Write-Host 'PASS: la reanudación usa solo el último intento preparado del canal.'
} finally { if(Test-Path -LiteralPath $root){Remove-Item -LiteralPath $root -Recurse -Force} }
