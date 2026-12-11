#!/usr/bin/env bash
# Run as root on Linux with iproute2 and .NET. The supplied test output must include the Linux bridge.
set -euo pipefail
ulimit -c 0
if [[ $# -lt 2 || $# -gt 4 || ( "$2" != ipv4 && "$2" != apipa && "$2" != ipv6 ) ]]; then
    echo "Usage: $0 /absolute/path/QuicPunchTests.dll ipv4|apipa|ipv6 [skew] [unicast]" >&2
    exit 2
fi
assembly=$(realpath "$1")
peer_assembly=$(realpath "${QUICNET_LAN_PEER_ASSEMBLY:-$assembly}")
mode=$2
options=("${@:3}")
unicast=false
for option in "${options[@]}"; do
    case "$option" in
        skew) ;;
        unicast) unicast=true ;;
        *) echo "Unknown test option: $option" >&2; exit 2 ;;
    esac
done
family=$mode
if [[ "$mode" == apipa ]]; then family=ipv4; fi
root=$(mktemp -d)
left="qp-lan-a-$$"
right="qp-lan-b-$$"
pid_a=
pid_b=
cleanup() {
    if [[ -n "$pid_a" ]]; then kill "$pid_a" 2>/dev/null || true; fi
    if [[ -n "$pid_b" ]]; then kill "$pid_b" 2>/dev/null || true; fi
    ip netns del "$left" 2>/dev/null || true
    ip netns del "$right" 2>/dev/null || true
    rm -rf -- "$root"
}
trap cleanup EXIT
ip netns add "$left"
ip netns add "$right"
ip -n "$left" link add link-a index 42 type veth peer name link-b netns "$right"
for ns in "$left" "$right"; do ip -n "$ns" link set lo up; done
ip -n "$left" link set link-a up
ip -n "$right" link set link-b up
if [[ "$mode" != ipv6 ]]; then
    ip netns exec "$left" sysctl -qw net.ipv6.conf.link-a.disable_ipv6=1
    ip netns exec "$right" sysctl -qw net.ipv6.conf.link-b.disable_ipv6=1
fi
case "$mode" in
    ipv4)
        ip -n "$left" addr add 192.168.77.1/24 dev link-a
        ip -n "$right" addr add 192.168.77.2/24 dev link-b
        ;;
    ipv6)
        # The kernel publishes tentative addresses before DAD finishes.
        for attempt in {1..50}; do
            if ip -n "$left" -6 addr show dev link-a scope link -tentative | grep -q 'inet6' &&
               ip -n "$right" -6 addr show dev link-b scope link -tentative | grep -q 'inet6'; then
                break
            fi
            sleep 0.1
        done
        ;;
    apipa)
        ip -n "$left" addr add 169.254.77.1/16 dev link-a
        ip -n "$right" addr add 169.254.77.2/16 dev link-b
        ;;
esac

if "$unicast"; then
    for ns in "$left" "$right"; do
        ip netns exec "$ns" nft -f - <<'NFT'
table inet quicnet_test {
    chain input {
        type filter hook input priority 0; policy accept;
        udp dport 7227 counter drop
    }
}
NFT
    done
fi

ip netns exec "$left" dotnet "$assembly" --test-lan-link "$root" a "$family" "${options[@]}" --verbose >"$root/a.log" 2>&1 &
pid_a=$!
ip netns exec "$right" dotnet "$peer_assembly" --test-lan-link "$root" b "$family" "${options[@]}" --verbose >"$root/b.log" 2>&1 &
pid_b=$!
status=0
wait "$pid_a" || status=1
pid_a=
wait "$pid_b" || status=1
pid_b=
if ((status)); then
    cat "$root/a.log" "$root/b.log"
else
    grep '^LAN ' "$root/a.log" "$root/b.log"
fi
exit "$status"
