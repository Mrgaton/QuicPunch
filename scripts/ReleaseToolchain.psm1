# Lo que una publicación necesita antes de empezar: qué SDK usar en Windows y en WSL, y si el resto está
# disponible. Comprobarlo aquí cuesta segundos; descubrirlo a mitad cuesta repetir la compilación.

# Returns the SDK to use: the requested one if installed, otherwise the newest stable .NET 11.
function Select-DotNetSdk([string]$Requested, [string[]]$Installed, [Parameter(Mandatory)][string]$Place) {
    $versions = @($Installed | ForEach-Object { ($_ -split '\s')[0] } | Where-Object { $_ })
    $list = if ($versions) { $versions -join ', ' } else { 'ninguno' }
    if ($Requested) {
        if ($versions -ccontains $Requested) { return $Requested }
        throw "El SDK $Requested no está instalado en $Place. Instalados: $list."
    }
    $stable = $versions | Where-Object { $_ -match '^11\.0\.\d+$' } | Sort-Object { [version]$_ } -Descending | Select-Object -First 1
    if (!$stable) { throw "No hay un SDK estable de .NET 11 en $Place. Instalados: $list." }
    return $stable
}

# A network drive that stopped answering blocks any call that touches it, so look for it from another process.
function Find-ReleaseCdn([string]$CdnRoot, [int]$TimeoutSeconds = 45) {
    $module = Join-Path $PSScriptRoot 'CdnDiscovery.psm1'
    $job = Start-Job -ArgumentList $module, $CdnRoot {
        param($module, $root)
        $ErrorActionPreference = 'Stop'
        Import-Module $module
        Resolve-CdnRoot -ExplicitPath $root
    }
    if (!(Wait-Job $job -Timeout $TimeoutSeconds)) {
        throw "El disco del CDN no responde tras $TimeoutSeconds s. Comprueba la unidad de red antes de publicar."
    }
    try { return Receive-Job $job -ErrorAction Stop }
    finally { Remove-Job $job -Force }
}

# Collects every problem at once instead of stopping at the first.
function Test-ReleasePrerequisites {
    param([string]$DotNetSdkVersion, [string]$LinuxDotNetSdkVersion, [string]$WslDistribution,
        [string]$CdnRoot, [switch]$AcceptAndroidSdkLicenses)
    $problems = [Collections.Generic.List[string]]::new()
    $result = [ordered]@{ Sdk = $null; LinuxSdk = $null; Cdn = $null; Problems = $problems }
    try { $result.Cdn = Find-ReleaseCdn $CdnRoot } catch { $problems.Add($_.Exception.Message) }
    try { $result.Sdk = Select-DotNetSdk $DotNetSdkVersion @(& dotnet --list-sdks) 'Windows' } catch { $problems.Add($_.Exception.Message) }
    try {
        $installed = @(& wsl.exe -d $WslDistribution --exec dotnet --list-sdks)
        if ($LASTEXITCODE -ne 0) { throw "WSL ($WslDistribution) no pudo ejecutar dotnet." }
        $result.LinuxSdk = Select-DotNetSdk $LinuxDotNetSdkVersion $installed "WSL ($WslDistribution)"
    } catch { $problems.Add($_.Exception.Message) }
    foreach ($command in 'python', 'npm.cmd') {
        if (!(Get-Command $command -ErrorAction SilentlyContinue)) { $problems.Add("Falta $command en el PATH.") }
    }
    $android = Join-Path ([IO.Path]::GetTempPath()) 'QuicPunch/release-dependencies'
    $ready = (Test-Path -LiteralPath (Join-Path $android 'android-jdk/bin/java.exe')) -and
        (Test-Path -LiteralPath (Join-Path $android 'android-sdk/build-tools'))
    if (!$ready -and !$AcceptAndroidSdkLicenses) {
        $problems.Add('Faltan el SDK o el JDK de Android. Para descargarlos añade -AcceptAndroidSdkLicenses.')
    }
    $drive = [IO.DriveInfo]::new([IO.Path]::GetPathRoot([IO.Path]::GetTempPath()))
    if ($drive.AvailableFreeSpace -lt 8GB) { $problems.Add("Quedan menos de 8 GB libres en $($drive.Name).") }
    return [pscustomobject]$result
}

Export-ModuleMember -Function Select-DotNetSdk, Find-ReleaseCdn, Test-ReleasePrerequisites
