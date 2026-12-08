#!/usr/bin/env bash
# run.sh — end-to-end smoke for MqttLink against a real instance bundle:
# generates a throwaway bundle (CA, creds, ACLs), boots its broker in local
# Docker on 127.0.0.1:18883, then runs Program.cs (device stand-in + the
# bridge's actual MqttLink). Needs Docker and the .NET SDK.
set -eu

here="$(cd "$(dirname "$0")" && pwd)"
broker_dir="$here/../broker"
name="linksmoke"
bundle="$broker_dir/instances/$name"
container="csb-linksmoke-$$"
hostport=18883

cleanup() { docker rm -f "$container" >/dev/null 2>&1 || true; }
trap cleanup EXIT

"$broker_dir/gen.sh" --name "$name" --host 127.0.0.1 \
  --device panel1 --bridge smoke --force >/dev/null
image="$(awk '/image:/ {print $2; exit}' "$bundle/docker-compose.yml")"

docker run -d --name "$container" -v "$bundle:/bundle:ro" \
  -p "127.0.0.1:$hostport:8883" \
  --entrypoint /bin/sh "$image" /bundle/entrypoint.sh >/dev/null
echo "broker: $image on 127.0.0.1:$hostport (bundle $bundle)"

dev_user="$(awk '$1=="device" {print $4; exit}' "$bundle/out/creds.txt")"
dev_pass="$(awk '$1=="device" {print $6; exit}' "$bundle/out/creds.txt")"
br_user="$(awk '$1=="bridge" {print $4; exit}' "$bundle/out/creds.txt")"
br_pass="$(awk '$1=="bridge" {print $6; exit}' "$bundle/out/creds.txt")"

sleep 2
# No exec: the EXIT trap must still fire to remove the broker container.
dotnet run --project "$here" -c Release -- \
  127.0.0.1 "$hostport" "$br_user" "$br_pass" "$bundle/certs/ca.crt" \
  panel1 "$dev_user" "$dev_pass"
