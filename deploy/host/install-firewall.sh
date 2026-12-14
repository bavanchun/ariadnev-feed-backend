#!/usr/bin/env bash
set -euo pipefail

if (( EUID != 0 )) || (( $# != 0 )); then
  printf 'Run as root without arguments from the reviewed hosting bundle.\n' >&2
  exit 2
fi

host_dir="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd -P)"
unit=ariadnev-feed-firewall.service

/usr/bin/nft --check --file "$host_dir/firewall.nft"
/usr/bin/install -o root -g root -m 0644 -T "$host_dir/firewall.nft" /etc/ariadnev-feed-firewall.nft
/usr/bin/install -o root -g root -m 0644 -T "$host_dir/systemd/$unit" "/etc/systemd/system/$unit"
/usr/bin/systemctl daemon-reload
/usr/bin/systemctl restart "$unit"
/usr/bin/systemctl enable "$unit"
