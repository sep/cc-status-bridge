#!/usr/bin/env bash
# smoke.sh — prove an instance bundle end-to-end on local Docker before it
# ships: TLS against the instance CA, password auth, h2d/d2h delivery, and
# ACL isolation between bridges. No network access beyond the local daemon.
#
#   ./smoke.sh instances/rmr
set -eu

[ $# -eq 1 ] || { echo "usage: smoke.sh <instance-dir>" >&2; exit 2; }
bundle="$(cd "$1" && pwd)"
[ -f "$bundle/mosquitto.conf" ] || { echo "smoke.sh: $1 is not an instance bundle" >&2; exit 2; }

image="$(awk '/image:/ {print $2; exit}' "$bundle/docker-compose.yml")"
port="$(awk '/^listener/ {print $2; exit}' "$bundle/mosquitto.conf")"

# creds.txt lines: "device D  user U  pass P" / "bridge B  user U  pass P"
dev_id="$(awk '$1=="device" {print $2; exit}' "$bundle/out/creds.txt")"
dev_user="$(awk '$1=="device" {print $4; exit}' "$bundle/out/creds.txt")"
dev_pass="$(awk '$1=="device" {print $6; exit}' "$bundle/out/creds.txt")"
br1_user="$(awk '$1=="bridge" {print $4; exit}' "$bundle/out/creds.txt")"
br1_pass="$(awk '$1=="bridge" {print $6; exit}' "$bundle/out/creds.txt")"
br2_user="$(awk '$1=="bridge" && $4!="'"$br1_user"'" {print $4; exit}' "$bundle/out/creds.txt")"
br2_pass="$(awk '$1=="bridge" && $4!="'"$br1_user"'" {print $6; exit}' "$bundle/out/creds.txt")"

broker="csb-smoke-$$"
pass=0 fail=0
cleanup() { docker rm -f "$broker" >/dev/null 2>&1 || true; }
trap cleanup EXIT

say()  { printf '%s\n' "$*"; }
ok()   { pass=$((pass+1)); say "  PASS  $*"; }
bad()  { fail=$((fail+1)); say "  FAIL  $*"; }

# Clients run inside the broker container's network namespace, so "localhost"
# is the broker and no host port is published. --insecure skips only the
# hostname check (the cert names the real broker host, not localhost); the
# chain is still verified against the instance CA.
cli() { # cli <tool> <user> <pass> <args...>
  local tool="$1" user="$2" passwd="$3"; shift 3
  docker run --rm --network "container:$broker" -v "$bundle:/bundle:ro" \
    --entrypoint "$tool" "$image" \
    -h 127.0.0.1 -p "$port" --cafile /bundle/certs/ca.crt --insecure \
    ${user:+-u "$user"} ${passwd:+-P "$passwd"} "$@"
}

say "smoke: $bundle"
say "broker: $image on container-local :$port (device $dev_id; bridges $br1_user, $br2_user)"

docker run -d --name "$broker" -v "$bundle:/bundle:ro" \
  --entrypoint /bin/sh "$image" /bundle/entrypoint.sh >/dev/null

for i in $(seq 1 20); do
  if cli mosquitto_pub "$br1_user" "$br1_pass" -t "csb/$dev_id/h2d/$br1_user" -m '{"type":"ping","seq":0}' -q 1 >/dev/null 2>&1; then
    break
  fi
  [ "$i" -eq 20 ] && { bad "broker did not come up"; docker logs "$broker" >&2 || true; exit 1; }
  sleep 0.5
done
ok "broker up; TLS + auth connect as $br1_user"

# 1. Anonymous and wrong-password connects are refused.
if cli mosquitto_pub "" "" -t "csb/$dev_id/h2d/x" -m x >/dev/null 2>&1; then
  bad "anonymous connect was accepted"
else
  ok "anonymous connect refused"
fi
if cli mosquitto_pub "$dev_user" "wrong-password" -t "csb/$dev_id/d2h/x" -m x >/dev/null 2>&1; then
  bad "wrong password was accepted"
else
  ok "wrong password refused"
fi

# 2. Bridge -> device delivery: device subscribed to h2d/+, bridge publishes.
sub_out="$(
  { cli mosquitto_sub "$dev_user" "$dev_pass" -t "csb/$dev_id/h2d/+" -C 1 -W 10 & } 2>/dev/null
  sub_pid=$!
  sleep 1.5
  cli mosquitto_pub "$br1_user" "$br1_pass" -t "csb/$dev_id/h2d/$br1_user" -m '{"type":"ping","seq":42}' -q 1 >/dev/null 2>&1
  wait "$sub_pid" 2>/dev/null || true
)"
if [ "$sub_out" = '{"type":"ping","seq":42}' ]; then
  ok "bridge line delivered to device on h2d/$br1_user"
else
  bad "h2d delivery (got: '$sub_out')"
fi

# 3. Device -> bridge reply on the matching d2h topic.
sub_out="$(
  { cli mosquitto_sub "$br1_user" "$br1_pass" -t "csb/$dev_id/d2h/$br1_user" -C 1 -W 10 & } 2>/dev/null
  sub_pid=$!
  sleep 1.5
  cli mosquitto_pub "$dev_user" "$dev_pass" -t "csb/$dev_id/d2h/$br1_user" -m '{"type":"pong","seq":42}' -q 1 >/dev/null 2>&1
  wait "$sub_pid" 2>/dev/null || true
)"
if [ "$sub_out" = '{"type":"pong","seq":42}' ]; then
  ok "device reply delivered to $br1_user on its d2h topic"
else
  bad "d2h delivery (got: '$sub_out')"
fi

# 4. ACL isolation: bridge 2 must not receive bridge 1's replies.
sub_out="$(
  { cli mosquitto_sub "$br2_user" "$br2_pass" -t "csb/$dev_id/d2h/$br1_user" -C 1 -W 5 & } 2>/dev/null
  sub_pid=$!
  sleep 1.5
  cli mosquitto_pub "$dev_user" "$dev_pass" -t "csb/$dev_id/d2h/$br1_user" -m 'secret' -q 1 >/dev/null 2>&1
  wait "$sub_pid" 2>/dev/null || true
)"
if [ -z "$sub_out" ]; then
  ok "ACL blocks $br2_user from $br1_user's d2h topic"
else
  bad "ACL leak: $br2_user read '$sub_out' from $br1_user's d2h topic"
fi

# 5. ACL write side: a bridge cannot spoof device output.
sub_out="$(
  { cli mosquitto_sub "$dev_user" "$dev_pass" -t "csb/$dev_id/h2d/+" -C 1 -W 5 & } 2>/dev/null
  sub_pid=$!
  sleep 1.5
  cli mosquitto_pub "$br2_user" "$br2_pass" -t "csb/$dev_id/h2d/$br1_user" -m 'spoof' -q 1 >/dev/null 2>&1
  wait "$sub_pid" 2>/dev/null || true
)"
if [ -z "$sub_out" ]; then
  ok "ACL blocks $br2_user from publishing as $br1_user"
else
  bad "ACL leak: $br2_user published on $br1_user's h2d topic"
fi

say
say "smoke: $pass passed, $fail failed"
[ "$fail" -eq 0 ]
