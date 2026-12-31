$project = Join-Path $PSScriptRoot '../QuicNet.ReleaseTools/QuicNet.ReleaseTools.csproj'
$built = $false

function Build-SecureDownloader {
    if ($script:built) { return }
    & dotnet build $script:project -c Release --nologo -v:q | Out-Host
    if ($LASTEXITCODE -ne 0) { throw 'Secure downloader build failed.' }
    $script:built = $true
}

# Size the server announces, without downloading the file.
function Get-SecureContentLength {
    param([Parameter(Mandatory)][uri]$Uri, [int]$TimeoutSec = 60)
    Build-SecureDownloader
    $length = & dotnet run --project $script:project -c Release --no-build -- size $Uri.AbsoluteUri $TimeoutSec
    if ($LASTEXITCODE -ne 0) { throw "Secure size check failed for $($Uri.Host)." }
    return [long]$length
}

function Invoke-SecureDownload {
    param(
        [Parameter(Mandatory)][uri]$Uri,
        [string]$OutFile,
        [int]$TimeoutSec = 300
    )

    Build-SecureDownloader
    $temporary = !$OutFile
    if ($temporary) { $OutFile = [IO.Path]::GetTempFileName() }
    try {
        $mime = & dotnet run --project $script:project -c Release --no-build -- fetch $Uri.AbsoluteUri $OutFile $TimeoutSec
        if ($LASTEXITCODE -ne 0) { throw "Secure download failed for $($Uri.Host)." }
        if ($temporary) {
            return [pscustomobject]@{
                Content = [IO.File]::ReadAllText($OutFile)
                Headers = @{ 'Content-Type' = $mime }
            }
        }
    } finally {
        if ($temporary) { Remove-Item -LiteralPath $OutFile -Force }
    }
}

Export-ModuleMember -Function Invoke-SecureDownload, Get-SecureContentLength
