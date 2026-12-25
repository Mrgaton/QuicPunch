#!/usr/bin/env bash
set -euo pipefail
repo="$1"; version="$2"; build="$3"; channel="$4"; output="$5"; sdk_version="${6:-11.0.100}"
cache="${XDG_CACHE_HOME:-$HOME/.cache}/QuicNet"
work="$cache/release-builds/$version-$build-$channel"
mkdir -p "$work" "$output"
# Keep source fresh for each publish. Reusing an extracted tree also reuses deleted files.
run="$(mktemp -d "$work/build.XXXXXX")"
trap 'rm -rf -- "$run"' EXIT
mkdir -p "$run/source"
# Build on the Linux filesystem: NTFS/network mounts are slow for compiler trees.
tar -C "$repo" --exclude=bin --exclude=obj --exclude='.codex-*' --exclude=.git --exclude=.artifacts --exclude=node_modules --exclude='*.pdb' --exclude='*.dbg' -cf - \
  QuicNet QuicNet.Shared QuicNet.Geolocation QuicNet.Routing QuicPunch QuicPunch.Vpn QuicPunch.NativeBuilder QuicPunch.AndroidProbe/native QuicNet.ReleaseTools native/media Release.props QuicPunch.slnx scripts | tar -C "$run/source" -xf -
# The publisher waits for this before changing files in the repository.
touch "$output/.sources-copied"
export QUICNET_NATIVE_BUILD_CACHE="$cache/native-builder"
export DOTNET_CLI_TELEMETRY_OPTOUT=1
export DOTNET_CLI_USE_MSBUILD_SERVER=0
export CoreLogsEnvFile="$repo/.env"
skip_tests=()
if [[ "${7:-false}" == true ]]; then skip_tests=(-SkipTests); fi
pwsh -NoProfile -File "$run/source/scripts/build-desktop-release.ps1" -Platform linux-x64 -Version "$version" -Build "$build" -Channel "$channel" -OutputDirectory "$run/output" -DotNetSdkVersion "$sdk_version" "${skip_tests[@]}"
cp "$run/output/QuicNet" "$run/output/build-info.json" "$run/output/QuicNet-ffmpeg-linux-x64.bin" "$run/output/ffmpeg-linux-source.tar.gz" "$output/"
