#!/usr/bin/env bash
set -euo pipefail
umask 077

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd -P)"
SCRIPT_PATH="${SCRIPT_DIR}/$(basename "${BASH_SOURCE[0]}")"
# shellcheck source=deploy/host/lib.sh
source "${SCRIPT_DIR}/lib.sh"

WORK_DIR=""
cleanup() {
  if [[ -n "$WORK_DIR" && -d "$WORK_DIR" ]]; then
    find "$WORK_DIR" -type f -exec shred -u {} + 2>/dev/null || true
    rm -rf "$WORK_DIR"
  fi
}
trap cleanup EXIT

ensure_work_dir() {
  if [[ -z "$WORK_DIR" ]]; then
    WORK_DIR="$(mktemp -d "${XDG_RUNTIME_DIR:-/tmp}/ariadnev-certs.XXXXXX")"
    chmod 0700 "$WORK_DIR"
  fi
}

usage() {
  cat >&2 <<'EOF'
Usage: provision-secrets.sh --prefix <PREFIX> --environment <ENV> [--backend <BACKEND>] [--rotate <SUFFIX>] [--project production|rehearsal] [--cert-days <DAYS>]
EOF
  exit 2
}

gen_password() {
  openssl rand -base64 32 | tr '+/' '-_' | tr -d '='
}

store_secret_stdin() {
  local ref="$1"
  local environment="$2"
  local backend="$3"
  local description="$4"
  local force="$5"
  local expires_at="${6:-}"
  local ak_bin="${7:-ak}"

  local -a args=(secrets set "$ref" --value=- --environment "$environment" --description "$description" --no-interactive --quiet)
  if [[ -n "$backend" ]]; then
    args+=(--backend "$backend")
  fi
  if [[ "$force" == "true" ]]; then
    args+=(--force)
  fi
  if [[ -n "$expires_at" ]]; then
    args+=(--expires-at "$expires_at")
  fi

  "$ak_bin" "${args[@]}"
  printf '%s stored\n' "$ref"
}

provision_password_if_missing() {
  local ref="$1"
  local environment="$2"
  local backend="$3"
  local description="$4"
  local out_file="${5:-}"

  local state
  state="$(check_ref_state "$ref" "$backend")"
  if [[ "$state" == "present" ]]; then
    printf '%s exists\n' "$ref"
    return 0
  fi

  ensure_work_dir
  local pw_file
  pw_file="$(mktemp "$WORK_DIR/pw.XXXXXX")"
  gen_password > "$pw_file"
  tr -d '\n' < "$pw_file" | store_secret_stdin "$ref" "$environment" "$backend" "$description" "false" ""
  if [[ -n "$out_file" ]]; then
    cp "$pw_file" "$out_file"
    chmod 0600 "$out_file"
  fi
  shred -u "$pw_file" 2>/dev/null || rm -f "$pw_file"
}

cert_meta() {
  local suffix="$1"
  case "$suffix" in
    IDENTITY_SIGNING_PFX)
      printf '%s|%s|%s\n' "AriadnevFeed Identity Signing" "digitalSignature" "OpenIddict identity signing"
      ;;
    IDENTITY_ENCRYPTION_PFX)
      printf '%s|%s|%s\n' "AriadnevFeed Identity Encryption" "keyEncipherment" "OpenIddict identity encryption"
      ;;
    DATA_PROTECTION_PFX)
      printf '%s|%s|%s\n' "AriadnevFeed Data Protection" "keyEncipherment,dataEncipherment" "ASP.NET Core Data Protection"
      ;;
    *)
      printf 'Unsupported certificate suffix "%s".\n' "$suffix" >&2
      return 2
      ;;
  esac
}

store_cert_pair() {
  local prefix="$1"
  local suffix="$2"
  local environment="$3"
  local backend="$4"
  local cert_days="$5"
  local force="$6"

  local meta cn key_usage desc_prefix
  meta="$(cert_meta "$suffix")"
  IFS='|' read -r cn key_usage desc_prefix <<< "$meta"

  local ref_pfx="${prefix}${suffix}"
  local ref_pw="${prefix}${suffix}_PASSWORD"

  ensure_work_dir
  local key_file cert_file pass_file pfx_file b64_file
  key_file="$(mktemp "$WORK_DIR/key.XXXXXX")"
  cert_file="$(mktemp "$WORK_DIR/crt.XXXXXX")"
  pass_file="$(mktemp "$WORK_DIR/pwx.XXXXXX")"
  pfx_file="$(mktemp "$WORK_DIR/pfx.XXXXXX")"
  b64_file="$(mktemp "$WORK_DIR/b64.XXXXXX")"

  printf '%s' "$(gen_password)" > "$pass_file"
  openssl req -x509 -newkey rsa:3072 -nodes \
    -keyout "$key_file" -out "$cert_file" \
    -days "$cert_days" -subj "/CN=${cn}" \
    -addext "basicConstraints=critical,CA:FALSE" \
    -addext "keyUsage=critical,${key_usage}" \
    >/dev/null 2>&1

  openssl pkcs12 -export \
    -out "$pfx_file" \
    -inkey "$key_file" \
    -in "$cert_file" \
    -passout "file:${pass_file}" \
    >/dev/null 2>&1

  base64 -w 0 < "$pfx_file" > "$b64_file"

  local expires_at
  expires_at="$(date -u -d "+${cert_days} days" +"%Y-%m-%dT%H:%M:%SZ")"

  store_secret_stdin "$ref_pfx" "$environment" "$backend" "${desc_prefix} PKCS12 certificate" "$force" "$expires_at" < "$b64_file"
  store_secret_stdin "$ref_pw" "$environment" "$backend" "${desc_prefix} PKCS12 password" "$force" "$expires_at" < "$pass_file"

  shred -u "$key_file" "$cert_file" "$pass_file" "$pfx_file" "$b64_file" 2>/dev/null || true
}

provision_cert_if_missing() {
  local prefix="$1"
  local suffix="$2"
  local environment="$3"
  local backend="$4"
  local cert_days="$5"

  local ref_pfx="${prefix}${suffix}"
  local ref_pw="${prefix}${suffix}_PASSWORD"

  local pfx_state pw_state
  pfx_state="$(check_ref_state "$ref_pfx" "$backend")"
  pw_state="$(check_ref_state "$ref_pw" "$backend")"

  if [[ "$pfx_state" == "present" && "$pw_state" == "present" ]]; then
    printf '%s exists\n' "$ref_pfx"
    printf '%s exists\n' "$ref_pw"
    return 0
  fi

  if [[ "$pfx_state" != "$pw_state" ]]; then
    printf 'Inconsistent certificate state for %s and %s; rotate to repair.\n' "$ref_pfx" "$ref_pw" >&2
    return 1
  fi

  store_cert_pair "$prefix" "$suffix" "$environment" "$backend" "$cert_days" "false"
}

find_running_service_container() {
  local proj_name="$1"
  local service_name="$2"
  local ctr
  ctr="$(docker ps -q --filter "label=com.docker.compose.project=${proj_name}" --filter "label=com.docker.compose.service=${service_name}" | head -n 1)"
  if [[ -z "$ctr" ]]; then
    printf 'Running container for service "%s" in project "%s" not found.\n' "$service_name" "$proj_name" >&2
    return 1
  fi
  printf '%s\n' "$ctr"
}

run_with_bundle() {
  local backend="$1"
  local profile="$2"
  shift 2
  local -a secret_specs=()
  while [[ $# -gt 0 && "$1" != "--" ]]; do
    secret_specs+=("$1")
    shift
  done
  [[ "${1:-}" == "--" ]] && shift

  ensure_work_dir
  local bundle_dir
  bundle_dir="$(mktemp -d "$WORK_DIR/bundle.XXXXXX")"
  chmod 0700 "$bundle_dir"

  local key_file="$bundle_dir/key"
  local akv_file="$bundle_dir/bundle.akv"
  local keygen_json
  keygen_json="$(ak secrets bundle keygen --key-out "$key_file" --json --no-interactive)"
  local recipient
  recipient="$(printf '%s' "$keygen_json" | jq -r '.data.recipient')"
  if [[ -z "$recipient" || "$recipient" == "null" ]]; then
    printf 'Failed to obtain bundle recipient from ak secrets bundle keygen.\n' >&2
    return 1
  fi

  local -a create_args=(secrets bundle create --profile "$profile" --encrypt-for "$recipient" --output "$akv_file" --no-interactive --quiet)
  if [[ -n "$backend" ]]; then
    create_args+=(--backend "$backend")
  fi
  local spec
  for spec in "${secret_specs[@]}"; do
    create_args+=(--secret "$spec")
  done
  ak "${create_args[@]}"

  local rc=0
  AK_CI_DECRYPT_KEY="$(<"$key_file")" \
    ak secrets run --bundle "$akv_file" --profile "$profile" -- "$@" || rc=$?

  shred -u "$key_file" "$akv_file" 2>/dev/null || true
  rm -rf "$bundle_dir"
  return "$rc"
}

provision_connstr_from_password_ref() {
  local target_ref="$1"
  local pw_ref="$2"
  local kind="$3"
  local environment="$4"
  local backend="$5"
  local description="$6"

  local state
  state="$(check_ref_state "$target_ref" "$backend")"
  if [[ "$state" == "present" ]]; then
    printf '%s exists\n' "$target_ref"
    return 0
  fi

  local ak_bin
  ak_bin="$(command -v ak)"
  run_with_bundle "$backend" "ariadnev-connstr" "SRC_PW=${pw_ref}" -- \
    "$SCRIPT_PATH" --internal-build-connstr \
      --target-ref "$target_ref" \
      --conn-kind "$kind" \
      --environment "$environment" \
      --backend "$backend" \
      --description "$description" \
      --ak-bin "$ak_bin"
}

format_connstr() {
  local kind="$1"
  local pw="$2"
  case "$kind" in
    platform)
      printf 'Host=postgres;Port=5432;Database=platform;Username=ariadnev_app;Password=%s' "$pw"
      ;;
    broker)
      printf 'amqp://ariadnev:%s@rabbitmq:5672/' "$pw"
      ;;
    valkey)
      printf 'valkey:6379,password=%s' "$pw"
      ;;
    *)
      printf 'Unknown connection string kind "%s".\n' "$kind" >&2
      return 2
      ;;
  esac
}

rotate_secret() {
  local prefix="$1"
  local environment="$2"
  local backend="$3"
  local suffix="$4"
  local project="$5"
  local cert_days="$6"

  case "$suffix" in
    POSTGRES_SUPERUSER_PASSWORD|POSTGRES_APP_PASSWORD|RABBITMQ_PASSWORD)
      if [[ -z "$project" ]]; then
        printf 'Rotating %s requires --project production|rehearsal.\n' "$suffix" >&2
        exit 2
      fi
      local proj_name
      proj_name="$(project_name "$project")"

      ensure_work_dir
      local pw_file rot_pw
      pw_file="$(mktemp "$WORK_DIR/rotpw.XXXXXX")"
      rot_pw="$(gen_password)"
      if ! [[ "$rot_pw" =~ ^[A-Za-z0-9_-]+$ ]]; then
        printf 'Generated password contains unexpected characters.\n' >&2
        exit 1
      fi
      printf '%s' "$rot_pw" > "$pw_file"

      case "$suffix" in
        POSTGRES_SUPERUSER_PASSWORD)
          local ctr
          ctr="$(find_running_service_container "$proj_name" "postgres")"
          printf "ALTER ROLE postgres WITH PASSWORD '%s';\n" "$rot_pw" | \
            docker exec -i "$ctr" psql -U postgres -d platform -v ON_ERROR_STOP=1 >/dev/null
          store_secret_stdin "${prefix}POSTGRES_SUPERUSER_PASSWORD" "$environment" "$backend" "PostgreSQL superuser password" "true" "" < "$pw_file"
          printf 'Rotated %sPOSTGRES_SUPERUSER_PASSWORD. Redeploy with compose-up.sh --project %s <image-tag> if container secret refresh is needed.\n' "$prefix" "$project"
          ;;
        POSTGRES_APP_PASSWORD)
          local ctr conn_file
          ctr="$(find_running_service_container "$proj_name" "postgres")"
          printf "ALTER ROLE ariadnev_app WITH PASSWORD '%s';\n" "$rot_pw" | \
            docker exec -i "$ctr" psql -U postgres -d platform -v ON_ERROR_STOP=1 >/dev/null
          store_secret_stdin "${prefix}POSTGRES_APP_PASSWORD" "$environment" "$backend" "PostgreSQL application role password" "true" "" < "$pw_file"
          conn_file="$(mktemp "$WORK_DIR/conn.XXXXXX")"
          format_connstr "platform" "$rot_pw" > "$conn_file"
          store_secret_stdin "${prefix}PLATFORM_CONNECTION_STRING" "$environment" "$backend" "Platform PostgreSQL connection string" "true" "" < "$conn_file"
          shred -u "$conn_file" 2>/dev/null || true
          printf 'Rotated %sPOSTGRES_APP_PASSWORD and %sPLATFORM_CONNECTION_STRING. Redeploy api and ingestion next: compose-up.sh --project %s <image-tag>\n' "$prefix" "$prefix" "$project"
          ;;
        RABBITMQ_PASSWORD)
          local ctr conn_file
          ctr="$(find_running_service_container "$proj_name" "rabbitmq")"
          { cat "$pw_file"; printf '\n'; } | \
            docker exec -i "$ctr" sh -c 'IFS= read -r pw && exec rabbitmqctl change_password ariadnev "$pw"' >/dev/null
          store_secret_stdin "${prefix}RABBITMQ_PASSWORD" "$environment" "$backend" "RabbitMQ application user password" "true" "" < "$pw_file"
          conn_file="$(mktemp "$WORK_DIR/conn.XXXXXX")"
          format_connstr "broker" "$rot_pw" > "$conn_file"
          store_secret_stdin "${prefix}BROKER_CONNECTION_STRING" "$environment" "$backend" "RabbitMQ AMQP connection string" "true" "" < "$conn_file"
          shred -u "$conn_file" 2>/dev/null || true
          printf 'Rotated %sRABBITMQ_PASSWORD and %sBROKER_CONNECTION_STRING. Redeploy api and ingestion next: compose-up.sh --project %s <image-tag>\n' "$prefix" "$prefix" "$project"
          ;;
      esac

      shred -u "$pw_file" 2>/dev/null || true
      ;;
    VALKEY_PASSWORD)
      if [[ -n "$project" ]]; then
        project_name "$project" >/dev/null
      fi
      ensure_work_dir
      local pw_file rot_pw conn_file
      pw_file="$(mktemp "$WORK_DIR/rotpw.XXXXXX")"
      rot_pw="$(gen_password)"
      printf '%s' "$rot_pw" > "$pw_file"
      store_secret_stdin "${prefix}VALKEY_PASSWORD" "$environment" "$backend" "Valkey password" "true" "" < "$pw_file"
      conn_file="$(mktemp "$WORK_DIR/conn.XXXXXX")"
      format_connstr "valkey" "$rot_pw" > "$conn_file"
      store_secret_stdin "${prefix}VALKEY_CONNECTION_STRING" "$environment" "$backend" "Valkey connection string" "true" "" < "$conn_file"
      shred -u "$pw_file" "$conn_file" 2>/dev/null || true
      printf 'Rotated %sVALKEY_PASSWORD and %sVALKEY_CONNECTION_STRING in vault. Redeploy valkey, api, and ingestion next: compose-up.sh --project %s <image-tag>\n' "$prefix" "$prefix" "${project:-<production|rehearsal>}"
      ;;
    IDENTITY_SIGNING_PFX|IDENTITY_ENCRYPTION_PFX|DATA_PROTECTION_PFX)
      local ref_pfx="${prefix}${suffix}"
      local ref_pw="${prefix}${suffix}_PASSWORD"
      local ref_prev_pfx="${prefix}${suffix}_PREVIOUS"
      local ref_prev_pw="${prefix}${suffix}_PREVIOUS_PASSWORD"

      if [[ "$(check_ref_state "$ref_pfx" "$backend")" != "present" || "$(check_ref_state "$ref_pw" "$backend")" != "present" ]]; then
        printf 'Cannot rotate %s: current certificate or password ref does not exist.\n' "$suffix" >&2
        exit 1
      fi

      local meta _cn _ku desc_prefix
      meta="$(cert_meta "$suffix")"
      IFS='|' read -r _cn _ku desc_prefix <<< "$meta"

      local ak_bin
      ak_bin="$(command -v ak)"
      run_with_bundle "$backend" "ariadnev-cert-rotate" \
        "OLD_PFX=${ref_pfx}" "OLD_PW=${ref_pw}" -- \
        "$SCRIPT_PATH" --internal-store-previous \
          --ref-prev-pfx "$ref_prev_pfx" \
          --ref-prev-pw "$ref_prev_pw" \
          --environment "$environment" \
          --backend "$backend" \
          --description "$desc_prefix" \
          --ak-bin "$ak_bin"

      store_cert_pair "$prefix" "$suffix" "$environment" "$backend" "$cert_days" "true"
      printf 'Rolled %s to %s and stored a new certificate. Redeploy api next: compose-up.sh --project %s <image-tag>\n' \
        "$ref_pfx" "$ref_prev_pfx" "${project:-<production|rehearsal>}"
      ;;
    *)
      printf 'Unsupported rotation target "%s".\n' "$suffix" >&2
      exit 2
      ;;
  esac
}

main() {
  local mode="provision"
  local prefix="" environment="" backend="" rotate_suffix="" project="" cert_days="730"
  local target_ref="" conn_kind="" description="" ak_bin="ak"
  local ref_prev_pfx="" ref_prev_pw=""

  while [[ $# -gt 0 ]]; do
    case "$1" in
      --prefix)
        [[ $# -ge 2 ]] || usage
        prefix="$2"; shift 2 ;;
      --environment)
        [[ $# -ge 2 ]] || usage
        environment="$2"; shift 2 ;;
      --backend)
        [[ $# -ge 2 ]] || usage
        backend="$2"; shift 2 ;;
      --rotate)
        [[ $# -ge 2 ]] || usage
        rotate_suffix="$2"; shift 2 ;;
      --project)
        [[ $# -ge 2 ]] || usage
        project="$2"; shift 2 ;;
      --cert-days)
        [[ $# -ge 2 ]] || usage
        cert_days="$2"; shift 2 ;;
      --internal-store-previous)
        mode="internal_store_previous"; shift ;;
      --internal-build-connstr)
        mode="internal_build_connstr"; shift ;;
      --target-ref)
        [[ $# -ge 2 ]] || usage
        target_ref="$2"; shift 2 ;;
      --conn-kind)
        [[ $# -ge 2 ]] || usage
        conn_kind="$2"; shift 2 ;;
      --description)
        [[ $# -ge 2 ]] || usage
        description="$2"; shift 2 ;;
      --ak-bin)
        [[ $# -ge 2 ]] || usage
        ak_bin="$2"; shift 2 ;;
      --ref-prev-pfx)
        [[ $# -ge 2 ]] || usage
        ref_prev_pfx="$2"; shift 2 ;;
      --ref-prev-pw)
        [[ $# -ge 2 ]] || usage
        ref_prev_pw="$2"; shift 2 ;;
      -h|--help)
        usage ;;
      *)
        printf 'Unknown argument "%s".\n' "$1" >&2
        usage ;;
    esac
  done

  if [[ "$mode" == "internal_store_previous" ]]; then
    if [[ -z "${OLD_PFX:-}" || -z "${OLD_PW:-}" || -z "$ref_prev_pfx" || -z "$ref_prev_pw" || -z "$environment" ]]; then
      printf 'Missing parameters for internal previous-certificate copy.\n' >&2
      exit 2
    fi
    printf '%s' "$OLD_PFX" | store_secret_stdin "$ref_prev_pfx" "$environment" "$backend" "Previous ${description} PKCS12 certificate" "true" "" "$ak_bin"
    printf '%s' "$OLD_PW" | store_secret_stdin "$ref_prev_pw" "$environment" "$backend" "Previous ${description} PKCS12 password" "true" "" "$ak_bin"
    return 0
  fi

  if [[ "$mode" == "internal_build_connstr" ]]; then
    if [[ -z "${SRC_PW:-}" || -z "$target_ref" || -z "$conn_kind" || -z "$environment" ]]; then
      printf 'Missing parameters for internal connection string build.\n' >&2
      exit 2
    fi
    format_connstr "$conn_kind" "$SRC_PW" | store_secret_stdin "$target_ref" "$environment" "$backend" "$description" "false" "" "$ak_bin"
    return 0
  fi

  if [[ -z "$prefix" || -z "$environment" ]]; then
    usage
  fi
  if ! [[ "$cert_days" =~ ^[1-9][0-9]*$ ]]; then
    printf 'Invalid --cert-days "%s"; expected a positive integer.\n' "$cert_days" >&2
    exit 2
  fi

  if [[ -n "$rotate_suffix" ]]; then
    rotate_secret "$prefix" "$environment" "$backend" "$rotate_suffix" "$project" "$cert_days"
    return 0
  fi

  ensure_work_dir

  provision_password_if_missing "${prefix}POSTGRES_SUPERUSER_PASSWORD" "$environment" "$backend" "PostgreSQL superuser password"

  local pg_app_pw_file="$WORK_DIR/pg_app.pw"
  provision_password_if_missing "${prefix}POSTGRES_APP_PASSWORD" "$environment" "$backend" "PostgreSQL application role password" "$pg_app_pw_file"
  if [[ -f "$pg_app_pw_file" ]]; then
    if [[ "$(check_ref_state "${prefix}PLATFORM_CONNECTION_STRING" "$backend")" == "present" ]]; then
      printf '%s exists\n' "${prefix}PLATFORM_CONNECTION_STRING"
    else
      format_connstr "platform" "$(tr -d '\n' < "$pg_app_pw_file")" | \
        store_secret_stdin "${prefix}PLATFORM_CONNECTION_STRING" "$environment" "$backend" "Platform PostgreSQL connection string" "false" ""
    fi
    shred -u "$pg_app_pw_file" 2>/dev/null || true
  else
    provision_connstr_from_password_ref "${prefix}PLATFORM_CONNECTION_STRING" "${prefix}POSTGRES_APP_PASSWORD" "platform" "$environment" "$backend" "Platform PostgreSQL connection string"
  fi

  local rmq_pw_file="$WORK_DIR/rmq.pw"
  provision_password_if_missing "${prefix}RABBITMQ_PASSWORD" "$environment" "$backend" "RabbitMQ application user password" "$rmq_pw_file"
  if [[ -f "$rmq_pw_file" ]]; then
    if [[ "$(check_ref_state "${prefix}BROKER_CONNECTION_STRING" "$backend")" == "present" ]]; then
      printf '%s exists\n' "${prefix}BROKER_CONNECTION_STRING"
    else
      format_connstr "broker" "$(tr -d '\n' < "$rmq_pw_file")" | \
        store_secret_stdin "${prefix}BROKER_CONNECTION_STRING" "$environment" "$backend" "RabbitMQ AMQP connection string" "false" ""
    fi
    shred -u "$rmq_pw_file" 2>/dev/null || true
  else
    provision_connstr_from_password_ref "${prefix}BROKER_CONNECTION_STRING" "${prefix}RABBITMQ_PASSWORD" "broker" "$environment" "$backend" "RabbitMQ AMQP connection string"
  fi

  local vk_pw_file="$WORK_DIR/vk.pw"
  provision_password_if_missing "${prefix}VALKEY_PASSWORD" "$environment" "$backend" "Valkey password" "$vk_pw_file"
  if [[ -f "$vk_pw_file" ]]; then
    if [[ "$(check_ref_state "${prefix}VALKEY_CONNECTION_STRING" "$backend")" == "present" ]]; then
      printf '%s exists\n' "${prefix}VALKEY_CONNECTION_STRING"
    else
      format_connstr "valkey" "$(tr -d '\n' < "$vk_pw_file")" | \
        store_secret_stdin "${prefix}VALKEY_CONNECTION_STRING" "$environment" "$backend" "Valkey connection string" "false" ""
    fi
    shred -u "$vk_pw_file" 2>/dev/null || true
  else
    provision_connstr_from_password_ref "${prefix}VALKEY_CONNECTION_STRING" "${prefix}VALKEY_PASSWORD" "valkey" "$environment" "$backend" "Valkey connection string"
  fi

  provision_password_if_missing "${prefix}WEB_CLIENT_SECRET" "$environment" "$backend" "OpenIddict confidential web client secret"

  provision_cert_if_missing "$prefix" "IDENTITY_SIGNING_PFX" "$environment" "$backend" "$cert_days"
  provision_cert_if_missing "$prefix" "IDENTITY_ENCRYPTION_PFX" "$environment" "$backend" "$cert_days"
  provision_cert_if_missing "$prefix" "DATA_PROTECTION_PFX" "$environment" "$backend" "$cert_days"
}

main "$@"
