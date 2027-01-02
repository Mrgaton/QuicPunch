# Build once and run only the requested suites. Successful builds stay silent.
[CmdletBinding()]
param(
    [string[]] $Tests = @(),
    [switch] $Web,
    [switch] $Browser,
    [string[]] $BrowserFilter,
    [switch] $NoBuild,
    [ValidateRange(0, 16)] [int] $Jobs = 0,
    [string] $Configuration = 'Test'
)

$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $false
$root = Split-Path -Parent $PSScriptRoot
& (Join-Path $PSScriptRoot 'use-local-artifacts.ps1')
$showLog = $VerbosePreference -eq 'Continue'
$failed = $false

function Write-CompactDiagnostic([string] $Line) {
    $Line = $Line.Replace($root + [IO.Path]::DirectorySeparatorChar, '')
    $Line = $Line -replace '^.*?: (error\b)', '$1'
    if ($Line.Length -gt 240) { $Line = $Line.Substring(0, 140) + ' ... ' + $Line.Substring($Line.Length - 95) }
    [Console]::Error.WriteLine($Line)
}

# pwsh -File passes a,b as one string, unlike a call from inside PowerShell.
$Tests = @($Tests -split ',' | Where-Object { $_ })
$BrowserFilter = @($BrowserFilter -split ',' | Where-Object { $_ })

if ($Tests.Count -eq 0 -and -not $Web -and -not $Browser) {
    [Console]::Error.WriteLine('Usage: ./scripts/test.ps1 -Tests sha3,output [-Web] [-Browser] [-BrowserFilter Name] [-NoBuild] [-Jobs N] [-Verbose]  (-Tests all runs every suite that needs no lab, elevation or Tor)')
    exit 2
}

Push-Location $root
try {
    $logDirectory = Join-Path '.artifacts' 'test-output'
    New-Item -ItemType Directory -Path $logDirectory -Force | Out-Null
    $runId = [Guid]::NewGuid().ToString('N')

    if ($Tests.Count -gt 0) {
        $project = Join-Path $root 'QuicPunchTests/QuicPunchTests.csproj'
        if (-not $NoBuild) {
            $buildLog = Join-Path $logDirectory "build-$runId.log"
            & dotnet build $project --configuration $Configuration --nologo --verbosity quiet *> $buildLog
            $buildExit = $LASTEXITCODE
            if ($showLog) { Get-Content -LiteralPath $buildLog }
            if ($buildExit -ne 0) {
                [Console]::Error.WriteLine("FAIL build (exit=$buildExit)")
                if (-not $showLog) {
                    Get-Content -LiteralPath $buildLog | Where-Object { $_ -match '\berror\b' } |
                        Select-Object -Unique -First 3 | ForEach-Object {
                            Write-CompactDiagnostic $_
                        }
                }
                [Console]::Error.WriteLine("Log: $buildLog")
                exit 1
            }
        }

        $target = & dotnet msbuild $project "-property:Configuration=$Configuration" -getProperty:TargetPath -nologo
        if ($LASTEXITCODE -ne 0 -or !$target -or !(Test-Path -LiteralPath $target -PathType Leaf)) {
            [Console]::Error.WriteLine("FAIL: test assembly for '$Configuration' is unavailable. Build it with ./scripts/test.ps1 -Tests output.")
            exit 1
        }

        if ($Tests -contains 'all') {
            # These need two nodes, elevation, a public WAN, a live Tor network or a large download, or move the real desktop. Run them by name.
            $explicitOnly = '--test-lan-link', '--test-nat-lab', '--test-restricted-net', '--test-relay-net', '--test-wan-listener', '--test-vpn-wintun', '--test-vpn-wintun-zones', '--test-tor', '--test-tor-cascade', '--test-speech-live', '--test-display-scale-live', '--test-warp-live', '--test-virtual-screen-live', '--test-secure-desktop-live', '--test-linux-desktop-live'
            $Tests = @(& dotnet $target --list | Where-Object { $_ -like '--test-*' -and $_ -notin $explicitOnly })
            Write-Output "Not included: $($explicitOnly -join ', ')"
        }
        $flags = @($Tests | ForEach-Object { if ($_.StartsWith('--')) { $_ } else { "--test-$_" } })
        if ($Jobs -eq 0) { $Jobs = if ([Environment]::ProcessorCount -ge 12) { 4 } elseif ([Environment]::ProcessorCount -ge 8) { 2 } else { 1 } }
        if ($showLog -or $flags.Count -lt 2) { $Jobs = 1 }

        $serial = $flags
        if ($Jobs -gt 1) {
            $retry = [Collections.Concurrent.ConcurrentBag[string]]::new()
            $flags | ForEach-Object -ThrottleLimit $Jobs -Parallel {
                $PSNativeCommandUseErrorActionPreference = $false
                $lines = & dotnet $using:target $_ 2>&1 | ForEach-Object { "$_" }
                # A failure under load is not a verdict: repeat it alone before reporting it.
                if ($LASTEXITCODE -eq 0) { @($lines) -match '^(OK|SKIP|Log:)' } else { ($using:retry).Add($_) }
            }
            $serial = @($retry | Sort-Object)
            if ($serial.Count) { Write-Output "Repeating alone, failed in parallel: $($serial -join ', ')" }
        }
        foreach ($flag in $serial) {
            $runArgs = @($target, $flag)
            if ($showLog) { $runArgs += '--verbose' }
            & dotnet @runArgs
            if ($LASTEXITCODE -ne 0) { $failed = $true }
        }
    }

    if ($Web -or $Browser) {
        $modes = @()
        if ($Web) { $modes += '--web' }
        if ($Browser) { $modes += '--browser' }
        foreach ($mode in $modes) {
            $nodeArgs = @((Join-Path $root 'scripts/test-web.mjs'), $mode)
            if ($mode -eq '--browser') {
                foreach ($filter in $BrowserFilter) { $nodeArgs += "--filter=$filter" }
            }
            if ($NoBuild) { $nodeArgs += '--no-build' }
            if ($showLog) { $nodeArgs += '--verbose' }
            & node @nodeArgs
            if ($LASTEXITCODE -ne 0) { $failed = $true }
        }
    }

} catch {
    Write-CompactDiagnostic "FAIL runner: $($_.Exception.Message)"
    exit 1
} finally {
    Pop-Location
}

if ($failed) { exit 1 }
exit 0
