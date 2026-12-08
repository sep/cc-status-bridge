# tools/broker — per-instance MQTT broker generator (wire v1.5)

Generates everything one claude-status instance needs to run its own
Mosquitto broker on any Docker host (a $6 DigitalOcean droplet, a home
server, a NUC in a closet), so bridges and displays on networks that
cannot see each other all meet at the broker. The moving parts and the
topic/ACL scheme are specified in [`FIRMWARE.md`](../../FIRMWARE.md)
§8 "Remote link over MQTT (v1.5)" — this directory is the reference
implementation of its "Broker requirements".

One `gen.sh` run emits one **instance bundle**: a directory that is the
single source of truth for that instance's trust. Everything agrees by
construction — the CA baked into the device's provision line is the CA
the bundle's server certificate chains to is the CA in the bridge's
`appsettings.json` fragment.

```
instances/<name>/
  certs/ca.crt ca.key server.crt server.key   private CA + broker cert (EC P-256, 10y)
  passwd.plain                                mosquitto users (hashed in-container at boot)
  acl                                         explicit per-identity topic grants
  mosquitto.conf                              TLS 1.2+, no anonymous, persistence on
  entrypoint.sh docker-compose.yml            stock eclipse-mosquitto:2 + this bundle
  out/
    device-<id>.ndjson                        provision line → led-panel tools/usb_send.py
    bridge-<id>.appsettings.json              merge into the bridge's appsettings.json
    bridge-<id>.ca.crt                        copy of the CA for the bridge machine
    creds.txt                                 every generated credential, chmod 600
```

**The whole bundle is secret material** (CA key, passwords). It is
gitignored here; treat it like a key file when you move it.

## Usage

```sh
# 1. Generate an instance (device ids and bridge ids are your choice of slug):
./gen.sh --name rmr --host 203.0.113.7 \
         --device panel1 \
         --bridge mbp --bridge win-desk \
         --wifi-ssid PanelNet --wifi-psk 'hunter22hunter22'

# 2. Prove the bundle works before it leaves the building (needs local Docker):
./smoke.sh instances/rmr

# 3. Put it on the droplet (Docker + compose plugin installed, port 8883 open):
./deploy.sh instances/rmr root@203.0.113.7

# 4. Provision the display over USB (led-panel repo):
python tools/usb_send.py /dev/cu.usbmodem101 "$(cat instances/rmr/out/device-panel1.ndjson)" --wait 10

# 5. Point each bridge at the broker: merge out/bridge-<id>.appsettings.json
#    into that machine's appsettings.json, put bridge-<id>.ca.crt where its
#    CaFile points, restart the bridge (or use the Manage display… window).
```

`--host` takes the broker's public IP or DNS name and lands in the
server certificate's SAN; add `--san` for extras (e.g. a future DNS
name next to today's IP). `--wifi-ssid`/`--wifi-psk` are optional —
without them the provision line carries placeholders to edit by hand.
Re-running with the same `--name` refuses to overwrite unless you pass
`--force` (which regenerates *everything*, CA included: every client
must then be re-provisioned).

## Droplet one-time setup

```sh
# Ubuntu: install Docker + compose plugin, open the MQTT TLS port
curl -fsSL https://get.docker.com | sh
ufw allow 8883/tcp
```

`deploy.sh` rsyncs the bundle (minus `out/`) to `~/csb-broker/<name>`
on the target and runs `docker compose up -d`. Redeploying after a
`gen.sh --force` is the rotation story: new CA, new certs, new
passwords, one command, then re-provision the clients.

## Design notes

- **Own CA, not Let's Encrypt.** Clients pin this CA and nothing else
  (the device stores it in NVS; the bridge reads `CaFile` and skips
  the OS trust store). No public DNS requirement, no 90-day renewals,
  and provisioning the CA *is* the trust decision — the v1.5 analogue
  of v1.4's host-key pin.
- **Secrets stay out of the image.** The container is stock
  `eclipse-mosquitto` (version-pinned in `docker-compose.yml`; see
  MAINTENANCE.md); the bundle rides in as a read-only mount, and the
  entrypoint hashes `passwd.plain` with `mosquitto_passwd -U` into a
  runtime copy at boot. No registry hygiene to get wrong, nothing to
  rebuild on rotation.
- **ACLs are explicit, never pattern-based.** A device credential can
  only serve its own topics; a bridge credential can only drive the
  display and read replies addressed to it. See the ACL shape in
  FIRMWARE.md §8 (v1.5), "Broker requirements".
