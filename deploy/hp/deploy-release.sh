#!/usr/bin/env bash
set -euo pipefail
umask 077

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd -P)"
SRV="${ARIADNEV_SRV_ROOT:-${HOME}/srv/ariadnev-feed}"

TAG=""
CHECK_ONLY="false"
COMMIT=""
SHORT_SHA=""
LOCK_ACQUIRED="false"
SWITCHED_CURRENT="false"
DEPLOY_COMPLETED="false"
MIGRATION_APPLIED="no"
MIGRATE_PHASE="false"

usage() {
  cat >&2 <<'EOF'
Usage: deploy-release.sh <tag> [--check]
EOF
  exit 2
}

write_atomic() {
  local target="$1"
  local content="$2"
  local dir tmp
  dir="$(dirname "$target")"
  tmp="$(mktemp "${dir}/.$(basename "$target").XXXXXX")"
  printf '%s\n' "$content" > "$tmp"
  chmod 0600 "$tmp"
  mv -f "$tmp" "$target"
}

append_deploy_log() {
  local result="$1"
  local ts
  ts="$(date -u +%Y-%m-%dT%H:%M:%SZ)"
  printf '%s tag=%s commit=%s migration=%s result=%s\n' \
    "$ts" "$TAG" "${SHORT_SHA:-unknown}" "$MIGRATION_APPLIED" "$result" >> "${SRV}/state/deploy.log"
  chmod 0600 "${SRV}/state/deploy.log"
}

on_exit() {
  local rc=$?
  if [[ "$LOCK_ACQUIRED" != "true" || "$DEPLOY_COMPLETED" == "true" ]]; then
    return "$rc"
  fi

  if [[ "$SWITCHED_CURRENT" == "true" ]]; then
    if [[ -s "${SRV}/state/previous-tag" ]]; then
      printf 'Deployment failed after switching current; running automatic rollback.\n' >&2
      "${SCRIPT_DIR}/rollback.sh" || printf 'Automatic rollback failed.\n' >&2
    else
      printf 'Deployment failed after switching current with no previous tag; stopping stack.\n' >&2
      docker compose -p ariadnev-feed stop >/dev/null 2>&1 || true
    fi
  elif [[ "$MIGRATE_PHASE" == "true" && ! -f "${SRV}/state/deployed-tag" ]]; then
    docker compose -p ariadnev-feed stop >/dev/null 2>&1 || true
  fi

  append_deploy_log "failed" || true
  if [[ "$rc" -eq 0 ]]; then
    return 1
  fi
  return "$rc"
}
trap on_exit EXIT

query_ef_migrations_total() {
  local cid="$1"
  local schemas_list
  schemas_list="$(docker exec "$cid" psql -U postgres -d platform -v ON_ERROR_STOP=1 -tAc "
    SELECT n.nspname
    FROM pg_class c
    JOIN pg_namespace n ON n.oid = c.relnamespace
    WHERE n.nspname IN ('platform', 'feed', 'identity', 'ingestion')
      AND c.relname = '__ef_migrations'
      AND c.relkind IN ('r', 'p')
    ORDER BY n.nspname;
  " 2>/dev/null || true)"

  if [[ -z "$schemas_list" ]]; then
    printf '0\n'
    return 0
  fi

  local total=0 schema cnt
  while IFS= read -r schema; do
    [[ -n "$schema" ]] || continue
    cnt="$(docker exec "$cid" psql -U postgres -d platform -v ON_ERROR_STOP=1 -tAc \
      "SELECT count(*) FROM \"${schema}\".\"__ef_migrations\";" 2>/dev/null || true)"
    cnt="${cnt//[[:space:]]/}"
    if ! [[ "$cnt" =~ ^[0-9]+$ ]]; then
      return 1
    fi
    total=$((total + cnt))
  done <<< "$schemas_list"

  printf '%s\n' "$total"
}

resolve_running_postgres() {
  local cid
  cid="$(docker ps -q \
    --filter "label=com.docker.compose.project=ariadnev-feed" \
    --filter "label=com.docker.compose.service=postgres" | head -n1 || true)"
  printf '%s\n' "$cid"
}

switch_current_atomic() {
  local worktree="$1"
  local tmp_link="${SRV}/.current.tmp.$$"
  ln -sfn "$worktree" "$tmp_link"
  mv -Tf "$tmp_link" "${SRV}/current"
}

prune_old_releases() {
  local deployed_tag="" previous_tag=""
  if [[ -f "${SRV}/state/deployed-tag" ]]; then
    deployed_tag="$(tr -d '[:space:]' < "${SRV}/state/deployed-tag")"
  fi
  if [[ -f "${SRV}/state/previous-tag" ]]; then
    previous_tag="$(tr -d '[:space:]' < "${SRV}/state/previous-tag")"
  fi

  local -a stale_tags=()
  mapfile -t stale_tags < <(python3 - "${SRV}/releases" "$deployed_tag" "$previous_tag" <<'PY'
import os
import re
import sys

releases_dir, deployed_tag, previous_tag = sys.argv[1:4]
semver_re = re.compile(r"^v(\d+)\.(\d+)\.(\d+)$")

def sort_key(entry):
    mtime_ns = entry.stat(follow_symlinks=False).st_mtime_ns
    m = semver_re.match(entry.name)
    ver = tuple(int(p) for p in m.groups()) if m else (-1, -1, -1)
    return (mtime_ns, ver, entry.name)

entries = []
with os.scandir(releases_dir) as it:
    for entry in it:
        if entry.is_dir(follow_symlinks=False):
            entries.append(entry)

entries.sort(key=sort_key, reverse=True)
keep = {e.name for e in entries[:3]}
if deployed_tag:
    keep.add(deployed_tag)
if previous_tag:
    keep.add(previous_tag)

for entry in entries:
    if entry.name not in keep:
        print(entry.name)
PY
)

  local old_tag old_wt
  for old_tag in "${stale_tags[@]}"; do
    [[ -n "$old_tag" ]] || continue
    old_wt="${SRV}/releases/${old_tag}"
    if ! git -C "${SRV}/source" worktree remove --force "$old_wt" 2>/dev/null; then
      rm -rf "$old_wt" || true
    fi
    docker image rm "ariadnev-feed-api:${old_tag}" >/dev/null 2>&1 || true
    docker image rm "ariadnev-feed-ingestion:${old_tag}" >/dev/null 2>&1 || true
  done

  docker builder prune --filter until=168h -f >/dev/null 2>&1 || true
}

check_public_health() {
  if [[ ! -f "${SRV}/state/public-enabled" ]]; then
    return 0
  fi

  local sleep_sec="${ARIADNEV_HEALTH_SLEEP_SEC:-10}"
  local attempt=1
  while (( attempt <= 3 )); do
    if curl -fsS --connect-timeout 5 --max-time 10 https://feed-api.ariadnev.com/v1/health >/dev/null; then
      return 0
    fi
    if (( attempt < 3 )); then
      sleep "$sleep_sec"
    fi
    attempt=$((attempt + 1))
  done

  printf 'Public health check failed after 3 attempts: https://feed-api.ariadnev.com/v1/health\n' >&2
  return 1
}

main() {
  while [[ $# -gt 0 ]]; do
    case "$1" in
      --check)
        CHECK_ONLY="true"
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
        if [[ -n "$TAG" ]]; then
          printf 'Unexpected extra argument "%s".\n' "$1" >&2
          usage
        fi
        TAG="$1"
        shift
        ;;
    esac
  done

  if [[ -z "$TAG" ]]; then
    usage
  fi

  if ! [[ "$TAG" =~ ^v[0-9]+\.[0-9]+\.[0-9]+$ ]]; then
    printf 'Invalid release tag "%s"; expected v<major>.<minor>.<patch>.\n' "$TAG" >&2
    exit 2
  fi

  local source_dir="${SRV}/source"
  if ! git -C "$source_dir" rev-parse --git-dir >/dev/null 2>&1; then
    printf 'Source repository not found at %s\n' "$source_dir" >&2
    exit 1
  fi

  git -C "$source_dir" fetch --prune --tags origin

  if ! COMMIT="$(git -C "$source_dir" rev-parse -q --verify "refs/tags/${TAG}^{commit}")"; then
    printf 'Release tag "%s" not found in %s.\n' "$TAG" "$source_dir" >&2
    exit 1
  fi
  SHORT_SHA="$(git -C "$source_dir" rev-parse --short "$COMMIT")"

  if ! git -C "$source_dir" merge-base --is-ancestor "$COMMIT" origin/main; then
    printf 'Release tag "%s" (%s) is not an ancestor of origin/main.\n' "$TAG" "$COMMIT" >&2
    exit 1
  fi

  local worktree="${SRV}/releases/${TAG}"
  local worktree_status="create"
  if [[ -e "$worktree" ]]; then
    if ! git -C "$worktree" rev-parse --is-inside-work-tree >/dev/null 2>&1; then
      printf 'Existing release path is not a git worktree: %s\n' "$worktree" >&2
      exit 1
    fi
    local wt_head wt_status
    wt_head="$(git -C "$worktree" rev-parse HEAD)"
    wt_status="$(git -C "$worktree" status --porcelain)"
    if [[ "$wt_head" != "$COMMIT" ]]; then
      printf 'Existing release worktree %s HEAD (%s) does not match tag commit (%s).\n' \
        "$worktree" "$wt_head" "$COMMIT" >&2
      exit 1
    fi
    if [[ -n "$wt_status" ]]; then
      printf 'Existing release worktree %s has uncommitted changes.\n' "$worktree" >&2
      exit 1
    fi
    worktree_status="reuse"
  fi

  "${SCRIPT_DIR}/preflight.sh"

  if [[ "$CHECK_ONLY" == "true" ]]; then
    cat <<EOF
Release check passed:
  tag: ${TAG}
  commit: ${COMMIT} (${SHORT_SHA})
  worktree: ${worktree} (${worktree_status})
  plan:
    1. Acquire ${SRV}/state/deploy.lock
    2. Prepare detached worktree at ${worktree}
    3. Build ariadnev-feed-api:${TAG} and ariadnev-feed-ingestion:${TAG}
    4. Run pre-deploy backup if database volume/container exists
    5. Run compose-up.sh --project production ${TAG} --ops migrate
    6. Switch ${SRV}/current atomically and install systemd user units
    7. Start production stack, wait for health, prune old releases
EOF
    exit 0
  fi

  mkdir -p "${SRV}/state" "${SRV}/backups" "${SRV}/releases"
  chmod 0700 "${SRV}/state" "${SRV}/backups" "${SRV}/releases"

  local lock_fd
  exec {lock_fd}>"${SRV}/state/deploy.lock"
  chmod 0600 "${SRV}/state/deploy.lock"
  if ! flock -n "$lock_fd"; then
    printf 'Another deployment is already in progress (lock held: %s/state/deploy.lock).\n' "$SRV" >&2
    exit 1
  fi
  LOCK_ACQUIRED="true"
  export ARIADNEV_DEPLOY_LOCK_HELD=1
  export ARIADNEV_DEPLOY_CONTEXT=release

  if [[ "$worktree_status" == "create" ]]; then
    (umask 022 && git -C "$source_dir" worktree add --detach "$worktree" "$COMMIT")
  fi

  docker build --target api -t "ariadnev-feed-api:${TAG}" \
    --build-arg "VERSION=${TAG}" --build-arg "REVISION=${COMMIT}" "$worktree"
  docker build --target ingestion -t "ariadnev-feed-ingestion:${TAG}" \
    --build-arg "VERSION=${TAG}" --build-arg "REVISION=${COMMIT}" "$worktree"

  local has_pg="false"
  local pg_container_any=""
  pg_container_any="$(docker ps -a -q \
    --filter "label=com.docker.compose.project=ariadnev-feed" \
    --filter "label=com.docker.compose.service=postgres" | head -n1 || true)"
  if docker volume inspect ariadnev-feed_pg-data >/dev/null 2>&1 || [[ -n "$pg_container_any" ]]; then
    has_pg="true"
  fi

  local initial_deploy="false"
  local dump_path=""
  local before_count=""
  if [[ "$has_pg" == "true" ]]; then
    local backup_out
    backup_out="$("${worktree}/deploy/hp/backup.sh" --project ariadnev-feed --reason pre-deploy --backup-dir "${SRV}/backups")"
    dump_path="$(printf '%s\n' "$backup_out" | grep -E '\.dump$' | tail -n1 || true)"
    if [[ -z "$dump_path" || ! -f "$dump_path" || ! -f "${dump_path}.sha256" ]]; then
      printf 'Pre-deploy backup missing expected .dump or .sha256 artifact (got "%s").\n' "$dump_path" >&2
      exit 1
    fi

    local running_pg=""
    running_pg="$(resolve_running_postgres)"
    if [[ -z "$running_pg" && -n "$pg_container_any" ]]; then
      docker start "$pg_container_any" >/dev/null 2>&1 || true
      running_pg="$(resolve_running_postgres)"
    fi
    if [[ -n "$running_pg" ]]; then
      local pg_wait=0
      while (( pg_wait < 20 )); do
        if docker exec "$running_pg" pg_isready -U postgres -d platform >/dev/null 2>&1; then
          break
        fi
        sleep 1
        pg_wait=$((pg_wait + 1))
      done
      before_count="$(query_ef_migrations_total "$running_pg" || true)"
    fi
  else
    initial_deploy="true"
    printf 'Initial deploy, no pg-data volume found; skipping pre-deploy backup.\n'
  fi

  MIGRATE_PHASE="true"
  "${worktree}/deploy/hp/compose-up.sh" --project production "$TAG" --ops migrate
  MIGRATE_PHASE="false"

  local after_pg="" after_count=""
  after_pg="$(resolve_running_postgres)"
  if [[ -n "$after_pg" ]]; then
    after_count="$(query_ef_migrations_total "$after_pg" || true)"
  fi

  if [[ "$initial_deploy" == "true" ]]; then
    if [[ "$after_count" =~ ^[0-9]+$ ]]; then
      if (( after_count > 0 )); then
        MIGRATION_APPLIED="yes"
      else
        MIGRATION_APPLIED="no"
      fi
    else
      MIGRATION_APPLIED="yes"
    fi
  else
    if ! [[ "$before_count" =~ ^[0-9]+$ && "$after_count" =~ ^[0-9]+$ ]]; then
      # Fail-safe to conservative warning when before/after migration counts cannot both be read.
      MIGRATION_APPLIED="yes"
    elif (( after_count > before_count )); then
      MIGRATION_APPLIED="yes"
    else
      MIGRATION_APPLIED="no"
    fi
  fi

  if [[ -n "$dump_path" ]]; then
    write_atomic "${SRV}/state/migration-applied" "${MIGRATION_APPLIED} ${dump_path}"
  else
    write_atomic "${SRV}/state/migration-applied" "${MIGRATION_APPLIED}"
  fi

  local old_deployed=""
  if [[ -f "${SRV}/state/deployed-tag" ]]; then
    old_deployed="$(tr -d '[:space:]' < "${SRV}/state/deployed-tag")"
  fi

  switch_current_atomic "$worktree"
  SWITCHED_CURRENT="true"

  if [[ -n "$old_deployed" && "$old_deployed" != "$TAG" ]]; then
    write_atomic "${SRV}/state/previous-tag" "$old_deployed"
  fi
  write_atomic "${SRV}/state/deployed-tag" "$TAG"

  "${SRV}/current/deploy/hp/compose-up.sh" --project production "$TAG"
  "${SRV}/current/deploy/hp/wait-healthy.sh" ariadnev-feed "${ARIADNEV_WAIT_HEALTHY_TIMEOUT_SEC:-240}"
  "${SRV}/current/deploy/hp/install-units.sh"
  check_public_health

  DEPLOY_COMPLETED="true"
  prune_old_releases
  append_deploy_log "ok"

  printf 'Deployed %s (%s) successfully.\n' "$TAG" "$SHORT_SHA"
}

main "$@"
