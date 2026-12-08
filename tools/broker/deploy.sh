#!/usr/bin/env bash
# deploy.sh — ship an instance bundle to a Docker host and (re)start the broker.
#
#   ./deploy.sh instances/rmr root@203.0.113.7 [remote-dir]
#
# The host needs Docker with the compose plugin, and the broker port open
# (README.md "Droplet one-time setup"). Re-running after gen.sh --force is
# the rotation story. out/ (client configs, creds summary) never leaves
# this machine.
set -eu

[ $# -ge 2 ] || { echo "usage: deploy.sh <instance-dir> <ssh-target> [remote-dir]" >&2; exit 2; }
bundle="$1"
target="$2"
[ -f "$bundle/docker-compose.yml" ] || { echo "deploy.sh: $bundle is not an instance bundle" >&2; exit 2; }
name="$(basename "$bundle")"
remote="${3:-csb-broker/$name}"

# rsync creates the last path component but not its parents, so make the
# remote dir first. Permissions are tightened on the remote, not via
# rsync --chmod: macOS ships openrsync, which rejects the octal spec and
# silently ignores the symbolic one.
ssh "$target" "mkdir -p '$remote'"
rsync -az --delete --exclude 'out/' "$bundle/" "$target:$remote/"
ssh "$target" "chmod -R u+rwX,go-rwx '$remote' && chmod 755 '$remote/entrypoint.sh' && cd '$remote' && docker compose up -d --force-recreate && docker compose ps"

echo
echo "Broker deployed to $target:$remote."
echo "Logs:    ssh $target 'cd $remote && docker compose logs -f'"
echo "Status:  ssh $target 'cd $remote && docker compose ps'"
