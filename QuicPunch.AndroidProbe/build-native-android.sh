#!/usr/bin/env bash
set -euo pipefail

# Run inside Linux/WSL with the .NET SDK and an Android NDK.
: "${ANDROID_NDK_HOME:?Set ANDROID_NDK_HOME to the Android NDK directory}"

script_dir="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd)"
repo_dir="$(cd -- "$script_dir/.." && pwd)"
abi="${1:-arm64-v8a}"
case "$abi" in
    arm64-v8a) triple=aarch64; rid=android-arm64; destination="$script_dir/native/$abi"; msquic_destination="$repo_dir/QuicPunch/runtimes/$rid/native" ;;
    x86_64)
        triple=x86_64
        rid=android-x64
        destination="$script_dir/bin/native/$abi"; msquic_destination="$destination"
        ;;
    *) echo "Unsupported Android ABI: $abi" >&2; exit 1 ;;
esac
toolchain="$ANDROID_NDK_HOME/build/cmake/android.toolchain.cmake"
clang="$ANDROID_NDK_HOME/toolchains/llvm/prebuilt/linux-x86_64/bin/$triple-linux-android29-clang"

if [[ ! -f "$toolchain" || ! -x "$clang" ]]; then
    echo "Android NDK toolchain was not found at $ANDROID_NDK_HOME" >&2
    exit 1
fi
builder="$repo_dir/QuicPunch.NativeBuilder"
if ! prepared=$(dotnet run --project "$builder" -c Release -- --prepare-source); then
    printf '%s\n' "$prepared" >&2
    exit 1
fi
msquic_source=$(sed -n 's/^MSQUIC_SOURCE=//p' <<< "$prepared")
opus_source=$(sed -n 's/^OPUS_SOURCE=//p' <<< "$prepared")
[[ -d "$msquic_source" && -d "$opus_source" ]] || { printf '%s\n' "$prepared" >&2; exit 1; }
ndk_version=$(sed -n 's/^Pkg.Revision = //p' "$ANDROID_NDK_HOME/source.properties" | tr -d '\r')
[[ -n "$ndk_version" ]] || { echo "Android NDK revision could not be read" >&2; exit 1; }
build_dir="${MSQUIC_ANDROID_BUILD_DIR:-$HOME/.cache/QuicNet/msquic-android}/${msquic_source##*/}/$ndk_version/$abi"
output_dir="$build_dir/bin"

cmake -S "$msquic_source" -B "$build_dir" -G Ninja \
    -DCMAKE_TOOLCHAIN_FILE="$toolchain" \
    -DANDROID_ABI="$abi" -DANDROID_PLATFORM=android-29 \
    -DCMAKE_BUILD_TYPE=Release -DQUIC_TLS_LIB=openssl \
    -DQUIC_BUILD_SHARED=ON -DQUIC_BUILD_TEST=OFF \
    -DQUIC_BUILD_TOOLS=OFF -DQUIC_BUILD_PERF=OFF \
    -DQUIC_OUTPUT_DIR="$output_dir" \
    '-DCMAKE_SHARED_LINKER_FLAGS=-Wl,-z,max-page-size=16384'

ANDROID_NDK_ROOT="$ANDROID_NDK_HOME" PATH="$ANDROID_NDK_HOME/toolchains/llvm/prebuilt/linux-x86_64/bin:$PATH" \
    cmake --build "$build_dir" --target msquic --parallel "${MSQUIC_ANDROID_JOBS:-4}"

opus_dir="$build_dir/${opus_source##*/}"
cmake -S "$opus_source" -B "$opus_dir" -G Ninja \
    -DCMAKE_TOOLCHAIN_FILE="$toolchain" \
    -DANDROID_ABI="$abi" -DANDROID_PLATFORM=android-29 \
    -DCMAKE_BUILD_TYPE=Release -DOPUS_DRED=ON -DCMAKE_POSITION_INDEPENDENT_CODE=ON
cmake --build "$opus_dir" --target opus --parallel "${MSQUIC_ANDROID_JOBS:-4}"

openssl_dir="$build_dir/_deps/opensslquic-build/openssl"
"$clang" -shared -fPIC -O2 '-Wl,-z,max-page-size=16384' \
    -I"$msquic_source/src/inc" -I"$openssl_dir/include" \
    -L"$output_dir" -L"$openssl_dir/lib" \
    -o "$build_dir/libqp_probe.so" "$script_dir/native/qp_probe.c" \
    -lmsquic -lcrypto -llog

install -D "$output_dir/libmsquic.so" "$msquic_destination/libmsquic.so"
install -D "$build_dir/libqp_probe.so" "$destination/libqp_probe.so"
"$clang" -shared -fPIC -O2 '-Wl,-z,max-page-size=16384' \
    -I"$msquic_source/src/inc" -I"$openssl_dir/include" \
    -L"$output_dir" -L"$openssl_dir/lib" \
    -I"$opus_source/include" -I"$opus_source/src" -I"$opus_source/celt" -I"$opus_dir" \
    -o "$build_dir/libqp_transport.so" "$script_dir/native/qp_transport.c" "$script_dir/native/qp_opus.c" \
    "$opus_dir/libopus.a" -Wl,--exclude-libs,libopus.a \
    -lmsquic -lcrypto -llog -lm
install -D "$build_dir/libqp_transport.so" "$destination/libqp_transport.so"
dotnet "$builder/bin/Release/net11.0/QuicPunch.NativeBuilder.dll" --record-android "$rid" "Android NDK $ndk_version"
echo "Android $abi MsQuic and certificate-pinned probe built."
