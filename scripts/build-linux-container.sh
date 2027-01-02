#!/usr/bin/env bash
# Compila lo nativo de Linux, x64 y ARM64, dentro del contenedor de scripts/linux-release.Dockerfile (Ubuntu 24.04).
# Uso: build-linux-container.sh <x64|arm64> [etapa...]     Etapas: native media ffmpeg (por defecto, las tres)
#   native  MsQuic y su puente   -> QuicPunch/runtimes/linux-<arquitectura>/native
#   media   Visor FFmpeg y captura de Wayland -> QuicNet.Shared/bin/native/linux-<arquitectura>
#   ffmpeg  FFmpeg estático que se publica aparte -> $QUICNET_LINUX_OUTPUT (.artifacts/linux-ffmpeg/linux-<arquitectura>)
#   run     Ejecuta lo que siga a «--» sobre una copia limpia del código, con la carpeta de salida en /output
# ARM64 se compila en cruzado; para comprobarlo hace falta qemu-user registrado en binfmt.
set -euo pipefail
repo="$(cd "$(dirname "$0")/.." && pwd)"
arch="${1:-}"; shift || true
case "$arch" in x64|arm64) ;; *) echo "Uso: $0 <x64|arm64> [native] [media] [ffmpeg] | run -- orden..." >&2; exit 2;; esac
rid="linux-$arch"
stages=(); command=()
while (($#)); do
    case "$1" in
        native|media|ffmpeg|run) stages+=("$1"); shift;;
        --) shift; command=("$@"); break;;
        *) echo "Etapa desconocida: $1" >&2; exit 2;;
    esac
done
((${#stages[@]})) || stages=(native media ffmpeg)

# Las bibliotecas guardan la ruta en la que se compilaron. Dentro del contenedor todo cuelga de /work, así que
# no aparece ninguna carpeta del usuario; fuera, la caché va aparte de la que usa el compilador del equipo.
cache="${QUICNET_LINUX_CACHE:-/var/tmp/quicnet-linux-release}"
output="${QUICNET_LINUX_OUTPUT:-$repo/.artifacts/linux-ffmpeg/$rid}"
dotnet="${DOTNET_ROOT:-$HOME/.dotnet}"
jobs="${QUICNET_JOBS:-$(($(nproc) / 2 > 0 ? $(nproc) / 2 : 1))}"
image="${QUICNET_LINUX_IMAGE:-quicnet-linux-release}"
[[ -x "$dotnet/dotnet" ]] || { echo "No hay SDK de .NET en $dotnet; indica DOTNET_ROOT." >&2; exit 1; }
[[ -x "$dotnet/tools/pwsh" ]] || { echo "Falta PowerShell: dotnet tool install --global PowerShell" >&2; exit 1; }
[[ ! -L "$cache" ]] || { echo "$cache es un enlace; bórralo o indica QUICNET_LINUX_CACHE." >&2; exit 1; }
if [[ "$arch" == arm64 && "$(uname -m)" != aarch64 && ! -e /proc/sys/fs/binfmt_misc/qemu-aarch64 ]]; then
    echo "Falta qemu-user para ARM64 en binfmt (paquetes qemu-user-static y qemu-user-static-binfmt)." >&2; exit 1
fi
mkdir -p -m 700 "$cache"
[[ -O "$cache" ]] || { echo "$cache pertenece a otro usuario." >&2; exit 1; }
mkdir -p "$output"

podman build --quiet --tag "$image" --file "$repo/scripts/linux-release.Dockerfile" "$repo/scripts" >/dev/null

# Copia limpia en cada ejecución: ni bin/obj del equipo, con sus rutas, ni archivos ya borrados.
run="$(mktemp -d "$cache/run.XXXXXX")"
trap 'podman unshare rm -rf -- "$run"' EXIT
mkdir -p "$run/source"
tar -C "$repo" --exclude=bin --exclude=obj --exclude='.codex-*' --exclude=node_modules --exclude='*.pdb' --exclude='*.dbg' -cf - \
    QuicNet QuicNet.Shared QuicNet.Routing QuicPunch QuicPunch.Vpn QuicPunch.NativeBuilder QuicPunch.AndroidProbe/native \
    QuicNet.ReleaseTools native/media Release.props QuicPunch.slnx global.json scripts | tar -C "$run/source" -xf -
# bin está excluido, pero las bibliotecas de vídeo ya compiladas viven ahí.
if [[ -d "$repo/QuicNet.Shared/bin/native/$rid" ]]; then
    mkdir -p "$run/source/QuicNet.Shared/bin/native"
    cp -a "$repo/QuicNet.Shared/bin/native/$rid" "$run/source/QuicNet.Shared/bin/native/"
fi

# La clave de los registros se lee del .env del repositorio. Solo se monta, de lectura: ni se copia ni se muestra.
log_key=()
if [[ -f "$repo/.env" ]]; then
    log_key=(--volume "$repo/.env:/work/core-logs.env:ro" --env CoreLogsEnvFile=/work/core-logs.env)
fi

# El kernel ya ejecuta ARM64 dentro del contenedor, pero la comprobación de la distribución busca su registro ahí.
binfmt=()
if [[ -e /proc/sys/fs/binfmt_misc/qemu-aarch64 ]]; then
    binfmt=(--volume /proc/sys/fs/binfmt_misc:/proc/sys/fs/binfmt_misc:ro)
fi

# Con podman sin privilegios, el root del contenedor es el usuario: los archivos quedan a su nombre.
# La orden no es el proceso 1 del contenedor: «dotnet run» se quedaba esperando para siempre al terminar si lo era.
inside() {
    podman run --rm --network=host --security-opt label=disable \
        --volume "$cache:/work/cache" --volume "$run/source:/work/source" --volume "$dotnet:/work/dotnet:ro" \
        --volume "$output:/output" "${log_key[@]}" "${binfmt[@]}" --workdir /work/source \
        --env HOME=/work/cache/home --env DOTNET_ROOT=/work/dotnet --env DOTNET_CLI_HOME=/work/cache/home \
        --env PATH=/work/dotnet:/work/dotnet/tools:/usr/local/sbin:/usr/local/bin:/usr/sbin:/usr/bin:/sbin:/bin \
        --env DOTNET_CLI_TELEMETRY_OPTOUT=1 --env DOTNET_NOLOGO=1 --env POWERSHELL_TELEMETRY_OPTOUT=1 --env DOTNET_CLI_USE_MSBUILD_SERVER=0 \
        --env NUGET_PACKAGES=/work/cache/nuget --env QUICNET_NATIVE_BUILD_CACHE=/work/cache/native \
        --env QUICNET_MEDIA_CACHE=/work/cache/media --env QUICNET_MEDIA_JOBS="$jobs" --env QUICNET_ARCH="$arch" \
        --env CMAKE_BUILD_PARALLEL_LEVEL="$jobs" --cpus "$jobs" "$image" bash -c '"$@"; exit $?' bash "$@"
}
mkdir -p "$cache/home" "$cache/nuget" "$cache/native" "$cache/media"
# El compilador comprueba el hash fijado de Opus: se puede aprovechar el archivo que ya bajó el del equipo.
for archive in /var/tmp/qp_nb/opus-*.tar.gz; do
    if [[ -f "$archive" && ! -e "$cache/native/${archive##*/}" ]]; then cp -- "$archive" "$cache/native/"; fi
done

# Sustituye cada archivo de una vez: una copia interrumpida no debe parecer una biblioteca válida.
install_files() {
    local from="$1" to="$2" file name
    mkdir -p "$to"
    for file in "$from"/*; do
        name="$(basename "$file")"
        cp -- "$file" "$to/.$name.tmp"
        mv -f -- "$to/.$name.tmp" "$to/$name"
    done
}

for stage in "${stages[@]}"; do
    echo "== $rid: $stage"
    case "$stage" in
        native)
            rm -rf -- "$run/source/QuicPunch/runtimes/$rid"
            inside dotnet run --project QuicPunch.NativeBuilder -c Release -- --rid "$rid"
            install_files "$run/source/QuicPunch/runtimes/$rid/native" "$repo/QuicPunch/runtimes/$rid/native"
            ;;
        media)
            inside bash scripts/build-native-media.sh "$rid"
            install_files "$run/source/QuicNet.Shared/bin/native/$rid" "$repo/QuicNet.Shared/bin/native/$rid"
            ;;
        ffmpeg) inside bash scripts/build-linux-ffmpeg.sh /output "$arch"; echo "FFmpeg en $output";;
        run) ((${#command[@]})) || { echo "Falta la orden: run -- orden..." >&2; exit 2; }; inside "${command[@]}";;
    esac
done
