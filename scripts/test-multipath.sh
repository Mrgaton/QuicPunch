#!/usr/bin/env bash
# One connection over the Wi-Fi and the mobile data of a phone, between two isolated nodes with real interfaces:
# first Wi-Fi stops carrying packets without any error, then it returns, and then its interface goes down.
# Needs Linux or WSL2 with iproute2 and .NET, but not root: everything runs in its own user and network namespace.
# The supplied test output must include the Linux bridge.
# With QP_LAB_TRANSFER=both or =one it measures a large upload with both networks or only with Wi-Fi instead.
# QP_LAB_LINKS="20 30 10 50 0" sets the Mb/s and round-trip ms of Wi-Fi and of mobile data, and the % of loss.
set -euo pipefail
if [[ $# -ne 1 ]]; then
    echo "Usage: $0 /absolute/path/QuicPunchTests.dll" >&2
    exit 2
fi
assembly=$(realpath "$1")
exec unshare --user --map-root-user --net --mount bash -euo pipefail -c '
    assembly=$1
    root=$(mktemp -d)
    trap '\''kill $(jobs -p) 2>/dev/null || true; rm -rf -- "$root"'\'' EXIT
    mkdir -p /run/netns 2>/dev/null || true
    mount -t tmpfs tmpfs /run
    ip link set lo up
    sysctl -qw net.ipv4.ip_forward=1
    for ns in phone computer; do ip netns add "$ns"; ip -n "$ns" link set lo up; done
    # The home network, where both are, and the network of the operator.
    ip link add home type bridge
    ip addr add 93.184.216.1/24 dev home
    ip link set home up
    ip link add wifi-port type veth peer name wlan0 netns phone
    ip link add cable-port type veth peer name eth0 netns computer
    ip link add operator type veth peer name rmnet0 netns phone
    for port in wifi-port cable-port; do ip link set "$port" master home up; done
    ip addr add 93.184.217.1/24 dev operator
    ip link set operator up
    ip -n computer addr add 93.184.216.10/24 dev eth0
    ip -n computer link set eth0 up
    ip -n computer route add default via 93.184.216.1
    ip -n phone addr add 93.184.216.20/24 dev wlan0
    ip -n phone addr add 93.184.217.20/24 dev rmnet0
    ip -n phone link set wlan0 up
    ip -n phone link set rmnet0 up
    ip -n phone route add default via 93.184.216.1 dev wlan0 metric 100
    ip -n phone route add default via 93.184.217.1 dev rmnet0 metric 600

    if [[ -n "${QP_LAB_TRANSFER:-}" ]]; then
        # Rate and round-trip time of each network, for the upload of the phone. Each router keeps up to 100 ms of packets.
        room() { echo $(($1 * 1000 * ($2 / 2 + 100) / 8 / 1300 + 20)); }
        read -r wifi_rate wifi_rtt mobile_rate mobile_rtt loss <<<"${QP_LAB_LINKS:-20 30 10 50 0}"
        ip netns exec phone tc qdisc add dev wlan0 root netem delay "$((wifi_rtt / 2))ms" rate "${wifi_rate}mbit" limit "$(room "$wifi_rate" "$wifi_rtt")" loss "${loss:-0}%"
        ip netns exec phone tc qdisc add dev rmnet0 root netem delay "$((mobile_rtt / 2))ms" rate "${mobile_rate}mbit" limit "$(room "$mobile_rate" "$mobile_rtt")" loss "${loss:-0}%"
        tc qdisc add dev wifi-port root netem delay "$((wifi_rtt / 2))ms"
        tc qdisc add dev operator root netem delay "$((mobile_rtt / 2))ms"
    fi

    ip netns exec computer dotnet "$assembly" --test-multipath --lab "$root" computer --verbose >"$root/computer.log" 2>&1 & computer=$!
    ip netns exec phone dotnet "$assembly" --test-multipath --lab "$root" phone --verbose >"$root/phone.log" 2>&1 & phone=$!
    if [[ -n "${QP_LAB_TRANSFER:-}" ]]; then
        status=0
        for ns in phone computer; do
            (sleep 28; ip netns exec "$ns" awk -v ns="$ns" "NR > 1 && \$NF > 0 { print \"PASS: \" ns \" socket \" \$2 \" dropped \" \$NF }" /proc/net/udp /proc/net/udp6) &
        done
        wait "$phone" || status=1
        wait "$computer" || status=1
        if ((status)); then tail -n 80 "$root/phone.log" "$root/computer.log"; else grep -hE "^PASS|PATHS" "$root/phone.log" "$root/computer.log"; fi
        exit "$status"
    fi
    reached() {
        for _ in {1..600}; do
            [[ -e "$root/$1" ]] && return 0
            kill -0 "$phone" 2>/dev/null || break
            sleep 0.05
        done
        echo "The phone never got to: $1" >&2
        tail -n 60 "$root/phone.log" "$root/computer.log" >&2
        exit 1
    }
    reached ready
    bridge link set dev wifi-port state 0
    reached silent-cut
    bridge link set dev wifi-port state 3
    reached wifi-again
    ip -n phone link set wlan0 down
    reached interface-down
    status=0
    wait "$phone" || status=1
    wait "$computer" || status=1
    if ((status)); then tail -n 80 "$root/phone.log" "$root/computer.log"; else grep -hE "^PASS" "$root/phone.log" "$root/computer.log"; fi
    exit "$status"
' bash "$assembly"
