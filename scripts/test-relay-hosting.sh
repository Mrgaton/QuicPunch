#!/usr/bin/env bash
# Prueba el alojamiento del relé con programas reales, en contenedores que se borran al terminar: certificados con Pebble (la
# autoridad de pruebas de Let's Encrypt), el puerto con miniupnpd, la instalación en systemd y Docker Compose con su
# actualización. Necesita Docker. En Windows, desde Git Bash. No toca el router, los servicios ni los puertos del equipo.
#   scripts/test-relay-hosting.sh [certificate|router|service|compose ...]
set -euo pipefail
export MSYS_NO_PATHCONV=1
cd "$(dirname "$0")/.."
p=qnrelaytest; port=5055; work=$(mktemp -d); chmod 755 "$work"
native() { command -v cygpath > /dev/null && cygpath -m "$1" || echo "$1"; }
clean() {
    docker ps -aq --filter "name=^$p-" | xargs -r docker rm -fv > /dev/null 2>&1 || true
    docker network ls -q --filter "name=^$p-" | xargs -r docker network rm > /dev/null 2>&1 || true
    docker volume ls -q --filter "name=^$p" | xargs -r docker volume rm > /dev/null 2>&1 || true
    docker images -q "localhost:$port/relay" | sort -u | xargs -r docker rmi -f > /dev/null 2>&1 || true
    rm -rf "$work"
}
trap clean EXIT
until_ok() { local limit=$((SECONDS + $1)); shift; until "$@" > /dev/null 2>&1; do [ $SECONDS -lt $limit ] || return 1; sleep 0.5; done; }
pass() { echo "PASS $1"; }
fail() { echo "FAIL $1"; shift; for name in "$@"; do echo "--- $name"; docker logs "$name" 2>&1 | tail -25; done; exit 1; }
says() { docker logs "$1" 2>&1 | grep -q -- "$2"; }

for version in 0.0.1 0.0.2; do
    docker build -q -f QuicNet.Relay/Dockerfile --build-arg VERSION=$version -t $p-image:$version . > /dev/null &
done
printf 'FROM alpine\nRUN apk add --no-cache miniupnpd curl iptables-legacy\n' | docker build -q -t $p-tools - > /dev/null &
printf 'FROM debian:stable-slim\nRUN apt-get update && apt-get install -y --no-install-recommends systemd curl ca-certificates kmod && rm -rf /var/lib/apt/lists/*\nCMD ["/lib/systemd/systemd"]\n' | docker build -q -t $p-systemd - > /dev/null &
for image in ghcr.io/letsencrypt/pebble:latest registry:2 docker:cli; do docker image inspect $image > /dev/null 2>&1 || docker pull -q $image > /dev/null & done
for job in $(jobs -p); do wait "$job"; done
echo "Images ready (${SECONDS} s)"

certificate() {
    local net=$p-acme; docker network create --subnet 10.213.7.0/24 $net > /dev/null
    docker create --name $p-pebble --network $net --network-alias pebble -e PEBBLE_VA_NOSLEEP=1 ghcr.io/letsencrypt/pebble:latest -config /test/config/relay.json > /dev/null
    docker cp $p-pebble:/test/certs/pebble.minica.pem "$(native "$work")/ca.pem" > /dev/null
    docker cp $p-pebble:/test/config/pebble-config.json "$(native "$work")/pebble.json" > /dev/null
    sed -i 's/"tlsPort": *[0-9]*/"tlsPort": 443/' "$work/pebble.json"
    docker cp "$(native "$work")/pebble.json" $p-pebble:/test/config/relay.json > /dev/null
    docker start $p-pebble > /dev/null
    for who in name ip; do
        [ $who = name ] && domain=relay.test || domain=10.213.7.50
        echo "{\"domain\":\"$domain\",\"acmeDirectory\":\"https://pebble:14000/dir\",\"openPort\":false,\"port\":443}" > "$work/$who.json"
        docker run -d --name $p-relay-$who --network $net $([ $who = name ] && echo --network-alias relay.test || echo --ip 10.213.7.50) --cap-drop ALL --cap-add NET_BIND_SERVICE --read-only \
            -v $p-data-$who:/data -v "$(native "$work"):/test:ro" -e RELAY_CONFIG=/test/$who.json -e SSL_CERT_FILE=/test/ca.pem $p-image:0.0.1 > /dev/null
    done
    for who in name ip; do until_ok 40 says $p-relay-$who "Certificate obtained" || fail "certificate for $who" $p-relay-$who $p-pebble; done
    [ "$(docker run --rm --network $net $p-tools sh -c 'curl -sk https://pebble:15000/roots/0 > /root.pem; for host in relay.test 10.213.7.50; do curl -s --cacert /root.pem https://$host/ | grep -o "<h1>QuicNet relay</h1>"; done' | wc -l)" = 2 ] || fail "certificate accepted by curl" $p-relay-name
    pass "Pebble certifies a name and an IP address through port 443, and curl accepts both with their whole chain"
    docker restart -t 10 $p-relay-name > /dev/null
    until_ok 15 docker exec $p-relay-name /quicnet-relay status || fail "restart" $p-relay-name
    [ "$(docker logs $p-relay-name 2>&1 | grep -c "Certificate obtained")" = 1 ] && docker exec $p-relay-name /quicnet-relay status | grep -q '"certificate": "relay.test' || fail "saved certificate" $p-relay-name
    [ "$(docker logs $p-relay-name 2>&1 | grep "^Relay " | sort -u | wc -l)" = 1 ] || fail "identity kept" $p-relay-name
    pass "After a restart it keeps its identity and its certificate"
}

router() {
    local net=$p-lan; docker network create $net > /dev/null
    docker run -d --name $p-router --network $net --cap-add NET_ADMIN $p-tools sh -c '
        lan=$(ip -4 -o addr show eth0 | tr -s " " | cut -d" " -f4)
        ip link add wan type dummy; ip addr add 9.9.9.10/24 dev wan; ip link set wan up
        iptables-legacy -t nat -N MINIUPNPD; iptables-legacy -t nat -A PREROUTING -i wan -j MINIUPNPD
        iptables-legacy -N MINIUPNPD; iptables-legacy -A FORWARD -i wan -j MINIUPNPD; iptables-legacy -t nat -N MINIUPNPD-POSTROUTING
        printf "ext_ifname=wan\nlistening_ip=eth0\next_ip=9.9.9.10\nenable_upnp=yes\nsecure_mode=yes\nhttp_port=5000\nuuid=11111111-2222-3333-4444-555555555555\nallow 443 0.0.0.0/0 7443\ndeny 0-65535 0.0.0.0/0 0-65535\n" > /m.conf
        exec miniupnpd -d -f /m.conf' > /dev/null
    sleep 2
    docker run -d --name $p-relay-lan --network $net $p-image:0.0.1 > /dev/null
    until_ok 20 says $p-relay-lan "sends TCP port 443 to .*port 7443" || fail "port opened by the router" $p-relay-lan $p-router
    docker exec $p-relay-lan /quicnet-relay status | grep -q '"port": 7443' || fail "inner port" $p-relay-lan
    pass "miniupnpd opens port 443 towards 7443"
    docker run -d --name $p-relay-second --network $net $p-image:0.0.1 > /dev/null
    until_ok 20 says $p-relay-second "did not open TCP port 443.*Create this rule" || fail "port in use" $p-relay-second $p-router
    pass "A second relay does not take it and explains the rule to create"
    docker stop -t 10 $p-relay-lan > /dev/null
    until_ok 5 says $p-router "DeletePortMapping" || fail "port given back" $p-relay-lan $p-router
    pass "It gives the port back when it stops"
}

registry_up() { # contenedor cuya red comparte
    docker run -d --name $p-registry --network container:"$1" registry:2 > /dev/null
    until_ok 20 curl -fs http://localhost:$port/v2/ || fail "registry" $p-registry
}
publish() { docker tag "$1" "localhost:$port/relay:$2" && docker push -q "localhost:$port/relay:$2" > /dev/null; }

service() {
    # Sin --privileged: con él, el systemd del contenedor puede borrar al apagarse los binfmt de todo WSL.
    docker run -d --name $p-system --cap-add SYS_ADMIN --security-opt seccomp=unconfined --security-opt apparmor=unconfined --cgroupns private --tmpfs /run --tmpfs /tmp \
        -p 127.0.0.1:$port:5000 $p-systemd sh -c 'mount -o remount,rw /sys/fs/cgroup; exec /lib/systemd/systemd' > /dev/null
    registry_up $p-system
    touch "$work/registry"
    publish $p-image:0.0.1 service
    docker cp "$(native "$PWD/QuicNet.Relay/install.sh")" $p-system:/install.sh > /dev/null
    inside() { docker exec -e RELAY_IMAGE=localhost:5000/relay:service $p-system "$@"; }
    until_ok 20 inside systemctl is-active basic.target || fail "systemd" $p-system
    inside sh /install.sh --contact 'admin "$x" \' --total-mbps 50 > "$work/install" 2>&1 || { cat "$work/install"; inside journalctl -u quicnet-relay --no-pager | tail -20; fail "install"; }
    id=$(inside quicnet-relay status | grep '"id"')
    inside sh -c 'systemctl is-active quicnet-relay quicnet-relay-update.timer && [ "$(ps -o user= -C quicnet-relay 2>/dev/null || stat -c %U /proc/$(systemctl show -p MainPID --value quicnet-relay))" != root ] && [ "$(stat -c %a /etc/quicnet-relay.conf)" = 600 ]' > /dev/null && inside curl -sk https://127.0.0.1/ | grep -qF 'admin &quot;$x&quot; \' || { inside journalctl -u quicnet-relay --no-pager | tail; fail "service"; }
    pass "install.sh leaves the relay running without root on port 443, with its settings and its timer"
    inside quicnet-relay update | grep -q "up to date" || fail "nothing to update"
    publish $p-image:0.0.2 service
    inside quicnet-relay update | grep -q "Updated from 0.0.1 to 0.0.2" || fail "update"
    inside quicnet-relay status | grep -q '"version": "0.0.2"' && [ "$(inside quicnet-relay status | grep '"id"')" = "$id" ] || fail "updated service"
    pass "It updates and keeps its identity"
    printf 'FROM alpine AS b\nRUN printf "#!/bin/sh\\n[ \\"\\$1\\" = version ] && echo 0.0.3 && exit 0\\nexit 1\\n" > /quicnet-relay && chmod 755 /quicnet-relay\nFROM scratch\nCOPY --from=b /quicnet-relay /quicnet-relay\n' | docker build -q -t $p-image:broken - > /dev/null
    publish $p-image:broken service
    if inside quicnet-relay update > "$work/broken" 2>&1; then cat "$work/broken"; fail "broken version accepted"; fi
    grep -q "0.0.2 is back" "$work/broken" && until_ok 10 inside quicnet-relay status && inside quicnet-relay status | grep -q '"version": "0.0.2"' || { cat "$work/broken"; fail "rollback"; }
    inside quicnet-relay update | grep -q "waiting for the next one" || fail "broken version retried"
    pass "A version that does not start is undone and not tried again"
    inside quicnet-relay uninstall > /dev/null
    inside sh -c '! systemctl is-active quicnet-relay && [ ! -e /usr/local/bin/quicnet-relay ] && [ -e /etc/quicnet-relay.conf ] && [ -e /var/lib/private/quicnet-relay/identity.key ]' > /dev/null || fail "uninstall"
    pass "Uninstalling removes the service and keeps settings and identity"
}

compose() {
    until_ok 60 test -e "$work/registry" || fail "registry"
    publish $p-image:0.0.1 compose
    mkdir "$work/compose"
    docker run --rm $p-image:0.0.1 compose > "$work/compose/compose.yaml"
    diff -q "$work/compose/compose.yaml" QuicNet.Relay/compose.yaml > /dev/null || fail "compose.yaml inside the program"
    # Red propia en vez de la del equipo: el relé no debe pedir nada al router de quien ejecuta la prueba.
    sed -i "s|^name: .*|name: $p-compose|; s|ghcr.io/mrgaton/quicnet-relay:latest|localhost:$port/relay:compose|; s|network_mode: host|network_mode: bridge|" "$work/compose/compose.yaml"
    dc() { docker compose -f "$(native "$work/compose")/compose.yaml" "$@"; }
    # Sin .env: los ajustes puestos solo al ejecutar deben sobrevivir a la actualización.
    RELAY_CONTACT=somebody dc up -d --quiet-pull > /dev/null 2>&1 || { dc logs; fail "compose up"; }
    until_ok 15 dc exec -T relay /quicnet-relay status || fail "relay in compose" $p-compose-relay-1
    id=$(dc exec -T relay /quicnet-relay status | grep '"id"')
    publish $p-image:0.0.2 compose
    dc restart updater > /dev/null 2>&1
    updated() { dc exec -T relay /quicnet-relay status | grep -q '"version": "0.0.2"'; }
    until_ok 45 updated || fail "compose update" $p-compose-updater-1 $p-compose-relay-1
    [ "$(dc exec -T relay /quicnet-relay status | grep '"id"')" = "$id" ] && docker inspect $p-compose-relay-1 | grep -q RELAY_CONTACT=somebody || fail "settings after the update"
    pass "Docker Compose starts it, and its updater installs the new version keeping identity and settings"
    until_ok 90 sh -c "docker inspect $p-compose-relay-1 | grep -q '\"Status\": \"healthy\"'" || fail "health" $p-compose-relay-1
    pass "Docker sees it as healthy"
    dc down -v > /dev/null 2>&1
}

wanted=${*:-certificate router service compose}
declare -A jobs
for section in $wanted; do ( set -e; $section ) & jobs[$section]=$!; done
status=0
for section in $wanted; do wait "${jobs[$section]}" || { echo "FAILED $section"; status=1; }; done
echo "Finished in ${SECONDS} s"
exit $status
