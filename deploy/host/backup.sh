#!/usr/bin/env bash
set -euo pipefail
umask 077

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd -P)"
# shellcheck source=deploy/host/lib.sh
source "${SCRIPT_DIR}/lib.sh"

usage() {
  cat >&2 <<'EOF'
Usage: backup.sh --project NAME [--reason nightly|pre-deploy|pre-restore] [--dry-run] [--backup-dir DIR]
EOF
  exit 2
}

PG_CONTAINER=""
STARTED_TEMPORARILY=false
PARTIAL_FILE=""

cleanup() {
  if [[ -n "$PARTIAL_FILE" && -f "$PARTIAL_FILE" ]]; then
    rm -f "$PARTIAL_FILE" || true
  fi
  if [[ "$STARTED_TEMPORARILY" == "true" && -n "$PG_CONTAINER" ]]; then
    docker stop "$PG_CONTAINER" >/dev/null 2>&1 || true
  fi
}
trap cleanup EXIT

resolve_postgres_container() {
  local project="$1"
  local cid
  cid="$(docker compose -p "$project" ps -a -q postgres 2>/dev/null | head -n1 || true)"
  if [[ -z "$cid" ]]; then
    cid="$(docker ps -a -q \
      --filter "label=com.docker.compose.project=${project}" \
      --filter "label=com.docker.compose.service=postgres" | head -n1 || true)"
  fi
  printf '%s\n' "$cid"
}

wait_for_postgres_ready() {
  local cid="$1"
  local deadline=$((SECONDS + 60))
  while true; do
    if docker exec "$cid" pg_isready -U postgres -d platform >/dev/null 2>&1; then
      return 0
    fi
    if (( SECONDS >= deadline )); then
      printf 'Timed out waiting for postgres container %s to become ready.\n' "$cid" >&2
      return 1
    fi
    sleep 1
  done
}

newest_dump_bytes() {
  local backup_dir="$1"
  local newest_ts=-1
  local newest_name=""
  local newest_size=0
  local file mtime size base

  shopt -s nullglob
  local files=("${backup_dir}"/platform-*.dump)
  shopt -u nullglob

  for file in "${files[@]}"; do
    [[ -f "$file" ]] || continue
    read -r mtime size < <(stat -c '%Y %s' "$file")
    base="$(basename "$file")"
    if (( mtime > newest_ts )) || { (( mtime == newest_ts )) && [[ "$base" > "$newest_name" ]]; }; then
      newest_ts="$mtime"
      newest_name="$base"
      newest_size="$size"
    fi
  done

  printf '%s\n' "$newest_size"
}

check_free_space() {
  local backup_dir="$1"
  local last_bytes required_bytes free_bytes

  last_bytes="$(newest_dump_bytes "$backup_dir")"
  required_bytes=$(( 2 * last_bytes + 1073741824 ))
  free_bytes="$(df -PB1 "$backup_dir" | awk 'NR==2 {print $4}')"

  if ! [[ "$free_bytes" =~ ^[0-9]+$ ]]; then
    printf 'Failed to determine free disk space in %s.\n' "$backup_dir" >&2
    exit 1
  fi

  if (( free_bytes < required_bytes )); then
    printf 'Insufficient free space in %s: %s bytes available, %s bytes required.\n' \
      "$backup_dir" "$free_bytes" "$required_bytes" >&2
    exit 3
  fi
}

apply_retention() {
  local backup_dir="$1"
  local dry_run="$2"

  python3 - "$backup_dir" "$dry_run" <<'PY'
from datetime import datetime, timedelta, timezone
import os
import re
import sys

backup_dir = sys.argv[1]
dry_run = sys.argv[2] == "true"

dump_re = re.compile(r"^platform-(\d{8}T\d{6}Z)-(nightly|pre-deploy)\.dump$")
nightly = []
pre_deploy = []

with os.scandir(backup_dir) as entries:
    for entry in entries:
        if not entry.is_file(follow_symlinks=False):
            continue
        match = dump_re.match(entry.name)
        if not match:
            continue
        ts_str, reason = match.groups()
        try:
            dt = datetime.strptime(ts_str, "%Y%m%dT%H%M%SZ").replace(tzinfo=timezone.utc)
        except ValueError:
            continue
        item = (dt, entry.name, entry.path)
        if reason == "nightly":
            nightly.append(item)
        elif reason == "pre-deploy":
            pre_deploy.append(item)

nightly.sort(key=lambda x: (x[0], x[1]), reverse=True)
pre_deploy.sort(key=lambda x: (x[0], x[1]), reverse=True)

keep_paths = set()

for _, _, path in nightly[:14]:
    keep_paths.add(path)

if nightly:
    newest_dt = nightly[0][0]
    anchor_monday = newest_dt.date() - timedelta(days=newest_dt.isoweekday() - 1)
    target_weeks = {
        (anchor_monday - timedelta(weeks=offset)).strftime("%G-W%V")
        for offset in range(8)
    }
    seen_weeks = set()
    for dt, _, path in nightly:
        iso_week = dt.strftime("%G-W%V")
        if iso_week in target_weeks and iso_week not in seen_weeks:
            seen_weeks.add(iso_week)
            keep_paths.add(path)

for _, _, path in pre_deploy[:5]:
    keep_paths.add(path)

candidates = sorted(nightly + pre_deploy, key=lambda x: (x[0], x[1]))
for _, _, path in candidates:
    if path in keep_paths:
        continue
    if dry_run:
        print(f"would delete {path}")
    else:
        os.remove(path)
        sha_path = f"{path}.sha256"
        if os.path.exists(sha_path):
            os.remove(sha_path)
PY
}

main() {
  local project=""
  local reason="nightly"
  local dry_run="false"
  local backup_dir="${HOME}/srv/ariadnev-feed/backups"

  while [[ $# -gt 0 ]]; do
    case "$1" in
      --project)
        [[ $# -ge 2 ]] || usage
        project="$2"
        shift 2
        ;;
      --reason)
        [[ $# -ge 2 ]] || usage
        reason="$2"
        shift 2
        ;;
      --backup-dir)
        [[ $# -ge 2 ]] || usage
        backup_dir="$2"
        shift 2
        ;;
      --dry-run)
        dry_run="true"
        shift
        ;;
      -h|--help)
        usage
        ;;
      *)
        usage
        ;;
    esac
  done

  if [[ -z "$project" || -z "$backup_dir" ]]; then
    usage
  fi

  case "$reason" in
    nightly|pre-deploy|pre-restore)
      ;;
    *)
      printf 'Invalid --reason "%s"; expected nightly, pre-deploy, or pre-restore.\n' "$reason" >&2
      exit 2
      ;;
  esac

  if [[ ! -d "$backup_dir" ]]; then
    mkdir -p "$backup_dir"
    chmod 0700 "$backup_dir"
  fi

  if [[ "$dry_run" == "true" ]]; then
    apply_retention "$backup_dir" "true"
    exit 0
  fi

  check_free_space "$backup_dir"

  PG_CONTAINER="$(resolve_postgres_container "$project")"
  if [[ -z "$PG_CONTAINER" ]]; then
    if docker volume inspect "${project}_pg-data" >/dev/null 2>&1; then
      printf 'Error: volume "%s_pg-data" exists without a postgres container; refusing to skip backup.\n' "$project" >&2
    else
      printf 'Error: no postgres container found for project "%s".\n' "$project" >&2
    fi
    exit 1
  fi

  local pg_state
  pg_state="$(docker inspect --format '{{.State.Status}}' "$PG_CONTAINER")"
  if [[ "$pg_state" != "running" ]]; then
    require_feed_firewall "$project"
    docker start "$PG_CONTAINER" >/dev/null
    STARTED_TEMPORARILY=true
  fi

  wait_for_postgres_ready "$PG_CONTAINER"

  local ts fname final_path
  ts="$(date -u +%Y%m%dT%H%M%SZ)"
  fname="platform-${ts}-${reason}.dump"
  PARTIAL_FILE="${backup_dir}/.${fname}.partial"
  final_path="${backup_dir}/${fname}"

  docker exec "$PG_CONTAINER" pg_dump -U postgres -d platform --format=custom > "$PARTIAL_FILE"
  docker exec -i "$PG_CONTAINER" pg_restore --list < "$PARTIAL_FILE" >/dev/null

  chmod 0600 "$PARTIAL_FILE"
  mv -f "$PARTIAL_FILE" "$final_path"
  PARTIAL_FILE=""

  (
    cd "$backup_dir"
    sha256sum "$fname" > "${fname}.sha256"
    chmod 0600 "${fname}.sha256"
  )

  printf '%s\n' "$final_path"

  if [[ "$reason" == "nightly" ]]; then
    apply_retention "$backup_dir" "false"
  fi
}

main "$@"
