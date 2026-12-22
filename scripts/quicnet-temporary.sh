#!/bin/sh
set -eu

if [ "$#" -ne 2 ]; then
    printf 'Usage: %s HTTPS_RELEASE_URL SHA256\n' "$0" >&2
    exit 2
fi
case "$1" in
    https://*) ;;
    *) printf 'Provide an HTTPS release URL.\n' >&2; exit 2 ;;
esac
case "$2" in
    *[!0-9a-fA-F]*) printf 'Provide a trusted SHA-256.\n' >&2; exit 2 ;;
esac
if [ "${#2}" -ne 64 ]; then
    printf 'Provide a trusted SHA-256.\n' >&2
    exit 2
fi

# The download must run from here, so skip temporary folders mounted with noexec.
directory=
trap 'if [ -n "$directory" ]; then rm -rf -- "$directory"; fi' EXIT
for root in "${TMPDIR:-/tmp}" /dev/shm "${XDG_RUNTIME_DIR:-/var/tmp}" /var/tmp; do
    directory=$(mktemp -d "$root/QuicNet-download-XXXXXXXX" 2>/dev/null) || { directory=; continue; }
    printf '#!/bin/sh\n' > "$directory/probe"
    chmod u+x "$directory/probe"
    if "$directory/probe" 2>/dev/null; then rm -- "$directory/probe"; break; fi
    rm -rf -- "$directory"
    directory=
done
if [ -z "$directory" ]; then
    printf 'No temporary folder allows running programs.\n' >&2
    exit 1
fi
stop_session() {
    if [ -n "${session_pid:-}" ]; then
        kill -TERM "$session_pid" 2>/dev/null || :
        wait "$session_pid" || :
    fi
    exit "$1"
}
trap 'stop_session 130' INT
trap 'stop_session 143' TERM
trap 'stop_session 129' HUP
binary="$directory/QuicNet"
# Releases are published compressed; the SHA-256 is always the one of the program itself.
download="$binary"
case "$1" in
    *.zst)
        command -v zstd >/dev/null 2>&1 || { printf 'Install zstd to open a compressed release.\n' >&2; exit 1; }
        download="$binary.zst" ;;
esac

if command -v wget >/dev/null 2>&1; then
    wget --https-only -O "$download" -- "$1"
elif command -v python3 >/dev/null 2>&1; then
    python3 - "$1" "$download" <<'PY'
import shutil
import sys
import urllib.request

try:
    with urllib.request.urlopen(sys.argv[1], timeout=30) as response:
        if not response.url.startswith("https://"):
            raise ValueError("The release must be downloaded over HTTPS.")
        with open(sys.argv[2], "wb") as target:
            shutil.copyfileobj(response, target)
except (OSError, ValueError) as error:
    sys.exit(f"Could not download QuicNet: {error}")
PY
elif command -v curl >/dev/null 2>&1; then
    curl --fail --location --proto '=https' --proto-redir '=https' -o "$download" -- "$1"
else
    printf 'Install wget or Python 3, or run the downloaded binary with --temporary.\n' >&2
    exit 1
fi

if [ "$download" != "$binary" ]; then
    zstd --quiet --decompress --long=27 -o "$binary" "$download"
fi
if ! printf '%s  %s\n' "$2" "$binary" | sha256sum --check --status; then
    printf 'QuicNet download failed SHA-256 verification.\n' >&2
    exit 1
fi
chmod u+x "$binary"
if [ "$("$binary" --version --temporary)" != quicnet-temporary-v1 ]; then
    printf 'This QuicNet release does not support temporary sessions.\n' >&2
    exit 1
fi
"$binary" --temporary &
session_pid=$!
wait "$session_pid"
