#!/usr/bin/env bash
# Rebuilds the Linux and Android copies of MsQuic and its bridge, and installs them in the repository.
# Run it inside Linux/WSL: scripts/build-native-wsl.sh [linux] [android]. Windows: dotnet run --project QuicPunch.NativeBuilder -c Release.
set -euo pipefail
repo="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")/.." && pwd)"
targets=("$@"); [[ $# -gt 0 ]] || targets=(linux android)
cache="${XDG_CACHE_HOME:-$HOME/.cache}/QuicNet"
# Build on the Linux filesystem: NTFS mounts are slow, and Windows may be using the same obj folders.
# Outside the home folder, because the libraries keep the path they were built in.
tree="$(mktemp -d /var/tmp/qp_nb-tree.XXXXXX)"
trap 'rm -rf -- "$tree"' EXIT
tar -C "$repo" --exclude=bin --exclude=obj -cf - \
  QuicPunch.slnx QuicPunch.NativeBuilder QuicPunch.AndroidProbe/native QuicPunch.AndroidProbe/build-native-android.sh QuicPunch/runtimes/android-arm64 | tar -C "$tree" -xf -
export DOTNET_CLI_TELEMETRY_OPTOUT=1 DOTNET_CLI_USE_MSBUILD_SERVER=0
for target in "${targets[@]}"; do
  case "$target" in
    linux)
      (cd "$tree" && dotnet run --project QuicPunch.NativeBuilder -c Release)
      cp "$tree/QuicPunch/runtimes/linux-x64/native/"{libmsquic.so,libqp_transport.so,native-provenance.json} "$repo/QuicPunch/runtimes/linux-x64/native/"
      ;;
    android)
      export ANDROID_NDK_HOME="${ANDROID_NDK_HOME:-$cache/android-ndk-r27c}"
      # CMake remembers the source path, and this tree has a new one every time.
      # From the tree: WSL starts in the caller's folder, and a global.json there would choose the .NET SDK.
      (cd "$tree" && MSQUIC_ANDROID_BUILD_DIR="$tree/android-build" bash "$tree/QuicPunch.AndroidProbe/build-native-android.sh")
      cp "$tree/QuicPunch/runtimes/android-arm64/native/libmsquic.so" "$repo/QuicPunch/runtimes/android-arm64/native/"
      cp "$tree/QuicPunch.AndroidProbe/native/arm64-v8a/"{libqp_probe.so,libqp_transport.so,native-provenance.json} "$repo/QuicPunch.AndroidProbe/native/arm64-v8a/"
      ;;
    *) echo "Unknown target: $target" >&2; exit 1 ;;
  esac
  echo "Installed $target."
done
