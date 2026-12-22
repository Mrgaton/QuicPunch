#!/usr/bin/env bash
set -euo pipefail
repo="$(cd "$(dirname "$0")/.." && pwd)"
cache="${QUICNET_MEDIA_CACHE:-$HOME/.cache/nettt-media}"
destination="${1:?Indica la carpeta de publicación Linux}"
destination="$(realpath -m "$destination")"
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
build="$cache/linux-ffmpeg-static-$ffmpeg-$x264"
prefix="$build/install"
mkdir -p "$build/x264" "$build/ffmpeg"
cd "$build/x264"
if [[ ! -f "$prefix/lib/pkgconfig/x264.pc" || ! -f "$prefix/lib/libx264.a" ]]; then
    "$cache/portable-x264/configure" --prefix="$prefix" --enable-static --enable-pic --disable-cli --disable-opencl
    make -j"$jobs"
    make install
fi

cd "$build/ffmpeg"
export PKG_CONFIG_PATH="$prefix/lib/pkgconfig${PKG_CONFIG_PATH:+:$PKG_CONFIG_PATH}"
"$cache/portable-ffmpeg/configure" --disable-autodetect --disable-debug --disable-doc --disable-network \
    --disable-ffplay --disable-ffprobe --disable-everything --enable-gpl --enable-libx264 \
    --enable-libxcb --enable-libxcb-shm --enable-libxcb-xfixes \
    --enable-avdevice --enable-indev=xcbgrab,lavfi --enable-decoder=rawvideo,wrapped_avframe \
    --enable-demuxer=rawvideo,yuv4mpegpipe --enable-encoder=libx264,mjpeg,wrapped_avframe \
    --enable-muxer=matroska,ivf,image2pipe,null --enable-protocol=pipe \
    --enable-filter=testsrc2,scale,format,fps,setsar,trim \
    --pkg-config-flags=--static --extra-ldexeflags=-static
make -j"$jobs" ffmpeg
install -m 0755 ffmpeg "$destination/QuicNet-ffmpeg-linux-x64.bin"
ffmpeg_bin="$destination/QuicNet-ffmpeg-linux-x64.bin"
# The bundled program must run on a system without FFmpeg, XCB or a matching glibc.
if readelf -d "$ffmpeg_bin" | grep -q NEEDED; then echo "FFmpeg no debe depender de bibliotecas del sistema." >&2; exit 1; fi
"$ffmpeg_bin" -hide_banner -devices | awk '$2 == "x11grab" { enabled = 1 } END { exit !enabled }'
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
cat > "$sources/README.txt" <<'EOF'
Corresponding sources for the standalone QuicNet-ffmpeg-linux-x64.bin program.
FFmpeg with libx264 is distributed under GNU GPL version 2 or later.
The two upstream archives and build-linux-ffmpeg.sh contain the exact source
revisions, configuration and commands used for this separately executed binary.
The program is statically linked. Build on Linux x86_64 with GCC, GNU make,
nasm, pkg-config, and the glibc, XCB, XCB SHM, XCB XFixes, Xau and Xdmcp
development packages, which include their static libraries.
EOF
tar -czf "$destination/ffmpeg-linux-source.tar.gz" -C "$sources" .
