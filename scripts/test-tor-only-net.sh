#!/usr/bin/env bash
# Runs the real QuicNet application and counts every packet it sends outside this device. In Tor-only mode the count must be
# zero: first run, after switching from a direct connection, and after a restart. The direct mode is the control: it must send.
# Needs Linux or WSL2 with iproute2, nftables, curl and .NET, but not root: it uses its own user, network and mount namespaces,
# a temporary profile and a network that leads nowhere, so nothing reaches the Internet.
set -euo pipefail
if [[ $# -ne 1 ]]; then echo "Usage: $0 /path/QuicNet.dll" >&2; exit 2; fi
app=$(realpath "$1"); folder=$(mktemp -d); trap 'rm -rf -- "$folder"' EXIT
exec 3>&1
unshare --user --map-root-user --net --mount --pid --fork --kill-child bash -euo pipefail -s "$app" "$folder" <<'LAB'
app=$1 folder=$2
ip link set lo up
ip link add wan0 type dummy; ip addr add 10.20.0.2/24 dev wan0; ip -6 addr add fd20::2/64 dev wan0 nodad; ip link set wan0 up
ip route add default via 10.20.0.1; ip -6 route add default via fd20::1
echo "nameserver 10.20.0.1" > "$folder/resolv"; mount --bind "$folder/resolv" "$(realpath /etc/resolv.conf)"
# Neighbour discovery is the kernel's. Multicast joins (IGMP, MLD), pings and everything else come from an application.
nft -f - <<'RULES'
table inet lab {
  set seen { type inet_proto . inet_service; flags dynamic; size 4096; }
  counter outside { }
  chain out { type filter hook output priority 0; policy accept;
    oifname "lo" accept
    icmpv6 type { nd-neighbor-solicit, nd-neighbor-advert, nd-router-solicit } accept
    counter name outside
    meta l4proto { tcp, udp } add @seen { meta l4proto . th dport }
  }
}
RULES
sent() { nft list counter inet lab outside | sed -n 's/.*packets \([0-9]*\).*/\1/p'; }
clean() { nft reset counter inet lab outside > /dev/null; nft flush set inet lab seen; }
ports() { nft list set inet lab seen | tr -d '\n\t' | sed -n 's/.*elements = {\(.*\)}.*}.*/\1/p'; }

export HOME="$folder/home" XDG_CONFIG_HOME="$folder/home/.config" XDG_DATA_HOME="$folder/home/.local/share" DOTNET_CLI_TELEMETRY_OPTOUT=1
unset DISPLAY WAYLAND_DISPLAY DBUS_SESSION_BUS_ADDRESS http_proxy https_proxy all_proxy HTTP_PROXY HTTPS_PROXY ALL_PROXY
mkdir -p "$HOME" "$XDG_CONFIG_HOME" "$folder/bin"
for name in xdg-open xdg-mime; do printf '#!/bin/sh\nexit 0\n' > "$folder/bin/$name"; chmod +x "$folder/bin/$name"; done
export PATH="$folder/bin:$PATH"

start() {
    # El núcleo de escritorio tal como lo arranca su guardián.
    dotnet "$app" --engine-core --browser < /dev/null > "$folder/$1.log" 2>&1 & process=$!
    for _ in $(seq 60); do
        link=$(dotnet "$app" url 2> /dev/null | head -n 1 || true)
        url=$(grep -o '^http://[^/]*/' <<< "$link" || true); rm -f "$folder/cookies"
        if [[ -n $url ]] && curl -sfL -o /dev/null -c "$folder/cookies" "$link" && curl -sf -b "$folder/cookies" -o "$folder/page" "${url}onboarding.html"; then
            csrf=$(sed -n 's/.*const csrf="\([^"]*\)".*/\1/p' "$folder/page"); return
        fi
        kill -0 $process || { tail -n 20 "$folder/$1.log"; exit 1; }
        sleep 0.5
    done
    echo "FAIL QuicNet did not start"; tail -n 20 "$folder/$1.log"; exit 1
}
stop() { kill -INT $process 2>/dev/null || true; sleep 1; kill -KILL $process 2>/dev/null || true; wait $process 2>/dev/null || true; }
post() { curl -s --max-time 20 -b "$folder/cookies" -H "X-QuicPunch-CSRF: $csrf" -H 'Content-Type: application/json' -d "$2" "${url}$1" || true; }
get() { curl -s --max-time 20 -b "$folder/cookies" "${url}$1" || true; }
# Whatever a person or a timer could trigger, with no Tor available.
use() {
    for path in api/status api/app/preferences api/speech/status api/voice/media-capabilities; do get "$path" > /dev/null; done
    post api/network/diagnose '{}' > /dev/null; post api/diagnostics/network '{}' > /dev/null; post api/wan/router-ports/retry '{}' > /dev/null
    post api/feedback '{"message":"prueba","kind":"bug"}' > /dev/null; post api/speech/install '{}' > /dev/null
    post api/updates/check '{}' > /dev/null
    echo "  answer to an open link: $(post api/external/open '{"url":"https://example.com/"}' | cut -c1-110)"
}
status=0
none() { local count; count=$(sent); if [[ $count == 0 ]]; then echo "PASS $1: 0 packets outside this device"; else echo "FAIL $1: $count packets -> $(ports)"; status=1; fi; }

clean; start first; sleep 5; none "First run, before choosing a mode"
clean; post api/onboarding '{"mode":"tor","displayName":"","approveIdentity":true,"startWithSystem":false,"runInBackground":false}' > /dev/null
sleep 5; use; sleep 25; none "Tor-only from the first run, 30 s in use"
echo "  Tor: $(get api/status | grep -o '"lastError":"Tor[^"]*"' | head -n 1)"
clean; post api/connection-mode '{"mode":"wan"}' > /dev/null; sleep 12
count=$(sent); if (( count > 10 )); then echo "PASS Control, direct connection: $count packets -> $(ports | cut -c1-200)"; else echo "FAIL Control: only $count packets, so this measures nothing"; status=1; fi
post api/connection-mode '{"mode":"tor"}' > /dev/null; sleep 1; clean; sleep 30; none "Tor-only one second after leaving the direct connection, 30 s"
stop; clean; start again; sleep 5; sleep 25; none "Restart in Tor-only mode, from the first instruction, 30 s"
stop
exit $status
LAB
