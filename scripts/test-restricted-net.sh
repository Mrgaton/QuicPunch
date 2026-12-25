#!/usr/bin/env bash
# Checks that QuicNet recognises why a network blocks it: no link, captive portal, TLS inspection, proxies, blocked
# encrypted DNS… Needs Linux or WSL2 with iproute2, nftables and .NET, but not root: each case runs in its own user,
# network and mount namespaces, where every public address belongs to a fake network. Nothing reaches the Internet.
set -euo pipefail
all="offline no-internet portal inspection inspection-untrusted replaced dns-blocked https-blocked tls-reset proxy proxy-auth proxy-denied tor-only"
if [[ $# -lt 1 ]]; then echo "Usage: $0 /path/QuicPunchTests.dll [$all]" >&2; exit 2; fi
assembly=$(realpath "$1"); shift
folder=$(mktemp -d); trap 'rm -rf -- "$folder"' EXIT
export DOTNET_CLI_TELEMETRY_OPTOUT=1
dotnet "$assembly" --test-restricted-net "$folder" prepare > "$folder/prepare.log" 2>&1 || { cat "$folder/prepare.log"; exit 1; }

run() {
    unshare --user --map-root-user --net --mount bash -euo pipefail -s "$assembly" "$1" "$folder" <<'LAB'
assembly=$1 scenario=$2 folder=$3
ip link set lo up
if [[ $scenario != offline ]]; then
    ip link add wan0 type dummy; ip addr add 10.20.0.2/24 dev wan0; ip link set wan0 up
    ip route add local 0.0.0.0/1 dev lo; ip route add local 128.0.0.0/1 dev lo
fi
echo "nameserver 10.20.0.2" > "$folder/$scenario.resolv"
mount --bind "$folder/$scenario.resolv" "$(realpath /etc/resolv.conf)"
unset http_proxy https_proxy all_proxy HTTP_PROXY HTTPS_PROXY ALL_PROXY no_proxy NO_PROXY
block() { nft "add table ip lab; add chain ip lab out { type filter hook output priority 0; }; add rule ip lab out $1"; }
resolvers='{ 1.1.1.1, 1.0.0.1, 8.8.8.8, 8.8.4.4, 86.54.11.100, 185.222.222.222, 194.242.2.2 }'
case $scenario in
    no-internet) block 'tcp dport { 80, 443 } drop';;
    dns-blocked) block "ip daddr $resolvers tcp dport 443 drop";;
    https-blocked) block 'tcp dport 443 drop';;
    proxy*) block 'tcp dport { 80, 443 } drop'; export https_proxy=http://proxy.corp.example:3128;;
    inspection|tor-only) cat "$folder/ca.pem" /etc/ssl/certs/ca-certificates.crt > "$folder/$scenario.pem"; export SSL_CERT_FILE="$folder/$scenario.pem";;
esac
exec dotnet "$assembly" --test-restricted-net "$folder" "$scenario" --verbose
LAB
}

pids=(); names=(${@:-$all})
for name in "${names[@]}"; do run "$name" > "$folder/$name.log" 2>&1 & pids+=($!); done
status=0
for i in "${!names[@]}"; do
    if wait "${pids[$i]}" && grep -h '^PASS' "$folder/${names[$i]}.log"; then :; else
        status=1; echo "FAIL ${names[$i]}"; tail -n 15 "$folder/${names[$i]}.log"
    fi
done
exit $status
