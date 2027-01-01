#!/usr/bin/env bash
# Dos núcleos de QuicNet sin pantalla, cada uno en su red aislada: se configuran, se invitan, se conectan y uno administra al otro con el
# código de dos pasos. Después se corta la red, se mata un proceso y los dos tienen que volver a encontrarse solos.
# Necesita Linux con iproute2, python3 y systemd-socket-activate, pero no root: todo ocurre en un espacio de nombres propio,
# sin Internet y con un systemctl simulado. No toca los servicios ni el perfil de este equipo.
#   scripts/test-engine-server.sh /ruta/QuicNet
set -euo pipefail
if [[ $# -ne 1 ]]; then echo "Uso: $0 /ruta/QuicNet" >&2; exit 2; fi
program=$(realpath "$1")
exec unshare --user --map-root-user --net --mount --pid --fork --mount-proc bash -euo pipefail -c '
    program=$1
    root=$(mktemp -d)
    unset DISPLAY WAYLAND_DISPLAY DBUS_SESSION_BUS_ADDRESS NOTIFY_SOCKET
    trap '\''kill $(jobs -p) 2>/dev/null || true; rm -rf -- "$root"'\'' EXIT
    mount -t tmpfs tmpfs /run
    mkdir -p /run/netns /run/systemd/system /run/quicnet "$root/bin" "$root/etc"
    # Solo para estas pruebas: /etc/quicnet sale de una carpeta temporal.
    mkdir -p "$root/up" "$root/work"
    mount -t overlay overlay -o "lowerdir=/etc,upperdir=$root/up,workdir=$root/work" /etc
    mkdir -p /etc/quicnet
    printf "services=nginx\npower=no\n" > /etc/quicnet/admin.conf
    cat > "$root/bin/systemctl" <<"END"
#!/bin/sh
echo "$@" >> "$FAKE_LOG"
case "$1" in
    list-units) echo "nginx.service loaded active running Web server"; echo "backup.service loaded failed failed Night backup" ;;
    show) for last; do :; done; [ "$last" = nginx.service ] && printf "Id=nginx.service\nDescription=Web server\nLoadState=loaded\nActiveState=active\nSubState=running\nNRestarts=0\n" || echo LoadState=not-found ;;
esac
END
    printf "#!/bin/sh\necho \"2027-01-01T00:00:00 server nginx[1]: started\"\n" > "$root/bin/journalctl"
    chmod +x "$root/bin/"*
    export DOTNET_ROOT=${DOTNET_ROOT:-$(dirname "$(realpath "$(command -v dotnet || echo /usr/share/dotnet/dotnet)")")}
    export FAKE_LOG=$root/systemctl.log PATH=$root/bin:$PATH
    : > "$FAKE_LOG"

    ip link set lo up
    ip link add lan type bridge; ip addr add 93.184.216.1/24 dev lan; ip link set lan up
    n=10
    for ns in server laptop; do
        ip netns add $ns; ip -n $ns link set lo up
        ip link add $ns-port type veth peer name eth0 netns $ns
        ip link set $ns-port master lan up
        ip -n $ns addr add 93.184.216.$n/24 dev eth0; ip -n $ns link set eth0 up; ip -n $ns route add default via 93.184.216.1
        n=$((n + 10)); mkdir -m 700 "$root/$ns"
    done
    start() { HOME=$root/$1 ip netns exec $1 "$program" engine --data "$root/$1/p" >> "$root/$1.log" 2>&1 & eval "$1_pid=$!"; }
    on() { local who=$1; shift; "$program" "$@" --data "$root/$who/p" 2>&1; }
    fail() { echo "FAIL $1"; echo "--- helper"; tail -15 "$root/helper.log"; for ns in server laptop; do echo "--- $ns"; on $ns status || true; tail -25 "$root/$ns.log"; done; exit 1; }
    within() { local limit=$((SECONDS + $1)); shift; until "$@" > /dev/null 2>&1; do [ $SECONDS -lt $limit ] || return 1; sleep 0.25; done; }
    connected() { on $1 status --json | grep -q "\"connected\": 1"; }
    # Una respuesta negativa también es una respuesta: aquí importa lo que dice.
    says() { local who=$1 text=$2; shift 2; answer=$(on "$who" "$@" || true); grep -Eq -- "$text" <<< "$answer" || { echo "$who $*: $answer"; return 1; }; }
    pass() { echo "PASS $1 (${SECONDS} s)"; }
    systemd-socket-activate --accept --inetd -l /run/quicnet/admin.sock -E FAKE_LOG -E PATH -E DOTNET_ROOT -E HOME "$program" admin-helper > "$root/helper.log" 2>&1 &

    start server; start laptop
    for ns in server laptop; do within 10 on $ns status || fail "$ns starts"; on $ns setup --name $ns > /dev/null || fail "setup of $ns"; done
    pass "Two nodes start without an interface and are set up with a command"
    within 20 on server invite || fail "invitation of the server"; within 20 on laptop invite || fail "invitation of the laptop"
    on server add "$(on laptop invite | head -1)" --trust > /dev/null || fail "add laptop"
    on laptop add "$(on server invite | head -1)" --trust > /dev/null || fail "add server"
    within 40 connected server && within 10 connected laptop || fail "connection"
    pass "Each adds the other and they connect"

    says laptop "Administrar  *no" remote server || fail "access without permission"
    says laptop "no te lo permite" remote server status || fail "status without permission"
    on server profile laptop admin > /dev/null
    secret=$(on server code laptop | sed -n 2p | tr -d " ")
    totp() { python3 -I -c "import base64,hashlib,hmac,struct,sys,time
s=sys.argv[1]; k=base64.b32decode(s+\"=\"*(-len(s)%8)); d=hmac.new(k,struct.pack(\">Q\",int(time.time())//30+int(sys.argv[2])),hashlib.sha1).digest(); o=d[19]&15
print(str((struct.unpack(\">I\",d[o:o+4])[0]&0x7fffffff)%1000000).zfill(6))" "$secret" "$1"; }
    says server "activada" code laptop "$(totp 0)" || fail "two-step setup"
    says laptop "pide tu código" remote server status || says laptop "Memoria" remote server status || fail "status asks for the code"
    pass "Nothing is allowed until it is granted, and then it asks for the code"
    says laptop "Memoria" remote server status || says laptop "abierto" remote server unlock "$(totp 1)" || fail "unlock"
    says laptop "Memoria" remote server status || fail "remote status"
    says laptop "failed.*backup.service" remote server services || fail "remote services"
    says laptop "nginx\[1\]: started" remote server logs nginx 5 || fail "remote logs"
    says laptop "Hecho" remote server restart nginx && grep -qx "restart -- nginx.service" "$FAKE_LOG" || { cat "$root/helper.log"; fail "remote restart"; }
    says laptop "no permite cambiar sshd.service" remote server restart sshd || fail "service outside the list"
    says laptop "no permite" remote server reboot || fail "reboot without permission"
    ! grep -Eq "sshd|reboot" "$FAKE_LOG" || fail "the helper ran something that was not allowed"
    pass "The laptop reads the state, the services and the log of the server, and restarts only the service it may"

    ip link set server-port down; sleep 15; ip link set server-port up
    works() { on laptop remote server | grep -q Operaciones; }
    within 40 works || fail "recovery after a network cut"
    pass "After 15 s without network they find each other again"
    kill -9 $server_pid; wait $server_pid 2> /dev/null || true; start server
    within 60 works || fail "recovery after a crash"
    pass "After killing the server it comes back with the same identity and its contact"
    says server "sin reinicios" status || fail "internal workers"
    kill -TERM $server_pid; wait $server_pid || fail "clean stop"
    [ ! -e "$root/server/p/control.sock" ] || fail "control socket left behind"
    pass "SIGTERM stops it cleanly"
' bash "$program"
