#!/usr/bin/env bash
set -euo pipefail
umask 077

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd -P)"
# shellcheck source=deploy/host/lib.sh
source "${SCRIPT_DIR}/lib.sh"

SRV="${ARIADNEV_SRV_ROOT:-${HOME}/srv/ariadnev-feed}"
CREATED_PUBLIC_MARKER="false"
TUNNEL_ENABLED_OK="false"

cleanup_marker() {
  if [[ "$CREATED_PUBLIC_MARKER" == "true" && "$TUNNEL_ENABLED_OK" != "true" ]]; then
    rm -f "${SRV}/state/public-enabled"
  fi
}
trap cleanup_marker EXIT

usage() {
  cat >&2 <<'EOF'
Usage: tunnel-on.sh
EOF
  exit 2
}

main() {
  if [[ $# -gt 0 ]]; then
    usage
  fi

  local tag_file="${SRV}/state/deployed-tag"
  if [[ ! -f "$tag_file" ]]; then
    printf 'Cannot enable tunnel: %s does not exist.\n' "$tag_file" >&2
    exit 1
  fi

  local deployed_tag
  deployed_tag="$(tr -d '[:space:]' < "$tag_file")"
  if [[ -z "$deployed_tag" ]]; then
    printf 'Cannot enable tunnel: %s is empty.\n' "$tag_file" >&2
    exit 1
  fi

  require_feed_firewall
  if ! ref_exists ARIADNEV_PROD_CLOUDFLARE_TUNNEL_TOKEN; then
    printf 'Cannot enable tunnel: ARIADNEV_PROD_CLOUDFLARE_TUNNEL_TOKEN secret ref is missing.\n' >&2
    exit 1
  fi

  mkdir -p "${SRV}/state"
  chmod 0700 "${SRV}/state"
  if [[ ! -e "${SRV}/state/public-enabled" ]]; then
    CREATED_PUBLIC_MARKER="true"
  fi
  : > "${SRV}/state/public-enabled"
  chmod 0600 "${SRV}/state/public-enabled"

  export ARIADNEV_DEPLOY_CONTEXT=release
  "${SCRIPT_DIR}/compose-up.sh" --project production "$deployed_tag"

  local unit_files_out
  unit_files_out="$(systemctl --user list-unit-files ariadnev-feed.service ariadnev-feed-tunnel.service --no-legend 2>/dev/null || true)"
  if grep -Eq 'ariadnev-feed(-tunnel)?\.service' <<< "$unit_files_out"; then
    if ! grep -q 'ariadnev-feed-tunnel\.service' <<< "$unit_files_out"; then
      local tunnel_unit="${SRV}/current/deploy/host/systemd/ariadnev-feed-tunnel.service"
      if [[ ! -f "$tunnel_unit" ]]; then
        tunnel_unit="${SCRIPT_DIR}/systemd/ariadnev-feed-tunnel.service"
      fi
      if [[ -f "$tunnel_unit" ]]; then
        systemctl --user link "$tunnel_unit"
        systemctl --user daemon-reload
      fi
    fi

    unit_files_out="$(systemctl --user list-unit-files ariadnev-feed-tunnel.service --no-legend 2>/dev/null || true)"
    if grep -q 'ariadnev-feed-tunnel\.service' <<< "$unit_files_out"; then
      systemctl --user enable --now ariadnev-feed-tunnel.service
    fi
  fi

  TUNNEL_ENABLED_OK="true"
}

main "$@"
