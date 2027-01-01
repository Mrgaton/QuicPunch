#!/usr/bin/env bash
# Connects two nodes through two real Linux NATs. Needs Linux or WSL2 with iproute2, nftables and .NET, but not
# root: everything runs in its own user, network and mount namespaces, so it cannot touch the host.
#   cone         both NATs keep the port (port-restricted)
#   hard-client  the client's NAT gives every destination another random port, although the client announces a stable one
#   hard-server  the same on the server's side
#   knock        the server's router gives a port away when somebody knocks before the server uses it, and the server starts later
#   cut          the client's carrier cuts the uplink of a flow that is answered before it has sent eight packets
# Add "block-quic" to drop every datagram that looks like QUIC v1, as a filtering network would.
# QUICNET_LAB_CLIENT may name another QuicPunchTests.dll, for example with older native libraries.
set -euo pipefail
if [[ $# -lt 2 || $# -gt 3 || ! "$2" =~ ^(cone|hard-client|hard-server|knock|cut)$ || "${3:-block-quic}" != block-quic ]]; then
    echo "Usage: $0 /absolute/path/QuicPunchTests.dll cone|hard-client|hard-server|knock|cut [block-quic]" >&2
    exit 2
fi
assembly=$(realpath "$1"); client_assembly=$(realpath "${QUICNET_LAB_CLIENT:-$1}")
folder=$(mktemp -d); trap 'rm -rf -- "$folder"' EXIT
unshare --user --map-root-user --net --mount bash -euo pipefail -s "$assembly" "$client_assembly" "$2" "${3:-}" "$folder" <<'LAB'
server_dll=$1 client_dll=$2 mode=$3 filter=$4 folder=$5
mount -t tmpfs tmpfs /run; mkdir -p /run/netns
for ns in server client nat-server nat-client; do ip netns add $ns; ip -n $ns link set lo up; done
ip -n nat-server link add wan type veth peer name wan netns nat-client
i=0
for side in server client; do
    i=$((i + 1)); public=93.184.216.$i
    ip -n $side link add lan type veth peer name lan netns nat-$side
    ip -n $side addr add 10.77.$i.2/24 dev lan; ip -n $side link set lan up
    ip -n nat-$side addr add 10.77.$i.1/24 dev lan; ip -n nat-$side link set lan up
    ip -n nat-$side addr add $public/24 dev wan; ip -n nat-$side link set wan up
    ip -n $side route add default via 10.77.$i.1
    random=; [[ $mode == hard-$side ]] && random=fully-random
    ip netns exec nat-$side sysctl -qw net.ipv4.ip_forward=1
    drop=; [[ $filter == block-quic ]] && drop=drop
    # A router that answers to unrequested packets keeps them as a connection of its own, and its port is taken.
    refuse=drop; [[ $mode == knock && $side == server ]] && refuse=accept
    cut=; restore=
    if [[ $mode == cut && $side == client ]]; then
        ip netns exec nat-client sysctl -qw net.netfilter.nf_conntrack_acct=1
        cut='iifname "wan" ct original packets < 8 ct mark set 1'; restore='iifname "lan" ct mark 1 drop'
    fi
    # Both NATs are next to each other: a packet sent with few hops dies here, as it would on the Internet.
    # Unrequested packets are dropped, as home routers do. A QUIC v1 long header has 00000001 after its first byte.
    ip netns exec nat-$side nft -f - <<NFT
table ip lab {
    chain far { type filter hook prerouting priority -400; iifname "wan" ip ttl < 32 drop; }
    chain post { type nat hook postrouting priority 100; oifname "wan" masquerade $random; }
    chain input { type filter hook input priority 0; iifname "wan" udp dport 1-65535 $refuse; }
    chain forward { type filter hook forward priority 0; iifname "lan" udp length > 20 @th,72,32 0x00000001 counter $drop
        $cut
        $restore; }
}
NFT
done
export DOTNET_CLI_TELEMETRY_OPTOUT=1
ip netns exec server dotnet "$server_dll" --test-nat-lab "$folder" server 93.184.216.1 93.184.216.2 41001 41001 $([[ $mode == knock ]] && echo 80 || echo 0) --verbose > "$folder/server.log" 2>&1 & a=$!
ip netns exec client dotnet "$client_dll" --test-nat-lab "$folder" client 93.184.216.2 93.184.216.1 41002 41002 --verbose > "$folder/client.log" 2>&1 & b=$!
status=0; wait $a || status=1; wait $b || status=1
grep -hE '^PASS|^FAIL|Starting UDP|Nominated peer|\[BIRTHDAY\] (Opening|Verified)|\[QUIC\] Headers' "$folder/server.log" "$folder/client.log" || true
[[ $status == 0 ]] || tail -n 12 "$folder/server.log" "$folder/client.log"
echo "Packets recognised as QUIC v1: $(for s in server client; do ip netns exec nat-$s nft list table ip lab; done | awk '/00000001|0x1 /{for(i=1;i<NF;i++) if($i=="packets") n+=$(i+1)} END{print n+0}')"
exit $status
LAB
