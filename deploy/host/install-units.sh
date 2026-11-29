#!/usr/bin/env bash
set -euo pipefail
umask 077

SRV="${ARIADNEV_SRV_ROOT:-${HOME}/srv/ariadnev-feed}"

usage() {
  cat >&2 <<'EOF'
Usage: install-units.sh
EOF
  exit 2
}

main() {
  if [[ $# -gt 0 ]]; then
    usage
  fi

  local current_user linger
  current_user="$(id -un)"
  linger="$(loginctl show-user "$current_user" -p Linger --value 2>/dev/null || true)"
  if [[ "$linger" != "yes" ]]; then
    printf 'Refusing to install user units: lingering is not enabled for user "%s" (got "%s").\n' \
      "$current_user" "$linger" >&2
    exit 1
  fi

  local unit_dir="${SRV}/current/deploy/host/systemd"
  if [[ ! -d "$unit_dir" ]]; then
    printf 'Systemd unit directory not found: %s\n' "$unit_dir" >&2
    exit 1
  fi

  shopt -s nullglob
  local -a service_files=("${unit_dir}"/*.service)
  local -a timer_files=("${unit_dir}"/*.timer)
  shopt -u nullglob

  local -a unit_files=("${service_files[@]}" "${timer_files[@]}")
  if [[ ${#unit_files[@]} -eq 0 ]]; then
    printf 'No .service or .timer unit files found under %s\n' "$unit_dir" >&2
    exit 1
  fi

  local unit_file
  for unit_file in "${unit_files[@]}"; do
    systemctl --user link "$unit_file"
  done

  systemctl --user daemon-reload

  systemctl --user enable ariadnev-feed.service

  local timer_file
  for timer_file in "${timer_files[@]}"; do
    systemctl --user enable --now "$(basename "$timer_file")"
  done

  systemctl --user start ariadnev-feed.service

  if [[ -f "${SRV}/state/public-enabled" ]]; then
    systemctl --user enable --now ariadnev-feed-tunnel.service
  else
    systemctl --user disable --now ariadnev-feed-tunnel.service 2>/dev/null || true
  fi
}

main "$@"
