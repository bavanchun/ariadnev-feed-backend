#!/usr/bin/env bash
set -euo pipefail
umask 077

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd -P)"
# shellcheck source=deploy/hp/lib.sh
source "${SCRIPT_DIR}/lib.sh"

BUNDLE_DIR=""
cleanup() {
  if [[ -n "$BUNDLE_DIR" && -d "$BUNDLE_DIR" ]]; then
    find "$BUNDLE_DIR" -type f -exec shred -u {} + 2>/dev/null || true
    rm -rf "$BUNDLE_DIR"
  fi
}
trap cleanup EXIT

usage() {
  cat >&2 <<'EOF'
Usage: compose-up.sh --project production|rehearsal <image-tag> [--ops migrate] [--backend <backend>]
EOF
  exit 2
}

write_release_override() {
  local out_file="$1"
  local tag="$2"
  cat > "$out_file" <<EOF
services:
  api:
    image: ariadnev-feed-api:${tag}
  ingestion:
    image: ariadnev-feed-ingestion:${tag}
  migrate:
    image: ariadnev-feed-ingestion:${tag}
EOF
}

write_optional_secrets_override() {
  local compose_file="$1"
  local out_file="$2"
  shift 2

  python3 - "$compose_file" "$out_file" "$@" <<'PY'
import sys
import yaml

compose_path, out_path, *missing_vars = sys.argv[1:]
missing_set = set(missing_vars)

with open(compose_path, "r", encoding="utf-8") as fh:
    data = yaml.safe_load(fh) or {}

top_secrets = data.get("secrets") or {}
dropped_secret_names = set()
for sec_name, sec_def in top_secrets.items():
    if isinstance(sec_def, dict) and sec_def.get("environment") in missing_set:
        dropped_secret_names.add(sec_name)

if not dropped_secret_names:
    with open(out_path, "w", encoding="utf-8") as fh:
        fh.write("{}\n")
    sys.exit(0)

services = data.get("services") or {}
svc_overrides = {}
for svc_name, svc_def in services.items():
    if not isinstance(svc_def, dict):
        continue
    svc_secrets = svc_def.get("secrets")
    if not svc_secrets:
        continue
    kept = []
    changed = False
    for entry in svc_secrets:
        if isinstance(entry, str):
            src = entry
        elif isinstance(entry, dict):
            src = entry.get("source")
        else:
            src = None
        if src in dropped_secret_names:
            changed = True
        else:
            kept.append(entry)
    if changed:
        svc_overrides[svc_name] = kept

lines = []
if svc_overrides:
    lines.append("services:")
    for svc_name in sorted(svc_overrides):
        kept = svc_overrides[svc_name]
        lines.append(f"  {svc_name}:")
        if not kept:
            lines.append("    secrets: !override []")
        else:
            lines.append("    secrets: !override")
            dumped = yaml.safe_dump(kept, sort_keys=False, default_flow_style=False)
            for item_line in dumped.splitlines():
                lines.append(f"      {item_line}")

lines.append("secrets:")
for sec_name in sorted(dropped_secret_names):
    lines.append(f"  {sec_name}: !reset {{}}")

with open(out_path, "w", encoding="utf-8") as fh:
    fh.write("\n".join(lines) + "\n")
PY
}

main() {
  local project="" image_tag="" ops_mode="" backend="${AK_SECRETS_BACKEND:-}"
  local emit_opt_out=""

  while [[ $# -gt 0 ]]; do
    case "$1" in
      --project)
        [[ $# -ge 2 ]] || usage
        project="$2"; shift 2 ;;
      --ops)
        [[ $# -ge 2 ]] || usage
        ops_mode="$2"
        if [[ "$ops_mode" != "migrate" ]]; then
          printf 'Unsupported --ops mode "%s"; expected migrate.\n' "$ops_mode" >&2
          exit 2
        fi
        shift 2 ;;
      --backend)
        [[ $# -ge 2 ]] || usage
        backend="$2"; shift 2 ;;
      --internal-emit-optional-override)
        [[ $# -ge 2 ]] || usage
        emit_opt_out="$2"; shift 2
        write_optional_secrets_override "${SCRIPT_DIR}/compose.yaml" "$emit_opt_out" "$@"
        return 0 ;;
      -h|--help)
        usage ;;
      -*)
        printf 'Unknown option "%s".\n' "$1" >&2
        usage ;;
      *)
        if [[ -n "$image_tag" ]]; then
          printf 'Unexpected extra argument "%s".\n' "$1" >&2
          usage
        fi
        image_tag="$1"
        shift ;;
    esac
  done

  if [[ -n "$emit_opt_out" ]]; then
    write_optional_secrets_override "${SCRIPT_DIR}/compose.yaml" "$emit_opt_out" "$@"
    return 0
  fi

  if [[ -z "$project" || -z "$image_tag" ]]; then
    usage
  fi
  if ! [[ "$image_tag" =~ ^[A-Za-z0-9._-]+(@sha256:[0-9a-f]{64})?$ ]]; then
    printf 'Invalid image tag "%s".\n' "$image_tag" >&2
    exit 2
  fi

  local proj_name
  proj_name="$(project_name "$project")"

  if [[ "$project" == "production" ]]; then
    require_release_context
  fi

  local base_compose="${SCRIPT_DIR}/compose.yaml"
  local project_compose="${SCRIPT_DIR}/projects/${project}.yaml"
  local refs_file="${SCRIPT_DIR}/secret-refs.txt"
  if [[ ! -f "$base_compose" || ! -f "$project_compose" || ! -f "$refs_file" ]]; then
    printf 'Required compose or secret-refs files are missing under %s.\n' "$SCRIPT_DIR" >&2
    exit 1
  fi

  local prefix
  prefix="$(secret_prefix_for_project "$project")"

  local public_enabled="false"
  if [[ "$project" == "production" && -f "${ARIADNEV_SRV_ROOT:-${HOME}/srv/ariadnev-feed}/state/public-enabled" ]]; then
    public_enabled="true"
  fi

  local -a bundle_secret_args=()
  local -a missing_optional_vars=()
  local tunnel_token_present="false"

  local compose_var suffix _services requirement full_ref ref_state
  while read -r compose_var suffix _services requirement; do
    [[ -z "${compose_var:-}" || "${compose_var:0:1}" == "#" ]] && continue
    full_ref="${prefix}${suffix}"
    ref_state="$(check_ref_state "$full_ref" "$backend")"
    if [[ "$ref_state" == "present" ]]; then
      bundle_secret_args+=(--secret "${compose_var}=${full_ref}")
      if [[ "$suffix" == "CLOUDFLARE_TUNNEL_TOKEN" ]]; then
        tunnel_token_present="true"
      fi
    else
      if [[ "$requirement" == "required" ]]; then
        printf 'Missing required secret ref: %s\n' "$full_ref" >&2
        exit 1
      fi
      missing_optional_vars+=("$compose_var")
    fi
  done < "$refs_file"

  if [[ "$public_enabled" == "true" && "$tunnel_token_present" != "true" ]]; then
    printf 'Public profile is enabled but %sCLOUDFLARE_TUNNEL_TOKEN is missing.\n' "$prefix" >&2
    exit 1
  fi

  local release_override="${SCRIPT_DIR}/compose.release.yaml"
  local optional_override="${SCRIPT_DIR}/compose.optional-secrets.yaml"
  write_release_override "$release_override" "$image_tag"
  write_optional_secrets_override "$base_compose" "$optional_override" "${missing_optional_vars[@]}"

  BUNDLE_DIR="$(mktemp -d "${XDG_RUNTIME_DIR:-/tmp}/ariadnev-bundle.XXXXXX")"
  chmod 0700 "$BUNDLE_DIR"

  local key_file="${BUNDLE_DIR}/deploy.key"
  local akv_file="${BUNDLE_DIR}/deploy.akv"
  local keygen_json recipient
  keygen_json="$(ak secrets bundle keygen --key-out "$key_file" --json --no-interactive)"
  recipient="$(printf '%s' "$keygen_json" | jq -r '.data.recipient')"
  if [[ -z "$recipient" || "$recipient" == "null" ]]; then
    printf 'Failed to obtain bundle recipient from ak secrets bundle keygen.\n' >&2
    exit 1
  fi

  local -a create_args=(
    secrets bundle create
    --profile "$proj_name"
    --encrypt-for "$recipient"
    --output "$akv_file"
    --no-interactive
    --quiet
  )
  if [[ -n "$backend" ]]; then
    create_args+=(--backend "$backend")
  fi
  create_args+=("${bundle_secret_args[@]}")
  ak "${create_args[@]}"

  local -a compose_args=(
    -p "$proj_name"
    -f "$base_compose"
    -f "$project_compose"
    -f "$release_override"
    -f "$optional_override"
  )
  if [[ "$public_enabled" == "true" ]]; then
    compose_args+=(--profile public)
  fi
  if [[ "$ops_mode" == "migrate" ]]; then
    compose_args+=(--profile ops run --rm migrate)
  else
    compose_args+=(up -d --wait --remove-orphans)
  fi

  local rc=0
  AK_CI_DECRYPT_KEY="$(<"$key_file")" \
    ak secrets run --bundle "$akv_file" --profile "$proj_name" -- /usr/bin/docker compose "${compose_args[@]}" || rc=$?

  if [[ "$rc" -eq 8 ]]; then
    printf 'Answer the pending requests with "ak secrets approve", then run again.\n' >&2
    return 8
  elif [[ "$rc" -eq 9 ]]; then
    printf 'Approval cooldown active; wait before retrying.\n' >&2
    return 9
  fi

  return "$rc"
}

main "$@"
