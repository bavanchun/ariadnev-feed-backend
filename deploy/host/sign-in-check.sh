#!/usr/bin/env bash
set -euo pipefail
umask 077

# Interactive PKCE sign-in and token-exchange verification for the production API.

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd -P)"
# shellcheck source=deploy/host/lib.sh
source "${SCRIPT_DIR}/lib.sh"

API_BASE="${ARIADNEV_API_BASE_URL:-https://feed-api.ariadnev.com}"
REDIRECT_URI="${ARIADNEV_REDIRECT_URI:-https://feed.ariadnev.com/auth/callback}"
CLIENT_ID="ariadnev-feed-web"
WEB_CLIENT_SECRET_REF="${ARIADNEV_WEB_CLIENT_SECRET_REF:-ARIADNEV_PROD_WEB_CLIENT_SECRET}"

TMP_DIR=""
cleanup() {
  if [[ -n "$TMP_DIR" && -d "$TMP_DIR" ]]; then
    find "$TMP_DIR" -type f -exec shred -u {} + 2>/dev/null || true
    rm -rf "$TMP_DIR"
  fi
}
trap cleanup EXIT
trap 'exit 130' INT
trap 'exit 143' TERM

usage() {
  cat >&2 <<'EOF'
Usage: sign-in-check.sh [--backend <backend>]
EOF
  exit 2
}

require_cmd() {
  local cmd="$1"
  if ! command -v "$cmd" >/dev/null 2>&1; then
    printf 'Required command not found: %s\n' "$cmd" >&2
    exit 1
  fi
}

main() {
  local backend="${AK_SECRETS_BACKEND:-}"

  while [[ $# -gt 0 ]]; do
    case "$1" in
      --backend)
        [[ $# -ge 2 ]] || usage
        backend="$2"
        shift 2
        ;;
      -h|--help)
        usage
        ;;
      *)
        printf 'Unknown argument "%s".\n' "$1" >&2
        usage
        ;;
    esac
  done

  local ak_bin="${AK_BIN:-ak}"
  local curl_bin="${ARIADNEV_CURL_BIN:-/usr/bin/curl}"

  require_cmd "$ak_bin"
  require_cmd "$curl_bin"
  require_cmd python3
  require_cmd shred

  TMP_DIR="$(secret_runtime_dir ariadnev-sign-in-check)"

  local verifier_file="${TMP_DIR}/code_verifier"
  local state_file="${TMP_DIR}/state"
  local callback_file="${TMP_DIR}/callback_url"
  local token_body_file="${TMP_DIR}/token_body"
  local token_resp_file="${TMP_DIR}/token_resp.json"
  local token_meta_file="${TMP_DIR}/token_meta"
  local auth_header_file="${TMP_DIR}/auth_header"
  local me_resp_file="${TMP_DIR}/me_resp.json"
  local revoke_body_file="${TMP_DIR}/revoke_body"
  local revoke_resp_file="${TMP_DIR}/revoke_resp"

  local authorize_url
  authorize_url="$(python3 - "$API_BASE" "$REDIRECT_URI" "$CLIENT_ID" "$verifier_file" "$state_file" <<'PY'
import base64
import hashlib
import os
import secrets
import sys
import urllib.parse

api_base, redirect_uri, client_id, verifier_path, state_path = sys.argv[1:6]

verifier = base64.urlsafe_b64encode(secrets.token_bytes(32)).rstrip(b"=").decode("ascii")
challenge = base64.urlsafe_b64encode(
    hashlib.sha256(verifier.encode("ascii")).digest()
).rstrip(b"=").decode("ascii")
state = base64.urlsafe_b64encode(secrets.token_bytes(24)).rstrip(b"=").decode("ascii")

for path, value in ((verifier_path, verifier), (state_path, state)):
    fd = os.open(path, os.O_WRONLY | os.O_CREAT | os.O_TRUNC, 0o600)
    with os.fdopen(fd, "w", encoding="utf-8") as fh:
        fh.write(value)

encoded_redirect = urllib.parse.quote(redirect_uri, safe="")
encoded_client = urllib.parse.quote(client_id, safe="")
url = (
    f"{api_base.rstrip('/')}/v1/connect/authorize"
    f"?response_type=code"
    f"&client_id={encoded_client}"
    f"&redirect_uri={encoded_redirect}"
    f"&scope=openid%20profile%20offline_access%20api"
    f"&code_challenge={challenge}"
    f"&code_challenge_method=S256"
    f"&state={state}"
)
print(url)
PY
)"

  printf '%s\n' "$authorize_url"

  local callback_url=""
  if [[ -t 0 ]]; then
    printf 'Paste final callback URL (hidden): ' >&2
  fi
  IFS= read -rs callback_url || true
  if [[ -t 0 ]]; then
    printf '\n' >&2
  fi
  if [[ -z "${callback_url//[[:space:]]/}" ]]; then
    printf 'Callback URL is empty.\n' >&2
    exit 1
  fi

  # Write callback URL via shell builtin redirection so it never enters process argv.
  printf '%s' "$callback_url" > "$callback_file"
  chmod 0600 "$callback_file"
  unset callback_url

  python3 - "$callback_file" "$state_file" "$verifier_file" "$REDIRECT_URI" "$token_body_file" <<'PY'
import os
import secrets
import sys
import urllib.parse

callback_path, state_path, verifier_path, redirect_uri, token_body_path = sys.argv[1:6]

def sanitize_single_line(text):
    return " ".join(text.replace("\r", " ").replace("\n", " ").split())

with open(callback_path, "r", encoding="utf-8") as fh:
    raw_callback = fh.read().strip()

with open(state_path, "r", encoding="utf-8") as fh:
    expected_state = fh.read().strip()

with open(verifier_path, "r", encoding="utf-8") as fh:
    code_verifier = fh.read().strip()

parsed = urllib.parse.urlparse(raw_callback)
params = urllib.parse.parse_qs(parsed.query, keep_blank_values=True)

if "error" in params:
    err = sanitize_single_line(params["error"][0]) or "unknown"
    desc_list = params.get("error_description") or []
    desc = sanitize_single_line(desc_list[0]) if desc_list else ""
    if desc:
        sys.stderr.write(f"Callback returned error: {err} ({desc})\n")
    else:
        sys.stderr.write(f"Callback returned error: {err}\n")
    sys.exit(1)

callback_state = (params.get("state") or [""])[0]
if not callback_state or not secrets.compare_digest(callback_state, expected_state):
    sys.stderr.write("Callback state mismatch or missing.\n")
    sys.exit(1)

code = (params.get("code") or [""])[0]
if not code:
    sys.stderr.write("Callback URL is missing authorization code.\n")
    sys.exit(1)

body = urllib.parse.urlencode(
    [
        ("grant_type", "authorization_code"),
        ("code", code),
        ("redirect_uri", redirect_uri),
        ("code_verifier", code_verifier),
    ]
)
fd = os.open(token_body_path, os.O_WRONLY | os.O_CREAT | os.O_TRUNC, 0o600)
with os.fdopen(fd, "w", encoding="utf-8") as fh:
    fh.write(body)
PY

  local key_file="${TMP_DIR}/bundle.key"
  local akv_file="${TMP_DIR}/bundle.akv"
  local keygen_json recipient
  keygen_json="$("$ak_bin" secrets bundle keygen --key-out "$key_file" --json --no-interactive)"
  recipient="$(printf '%s' "$keygen_json" | python3 -c 'import json,sys; d=json.load(sys.stdin); print((d.get("data") or {}).get("recipient") or "")')"
  if [[ -z "$recipient" || "$recipient" == "null" ]]; then
    printf 'Failed to obtain bundle recipient from ak secrets bundle keygen.\n' >&2
    exit 1
  fi

  local -a create_args=(
    secrets bundle create
    --profile ariadnev-feed-sign-in-check
    --encrypt-for "$recipient"
    --output "$akv_file"
    --no-interactive
    --quiet
    --secret "WEB_CLIENT_SECRET=${WEB_CLIENT_SECRET_REF}"
  )
  if [[ -n "$backend" ]]; then
    create_args+=(--backend "$backend")
  fi
  "$ak_bin" "${create_args[@]}"

  local token_http="" token_rc=0
  token_http="$(
    AK_CI_DECRYPT_KEY="$(cat "$key_file")" \
      "$ak_bin" secrets run --bundle "$akv_file" --profile ariadnev-feed-sign-in-check -- \
      "$curl_bin" -sS --connect-timeout 10 --max-time 30 \
      --variable %WEB_CLIENT_SECRET \
      --expand-user 'ariadnev-feed-web:{{WEB_CLIENT_SECRET}}' \
      --data-binary "@${token_body_file}" \
      -H 'Content-Type: application/x-www-form-urlencoded' \
      -o "${token_resp_file}" \
      -w '%{http_code}' \
      "${API_BASE%/}/v1/connect/token"
  )" || token_rc=$?

  if [[ "$token_rc" -eq 8 ]]; then
    printf 'Answer the pending requests with "ak secrets approve", then run again.\n' >&2
    exit 8
  elif [[ "$token_rc" -eq 9 ]]; then
    printf 'Approval cooldown active; wait before retrying.\n' >&2
    exit 9
  elif [[ "$token_rc" -ne 0 && -z "$token_http" ]]; then
    printf 'Token request failed before receiving an HTTP response (exit %d).\n' "$token_rc" >&2
    exit 1
  fi

  python3 - "$token_http" "$token_resp_file" "$auth_header_file" "$revoke_body_file" "$token_meta_file" <<'PY'
import json
import os
import sys
import urllib.parse

token_http, resp_path, auth_header_path, revoke_body_path, meta_path = sys.argv[1:6]

raw_body = ""
if os.path.exists(resp_path):
    with open(resp_path, "r", encoding="utf-8", errors="replace") as fh:
        raw_body = fh.read()

payload = None
try:
    payload = json.loads(raw_body) if raw_body.strip() else None
except Exception:
    payload = None

err_code = payload.get("error") if isinstance(payload, dict) else None
if err_code == "invalid_grant" or "invalid_grant" in raw_body:
    sys.stderr.write(
        "Token exchange returned invalid_grant: the authorization code either expired "
        "or was already consumed by a live frontend BFF handling feed.ariadnev.com/auth/callback.\n"
    )
    sys.exit(1)

if token_http != "200":
    safe_err = f" ({err_code})" if isinstance(err_code, str) and err_code else ""
    sys.stderr.write(f"Token exchange failed with HTTP {token_http}{safe_err}.\n")
    sys.exit(1)

if not isinstance(payload, dict):
    sys.stderr.write("Token response was not valid JSON.\n")
    sys.exit(1)

access_token = payload.get("access_token")
if not isinstance(access_token, str) or not access_token:
    sys.stderr.write("Token response is missing access_token.\n")
    sys.exit(1)

fd = os.open(auth_header_path, os.O_WRONLY | os.O_CREAT | os.O_TRUNC, 0o600)
with os.fdopen(fd, "w", encoding="utf-8") as fh:
    fh.write(f"Authorization: Bearer {access_token}\n")

refresh_token = payload.get("refresh_token")
if isinstance(refresh_token, str) and refresh_token:
    revoke_body = urllib.parse.urlencode(
        [
            ("token_type_hint", "refresh_token"),
            ("token", refresh_token),
        ]
    )
    rfd = os.open(revoke_body_path, os.O_WRONLY | os.O_CREAT | os.O_TRUNC, 0o600)
    with os.fdopen(rfd, "w", encoding="utf-8") as fh:
        fh.write(revoke_body)

token_type = payload.get("token_type")
if not isinstance(token_type, str) or not token_type:
    token_type = "unknown"
expires_in = payload.get("expires_in")
if expires_in is None or isinstance(expires_in, bool):
    expires_str = "unknown"
else:
    expires_str = str(expires_in)

mfd = os.open(meta_path, os.O_WRONLY | os.O_CREAT | os.O_TRUNC, 0o600)
with os.fdopen(mfd, "w", encoding="utf-8") as fh:
    fh.write(f"{token_type}\n{expires_str}\n")
PY

  local token_type="unknown" expires_in="unknown"
  {
    IFS= read -r token_type || true
    IFS= read -r expires_in || true
  } < "$token_meta_file"

  local me_http="000" me_rc=0
  me_http="$(
    "$curl_bin" -sS --connect-timeout 10 --max-time 30 \
      -H "@${auth_header_file}" \
      -o "${me_resp_file}" \
      -w '%{http_code}' \
      "${API_BASE%/}/v1/me"
  )" || me_rc=$?

  local github_login="unknown"
  if [[ -f "$me_resp_file" ]]; then
    github_login="$(python3 - "$me_resp_file" <<'PY'
import json
import sys

try:
    with open(sys.argv[1], "r", encoding="utf-8", errors="replace") as fh:
        data = json.load(fh)
except Exception:
    print("unknown")
    sys.exit(0)

login = None
if isinstance(data, dict):
    val = data.get("githubLogin")
    if isinstance(val, str) and val.strip():
        login = val.strip()
    elif isinstance(data.get("data"), dict):
        nested = data["data"].get("githubLogin")
        if isinstance(nested, str) and nested.strip():
            login = nested.strip()

if login:
    print(" ".join(login.replace("\r", " ").replace("\n", " ").split()))
else:
    print("unknown")
PY
)"
  fi

  local revoke_http="skipped" revoke_rc=0
  if [[ -f "$revoke_body_file" ]]; then
    revoke_http="$(
      AK_CI_DECRYPT_KEY="$(cat "$key_file")" \
        "$ak_bin" secrets run --bundle "$akv_file" --profile ariadnev-feed-sign-in-check -- \
        "$curl_bin" -sS --connect-timeout 10 --max-time 30 \
        --variable %WEB_CLIENT_SECRET \
        --expand-user 'ariadnev-feed-web:{{WEB_CLIENT_SECRET}}' \
        --data-binary "@${revoke_body_file}" \
        -H 'Content-Type: application/x-www-form-urlencoded' \
        -o "${revoke_resp_file}" \
        -w '%{http_code}' \
        "${API_BASE%/}/v1/connect/revoke"
    )" || revoke_rc=$?
  fi

  printf 'token_http: %s\n' "$token_http"
  printf 'me_http: %s\n' "$me_http"
  printf 'revoke_http: %s\n' "$revoke_http"
  printf 'githubLogin: %s\n' "$github_login"
  printf 'token_type: %s\n' "$token_type"
  printf 'expires_in: %s\n' "$expires_in"

  if [[ "$me_rc" -ne 0 || "$me_http" != "200" ]]; then
    exit 1
  fi
  if [[ "$revoke_http" != "skipped" ]]; then
    if [[ "$revoke_rc" -ne 0 || ( "$revoke_http" != "200" && "$revoke_http" != "204" ) ]]; then
      exit 1
    fi
  fi
}

main "$@"
