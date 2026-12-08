# mqtt-link-smoke

End-to-end harness for `MqttLink` (wire v1.5), sibling of
`ssh-link-smoke`. `./run.sh` generates a throwaway instance bundle with
[`tools/broker/gen.sh`](../broker/gen.sh), boots its Mosquitto in local
Docker, then runs a device stand-in (device credentials, subscribes
`h2d/+`, answers pings, publishes retained presence) and the bridge's
real `MqttLink` (bridge credentials) against it.

Covers: TLS against the instance CA, ping→pong through the broker both
ways, and the boot_id resync rule — a presence message with a new
`boot_id` must cycle the link closed, and a reopen must pong again.

Needs Docker and the .NET SDK. Exit 0 = all pass.
