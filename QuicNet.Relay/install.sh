#!/bin/sh
# Installs the QuicNet relay as a systemd service that updates itself, without Docker. As root:
#   sh install.sh [--domain relay.example.org] [--contact email] [--total-mbps 50] [--monthly-gb 1000] [--access-key key]
# Takes the program from the same image Docker uses and checks the hash of every piece.
set -eu
image=${RELAY_IMAGE:-ghcr.io/mrgaton/quicnet-relay:latest}
fail() { echo "$1" >&2; exit 1; }
[ "$(id -u)" = 0 ] || fail "Run this as root, for example with sudo."
[ -d /run/systemd/system ] || fail "This computer does not use systemd. Use Docker instead."
command -v curl > /dev/null || fail "Install curl first."
case $(uname -m) in x86_64) cpu=amd64;; aarch64) cpu=arm64;; *) fail "Only x64 and ARM64 are supported.";; esac
host=${image%%/*}; path=${image#*/}; tag=${path##*:}; path=${path%:*}
case $host in localhost:*|127.0.0.1:*) root=http://$host/v2/$path;; *) root=https://$host/v2/$path;; esac
folder=$(mktemp -d); trap 'rm -rf "$folder"' EXIT
token=
if [ "$host" = ghcr.io ]; then
    token=$(curl -fsSL "https://ghcr.io/token?scope=repository:$path:pull" | sed 's/.*"token":"\([^"]*\)".*/\1/') || fail "The registry refused access."
fi
get() { # path, file, expected hash
    curl -fsSL ${token:+-H "Authorization: Bearer $token"} -H "Accept: application/vnd.oci.image.index.v1+json" -H "Accept: application/vnd.oci.image.manifest.v1+json" \
        -H "Accept: application/vnd.docker.distribution.manifest.list.v2+json" -H "Accept: application/vnd.docker.distribution.manifest.v2+json" "$root/$1" -o "$2" || fail "Could not download the relay."
    [ -z "${3:-}" ] || [ "sha256:$(sha256sum "$2" | cut -d' ' -f1)" = "$3" ] || fail "The download is damaged or was altered."
}
digest() { grep -o 'sha256:[0-9a-f]\{64\}' | head -n 1; }
get "manifests/$tag" "$folder/index"
# One platform per line, to keep the one for this computer.
tr -d ' \n\t' < "$folder/index" | sed 's/{"mediaType"/\n&/g' > "$folder/list"
if grep -q '"manifests"' "$folder/list"; then
    wanted=$(grep "\"architecture\":\"$cpu\"" "$folder/list" | digest); [ -n "$wanted" ] || fail "There is no version for $cpu."
    get "manifests/$wanted" "$folder/manifest" "$wanted"
else cp "$folder/index" "$folder/manifest"; fi
for layer in $(tr -d ' \n\t' < "$folder/manifest" | sed 's/.*"layers"://' | grep -o 'sha256:[0-9a-f]\{64\}'); do
    get "blobs/$layer" "$folder/layer" "$layer"
    if tar -xzf "$folder/layer" -C "$folder" quicnet-relay 2> /dev/null; then break; fi
done
[ -f "$folder/quicnet-relay" ] || fail "The published image does not contain the relay."
# Not run from the temporary folder: many servers forbid it.
install -m 755 "$folder/quicnet-relay" /usr/local/bin/quicnet-relay.new
mv /usr/local/bin/quicnet-relay.new /usr/local/bin/quicnet-relay
/usr/local/bin/quicnet-relay install "$@"
