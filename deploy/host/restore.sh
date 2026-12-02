#!/usr/bin/env bash
set -euo pipefail
umask 077

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd -P)"
# shellcheck source=deploy/host/lib.sh
source "${SCRIPT_DIR}/lib.sh"

usage() {
  cat >&2 <<'EOF'
Usage: restore.sh <dump-file> --confirm-production-restore [--project NAME] [--backup-dir DIR]
EOF
  exit 2
}

PG_CONTAINER=""
TOC_FILE=""

cleanup() {
  if [[ -n "$TOC_FILE" && -n "$PG_CONTAINER" ]]; then
    docker exec "$PG_CONTAINER" rm -f "$TOC_FILE" >/dev/null 2>&1 || true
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
    if docker exec "$cid" pg_isready -U postgres -d postgres >/dev/null 2>&1; then
      return 0
    fi
    if (( SECONDS >= deadline )); then
      printf 'Timed out waiting for postgres container %s to become ready.\n' "$cid" >&2
      return 1
    fi
    sleep 1
  done
}

main() {
  local project="ariadnev-feed"
  local backup_dir="${HOME}/srv/ariadnev-feed/backups"
  local confirm="false"
  local dump_file=""

  while [[ $# -gt 0 ]]; do
    case "$1" in
      --project)
        [[ $# -ge 2 ]] || usage
        project="$2"
        shift 2
        ;;
      --backup-dir)
        [[ $# -ge 2 ]] || usage
        backup_dir="$2"
        shift 2
        ;;
      --confirm-production-restore)
        confirm="true"
        shift
        ;;
      -h|--help)
        usage
        ;;
      -*)
        usage
        ;;
      *)
        if [[ -n "$dump_file" ]]; then
          usage
        fi
        dump_file="$1"
        shift
        ;;
    esac
  done

  if [[ -z "$dump_file" || -z "$project" || -z "$backup_dir" ]]; then
    usage
  fi

  printf 'Target project: %s\n' "$project"

  if [[ "$confirm" != "true" ]]; then
    printf 'Refusing restore without --confirm-production-restore.\n' >&2
    exit 2
  fi

  if [[ ! -f "$dump_file" || ! -r "$dump_file" ]]; then
    printf 'Dump file not found or unreadable: %s\n' "$dump_file" >&2
    exit 1
  fi

  local abs_dump
  abs_dump="$(cd "$(dirname "$dump_file")" && pwd -P)/$(basename "$dump_file")"
  local sha_file="${abs_dump}.sha256"

  if [[ ! -f "$sha_file" || ! -r "$sha_file" ]]; then
    printf 'Checksum file not found or unreadable: %s\n' "$sha_file" >&2
    exit 1
  fi

  printf 'Step 1/6: Verifying checksum for %s...\n' "$abs_dump"
  (
    cd "$(dirname "$abs_dump")"
    sha256sum -c "$(basename "$sha_file")" >/dev/null
  )

  require_feed_firewall "$project"
  printf 'Step 2/6: Taking pre-restore backup...\n'
  bash "${SCRIPT_DIR}/backup.sh" --project "$project" --reason pre-restore --backup-dir "$backup_dir"

  printf 'Step 3/6: Stopping running api and ingestion services...\n'
  local ps_out=""
  ps_out="$(docker ps -a --filter "label=com.docker.compose.project=${project}" --format '{{.Label "com.docker.compose.service"}}|{{.State}}')"
  local -a stopped_services=()
  local svc status
  while IFS='|' read -r svc status; do
    [[ -n "$svc" ]] || continue
    if [[ ( "$svc" == "api" || "$svc" == "ingestion" ) && ( "$status" == "running" || "$status" == "restarting" ) ]]; then
      if [[ " ${stopped_services[*]-} " != *" ${svc} "* ]]; then
        stopped_services+=("$svc")
      fi
    fi
  done <<< "$ps_out"
  if [[ ${#stopped_services[@]} -gt 0 ]]; then
    docker compose -p "$project" stop "${stopped_services[@]}"
  fi

  printf 'Step 4/6: Ensuring postgres is running and recreating platform database...\n'
  PG_CONTAINER="$(resolve_postgres_container "$project")"
  if [[ -z "$PG_CONTAINER" ]]; then
    printf 'Error: no postgres container found for project "%s".\n' "$project" >&2
    exit 1
  fi

  local pg_state
  pg_state="$(docker inspect --format '{{.State.Status}}' "$PG_CONTAINER")"
  if [[ "$pg_state" != "running" ]]; then
    require_feed_firewall "$project"
    docker start "$PG_CONTAINER" >/dev/null
  fi
  wait_for_postgres_ready "$PG_CONTAINER"

  docker exec "$PG_CONTAINER" psql -U postgres -d postgres -v ON_ERROR_STOP=1 -c \
    "SELECT pg_terminate_backend(pid) FROM pg_stat_activity WHERE datname = 'platform' AND pid <> pg_backend_pid();" >/dev/null
  docker exec "$PG_CONTAINER" dropdb --if-exists -U postgres platform
  docker exec "$PG_CONTAINER" createdb -U postgres -O ariadnev_app platform
  docker exec "$PG_CONTAINER" psql -U postgres -d platform -v ON_ERROR_STOP=1 -c \
    "CREATE EXTENSION IF NOT EXISTS vector;" >/dev/null

  printf 'Step 5/6: Restoring dump as role ariadnev_app...\n'
  TOC_FILE="$(docker exec "$PG_CONTAINER" mktemp /tmp/pg-restore-list.XXXXXX)"
  {
    docker exec -i "$PG_CONTAINER" pg_restore --list < "$abs_dump" \
      | grep -Ev '^[0-9]+; [0-9]+ [0-9]+ (EXTENSION - |COMMENT - EXTENSION )' || true
  } | docker exec -i "$PG_CONTAINER" sh -c 'cat > "$1"' _ "$TOC_FILE"

  docker exec -i "$PG_CONTAINER" pg_restore \
    -U postgres \
    --no-owner \
    --role=ariadnev_app \
    --exit-on-error \
    -L "$TOC_FILE" \
    -d platform < "$abs_dump"

  docker exec "$PG_CONTAINER" rm -f "$TOC_FILE" >/dev/null 2>&1 || true
  TOC_FILE=""

  printf 'Step 6/6: Restarting stopped services and waiting for health...\n'
  if [[ ${#stopped_services[@]} -gt 0 ]]; then
    require_feed_firewall "$project"
    docker compose -p "$project" start "${stopped_services[@]}"
  fi
  bash "${SCRIPT_DIR}/wait-healthy.sh" "$project"

  printf 'Restore completed for project %s from %s\n' "$project" "$abs_dump"
}

main "$@"
