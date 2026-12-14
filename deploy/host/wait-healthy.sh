#!/usr/bin/env bash
set -euo pipefail

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd -P)"
# shellcheck source=deploy/host/lib.sh
source "${SCRIPT_DIR}/lib.sh"

usage() {
  cat >&2 <<'EOF'
Usage: wait-healthy.sh [--private-only] <project-name> [timeout-seconds]
EOF
  exit 2
}

PRIVATE_ONLY="false"
positional=()
while [[ $# -gt 0 ]]; do
  case "$1" in
    --private-only)
      PRIVATE_ONLY="true"
      shift
      ;;
    -h|--help)
      usage
      ;;
    -*)
      printf 'Unknown option "%s".\n' "$1" >&2
      usage
      ;;
    *)
      positional+=("$1")
      shift
      ;;
  esac
done

if [[ ${#positional[@]} -lt 1 || ${#positional[@]} -gt 2 ]]; then
  usage
fi

PROJECT_NAME="${positional[0]}"
TIMEOUT_SECONDS="${positional[1]:-120}"
SRV="${ARIADNEV_SRV_ROOT:-${HOME}/srv/ariadnev-feed}"

if [[ -z "$PROJECT_NAME" ]]; then
  usage
fi
if ! [[ "$TIMEOUT_SECONDS" =~ ^[1-9][0-9]*$ ]]; then
  printf 'Invalid timeout "%s"; expected a positive integer.\n' "$TIMEOUT_SECONDS" >&2
  exit 2
fi

deadline=$((SECONDS + TIMEOUT_SECONDS))
last_summary=""

while true; do
  mapfile -t running_ids < <(docker ps -q --filter "label=com.docker.compose.project=${PROJECT_NAME}")
  mapfile -t all_ids < <(docker ps -a -q --filter "label=com.docker.compose.project=${PROJECT_NAME}")

  if [[ ${#running_ids[@]} -eq 0 ]]; then
    last_summary="no running containers found for project ${PROJECT_NAME}"
  else
    all_ready="true"
    summary_lines=()
    for cid in "${all_ids[@]}"; do
      if ! info="$(docker inspect --format '{{index .Config.Labels "com.docker.compose.service"}}|{{.State.Status}}|{{if .State.Health}}{{.State.Health.Status}}{{else}}none{{end}}|{{.State.ExitCode}}' "$cid" 2>/dev/null)"; then
        continue
      fi
      IFS='|' read -r svc status health exit_code <<< "$info"
      if [[ "$svc" == "migrate" && "$status" == "exited" && "$exit_code" == "0" ]]; then
        continue
      fi
      if [[ "$svc" == "cloudflared" ]]; then
        if [[ "$PRIVATE_ONLY" == "true" ]]; then
          continue
        fi
        if [[ "$PROJECT_NAME" == "ariadnev-feed" && ! -f "${SRV}/state/public-enabled" && "$status" != "running" ]]; then
          continue
        fi
      fi
      summary_lines+=("${svc}:${status}:${health}")
      if [[ "$status" != "running" ]]; then
        all_ready="false"
      elif [[ "$health" != "none" && "$health" != "healthy" ]]; then
        all_ready="false"
      fi
    done

    last_summary="${summary_lines[*]:-none}"
    if [[ "$all_ready" == "true" ]]; then
      printf 'Project %s healthy (%s)\n' "$PROJECT_NAME" "$last_summary"
      exit 0
    fi
  fi

  if ((SECONDS >= deadline)); then
    printf 'Timed out after %ss waiting for %s health (%s)\n' "$TIMEOUT_SECONDS" "$PROJECT_NAME" "$last_summary" >&2
    exit 1
  fi

  sleep 2
done
