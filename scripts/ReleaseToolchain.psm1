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

# El JDK vive en la carpeta temporal y una limpieza puede borrarle programas y dejar java.exe, así que no
# basta con mirar ese.
function Get-MissingAndroidJdkFiles([Parameter(Mandatory)][string]$Jdk) {
    $exe = if ($IsWindows) { '.exe' } else { '' }
    $required = @('java', 'javac', 'jar', 'jarsigner', 'keytool' | ForEach-Object { "bin/$_$exe" }) + 'lib/modules'
    return @($required | Where-Object { !(Test-Path -LiteralPath (Join-Path $Jdk $_) -PathType Leaf) })
}

# El SDK también vive ahí y puede perder programas. Sin adb, la compilación descarta el SDK entero y busca otro.
# Devuelve las carpetas de componentes incompletos: se borran para que InstallAndroidDependencies las reponga.
function Get-BrokenAndroidSdkFolders([Parameter(Mandatory)][string]$Sdk) {
    $exe = if ($IsWindows) { '.exe' } else { '' }
    $tools = Join-Path $Sdk 'platform-tools'
    if ((Test-Path -LiteralPath $tools) -and !(Test-Path -LiteralPath (Join-Path $tools "adb$exe"))) { $tools }
    $newest = Get-ChildItem -LiteralPath (Join-Path $Sdk 'build-tools') -Directory -ErrorAction SilentlyContinue |
        Sort-Object Name -Descending | Select-Object -First 1
    if ($newest) {
        $required = @('aapt', 'aapt2', 'zipalign' | ForEach-Object { "$_$exe" }) + 'lib/apksigner.jar'
        if ($required | Where-Object { !(Test-Path -LiteralPath (Join-Path $newest.FullName $_) -PathType Leaf) }) { $newest.FullName }
    }
}

# Identifies the files something is generated from, so that it is only generated again when they change.
function Get-ReleaseInputsFingerprint([Parameter(Mandatory)][string]$Repository, [Parameter(Mandatory)][string[]]$Paths) {
    $lines = foreach ($path in $Paths) {
        foreach ($file in Get-ChildItem -LiteralPath (Join-Path $Repository $path) -Recurse -File | Sort-Object FullName) {
            [IO.Path]::GetRelativePath($Repository, $file.FullName).Replace('\', '/') + ':' + (Get-FileHash -LiteralPath $file.FullName).Hash
        }
    }
    return [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData([Text.Encoding]::UTF8.GetBytes(($lines -join "`n"))))
}

# A second tree for the Android build. Its bin/ and obj/ stay from one release to the next; anything deleted
# in the repository is deleted here too. Local settings and keys (.env) are not copied.
function Copy-AndroidSources([Parameter(Mandatory)][string]$Repository, [Parameter(Mandatory)][string]$Destination) {
    function Copy-Tree([string]$Folder, [string[]]$Exclude) {
        $source = Join-Path $Repository $Folder
        if (!(Test-Path -LiteralPath $source)) { throw "Falta $source para compilar Android." }
        $arguments = @($source, (Join-Path $Destination $Folder), '/MIR', '/NFL', '/NDL', '/NJH', '/NJS', '/NP', '/R:2', '/W:1', '/XF', '*.log', '.env')
        if ($Exclude) { $arguments += @('/XD') + $Exclude }
        & robocopy.exe @arguments | Out-Host
        if ($LASTEXITCODE -ge 8) { throw "No se pudieron copiar las fuentes de Android ($Folder, robocopy $LASTEXITCODE)." }
    }
    foreach ($folder in 'QuicNet.AndroidApp', 'QuicNet.Shared', 'QuicNet.Routing', 'QuicPunch', 'QuicPunch.NativeBuilder',
        'QuicPunch.AndroidProbe/native', 'QuicNet.MsQuicProbe.Shared', 'native/media', 'scripts') {
        Copy-Tree $folder @('bin', 'obj', 'node_modules')
    }
    # Prepared inputs that live under obj/. Without the native stamp (fresh clone) the Android build recreates it.
    Copy-Tree 'QuicNet.AndroidApp/obj/tor-runtime'
    if (Test-Path -LiteralPath (Join-Path $Repository 'QuicPunch/obj/native')) { Copy-Tree 'QuicPunch/obj/native' }
    Copy-Item -LiteralPath (Join-Path $Repository 'Release.props') -Destination $Destination -Force
}

# Sin esto, ARM64 falla a mitad de la compilación: el compilador cruzado, sus bibliotecas y el emulador que comprueba el ejecutable.
function Test-LinuxArm64Ready([Parameter(Mandatory)][string]$WslDistribution) {
    $probe = 'command -v aarch64-linux-gnu-g++ && command -v ld.lld && test -e /usr/lib/aarch64-linux-gnu/pkgconfig/gio-unix-2.0.pc && test -e /proc/sys/fs/binfmt_misc/qemu-aarch64'
    $null = & wsl.exe -d $WslDistribution --exec bash -c $probe
    return $LASTEXITCODE -eq 0
}

# Collects every problem at once instead of stopping at the first.
function Test-ReleasePrerequisites {
    param([string]$DotNetSdkVersion, [string]$LinuxDotNetSdkVersion, [string]$WslDistribution,
        [string]$CdnRoot, [switch]$AcceptAndroidSdkLicenses, [switch]$SkipLinux, [switch]$WithLinuxArm64)
    $problems = [Collections.Generic.List[string]]::new()
    $result = [ordered]@{ Sdk = $null; LinuxSdk = $null; Cdn = $null; Problems = $problems }
    try { $result.Cdn = Find-ReleaseCdn $CdnRoot } catch { $problems.Add($_.Exception.Message) }
    try { $result.Sdk = Select-DotNetSdk $DotNetSdkVersion @(& dotnet --list-sdks) 'Windows' } catch { $problems.Add($_.Exception.Message) }
    if (!$SkipLinux) { try {
        $installed = @(& wsl.exe -d $WslDistribution --exec dotnet --list-sdks)
        if ($LASTEXITCODE -ne 0) { throw "WSL ($WslDistribution) no pudo ejecutar dotnet." }
        $result.LinuxSdk = Select-DotNetSdk $LinuxDotNetSdkVersion $installed "WSL ($WslDistribution)"
    } catch { $problems.Add($_.Exception.Message) } }
    if ($WithLinuxArm64 -and !$SkipLinux -and !(Test-LinuxArm64Ready $WslDistribution)) {
        $problems.Add("WSL ($WslDistribution) no está preparado para Linux ARM64. Consulta «Preparar WSL para ARM64» en doc/deployment/auto-updates.md.")
    }
    foreach ($command in @('npm.cmd')) {
        if (!(Get-Command $command -ErrorAction SilentlyContinue)) { $problems.Add("Falta $command en el PATH.") }
    }
    $android = Join-Path ([IO.Path]::GetTempPath()) 'QuicPunch/release-dependencies'
    # Un JDK ausente o incompleto lo repone prepare-android-release.ps1; las licencias solo hacen falta sin SDK.
    if (!(Test-Path -LiteralPath (Join-Path $android 'android-sdk/build-tools')) -and !$AcceptAndroidSdkLicenses) {
        $problems.Add('Falta el SDK de Android. Para descargarlo añade -AcceptAndroidSdkLicenses.')
    }
    $drive = [IO.DriveInfo]::new([IO.Path]::GetPathRoot([IO.Path]::GetTempPath()))
    if ($drive.AvailableFreeSpace -lt 8GB) { $problems.Add("Quedan menos de 8 GB libres en $($drive.Name).") }
    return [pscustomobject]$result
}

Export-ModuleMember -Function Select-DotNetSdk, Find-ReleaseCdn, Test-LinuxArm64Ready, Test-ReleasePrerequisites,Get-MissingAndroidJdkFiles, Get-BrokenAndroidSdkFolders, Get-ReleaseInputsFingerprint, Copy-AndroidSources
