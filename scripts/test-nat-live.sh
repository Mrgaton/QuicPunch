#!/usr/bin/env bash
# Connects two nodes of this computer through two real Internet connections, for example mobile data and the home
# line. Needs Linux, .NET and pasta (package passt), but not root: each node runs in its own namespace, leaves only
# through its interface, and neither the routes nor the firewall of the host change.
# The public addresses are the ones that each side will see: a mobile carrier may use another one than STUN shows,
# and `natlab mobile-home` prints it. Both NATs must keep the port.
set -euo pipefail
if [[ $# -lt 5 || $# -gt 7 ]]; then
    echo "Usage: $0 /absolute/path/QuicPunchTests.dll <server interface> <server public IPv4> <client interface> <client public IPv4> [server starts late, ms] [client starts late, ms]" >&2
    exit 2
fi
assembly=$(realpath "$1")
folder=$(mktemp -d); trap 'rm -rf -- "$folder"' EXIT
export DOTNET_CLI_TELEMETRY_OPTOUT=1
# At random: a carrier that cuts a pair of ports keeps it cut for minutes, and the next run would inherit it.
server_port=$((20000 + RANDOM)) client_port=$((20000 + RANDOM))
node() { # role interface own-address peer-address port late
    pasta --config-net --quiet -4 --interface "$2" --outbound-if4 "$2" -- \
        dotnet "$assembly" --test-nat-lab "$folder" "$1" "$3" "$4" "$5" "$5" "$6" --verbose > "$folder/$1.log" 2>&1
}
node server "$2" "$3" "$5" "$server_port" "${6:-0}" & a=$!
node client "$4" "$5" "$3" "$client_port" "${7:-0}" & b=$!
status=0; wait $a || status=1; wait $b || status=1
grep -hE '^PASS|^FAIL|\[BIRTHDAY\] (Opening|Verified)|Starting UDP|Nominated peer' "$folder/server.log" "$folder/client.log" || true
[[ $status == 0 ]] || tail -n 12 "$folder/server.log" "$folder/client.log"
exit $status
