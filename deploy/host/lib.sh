#!/usr/bin/env bash
# Shared deployment safety helpers for the HP Docker Compose stack.

# The host also runs another project's Docker engine, selected by the ambient
# context and buildx builder. Every feed command must reach the native engine.
export DOCKER_CONTEXT=default
export DOCKER_HOST="${ARIADNEV_DOCKER_HOST:-unix:///var/run/docker.sock}"
export BUILDX_BUILDER=default

hp_dir() {
  cd "$(dirname "${BASH_SOURCE[0]}")" && pwd -P
}

secret_runtime_dir() {
  local runtime="${XDG_RUNTIME_DIR:-}"
  if [[ "$runtime" != /* || ! -d "$runtime" || ! -O "$runtime" ]] ||
    [[ "$(stat -f -c %T -- "$runtime")" != "tmpfs" || "$(stat -Lc %a -- "$runtime")" != "700" ]]; then
    printf 'Secret handling requires a user-owned XDG_RUNTIME_DIR with mode 0700 on tmpfs.\n' >&2
    return 1
  fi
  mktemp -d -- "$runtime/$1.XXXXXX"
}

project_name() {
  local target="${1:-}"
  case "$target" in
    production)
      printf '%s\n' "ariadnev-feed"
      ;;
    rehearsal)
      printf '%s\n' "ariadnev-feed-rehearsal"
      ;;
    *)
      printf 'Unknown project "%s"; expected production or rehearsal.\n' "$target" >&2
      return 1
      ;;
  esac
}

secret_prefix_for_project() {
  local target="${1:-}"
  case "$target" in
    production)
      printf '%s\n' "ARIADNEV_PROD_"
      ;;
    rehearsal)
      printf '%s\n' "ARIADNEV_REHEARSAL_"
      ;;
    *)
      printf 'Unknown project "%s"; expected production or rehearsal.\n' "$target" >&2
      return 1
      ;;
  esac
}

environment_for_project() {
  local target="${1:-}"
  case "$target" in
    production)
      printf '%s\n' "production"
      ;;
    rehearsal)
      printf '%s\n' "development"
      ;;
    *)
      printf 'Unknown project "%s"; expected production or rehearsal.\n' "$target" >&2
      return 1
      ;;
  esac
}

refuse_production_teardown() {
  local proj="${1:-}"
  local normalized
  normalized="$(printf '%s' "$proj" | tr '[:upper:]' '[:lower:]' | tr -d '[:space:]')"
  if [[ -z "$normalized" ]]; then
    printf 'Project name is required.\n' >&2
    return 1
  fi
  if [[ "$normalized" == "ariadnev-feed" ]]; then
    printf 'Refusing destructive cleanup on production project "%s".\n' "$proj" >&2
    return 1
  fi
  return 0
}

require_release_context() {
  if [[ "${ARIADNEV_DEPLOY_CONTEXT:-}" != "release" ]]; then
    printf 'Production deployment requires ARIADNEV_DEPLOY_CONTEXT=release.\n' >&2
    return 1
  fi
  return 0
}

require_feed_firewall() {
  case "${1:-ariadnev-feed}" in
    ariadnev-feed|ariadnev-feed-rehearsal)
      if ! systemctl is-active --quiet ariadnev-feed-firewall.service; then
        printf 'AriadnevFeed startup requires an active ariadnev-feed-firewall.service.\n' >&2
        return 1
      fi
      ;;
  esac
}

ref_exists() {
  local ref="${1:-}"
  local backend="${2:-${AK_SECRETS_BACKEND:-}}"
  if [[ -z "$ref" ]]; then
    printf 'Secret ref name is required.\n' >&2
    return 2
  fi

  local -a args=(secrets get "$ref" --json --no-interactive)
  if [[ -n "$backend" ]]; then
    args+=(--backend "$backend")
  fi

  local err_out rc=0
  err_out="$(ak "${args[@]}" 2>&1 >/dev/null)" || rc=$?
  if [[ "$rc" -eq 0 ]]; then
    return 0
  elif [[ "$rc" -eq 3 ]]; then
    return 1
  else
    printf 'Failed to query secret metadata for %s (exit %d): %s\n' "$ref" "$rc" "$err_out" >&2
    return "$rc"
  fi
}

check_ref_state() {
  local ref="${1:-}"
  local backend="${2:-${AK_SECRETS_BACKEND:-}}"
  local rc=0
  ref_exists "$ref" "$backend" || rc=$?
  case "$rc" in
    0) printf 'present\n' ;;
    1) printf 'missing\n' ;;
    *) return "$rc" ;;
  esac
}
