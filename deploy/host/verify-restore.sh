#!/usr/bin/env bash
set -euo pipefail
umask 077

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd -P)"
# shellcheck source=deploy/host/lib.sh
source "${SCRIPT_DIR}/lib.sh"

readonly PGVECTOR_IMAGE="pgvector/pgvector:0.8.7-pg18@sha256:38681dc6eaf55308e2a4c6de392d131652dcfac70e1263e35cd9b5ea3fe39782"

usage() {
  cat >&2 <<'EOF'
Usage: verify-restore.sh [--project NAME] [--backup-dir DIR] [--dump FILE] [--schemas s1,s2,...]
EOF
  exit 2
}

THROWAWAY_CID=""

cleanup() {
  if [[ -n "$THROWAWAY_CID" ]]; then
    docker rm -vf "$THROWAWAY_CID" >/dev/null 2>&1 || true
  fi
}
trap cleanup EXIT

find_newest_dump() {
  local backup_dir="$1"
  local newest_ts=-1
  local newest_name=""
  local newest_path=""
  local file mtime base

  shopt -s nullglob
  local files=("${backup_dir}"/platform-*.dump)
  shopt -u nullglob

  for file in "${files[@]}"; do
    [[ -f "$file" ]] || continue
    mtime="$(stat -c '%Y' "$file")"
    base="$(basename "$file")"
    if (( mtime > newest_ts )) || { (( mtime == newest_ts )) && [[ "$base" > "$newest_name" ]]; }; then
      newest_ts="$mtime"
      newest_name="$base"
      newest_path="$file"
    fi
  done

  printf '%s\n' "$newest_path"
}

resolve_running_postgres() {
  local project="$1"
  local cid
  cid="$(docker compose -p "$project" ps -q postgres 2>/dev/null | head -n1 || true)"
  if [[ -z "$cid" ]]; then
    cid="$(docker ps -q \
      --filter "label=com.docker.compose.project=${project}" \
      --filter "label=com.docker.compose.service=postgres" | head -n1 || true)"
  fi
  if [[ -n "$cid" ]]; then
    local status
    status="$(docker inspect --format '{{.State.Status}}' "$cid" 2>/dev/null || true)"
    if [[ "$status" == "running" ]]; then
      printf '%s\n' "$cid"
      return 0
    fi
  fi
  printf '\n'
}

wait_for_pg_ready() {
  local cid="$1"
  local deadline=$((SECONDS + 60))
  while true; do
    if docker exec "$cid" pg_isready -U postgres >/dev/null 2>&1; then
      return 0
    fi
    if (( SECONDS >= deadline )); then
      printf 'Timed out waiting for verification container %s to become ready.\n' "$cid" >&2
      return 1
    fi
    sleep 1
  done
}

detect_migration_column() {
  local cid="$1"
  local schema="$2"
  docker exec "$cid" psql -U postgres -d platform -v ON_ERROR_STOP=1 -tAc "
    SELECT a.attname
    FROM pg_attribute a
    JOIN pg_class c ON c.oid = a.attrelid
    JOIN pg_namespace n ON n.oid = c.relnamespace
    WHERE n.nspname = '${schema}'
      AND c.relname = '__ef_migrations'
      AND a.attnum > 0
      AND NOT a.attisdropped
      AND a.attname IN ('MigrationId', 'migration_id')
    ORDER BY CASE a.attname WHEN 'MigrationId' THEN 0 ELSE 1 END
    LIMIT 1;
  "
}

main() {
  local project="ariadnev-feed"
  local backup_dir="${HOME}/srv/ariadnev-feed/backups"
  local dump_file=""
  local schemas_csv="platform,feed,identity,ingestion"
  # Added after the first release: a dump taken before its first migration lacks it.
  local -a later_schemas=(repositories)
  local default_schemas="true"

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
      --dump)
        [[ $# -ge 2 ]] || usage
        dump_file="$2"
        shift 2
        ;;
      --schemas)
        [[ $# -ge 2 ]] || usage
        schemas_csv="$2"
        default_schemas="false"
        shift 2
        ;;
      -h|--help)
        usage
        ;;
      *)
        usage
        ;;
    esac
  done

  if [[ -z "$project" || -z "$backup_dir" || -z "$schemas_csv" ]]; then
    usage
  fi

  local -a schemas=()
  IFS=',' read -r -a schemas <<< "$schemas_csv"
  if [[ ${#schemas[@]} -eq 0 ]]; then
    usage
  fi
  local schema
  for schema in "${schemas[@]}"; do
    if ! [[ "$schema" =~ ^[a-zA-Z_][a-zA-Z0-9_]*$ ]]; then
      printf 'Invalid schema name "%s".\n' "$schema" >&2
      exit 2
    fi
  done

  if [[ -z "$dump_file" ]]; then
    if [[ ! -d "$backup_dir" ]]; then
      printf 'Backup directory does not exist: %s\n' "$backup_dir" >&2
      exit 1
    fi
    dump_file="$(find_newest_dump "$backup_dir")"
    if [[ -z "$dump_file" ]]; then
      printf 'No platform-*.dump files found in %s.\n' "$backup_dir" >&2
      exit 1
    fi
  fi

  if [[ ! -f "$dump_file" || ! -r "$dump_file" ]]; then
    printf 'Dump file not found or unreadable: %s\n' "$dump_file" >&2
    exit 1
  fi

  local sha_file="${dump_file}.sha256"
  if [[ ! -f "$sha_file" || ! -r "$sha_file" ]]; then
    printf 'Checksum file not found or unreadable: %s\n' "$sha_file" >&2
    exit 1
  fi

  (
    cd "$(dirname "$dump_file")"
    sha256sum -c "$(basename "$sha_file")" >/dev/null
  )

  THROWAWAY_CID="$(docker run -d \
    --network none \
    --memory 256m \
    -e POSTGRES_HOST_AUTH_METHOD=trust \
    "$PGVECTOR_IMAGE")"

  wait_for_pg_ready "$THROWAWAY_CID"

  docker exec "$THROWAWAY_CID" psql -U postgres -d postgres -v ON_ERROR_STOP=1 -c \
    "CREATE ROLE ariadnev_app WITH NOSUPERUSER NOCREATEDB NOCREATEROLE LOGIN;" >/dev/null
  docker exec "$THROWAWAY_CID" createdb -U postgres -O ariadnev_app platform
  docker exec "$THROWAWAY_CID" psql -U postgres -d platform -v ON_ERROR_STOP=1 -c \
    "CREATE EXTENSION IF NOT EXISTS vector;" >/dev/null

  docker exec -i "$THROWAWAY_CID" pg_restore -U postgres --no-owner --exit-on-error -d platform < "$dump_file"

  if [[ "$default_schemas" == "true" ]]; then
    local present
    for schema in "${later_schemas[@]}"; do
      present="$(docker exec "$THROWAWAY_CID" psql -U postgres -d platform -v ON_ERROR_STOP=1 -tAc \
        "SELECT 1 FROM pg_namespace WHERE nspname = '${schema}';")"
      if [[ -n "$present" ]]; then
        schemas+=("$schema")
      else
        printf '%s: not in this dump, not checked\n' "$schema"
      fi
    done
  fi

  local live_pg_ctr
  live_pg_ctr="$(resolve_running_postgres "$project")"

  local mig_col restored_info mig_count restored_mig live_mig
  for schema in "${schemas[@]}"; do
    mig_col="$(detect_migration_column "$THROWAWAY_CID" "$schema")"
    if [[ -z "$mig_col" ]]; then
      printf 'Missing __ef_migrations table or migration column in schema "%s".\n' "$schema" >&2
      exit 1
    fi

    restored_info="$(docker exec "$THROWAWAY_CID" psql -U postgres -d platform -v ON_ERROR_STOP=1 -F '|' -tAc "
      SELECT count(*), COALESCE((SELECT \"${mig_col}\" FROM \"${schema}\".__ef_migrations ORDER BY \"${mig_col}\" DESC LIMIT 1), '')
      FROM \"${schema}\".__ef_migrations;
    ")"
    IFS='|' read -r mig_count restored_mig <<< "$restored_info"

    if ! [[ "$mig_count" =~ ^[0-9]+$ ]] || (( mig_count < 1 )) || [[ -z "$restored_mig" ]]; then
      printf 'Schema "%s" has no applied migrations in restored dump.\n' "$schema" >&2
      exit 1
    fi

    if [[ -n "$live_pg_ctr" ]]; then
      live_mig="$(docker exec "$live_pg_ctr" psql -U postgres -d platform -v ON_ERROR_STOP=1 -tAc "
        SELECT \"${mig_col}\" FROM \"${schema}\".__ef_migrations ORDER BY \"${mig_col}\" DESC LIMIT 1;
      ")"
      if [[ -z "$live_mig" || "$restored_mig" != "$live_mig" ]]; then
        printf 'Migration mismatch in schema "%s": restored=%s live=%s\n' \
          "$schema" "$restored_mig" "${live_mig:-missing}" >&2
        exit 1
      fi
      printf '%s: %s (matches live)\n' "$schema" "$restored_mig"
    else
      printf '%s: %s\n' "$schema" "$restored_mig"
    fi
  done

  local tbl row_count
  for tbl in feed.items feed.sources identity.users; do
    row_count="$(docker exec "$THROWAWAY_CID" psql -U postgres -d platform -v ON_ERROR_STOP=1 -tAc \
      "SELECT count(*) FROM ${tbl};")"
    if ! [[ "$row_count" =~ ^[0-9]+$ ]]; then
      printf 'Failed to read numeric row count for %s.\n' "$tbl" >&2
      exit 1
    fi
    printf '%s: %s\n' "$tbl" "$row_count"
  done

  printf 'Verification passed: %s\n' "$dump_file"
}

main "$@"
