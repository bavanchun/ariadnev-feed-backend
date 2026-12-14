#!/usr/bin/env bash
set -euo pipefail

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd -P)"
# shellcheck source=deploy/host/lib.sh
source "${SCRIPT_DIR}/lib.sh"

if (( EUID != 0 )) || (( $# != 0 )); then
  printf 'Run as root without arguments after quiescing both feed projects.\n' >&2
  exit 2
fi

for project in ariadnev-feed ariadnev-feed-rehearsal; do
  containers=$(/usr/bin/docker --host unix:///var/run/docker.sock ps --quiet \
    --filter "label=com.docker.compose.project=$project")
  if [[ -n "$containers" ]]; then
    printf 'Stop the running containers in %s before firewall rollback.\n' "$project" >&2
    exit 1
  fi
done

unit=ariadnev-feed-firewall.service
if [[ -f "/etc/systemd/system/$unit" ]]; then
  /usr/bin/systemctl disable --now "$unit"
fi
/usr/bin/nft destroy table inet ariadnev_feed
/usr/bin/rm -f -- /etc/ariadnev-feed-firewall.nft "/etc/systemd/system/$unit"
/usr/bin/systemctl daemon-reload
