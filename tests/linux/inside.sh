#!/bin/sh
# Runs inside the test container (see run.ps1). setup.sh has started Xvfb, a
# real sshd, a fake database on 3306 and the stand-in gcloud. This script runs
# the test suite on Linux, then drives the real window with xdotool: real ssh,
# real ProxyCommand (through a gcloud path with a space), real -L forward.
set -u
out=/work/out
export HOME=/tmp/home
fail=0
check() { if [ "$1" = "0" ]; then echo "  ok    $2"; else echo "  FAIL  $2"; fail=$((fail+1)); fi; }
yes_if() { if eval "$1"; then echo 0; else echo 1; fi; }
db() { socat -T3 - TCP:127.0.0.1:$1 </dev/null 2>/dev/null; }
listening() { ss -ltn | grep -c ":$1 "; }
live_ssh() { ps -eo stat=,comm= | awk '$2=="ssh" && $1 !~ /^Z/' | wc -l; }
app_up() {
    cd /tmp; HOME=${2:-$HOME} nohup /work/app/CloudTunnelManager > "$out/$1.log" 2>&1 &
    for i in $(seq 1 60); do
        wid=$(xdotool search --name 'Cloud Tunnel Manager' 2>/dev/null | head -1); [ -n "$wid" ] && break; sleep 0.5
    done
    sleep 4; xdotool windowmove "$wid" 0 0 2>/dev/null; sleep 1
}
title() { xdotool getwindowname "$wid"; }
app_pid() { pgrep -x CloudTunnelMana | while read p; do [ "$(ps -o stat= -p $p | cut -c1)" != "Z" ] && echo $p; done; }

echo "== test suite on Linux"
( cd /work/tests && ./TunnelTests ) > "$out/tests.log" 2>&1
check $? "test suite ($(tail -1 "$out/tests.log"))"
( cd /work/tests && HOME=/tmp/fresh sh -c 'rm -rf /tmp/fresh; mkdir -p /tmp/fresh; ./TunnelTests' ) > "$out/tests-fresh-home.log" 2>&1
check $? "test suite with an empty home folder ($(tail -1 "$out/tests-fresh-home.log"))"

echo "== window"
app_up app1
check "$(yes_if '[ -n "$wid" ]')" "window appeared"
import -window root "$out/1-idle.png"
xdotool mousemove 614 248 click 1; sleep 8
check "$(yes_if 'title | grep -q "1 tunnel open"')" "Connect -> open ($(title))"
check "$(yes_if '[ "$(db 3307)" = "hello-from-the-database" ]')" "data flows through the real ssh -L forward on 3307"
check "$(yes_if 'grep -q "start-iap-tunnel test-bastion 22 --listen-on-stdin" /tmp/iap-args')" "ProxyCommand reached gcloud through a path with a space"
check "$(yes_if '[ -s $HOME/.local/share/CloudTunnelManager/known_hosts ]')" "host key saved under ~/.local/share"
import -window root "$out/2-connected.png"

xdotool mousemove 614 331 click 1; sleep 8
check "$(yes_if 'title | grep -q "2 tunnels open" && [ "$(db 3308)" = "hello-from-the-database" ]')" "second tunnel open at the same time"
import -window root "$out/3-two-open.png"

pkill -f '^sshd.*root'; sleep 1
check "$(yes_if 'title | grep -q "reconnecting"')" "server dropped the sessions -> reconnecting"
import -window root "$out/4-reconnecting.png"
sleep 10
check "$(yes_if 'title | grep -q "2 tunnels open" && [ "$(db 3307)" = "hello-from-the-database" ]')" "both back by themselves ($(title))"

xdotool mousemove 621 36 click 1; sleep 2
check "$(yes_if '[ "$(live_ssh)" = 0 ] && [ "$(listening 3307)" = 0 ]')" "Disconnect all ends ssh and frees the ports"

echo 4033 > /tmp/iap-mode
xdotool mousemove 614 248 click 1; sleep 8
check "$(yes_if '[ "$(title)" = "Cloud Tunnel Manager" ]')" "IAP 4033 stops the tunnel (no tunnel open: $(title))"
check "$(yes_if '[ "$(live_ssh)" = 0 ]')" "no ssh left after 4033"
import -window root "$out/5-iap-refused.png"
rm -f /tmp/iap-mode

kill -TERM $(app_pid); sleep 3
app_up app2
xdotool mousemove 614 248 click 1; sleep 8
kill -TERM $(app_pid); sleep 3
check "$(yes_if '[ "$(live_ssh)" = 0 ] && [ "$(listening 3307)" = 0 ]')" "SIGTERM to the app ends its tunnels"

app_up app3
xdotool mousemove 614 248 click 1; sleep 8
kill -KILL $(app_pid); sleep 2
check "$(yes_if '[ "$(live_ssh)" = 1 ]')" "kill -9 leaves ssh behind (expected on Linux)"
app_up app4
check "$(yes_if '[ "$(live_ssh)" = 0 ] && [ "$(listening 3307)" = 0 ]')" "next start closes the leftover tunnel"
import -window root "$out/6-leftover-closed.png"
xdotool mousemove 614 248 click 1; sleep 8
first=$(app_pid)
app_up app5
check "$(yes_if '[ "$(db 3307)" = "hello-from-the-database" ]')" "starting the app again leaves the first copy's tunnel alone"
check "$(yes_if '[ "$(app_pid | wc -l)" = 1 ] && [ "$(app_pid)" = "$first" ]')" "starting the app again does not leave a second copy running"
kill -TERM $(app_pid); sleep 3

rm -rf /tmp/alert; mkdir -p /tmp/alert
export CTM_SKIP_TOOL_SEARCH=1
app_up app6 /tmp/alert
unset CTM_SKIP_TOOL_SEARCH
sleep 2
check "$(yes_if '[ "$(xdotool search --name "Cloud Tunnel Manager" | wc -l)" -ge 2 ]')" "missing gcloud/ssh: the alert window opens"
import -window root "$out/7-missing-alert.png"
kill -TERM $(app_pid); sleep 2

echo
echo "$fail failed"
exit $fail
