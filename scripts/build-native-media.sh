#!/usr/bin/env bash
set -euo pipefail
# Run in Linux/WSL. All downloads/builds are reproducible caches, never secrets.
repo="$(cd "$(dirname "$0")/.." && pwd)"
cache="${QUICNET_MEDIA_CACHE:-$HOME/.cache/nettt-media}"
platform="${1:-android-arm64}"
ffmpeg_commit=1041abdc962f4cc4f394aa8de9dc5236c0c3b9e7
dav1d_commit=42b2b24fb8819f1ed3643aa9cf2a62f03868e3aa
pipewire_commit=a2287be601710eea0d073261223ec34b92384c8a
mkdir -p "$cache"
checkout() {
    local url="$1" name="$2" tag="$3" commit="$4"
    if [[ ! -d "$cache/$name/.git" ]]; then git clone --depth 1 --branch "$tag" "$url" "$cache/$name"; fi
    [[ "$(git -C "$cache/$name" rev-parse HEAD)" == "$commit" ]] || { echo "Unexpected $name commit"; exit 1; }
}
checkout https://github.com/FFmpeg/FFmpeg.git ffmpeg n8.1.3 "$ffmpeg_commit"
checkout https://code.videolan.org/videolan/dav1d.git dav1d 1.5.1 "$dav1d_commit"
if [[ "$platform" == sources || "$platform" == win-x64 ]]; then
    checkout https://github.com/FFmpeg/nv-codec-headers.git nv-codec-headers n12.2.72.0 c69278340ab1d5559c7d7bf0edf615dc33ddbba7
fi
if [[ "$platform" == sources || "$platform" == linux-* ]]; then
    # Only the headers are used: the Wayland helper loads the desktop's own libpipewire.
    checkout https://gitlab.freedesktop.org/pipewire/pipewire.git pipewire 1.0.5 "$pipewire_commit"
fi
if [[ "$platform" == sources ]]; then exit 0; fi
python3 "$repo/native/media/patch_ffmpeg.py" "$cache/ffmpeg"
prefix="$cache/$platform/install"
build="$cache/$platform"
mkdir -p "$prefix" "$build"
common=(--prefix="$prefix" --pkg-config=pkg-config --disable-programs --disable-doc --disable-debug --disable-autodetect --disable-everything --enable-avcodec --enable-avutil --enable-swscale --disable-avformat --disable-avfilter --disable-avdevice --disable-swresample --enable-decoder=h264,hevc,vp9,libdav1d --enable-parser=h264,hevc,vp9,av1 --enable-bsf=h264_mp4toannexb,hevc_mp4toannexb,extract_extradata,av1_metadata --enable-libdav1d --enable-shared --disable-static --enable-pic --extra-cflags="-I$prefix/include" --extra-ldflags="-L$prefix/lib")
case "$platform" in
linux-x64|linux-arm64)
    system=linux; cpu=x86_64; cross=""
    if [[ "$platform" == linux-arm64 ]]; then cpu=aarch64; fi
    ffextra=(--enable-decoder=av1)
    if [[ "$platform" == linux-arm64 && "$(uname -m)" != aarch64 ]]; then
        # Cross build from x64, with the arm64 development packages of scripts/linux-release.Dockerfile.
        cross=aarch64-linux-gnu-
        ffextra+=(--target-os=linux --arch="$cpu" --enable-cross-compile --cross-prefix="$cross")
        system_pkgconfig="/usr/lib/${cross%-}/pkgconfig:/usr/share/pkgconfig"
    fi
    cc="${cross}gcc"; cxx="${cross}g++"; ar="${cross}ar"; strip="${cross}strip"
    destination="$repo/QuicNet.Shared/bin/native/$platform"
    ;;
android-arm64|android-x64)
    ndk="${ANDROID_NDK_HOME:-/opt/android/android-ndk-r27c}"
    toolchain="$ndk/toolchains/llvm/prebuilt/linux-x86_64/bin"
    export PATH="$toolchain:$PATH"
    if [[ "$platform" == android-x64 ]]; then
        cpu=x86_64; abi=x86_64
    else
        cpu=aarch64; abi=arm64-v8a
    fi
    cc="$cpu-linux-android29-clang"; cxx="$cpu-linux-android29-clang++"
    ar=llvm-ar; strip=llvm-strip
    system=android
    ffextra=(--target-os=android --arch="$cpu" --enable-cross-compile --cc="$cc" --cxx="$cxx" --ar="$ar" --ranlib=llvm-ranlib --strip="$strip" --enable-jni --enable-mediacodec --enable-decoder=h264_mediacodec,hevc_mediacodec,vp9_mediacodec,av1_mediacodec --enable-encoder=h264_mediacodec,hevc_mediacodec,av1_mediacodec --extra-ldflags="-L$prefix/lib -Wl,-z,max-page-size=16384")
    destination="$repo/QuicPunch.AndroidProbe/native/$abi"
    if [[ "$platform" == android-x64 ]]; then destination="$repo/QuicPunch.AndroidProbe/bin/native/$abi"; fi
    ;;
win-x64)
    make -C "$cache/nv-codec-headers" install PREFIX="$prefix" LIBDIR=lib
    cc=x86_64-w64-mingw32-gcc-posix; cxx=x86_64-w64-mingw32-g++-posix
    ar=x86_64-w64-mingw32-ar; strip=x86_64-w64-mingw32-strip
    system=windows; cpu=x86_64
    ffextra=(--target-os=mingw32 --arch=x86_64 --enable-cross-compile --cross-prefix=x86_64-w64-mingw32- --cc="$cc" --cxx="$cxx" --enable-d3d11va --enable-dxva2 --enable-hwaccel=h264_d3d11va,h264_d3d11va2,hevc_d3d11va,hevc_d3d11va2,vp9_d3d11va,vp9_d3d11va2,av1_d3d11va,av1_d3d11va2 --enable-decoder=av1 --extra-ldflags="-L$prefix/lib -static-libgcc")
    ffextra+=(--enable-ffnvcodec --enable-nvenc --enable-encoder=h264_nvenc,hevc_nvenc --enable-mediafoundation --enable-encoder=h264_mf,hevc_mf --enable-avfilter --enable-filter=ddagrab)
    destination="$repo/QuicNet.Shared/runtimes/win-x64/native"
    ;;
*) echo "Unsupported platform: $platform"; exit 1;;
esac
destination="${QUICNET_MEDIA_OUTPUT:-$destination}"
cat > "$build/cross.ini" <<EOF
[binaries]
c = '$cc'
cpp = '$cxx'
ar = '$ar'
strip = '$strip'
pkgconfig = 'pkg-config'
[host_machine]
system = '$system'
cpu_family = '$cpu'
cpu = '$cpu'
endian = 'little'
EOF
if [[ ! -f "$prefix/lib/pkgconfig/dav1d.pc" ]]; then
    meson setup "$build/dav1d" "$cache/dav1d" --cross-file "$build/cross.ini" --prefix "$prefix" --libdir lib --default-library static --buildtype release -Denable_tools=false -Denable_tests=false -Dtestdata_tests=false
    ninja -C "$build/dav1d" install
fi
mkdir -p "$build/ffmpeg"
cd "$build/ffmpeg"
if [[ "${2:-}" != --bridge-only ]]; then
    PKG_CONFIG_LIBDIR="$prefix/lib/pkgconfig" "$cache/ffmpeg/configure" "${common[@]}" "${ffextra[@]}"
    make -j"${QUICNET_MEDIA_JOBS:-8}"
    make install
fi
mkdir -p "$destination"
if [[ "$platform" == linux-* ]]; then
    "$cxx" -std=c++17 -O2 -fPIC -shared -pthread -I"$prefix/include" "$repo/native/media/nettt_media.cpp" \
        -L"$prefix/lib" -lavcodec -lavutil -lswscale -lX11 -lXext -Wl,-rpath,'$ORIGIN' -o "$destination/libnettt_media.so"
    for library in libavcodec.so.62 libavutil.so.60 libswscale.so.9; do
        cp -L "$prefix/lib/$library" "$destination/$library"
    done
    if [[ -n "${system_pkgconfig:-}" ]]; then export PKG_CONFIG_LIBDIR="$system_pkgconfig"; fi
    portal_config="$(pkg-config --cflags --libs gio-unix-2.0)"
    read -r -a portal_flags <<< "$portal_config"
    mkdir -p "$build/pipewire/pipewire"
    sed -e 's/@PIPEWIRE_VERSION_MAJOR@/1/; s/@PIPEWIRE_VERSION_MINOR@/0/; s/@PIPEWIRE_VERSION_MICRO@/5/; s/@PIPEWIRE_API_VERSION@/0.3/' \
        "$cache/pipewire/src/pipewire/version.h.in" > "$build/pipewire/pipewire/version.h"
    "$cc" -std=gnu11 -O3 "$repo/native/media/linux_screencast.c" -isystem "$build/pipewire" -isystem "$cache/pipewire/src" \
        -isystem "$cache/pipewire/spa/include" "${portal_flags[@]}" -ldl -o "$destination/quicnet-screencast"
    "$destination/quicnet-screencast" --version
    "$cc" -O2 -fPIC -shared -Wl,-soname,libnuma.so.1 -Wl,--version-script="$repo/native/media/libnuma_stub.map" \
        "$repo/native/media/libnuma_stub.c" -o "$destination/libnuma.so.1"
elif [[ "$platform" == win-x64 ]]; then
    "$cxx" -std=c++17 -O2 -shared -static-libgcc -static-libstdc++ -I"$prefix/include" "$repo/native/media/nettt_media.cpp" "$repo/native/media/windows_screen_encoder.cpp" -L"$prefix/lib" -lavfilter -lavcodec -lavutil -lswscale -ld3d11 -ldxgi -luser32 -o "$destination/nettt_media.dll"
    cp "$prefix/bin/"*.dll "$destination/"
    # libgcc is statically linked; POSIX toolchain's synchronization runtime is explicit.
    winpthread="$("$cc" -print-file-name=libwinpthread-1.dll)"
    cp "$winpthread" "$destination/"
else
    "$cxx" -std=c++17 -O2 -fPIC -shared -static-libstdc++ -I"$prefix/include" "$repo/native/media/nettt_media.cpp" -L"$prefix/lib" -lavcodec -lavutil -lswscale -landroid -llog -lEGL -lGLESv2 -Wl,-z,max-page-size=16384 -Wl,-rpath,'$ORIGIN' -o "$destination/libnettt_media.so"
    cp -L "$prefix/lib/"*.so "$destination/"
fi
echo "Native FFmpeg media built for $platform"
