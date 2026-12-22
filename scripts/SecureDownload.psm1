$project = Join-Path $PSScriptRoot '../QuicNet.ReleaseTools/QuicNet.ReleaseTools.csproj'
$built = $false

function Invoke-SecureDownload {
    param(
        [Parameter(Mandatory)][uri]$Uri,
        [string]$OutFile,
        [int]$TimeoutSec = 300
    )

    if (!$script:built) {
        & dotnet build $script:project -c Release --nologo -v:q | Out-Host
        if ($LASTEXITCODE -ne 0) { throw 'Secure downloader build failed.' }
        $script:built = $true
    }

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

Export-ModuleMember -Function Invoke-SecureDownload
