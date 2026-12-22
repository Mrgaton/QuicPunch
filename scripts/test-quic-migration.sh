#!/usr/bin/env bash
# Moves a live QUIC client to another address after its old one disappears, as when leaving Wi-Fi.
# Needs Linux or WSL2 with iproute2, nftables and .NET, but not root: each case runs in its own
# user and network namespace, so it cannot touch the host's addresses or firewall.
set -euo pipefail
if [[ $# -ne 1 ]]; then
    echo "Usage: $0 /absolute/path/QuicPunchTests.dll" >&2
    exit 2
fi
assembly=$(realpath "$1")
status=0
for mode in open closed; do
    echo "CASE: $mode"
    unshare --user --map-root-user --net bash -euc '
        server=93.184.216.10 old=93.184.216.21 new=93.184.216.22
        ip link set lo up
        for address in "$server" "$old" "$new"; do ip addr add "$address/32" dev lo; done
        ip route change local "$server" dev lo table local src "$old"
        exec dotnet "$1" --test-quic-migration "$server" "$old" "$new" "$2" --verbose
    ' bash "$assembly" "$mode" || status=1
done
exit "$status"
