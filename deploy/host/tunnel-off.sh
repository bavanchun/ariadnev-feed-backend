#!/usr/bin/env bash
set -euo pipefail
umask 077

SRV="${ARIADNEV_SRV_ROOT:-${HOME}/srv/ariadnev-feed}"

usage() {
  cat >&2 <<'EOF'
Usage: tunnel-off.sh
EOF
  exit 2
}

main() {
  if [[ $# -gt 0 ]]; then
    usage
  fi

  rm -f "${SRV}/state/public-enabled"

  if systemctl --user list-unit-files ariadnev-feed-tunnel.service --no-legend 2>/dev/null \
    | grep -q ariadnev-feed-tunnel.service; then
    systemctl --user disable --now ariadnev-feed-tunnel.service || true
  fi

  local running_cf
  running_cf="$(docker ps -q \
    --filter "label=com.docker.compose.project=ariadnev-feed" \
    --filter "label=com.docker.compose.service=cloudflared" || true)"
  if [[ -n "$running_cf" ]]; then
    docker compose -p ariadnev-feed stop cloudflared
  fi
}

main "$@"
