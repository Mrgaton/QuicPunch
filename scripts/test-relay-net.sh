#!/usr/bin/env bash
# Measures QuicNet's QUIC through the public relay on simulated 100 Mbit/s links, 40 ms between the two devices, with and
# without packet loss and with each congestion control. Needs Linux or WSL2 with iproute2 and .NET, but
# not root: each case runs in its own user, network and mount namespaces and nothing reaches the Internet.
# Set QUICNET_RELAY=/path/quicnet-relay to measure a published relay instead of the one inside the tests.
# BBR needs the tcp_bbr module loaded (sudo modprobe tcp_bbr); each case prints the congestion control it really used.
set -euo pipefail
if [[ $# -lt 1 ]]; then echo "Usage: $0 /path/QuicPunchTests.dll [loss:cc ...]   cc: bbr or cubic" >&2; exit 2; fi
assembly=$(realpath "$1"); shift
cases=(${@:-0%:bbr 1%:bbr 3%:bbr 0%:cubic 1%:cubic})
folder=$(mktemp -d); trap 'rm -rf -- "$folder"' EXIT
export DOTNET_CLI_TELEMETRY_OPTOUT=1

run() {
    mkdir -p "$2"
    unshare --user --map-root-user --net --mount --pid --fork --kill-child bash -euo pipefail -s "$assembly" "$2" ${1//:/ } <<'LAB'
assembly=$1 folder=$2 loss=$3 cc=$4
mount -t tmpfs tmpfs /run; mount -t proc proc /proc
link() { # node, its address, relay address
    ip netns add "$1"; ip -n "$1" link set lo up
    ip link add "$1" type veth peer name net0 netns "$1"
    ip addr add "$3/24" dev "$1"; ip link set "$1" up; ip -n "$1" addr add "$2/24" dev net0; ip -n "$1" link set net0 up
    # Without offloads, so that each loss is one packet and not a 64 KB block.
    ethtool -K "$1" tso off gso off gro off > /dev/null 2>&1 || true
    ip netns exec "$1" ethtool -K net0 tso off gso off gro off > /dev/null 2>&1 || true
    tc qdisc add dev "$1" root netem rate 100mbit delay 10ms loss "$loss" limit 1000
    tc -n "$1" qdisc add dev net0 root netem rate 100mbit delay 10ms loss "$loss" limit 1000
    [[ $cc == bbr ]] || ip netns exec "$1" sysctl -qw net.ipv4.tcp_congestion_control="$cc"
}
ip link set lo up
link caller 10.1.0.2 10.1.0.1
link callee 10.2.0.2 10.2.0.1
export QUICNET_TEST_RELAY_CC=$cc
if [[ -n ${QUICNET_RELAY:-} ]]; then
    [[ $cc == bbr ]] || echo "Note: a published relay asks for BBR when the system has it" >&2
    echo "{ \"port\": 8443, \"openPort\": false, \"dataDirectory\": \"$folder/data\", \"limits\": { \"circuitMbps\": 0, \"sustainedMbps\": 0 } }" > "$folder/relay.json"
    "$QUICNET_RELAY" run --config "$folder/relay.json" > "$folder/relay.log" 2>&1 & relay=$!
    until grep -q '^Listening' "$folder/relay.log"; do kill -0 "$relay"; sleep 0.1; done
    "$QUICNET_RELAY" id --config "$folder/relay.json" | xxd -r -p > "$folder/relay.tmp"; mv "$folder/relay.tmp" "$folder/relay"
else
    dotnet "$assembly" --test-relay-net "$folder" relay --verbose > "$folder/relay.log" 2>&1 & relay=$!
fi
ip netns exec callee dotnet "$assembly" --test-relay-net "$folder" callee 10.2.0.1 --verbose > "$folder/callee.log" 2>&1 &
ip netns exec caller dotnet "$assembly" --test-relay-net "$folder" caller 10.1.0.1 --verbose > "$folder/caller.log" 2>&1
if [[ -n ${QUICNET_RELAY:-} ]]; then
    "$QUICNET_RELAY" status --config "$folder/relay.json" > "$folder/status.log"
    read -ra usage < "/proc/$relay/stat"; memory=$(awk '/VmRSS/ { print int($2 / 1024) }' "/proc/$relay/status")
    kill -TERM "$relay"
    echo "Relay used $(( usage[13] * 10 )) ms of CPU, plus $(( usage[14] * 10 )) ms in the kernel, for $(awk -F'[:,]' '/bytesRelayed/ { print int($2 / 1000000) }' "$folder/status.log") MB, $memory MB of memory" >> "$folder/relay.log"
fi
wait "$relay"
LAB
}

pids=(); status=0
for i in "${!cases[@]}"; do run "${cases[$i]}" "$folder/$i" > "$folder/$i.log" 2>&1 & pids+=($!); done
for i in "${!cases[@]}"; do
    if wait "${pids[$i]}"; then
        echo "${cases[$i]}  $(grep -h '^RESULT' "$folder/$i/caller.log" | cut -c8-); $(grep -h '^Relay' "$folder/$i/relay.log" | paste -sd ';')"
    else
        status=1; echo "FAIL ${cases[$i]}"; tail -n 12 "$folder/$i.log" "$folder/$i"/*.log 2> /dev/null || true
    fi
done
exit $status
