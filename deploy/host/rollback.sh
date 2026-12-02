#!/usr/bin/env bash
set -euo pipefail
umask 077

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd -P)"
# shellcheck source=deploy/host/lib.sh
source "${SCRIPT_DIR}/lib.sh"
SRV="${ARIADNEV_SRV_ROOT:-${HOME}/srv/ariadnev-feed}"

usage() {
  cat >&2 <<'EOF'
Usage: rollback.sh [tag]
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

switch_current_atomic() {
  local worktree="$1"
  local tmp_link="${SRV}/.current.tmp.$$"
  ln -sfn "$worktree" "$tmp_link"
  mv -Tf "$tmp_link" "${SRV}/current"
}

print_migration_guidance() {
  local state_file="${SRV}/state/migration-applied"
  if [[ ! -f "$state_file" ]]; then
    printf 'no migration applied: safe.\n'
    return 0
  fi

  local line applied dump_path=""
  IFS= read -r line < "$state_file" || true
  read -r applied dump_path <<< "$line"

  if [[ "$applied" == "yes" ]]; then
    local dump_hint="${dump_path:-<pre-deploy dump>}"
    printf 'migration applied: old release runs on the new schema only if the release notes say the migration is backward compatible; otherwise run deploy/host/restore.sh %s --confirm-production-restore.\n' \
      "$dump_hint"
  else
    printf 'no migration applied: safe.\n'
  fi
}

main() {
  if [[ $# -gt 1 ]]; then
    usage
  fi

  local tag="${1:-}"
  if [[ "$tag" == "-h" || "$tag" == "--help" ]]; then
    usage
  fi

  if [[ -z "$tag" ]]; then
    local prev_file="${SRV}/state/previous-tag"
    if [[ ! -f "$prev_file" ]]; then
      printf 'Cannot determine rollback target: %s does not exist.\n' "$prev_file" >&2
      exit 1
    fi
    tag="$(tr -d '[:space:]' < "$prev_file")"
    if [[ -z "$tag" ]]; then
      printf 'Cannot determine rollback target: %s is empty.\n' "$prev_file" >&2
      exit 1
    fi
  fi

  if ! [[ "$tag" =~ ^v[0-9]+\.[0-9]+\.[0-9]+$ ]]; then
    printf 'Invalid rollback tag "%s"; expected v<major>.<minor>.<patch>.\n' "$tag" >&2
    exit 2
  fi

  local worktree="${SRV}/releases/${tag}"
  if [[ ! -d "$worktree" ]]; then
    printf 'Rollback target worktree does not exist: %s\n' "$worktree" >&2
    exit 1
  fi

  if ! git -C "$worktree" rev-parse --is-inside-work-tree >/dev/null 2>&1; then
    printf 'Rollback target is not a git worktree: %s\n' "$worktree" >&2
    exit 1
  fi

  local wt_status wt_head tag_commit
  wt_status="$(git -C "$worktree" status --porcelain)"
  if [[ -n "$wt_status" ]]; then
    printf 'Refusing rollback to dirty worktree: %s\n' "$worktree" >&2
    exit 1
  fi

  wt_head="$(git -C "$worktree" rev-parse HEAD)"
  tag_commit="$(git -C "$worktree" rev-parse -q --verify "refs/tags/${tag}^{commit}" 2>/dev/null || true)"
  if [[ -n "$tag_commit" && "$wt_head" != "$tag_commit" ]]; then
    printf 'Rollback worktree %s HEAD (%s) does not match tag %s (%s).\n' \
      "$worktree" "$wt_head" "$tag" "$tag_commit" >&2
    exit 1
  fi

  if [[ ! -x "${worktree}/deploy/host/compose-up.sh" || ! -x "${worktree}/deploy/host/wait-healthy.sh" ]] \
    || ! git -C "$worktree" grep -Fq require_feed_firewall HEAD -- deploy/host/compose-up.sh; then
    printf 'Rollback target %s does not contain the host deployment bundle with a firewall startup guard.\n' "$tag" >&2
    exit 1
  fi
  require_feed_firewall

  mkdir -p "${SRV}/state"
  chmod 0700 "${SRV}/state"

  if [[ "${ARIADNEV_DEPLOY_LOCK_HELD:-0}" != "1" ]]; then
    local lock_fd
    exec {lock_fd}>"${SRV}/state/deploy.lock"
    chmod 0600 "${SRV}/state/deploy.lock"
    if ! flock -n "$lock_fd"; then
      printf 'Another deployment is already in progress (lock held: %s/state/deploy.lock).\n' "$SRV" >&2
      exit 1
    fi
    export ARIADNEV_DEPLOY_LOCK_HELD=1
  fi

  if ! docker image inspect "ariadnev-feed-api:${tag}" >/dev/null 2>&1 \
    || ! docker image inspect "ariadnev-feed-ingestion:${tag}" >/dev/null 2>&1; then
    docker build --target api -t "ariadnev-feed-api:${tag}" \
      --build-arg "VERSION=${tag}" --build-arg "REVISION=${wt_head}" "$worktree"
    docker build --target ingestion -t "ariadnev-feed-ingestion:${tag}" \
      --build-arg "VERSION=${tag}" --build-arg "REVISION=${wt_head}" "$worktree"
  fi

  export ARIADNEV_DEPLOY_CONTEXT=release
  switch_current_atomic "$worktree"

  "${SRV}/current/deploy/host/compose-up.sh" --project production "$tag"
  "${SRV}/current/deploy/host/wait-healthy.sh" ariadnev-feed 240

  local cur_deployed=""
  if [[ -f "${SRV}/state/deployed-tag" ]]; then
    cur_deployed="$(tr -d '[:space:]' < "${SRV}/state/deployed-tag")"
  fi
  if [[ -n "$cur_deployed" && "$cur_deployed" != "$tag" ]]; then
    write_atomic "${SRV}/state/previous-tag" "$cur_deployed"
  fi
  write_atomic "${SRV}/state/deployed-tag" "$tag"

  print_migration_guidance
  printf 'Rolled back to %s successfully.\n' "$tag"
}

main "$@"
