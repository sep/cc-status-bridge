#!/bin/sh
# Boot a stock eclipse-mosquitto container from a read-only instance bundle
# mounted at /bundle (tools/broker/gen.sh). The plaintext passwd is hashed
# into a runtime copy here, so the image carries no secrets and rotation is
# "replace the bundle, restart the container".
set -eu

CFG=/mosquitto/config_rt
mkdir -p "$CFG"
cp /bundle/mosquitto.conf /bundle/acl "$CFG/"
cp /bundle/certs/server.crt /bundle/certs/server.key "$CFG/"
cp /bundle/passwd.plain "$CFG/passwd"
chmod 600 "$CFG/passwd" "$CFG/server.key"
mosquitto_passwd -U "$CFG/passwd"
chown -R mosquitto:mosquitto "$CFG" /mosquitto/data

exec mosquitto -c "$CFG/mosquitto.conf"
