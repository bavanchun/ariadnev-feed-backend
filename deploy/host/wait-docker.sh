#!/usr/bin/env bash
set -euo pipefail
umask 077

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd -P)"
# shellcheck source=deploy/host/lib.sh
source "${SCRIPT_DIR}/lib.sh"

usage() {
  cat >&2 <<'EOF'
Usage: wait-docker.sh [timeout-seconds]
EOF
  exit 2
}

main() {
  if [[ $# -gt 1 ]]; then
    usage
  fi

  local timeout_seconds="${1:-180}"
  if [[ "$timeout_seconds" == "-h" || "$timeout_seconds" == "--help" ]]; then
    usage
  fi

  if ! [[ "$timeout_seconds" =~ ^[1-9][0-9]*$ ]]; then
    printf 'Invalid timeout "%s"; expected a positive integer.\n' "$timeout_seconds" >&2
    exit 2
  fi

  local deadline=$((SECONDS + timeout_seconds))
  while true; do
    if docker info >/dev/null 2>&1; then
      exit 0
    fi

    if (( SECONDS >= deadline )); then
      printf 'Timed out after %ss waiting for Docker daemon.\n' "$timeout_seconds" >&2
      exit 1
    fi

    sleep 2
  done
}

main "$@"
