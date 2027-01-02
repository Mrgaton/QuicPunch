# Publicar desde cualquier copia del repositorio sin preparar nada a mano: trae a una copia de trabajo
# (git worktree) lo que git ignora y la publicación necesita, y da un camino corto a las rutas largas.

# La carpeta principal del repositorio, o $null si $Repository ya lo es.
function Get-MainCheckout([Parameter(Mandatory)][string]$Repository) {
    $own = git -C $Repository rev-parse --path-format=absolute --git-dir 2>$null
    $common = git -C $Repository rev-parse --path-format=absolute --git-common-dir 2>$null
    if (!$common -or $own -eq $common) { return $null }
    return [IO.Path]::GetFullPath((Split-Path $common -Parent))
}

# Bibliotecas nativas ya compiladas, Tor y la clave de registros. Solo lo que falte: lo propio no se pisa.
# De .env se copia únicamente la línea que usa la compilación.
function Copy-ReleaseLocalInputs([Parameter(Mandatory)][string]$Source, [Parameter(Mandatory)][string]$Repository) {
    $files = @(git -C $Source -c core.quotepath=off ls-files --others --ignored --exclude-standard -- `
            QuicPunch/runtimes QuicPunch.AndroidProbe/native QuicPunch/obj/native QuicNet.AndroidApp/obj/tor-runtime)
    foreach ($file in $files) {
        $destination = Join-Path $Repository $file
        if (Test-Path -LiteralPath $destination) { continue }
        [IO.Directory]::CreateDirectory((Split-Path $destination -Parent)) | Out-Null
        Copy-Item -LiteralPath (Join-Path $Source $file) -Destination $destination
        $file
    }
    $settings = Join-Path $Source '.env'
    $own = Join-Path $Repository '.env'
    if (!(Test-Path -LiteralPath $own) -and (Test-Path -LiteralPath $settings)) {
        $key = @(Get-Content -LiteralPath $settings | Where-Object { $_ -match '^CORE_LOGS_POST_KEY[ \t]*=' })
        if ($key) { Set-Content -LiteralPath $own -Value $key; '.env' }
    }
}

# CMake y MSBuild fallan al pasar de 260 caracteres, y dentro del repositorio llegan a añadir unos 180.
function Test-ReleasePathTooLong([Parameter(Mandatory)][string]$Repository) { return $Repository.Length -gt 80 }

# Un enlace corto en el perfil del usuario. WSL lo sigue; una unidad de subst, no.
function New-ShortReleasePath([Parameter(Mandatory)][string]$Repository, [string]$Parent = $env:USERPROFILE) {
    $hash = [Security.Cryptography.SHA256]::HashData([Text.Encoding]::UTF8.GetBytes($Repository.ToLowerInvariant()))
    $link = Join-Path $Parent ('.qp-' + [Convert]::ToHexString($hash, 0, 4).ToLowerInvariant())
    $item = Get-Item -LiteralPath $link -Force -ErrorAction SilentlyContinue
    if ($item) {
        if ([string]($item.Target | Select-Object -First 1) -ne $Repository) { throw "$link ya existe y no es un enlace a $Repository. Bórralo o muévelo." }
    } else { New-Item -ItemType Junction -Path $link -Target $Repository | Out-Null }
    # CMake recuerda la ruta con la que se configuró; la caché del puente nativo se regenera.
    $cache = Join-Path $Repository 'QuicPunch.NativeBuilder/obj/bridge'
    if (Test-Path -LiteralPath $cache) { Remove-Item -LiteralPath $cache -Recurse -Force }
    return $link
}

# Quita solo el enlace. Nunca borrar en recursivo: arrastraría el contenido del repositorio.
function Remove-ShortReleasePath([Parameter(Mandatory)][string]$Link) {
    $item = Get-Item -LiteralPath $Link -Force -ErrorAction SilentlyContinue
    if ($item -and ($item.Attributes -band [IO.FileAttributes]::ReparsePoint)) { [IO.Directory]::Delete($Link) }
}

Export-ModuleMember -Function Get-MainCheckout, Copy-ReleaseLocalInputs, Test-ReleasePathTooLong, New-ShortReleasePath, Remove-ShortReleasePath
