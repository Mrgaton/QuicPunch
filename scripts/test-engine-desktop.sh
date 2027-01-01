#!/usr/bin/env bash
# QuicNet de escritorio de verdad: el guardián, el núcleo y la ventana, cada uno en su proceso. Se mata la ventana, el núcleo y
# el guardián y se comprueba qué sigue en marcha, y una versión nueva tiene que confirmar que abre.
# Necesita Linux con sway, dbus-run-session, jq, iproute2, GTK 3 y WebKitGTK, pero no root: usa un escritorio sin pantalla, un
# perfil temporal y una red sin salida. No toca el QuicNet ni el escritorio de este equipo.
#   scripts/test-engine-desktop.sh /ruta/QuicNet
set -euo pipefail
if [[ $# -ne 1 ]]; then echo "Uso: $0 /ruta/QuicNet" >&2; exit 2; fi
program=$(realpath "$1"); root=$(mktemp -d); trap 'rm -rf -- "$root"' EXIT
mkdir -p "$root/home/.config" "$root/home/.local/share"; mkdir -m 700 "$root/run"
env -u DISPLAY -u WAYLAND_DISPLAY -u DBUS_SESSION_BUS_ADDRESS -u SWAYSOCK -u HYPRLAND_INSTANCE_SIGNATURE -u XDG_SESSION_ID \
    HOME="$root/home" XDG_CONFIG_HOME="$root/home/.config" XDG_DATA_HOME="$root/home/.local/share" XDG_RUNTIME_DIR="$root/run" \
    WLR_BACKENDS=headless WLR_LIBINPUT_NO_DEVICES=1 WLR_RENDERER=pixman LIBGL_ALWAYS_SOFTWARE=1 WEBKIT_DISABLE_DMABUF_RENDERER=1 GIO_USE_VFS=local XDG_SESSION_TYPE=wayland \
    unshare --user --map-current-user --keep-caps --net --mount --pid --fork --kill-child --mount-proc dbus-run-session -- bash -euo pipefail -s "$program" "$root" 2> "$root/dbus.log" <<'LAB'
program=$1 root=$2
exec 2>&1
ip link set lo up
# Los sockets de X11 del escritorio de verdad no pueden verse desde aquí.
mkdir -p /tmp/.X11-unix; mount -t tmpfs -o mode=1777 tmpfs /tmp/.X11-unix
echo 'output HEADLESS-1 resolution 1400x900' > "$root/sway.conf"
sway -c "$root/sway.conf" > "$root/sway.log" 2>&1 &
pass() { echo "PASS $1 (${SECONDS} s)"; }
fail() { echo "FAIL $1"; ps -eo pid,ppid,stat,args | grep -v 'ps -eo'; "$program" status || true; cat "$data/last-crash.txt" 2>/dev/null | head -40; tail -5 "$root/sway.log"; exit 1; }
within() { local limit=$((SECONDS + $1)); shift; until "$@" > /dev/null 2>&1; do [ $SECONDS -lt $limit ] || return 1; sleep 0.1; done; }
data=$root/home/none
within 10 ls "$root"/run/wayland-1 && within 5 ls "$root"/run/sway-ipc.*.sock || fail "sway starts"
export WAYLAND_DISPLAY=wayland-1 SWAYSOCK; SWAYSOCK=$(ls "$root"/run/sway-ipc.*.sock)
within 5 ls /tmp/.X11-unix/X* && export DISPLAY && DISPLAY=:$(ls /tmp/.X11-unix | head -1 | tr -d X) || echo "SKIP Xwayland"
# El papel de cada proceso, por sus argumentos.
pids() { pgrep -f -- "QuicNet(\.dll)? --$1" || true; }
pid() { pids "$1" | head -1; }
running() { [ -n "$(pids "$1")" ]; }
gone() { ! running "$1"; }
shown() { [ "$(swaymsg -t get_tree | jq '[.. | objects | select(.pid? and .name? == "QuicNet")] | length')" = "$1" ]; }
# La página de la ventana mantiene una conexión con el núcleo.
loaded() { ss -Htnp state established | grep -q "pid=$(pid engine-core),"; }
changed() { local now; now=$(pid "$1"); [ -n "$now" ] && [ "$now" != "$2" ]; }

"$program" & launcher=$!
within 30 shown 1 || fail "the first launch opens a window"
wait $launcher || fail "the launcher ends well"
running engine-guard && running engine-core && running window || fail "three processes"
pass "Opening QuicNet starts the guardian, the core and a window, and the launcher ends"
"$program" status | grep -q "QuicNet" || fail "status"
data=$(ls -d "$root"/home/*/QuicPunch*/profile-v2 "$root"/home/.*/*/profile-v2 2>/dev/null | head -1 || true)
[ "$(stat -c %a "$data/control.sock")" = 600 ] && [ ! -e "$data/desktop-url.txt" ] || fail "the local channel is private"
"$program" qp://prueba; sleep 1; shown 1 || fail "a second launch reuses the window"
pass "Commands and a second launch use the core that is running"
within 20 loaded || fail "the page loads"

core=$(pid engine-core) window=$(pid window)
kill -9 $window
within 20 changed window $window && within 20 shown 1 && [ "$(pid engine-core)" = $core ] || fail "the window comes back"
pass "If the window crashes the core goes on and opens it again"
window=$(pid window)
kill -9 $core
within 20 changed engine-core $core && within 20 "$program" status && within 20 loaded && [ "$(pid window)" = $window ] && shown 1 || fail "the core comes back"
pass "If the core crashes the guardian starts it again and the same window reconnects"

core=$(pid engine-core)
"$program" restart > /dev/null; within 20 changed engine-core $core && within 20 loaded && [ "$(pid window)" = $window ] || fail "restart"
pass "A restart keeps the window"
kill -9 "$(pid engine-guard)"; sleep 1
"$program" status > /dev/null && shown 1 || fail "the core lives without its guardian"
"$program" stop > /dev/null; within 5 gone engine-core && within 5 gone window && within 5 gone engine-guard || fail "stop"
pass "Stopping it closes everything and leaves nothing behind"

"$program" start > /dev/null; running engine-core && gone window || fail "start without a window"
"$program" > /dev/null; within 20 shown 1 && within 20 loaded || fail "opening it later"
swaymsg '[title="QuicNet"] kill' > /dev/null
within 10 gone window || fail "closing the window frees its process"
pass "It can run without a window, and closing one ends its process"
"$program" stop > /dev/null 2>&1 || true; within 15 gone engine-core && within 5 gone engine-guard || fail "end"

"$program" --update-health "$root/healthy" --background > /dev/null 2>&1 & update=$!
within 40 ls "$root/healthy" || fail "the new version confirms that it opens"
within 15 gone window && shown 0 && "$program" status > /dev/null && kill -0 $update || fail "and stays out of sight"
pass "An updated version confirms that its page loads and stays in the background"
"$program" stop > /dev/null; within 10 gone engine-core; wait $update || fail "the updated version ends well"
# Si quien la instaló mata al guardián antes de la confirmación, no puede quedar un núcleo suelto.
"$program" --update-health /nowhere/healthy --background > /dev/null 2>&1 & update=$!
within 20 running engine-core || fail "second update"
kill -9 $update; within 10 gone engine-core || fail "an update that is undone leaves no core behind"
pass "An update that is undone leaves nothing running"
LAB
