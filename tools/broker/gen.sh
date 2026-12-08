#!/usr/bin/env bash
# gen.sh — generate one claude-status MQTT broker instance bundle.
# See README.md in this directory; spec in FIRMWARE.md §8 (v1.5).
#
# Works with macOS bash 3.2 and LibreSSL as well as GNU bash / OpenSSL.
# Needs: openssl, python3.
set -eu

usage() {
  cat >&2 <<'EOF'
usage: gen.sh --name NAME --host HOST [--san HOST]...
              --device ID [--device ID]... --bridge ID [--bridge ID]...
              [--wifi-ssid SSID --wifi-psk PSK] [--port N] [--out DIR] [--force]

  --name     instance name (directory + CA CN)
  --host     broker address the clients will dial (IP or DNS); first SAN
  --san      extra subjectAltName entries for the server certificate
  --device   display device slug (1-32 of a-z 0-9 '-'); repeatable
  --bridge   bridge machine slug (same alphabet); repeatable
  --wifi-ssid / --wifi-psk
             baked into the device provision line; placeholders if omitted
  --port     broker TLS port (default 8883)
  --out      output directory (default instances/NAME next to this script)
  --force    overwrite an existing bundle (new CA: re-provision everything)
EOF
  exit 2
}

here="$(cd "$(dirname "$0")" && pwd)"
name="" host="" port=8883 out="" force=0 wifi_ssid="" wifi_psk=""
sans=() devices=() bridges=()

while [ $# -gt 0 ]; do
  case "$1" in
    --name)      name="$2"; shift 2 ;;
    --host)      host="$2"; shift 2 ;;
    --san)       sans+=("$2"); shift 2 ;;
    --device)    devices+=("$2"); shift 2 ;;
    --bridge)    bridges+=("$2"); shift 2 ;;
    --wifi-ssid) wifi_ssid="$2"; shift 2 ;;
    --wifi-psk)  wifi_psk="$2"; shift 2 ;;
    --port)      port="$2"; shift 2 ;;
    --out)       out="$2"; shift 2 ;;
    --force)     force=1; shift ;;
    *) usage ;;
  esac
done

[ -n "$name" ] && [ -n "$host" ] || usage
[ ${#devices[@]} -ge 1 ] || { echo "gen.sh: at least one --device" >&2; usage; }
[ ${#bridges[@]} -ge 1 ] || { echo "gen.sh: at least one --bridge" >&2; usage; }

slug_ok() { printf '%s' "$1" | LC_ALL=C grep -Eq '^[a-z0-9]([a-z0-9-]{0,30}[a-z0-9])?$'; }
for id in "$name" "${devices[@]}" "${bridges[@]}"; do
  slug_ok "$id" || { echo "gen.sh: '$id' is not a slug (1-32 of a-z 0-9 '-', no edge hyphens)" >&2; exit 2; }
done

out="${out:-$here/instances/$name}"
if [ -e "$out" ] && [ "$force" -ne 1 ]; then
  echo "gen.sh: $out exists; pass --force to regenerate (new CA => re-provision every client)" >&2
  exit 1
fi
rm -rf "$out"
mkdir -p "$out/certs" "$out/out"
chmod 700 "$out"

# ----------------------------------------------------------------- SAN list
# IP entries must be typed IP:, names DNS:.
san_entry() {
  if printf '%s' "$1" | LC_ALL=C grep -Eq '^[0-9]+\.[0-9]+\.[0-9]+\.[0-9]+$'; then
    printf 'IP:%s' "$1"
  else
    printf 'DNS:%s' "$1"
  fi
}
san_list="$(san_entry "$host")"
if [ ${#sans[@]} -gt 0 ]; then
  for s in "${sans[@]}"; do san_list="$san_list,$(san_entry "$s")"; done
fi

# ----------------------------------------------------------------- certs
certs="$out/certs"
days=3650

openssl ecparam -name prime256v1 -genkey -noout -out "$certs/ca.key"
openssl req -x509 -new -key "$certs/ca.key" -sha256 -days "$days" \
  -subj "/CN=csb-$name CA" -out "$certs/ca.crt" \
  -config <(printf '[req]\ndistinguished_name=dn\nx509_extensions=v3\n[dn]\n[v3]\nbasicConstraints=critical,CA:TRUE,pathlen:0\nkeyUsage=critical,keyCertSign,cRLSign\nsubjectKeyIdentifier=hash\n')

openssl ecparam -name prime256v1 -genkey -noout -out "$certs/server.key"
openssl req -new -key "$certs/server.key" -subj "/CN=$host" -out "$certs/server.csr"
openssl x509 -req -in "$certs/server.csr" -CA "$certs/ca.crt" -CAkey "$certs/ca.key" \
  -CAcreateserial -days "$days" -sha256 -out "$certs/server.crt" \
  -extfile <(printf 'basicConstraints=CA:FALSE\nkeyUsage=critical,digitalSignature\nextendedKeyUsage=serverAuth\nsubjectAltName=%s\n' "$san_list")
rm -f "$certs/server.csr" "$certs/ca.srl" "$out/certs/.srl" 2>/dev/null || true
chmod 600 "$certs"/*.key

# ----------------------------------------------------------------- credentials
newpass() { openssl rand -base64 24 | tr -d '\n'; }

: > "$out/passwd.plain"
: > "$out/acl"
: > "$out/out/creds.txt"
chmod 600 "$out/passwd.plain" "$out/out/creds.txt"

dev_users=() dev_passes=()
for d in "${devices[@]}"; do
  u="dev-$d"; p="$(newpass)"
  dev_users+=("$u"); dev_passes+=("$p")
  printf '%s:%s\n' "$u" "$p" >> "$out/passwd.plain"
  printf 'device %s  user %s  pass %s\n' "$d" "$u" "$p" >> "$out/out/creds.txt"
  {
    printf 'user %s\n' "$u"
    printf 'topic read csb/%s/h2d/+\n' "$d"
    printf 'topic write csb/%s/d2h/+\n' "$d"
    printf 'topic write csb/%s/presence\n' "$d"
    printf '\n'
  } >> "$out/acl"
done

br_users=() br_passes=()
for b in "${bridges[@]}"; do
  u="br-$b"; p="$(newpass)"
  br_users+=("$u"); br_passes+=("$p")
  printf '%s:%s\n' "$u" "$p" >> "$out/passwd.plain"
  printf 'bridge %s  user %s  pass %s\n' "$b" "$u" "$p" >> "$out/out/creds.txt"
  {
    printf 'user %s\n' "$u"
    for d in "${devices[@]}"; do
      printf 'topic write csb/%s/h2d/%s\n' "$d" "$u"
      printf 'topic read csb/%s/d2h/%s\n' "$d" "$u"
      printf 'topic read csb/%s/presence\n' "$d"
    done
    printf '\n'
  } >> "$out/acl"
done

# ----------------------------------------------------------------- static files
sed "s/@PORT@/$port/g" "$here/templates/mosquitto.conf" > "$out/mosquitto.conf"
sed "s/@PORT@/$port/g" "$here/templates/docker-compose.yml" > "$out/docker-compose.yml"
cp "$here/templates/entrypoint.sh" "$out/entrypoint.sh"
chmod 755 "$out/entrypoint.sh"

# ----------------------------------------------------------------- client configs
# JSON built by python3 so the CA PEM and any awkward password characters
# are escaped correctly.
i=0
for d in "${devices[@]}"; do
  OUT_DIR="$out" DEV="$d" USER_="${dev_users[$i]}" PASS_="${dev_passes[$i]}" \
  HOST_="$host" PORT_="$port" SSID_="$wifi_ssid" PSK_="$wifi_psk" \
  python3 - <<'PY'
import json, os
out = os.environ["OUT_DIR"]
ca = open(os.path.join(out, "certs", "ca.crt")).read()
wifi = {"ssid": os.environ["SSID_"] or "YOUR_WIFI_SSID",
        "psk":  os.environ["PSK_"]  or "YOUR_WIFI_PSK"}
line = {"type": "provision",
        "wifi": wifi,
        "mqtt": {"host": os.environ["HOST_"], "port": int(os.environ["PORT_"]),
                 "user": os.environ["USER_"], "pass": os.environ["PASS_"],
                 "device": os.environ["DEV"], "ca": ca, "enabled": True}}
path = os.path.join(out, "out", f"device-{os.environ['DEV']}.ndjson")
with open(path, "w") as f:
    f.write(json.dumps(line, separators=(",", ":")) + "\n")
os.chmod(path, 0o600)
PY
  i=$((i + 1))
done

first_device="${devices[0]}"
i=0
for b in "${bridges[@]}"; do
  OUT_DIR="$out" BR="$b" USER_="${br_users[$i]}" PASS_="${br_passes[$i]}" \
  HOST_="$host" PORT_="$port" DEV="$first_device" \
  python3 - <<'PY'
import json, os, shutil
out = os.environ["OUT_DIR"]
br  = os.environ["BR"]
frag = {"Bridge": {"Transport": "mqtt",
                   "Mqtt": {"Host": os.environ["HOST_"], "Port": int(os.environ["PORT_"]),
                            "Username": os.environ["USER_"], "Password": os.environ["PASS_"],
                            "CaFile": f"bridge-{br}.ca.crt",
                            "DeviceId": os.environ["DEV"]}}}
path = os.path.join(out, "out", f"bridge-{br}.appsettings.json")
with open(path, "w") as f:
    json.dump(frag, f, indent=2)
    f.write("\n")
os.chmod(path, 0o600)
shutil.copyfile(os.path.join(out, "certs", "ca.crt"),
                os.path.join(out, "out", f"bridge-{br}.ca.crt"))
PY
  i=$((i + 1))
done

cat <<EOF
Instance bundle: $out

  broker:   $host:$port  (server cert SAN: $san_list, CA csb-$name CA, 10y)
  devices:  ${devices[*]}
  bridges:  ${bridges[*]}

Next:
  ./smoke.sh $out                    # prove the bundle locally (Docker)
  ./deploy.sh $out user@$host        # ship it to the broker host
  out/device-<id>.ndjson             # -> led-panel tools/usb_send.py (over USB)
  out/bridge-<id>.appsettings.json   # -> merge into that bridge's appsettings.json
                                     #    (set CaFile to wherever you put bridge-<id>.ca.crt)

The bundle holds the CA key and every password: keep it like a key file.
EOF
