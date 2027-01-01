#!/usr/bin/env bash
set -euo pipefail
repo="$(cd "$(dirname "$0")/.." && pwd)"
cache="${QUICNET_MEDIA_CACHE:-$HOME/.cache/nettt-media}"
destination="${1:?Indica la carpeta de publicación Linux}"
destination="$(realpath -m "$destination")"
arch="${2:-x64}"
jobs="${QUICNET_MEDIA_JOBS:-8}"
ffmpeg=1041abdc962f4cc4f394aa8de9dc5236c0c3b9e7
x264=31e19f92f00c7003fa115047ce50978bc98c3a0d
mkdir -p "$cache" "$destination"

checkout() {
    local name="$1" url="$2" commit="$3"
    if [[ ! -d "$cache/$name/.git" ]]; then git init -q "$cache/$name"; fi
    if ! git -C "$cache/$name" cat-file -e "$commit^{commit}" 2>/dev/null; then
        git -C "$cache/$name" fetch --depth=1 "$url" "$commit"
    fi
    git -C "$cache/$name" checkout -q --detach "$commit"
}

checkout portable-ffmpeg https://github.com/FFmpeg/FFmpeg.git "$ffmpeg"
checkout portable-x264 https://github.com/mirror/x264.git "$x264"
build="$cache/linux-ffmpeg-static-$arch-$ffmpeg-$x264"
x264_target=(); ffmpeg_target=()
case "$arch" in
x64) ;;
arm64)
    if [[ "$(uname -m)" != aarch64 ]]; then
        # Compilación cruzada con los paquetes arm64 de scripts/linux-release.Dockerfile.
        triplet=aarch64-linux-gnu
        x264_target=(--host="$triplet" --cross-prefix="$triplet-")
        ffmpeg_target=(--enable-cross-compile --target-os=linux --arch=aarch64 --cross-prefix="$triplet-" --pkg-config=pkg-config)
        export PKG_CONFIG_LIBDIR="/usr/lib/$triplet/pkgconfig:/usr/share/pkgconfig"
    fi
    ;;
*) echo "Arquitectura desconocida: $arch" >&2; exit 1;;
esac
prefix="$build/install"
mkdir -p "$build/x264" "$build/ffmpeg"
cd "$build/x264"
if [[ ! -f "$prefix/lib/pkgconfig/x264.pc" || ! -f "$prefix/lib/libx264.a" ]]; then
    "$cache/portable-x264/configure" --prefix="$prefix" "${x264_target[@]}" --enable-static --enable-pic --disable-cli --disable-opencl
    make -j"$jobs"
    make install
fi

cd "$build/ffmpeg"
export PKG_CONFIG_PATH="$prefix/lib/pkgconfig${PKG_CONFIG_PATH:+:$PKG_CONFIG_PATH}"
"$cache/portable-ffmpeg/configure" "${ffmpeg_target[@]}" --disable-autodetect --disable-debug --disable-doc --disable-network \
    --disable-ffplay --disable-ffprobe --disable-everything --enable-gpl --enable-libx264 \
    --enable-libxcb --enable-libxcb-shm --enable-libxcb-xfixes \
    --enable-avdevice --enable-indev=xcbgrab,lavfi,v4l2 --enable-decoder=rawvideo,wrapped_avframe,mjpeg,h264 \
    --enable-demuxer=rawvideo,yuv4mpegpipe --enable-encoder=libx264,mjpeg,wrapped_avframe \
    --enable-muxer=matroska,ivf,image2pipe,null --enable-protocol=pipe \
    --enable-filter=testsrc2,scale,format,fps,setsar,trim \
    --pkg-config-flags=--static --extra-ldexeflags=-static
make -j"$jobs" ffmpeg
install -m 0755 ffmpeg "$destination/QuicNet-ffmpeg-linux-$arch.bin"
ffmpeg_bin="$destination/QuicNet-ffmpeg-linux-$arch.bin"
# The bundled program must run on a system without FFmpeg, XCB or a matching glibc.
if readelf -d "$ffmpeg_bin" | grep -q NEEDED; then echo "FFmpeg no debe depender de bibliotecas del sistema." >&2; exit 1; fi
"$ffmpeg_bin" -hide_banner -devices | awk '$2 == "x11grab" { screen = 1 } $2 ~ /v4l2/ { camera = 1 } END { exit !(screen && camera) }'
"$ffmpeg_bin" -v error -nostdin -f lavfi -i testsrc2=size=320x180:rate=30 -frames:v 2 \
    -an -c:v libx264 -pix_fmt yuv420p -profile:v high -preset ultrafast -tune zerolatency \
    -f matroska pipe:1 > "$build/h264.mkv"
test -s "$build/h264.mkv"
"$ffmpeg_bin" -v error -nostdin -f lavfi -i testsrc2=size=320x180:rate=30 -frames:v 1 \
    -c:v mjpeg -f image2pipe pipe:1 > "$build/preview.jpg"
test -s "$build/preview.jpg"

sources="$(mktemp -d "$build/source.XXXXXXXX")"
trap 'rm -r -- "$sources"' EXIT
git -C "$cache/portable-ffmpeg" archive --format=tar --prefix=ffmpeg/ HEAD > "$sources/ffmpeg.tar"
git -C "$cache/portable-x264" archive --format=tar --prefix=x264/ HEAD > "$sources/x264.tar"
cp "$cache/portable-ffmpeg/COPYING.GPLv2" "$sources/FFmpeg-GPLv2.txt"
cp "$cache/portable-x264/COPYING" "$sources/x264-COPYING.txt"
cp "$repo/scripts/build-linux-ffmpeg.sh" "$sources/"
cat > "$sources/README.txt" <<EOF
Corresponding sources for the standalone QuicNet-ffmpeg-linux-$arch.bin program.
FFmpeg with libx264 is distributed under GNU GPL version 2 or later.
The two upstream archives and build-linux-ffmpeg.sh contain the exact source
revisions, configuration and commands used for this separately executed binary.
The program is statically linked. Build on Linux with GCC, GNU make, nasm (x86_64),
pkg-config, and the glibc, XCB, XCB SHM, XCB XFixes, Xau and Xdmcp
development packages, which include their static libraries. The first argument of the
script is the output folder and the second the architecture, x64 or arm64; arm64 is
also cross-compiled from x86_64 with the aarch64-linux-gnu toolchain.
EOF
tar -czf "$destination/ffmpeg-linux-source.tar.gz" -C "$sources" .
