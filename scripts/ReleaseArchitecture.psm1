# Nombres de los paquetes de cada plataforma, en un solo sitio, y comprobación de su arquitectura.
# Comprueba para qué arquitectura es un programa o biblioteca de Linux leyendo su cabecera ELF. x64 y ARM64
# comparten nombres y extensiones, así que un paquete equivocado no fallaría hasta abrirlo en el equipo de destino.

# Archivo con el que se publica cada plataforma: QuicNet-<plataforma>.<extensión>.
function Get-ReleaseFileName([Parameter(Mandatory)][string]$Platform) {
    $extension = switch -CaseSensitive ($Platform) {
        'win-x64' { 'exe' } 'android-arm64' { 'apk' }
        { $_ -cin 'linux-x64', 'linux-arm64', 'ffmpeg-linux-x64', 'ffmpeg-linux-arm64' } { 'bin' }
        default { throw "Plataforma desconocida: $Platform" }
    }
    return "QuicNet-$Platform.$extension"
}

# Los dos FFmpeg comparten carpeta en el CDN. El de x64 conserva el nombre de las versiones anteriores.
function Get-FfmpegSourceName([Parameter(Mandatory)][string]$Platform) {
    return $Platform -ceq 'linux-x64' ? 'ffmpeg-linux-source.tar.gz' : "ffmpeg-$Platform-source.tar.gz"
}

# Carpeta de la compilación de escritorio dentro de la de su versión.
function Get-ReleaseFolder([Parameter(Mandatory)][string]$Platform) {
    switch ($Platform) { 'win-x64' { 'desktop' } 'linux-x64' { 'linux' } default { $Platform } }
}

# Devuelve linux-x64, linux-arm64 o nada si no es un ELF de 64 bits de esas arquitecturas.
function Get-LinuxArchitecture([Parameter(Mandatory)][string]$Path) {
    $header = [byte[]]::new(20)
    $file = [IO.File]::OpenRead($Path)
    try { if ($file.ReadAtLeast($header, 20, $false) -lt 20) { return } } finally { $file.Dispose() }
    # 0x7F ELF, 64 bits, little-endian; e_machine está en el byte 18.
    if ([Convert]::ToHexString($header, 0, 6) -ne '7F454C460201') { return }
    switch ([BitConverter]::ToUInt16($header, 18)) { 0x3E { 'linux-x64' } 0xB7 { 'linux-arm64' } }
}

function Assert-LinuxArchitecture([Parameter(Mandatory)][string]$Path, [Parameter(Mandatory)][string]$Platform) {
    $actual = Get-LinuxArchitecture $Path
    if ($actual -cne $Platform) { throw "$(Split-Path $Path -Leaf) debería ser $Platform y es $(if ($actual) { $actual } else { 'otra cosa' })." }
}

# Si este equipo puede ejecutar los programas de esa plataforma, de forma nativa o con qemu-user registrado en binfmt.
function Test-RunsHere([Parameter(Mandatory)][string]$Platform) {
    if ($Platform -eq 'win-x64' -or !$IsLinux) { return ($Platform -eq 'win-x64') -eq $IsWindows }
    $native = "linux-$([Runtime.InteropServices.RuntimeInformation]::OSArchitecture.ToString().ToLowerInvariant())"
    return $Platform -eq $native -or ($Platform -eq 'linux-arm64' -and (Test-Path -LiteralPath '/proc/sys/fs/binfmt_misc/qemu-aarch64'))
}

Export-ModuleMember -Function Get-ReleaseFileName, Get-FfmpegSourceName, Get-ReleaseFolder, Get-LinuxArchitecture, Assert-LinuxArchitecture, Test-RunsHere
