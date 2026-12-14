#!/usr/bin/env bash
set -euo pipefail
umask 077

# Periodic host OS, security-advisory, vault-certificate, and availability audit.

SRV="${ARIADNEV_SRV_ROOT:-${HOME}/srv/ariadnev-feed}"
TMP_REPORT=""
trap 'rm -f "${TMP_REPORT:-}"' EXIT

usage() {
  cat >&2 <<'EOF'
Usage: host-audit.sh [--backend <backend>]
EOF
  exit 2
}

AUDIT_FAILED=0
REPORT_LINES=()

add_line() {
  REPORT_LINES+=("$1")
}

audit_os_updates() {
  if command -v checkupdates >/dev/null 2>&1; then
    local cu_out="" rc=0
    cu_out="$(checkupdates 2>&1)" || rc=$?
    if [[ "$rc" -eq 0 ]]; then
      local pending_count
      pending_count="$(printf '%s\n' "$cu_out" | awk 'NF { count++ } END { print count + 0 }')"
      add_line "os_updates_pending: ${pending_count}"
    elif [[ "$rc" -eq 2 ]]; then
      add_line "os_updates_pending: 0"
    else
      add_line "os_updates_pending: FAIL (checkupdates_exit=${rc})"
      AUDIT_FAILED=1
    fi
  else
    add_line "checkupdates: unavailable"
  fi
}

audit_security_advisories() {
  if command -v arch-audit >/dev/null 2>&1; then
    local aa_out="" rc=0
    aa_out="$(arch-audit --upgradable 2>&1)" || rc=$?
    local aa_count
    aa_count="$(printf '%s\n' "$aa_out" | awk 'NF { count++ } END { print count + 0 }')"
    if [[ "$rc" -ne 0 || "$aa_count" -gt 0 ]]; then
      AUDIT_FAILED=1
      if [[ "$aa_count" -gt 0 ]]; then
        add_line "security_advisories: FAIL (${aa_count} upgradable advisory lines)"
        local adv_line
        while IFS= read -r adv_line; do
          [[ -z "${adv_line//[[:space:]]/}" ]] && continue
          add_line "  ${adv_line}"
        done <<< "$aa_out"
      else
        add_line "security_advisories: FAIL (arch-audit_exit=${rc})"
      fi
    else
      add_line "security_advisories: ok (0)"
    fi
  else
    add_line "arch-audit: unavailable (install arch-audit)"
    AUDIT_FAILED=1
  fi
}

audit_vault_certs() {
  local backend="$1"
  local ak_bin="${AK_BIN:-ak}"
  local default_refs="ARIADNEV_PROD_IDENTITY_SIGNING_PFX ARIADNEV_PROD_IDENTITY_ENCRYPTION_PFX ARIADNEV_PROD_DATA_PROTECTION_PFX"
  local raw_list="${ARIADNEV_CERT_AUDIT_LIST:-$default_refs}"
  local normalized_list="${raw_list//,/ }"
  local -a cert_refs=()
  read -r -a cert_refs <<< "$normalized_list"

  if [[ "${#cert_refs[@]}" -eq 0 ]]; then
    add_line "vault_certs: skipped (empty list)"
    return 0
  fi

  if ! command -v "$ak_bin" >/dev/null 2>&1; then
    local ref
    for ref in "${cert_refs[@]}"; do
      [[ -z "$ref" ]] && continue
      add_line "${ref}: FAIL (ak_unavailable)"
    done
    AUDIT_FAILED=1
    return 0
  fi

  local ref
  for ref in "${cert_refs[@]}"; do
    [[ -z "$ref" ]] && continue
    local -a ak_args=(secrets get "$ref" --json --no-interactive)
    if [[ -n "$backend" ]]; then
      ak_args+=(--backend "$backend")
    fi

    local json_out="" rc=0
    json_out="$("$ak_bin" "${ak_args[@]}" 2>/dev/null)" || rc=$?

    if [[ "$rc" -eq 3 ]]; then
      add_line "${ref}: not_configured"
      continue
    elif [[ "$rc" -ne 0 ]]; then
      add_line "${ref}: FAIL (ak_exit=${rc})"
      AUDIT_FAILED=1
      continue
    fi

    local eval_out="" eval_rc=0
    eval_out="$(printf '%s' "$json_out" | python3 /dev/fd/3 3<<'PY'
from datetime import datetime, timezone
import json
import sys

try:
    payload = json.load(sys.stdin)
except Exception:
    print("FAIL (missing_expiry_metadata)")
    sys.exit(1)

if not isinstance(payload, dict):
    print("FAIL (missing_expiry_metadata)")
    sys.exit(1)

candidates = []
data = payload.get("data")
if isinstance(data, dict):
    profile = data.get("profile")
    if isinstance(profile, dict):
        candidates.append(profile)
    candidates.append(data)
candidates.append(payload)

expires_raw = None
for obj in candidates:
    for key in ("expiresAt", "expires_at"):
        val = obj.get(key)
        if isinstance(val, dict):
            val = val.get("value")
        if isinstance(val, str) and val.strip():
            expires_raw = val.strip()
            break
    if expires_raw is not None:
        break

if not expires_raw:
    print("FAIL (missing_expiry_metadata)")
    sys.exit(1)

iso_candidate = expires_raw[:-1] + "+00:00" if expires_raw.endswith("Z") else expires_raw
try:
    expires_dt = datetime.fromisoformat(iso_candidate)
except ValueError:
    print("FAIL (missing_expiry_metadata)")
    sys.exit(1)

if expires_dt.tzinfo is None:
    expires_dt = expires_dt.replace(tzinfo=timezone.utc)
else:
    expires_dt = expires_dt.astimezone(timezone.utc)

now = datetime.now(timezone.utc)
days_left = (expires_dt - now).days
expires_date = expires_dt.strftime("%Y-%m-%dT%H:%M:%SZ")

if days_left < 60:
    print(f"FAIL (expires={expires_date}, days_left={days_left}, threshold=60)")
    sys.exit(1)

print(f"ok (expires={expires_date}, days_left={days_left})")
sys.exit(0)
PY
)" || eval_rc=$?

    add_line "${ref}: ${eval_out}"
    if [[ "$eval_rc" -ne 0 ]]; then
      AUDIT_FAILED=1
    fi
  done
}

audit_logind_lid_switch() {
  if ! command -v systemd-analyze >/dev/null 2>&1; then
    add_line "logind_lid_switch: FAIL (systemd-analyze_unavailable)"
    AUDIT_FAILED=1
    return 0
  fi

  local cat_out="" rc=0
  cat_out="$(systemd-analyze cat-config systemd/logind.conf 2>&1)" || rc=$?
  if [[ "$rc" -ne 0 ]]; then
    add_line "logind_lid_switch: FAIL (systemd-analyze_exit=${rc})"
    AUDIT_FAILED=1
    return 0
  fi

  local lid_switch="" lid_ext=""
  local line key val
  while IFS= read -r line; do
    line="${line%$'\r'}"
    [[ "$line" =~ ^[[:space:]]*(#|$) ]] && continue
    [[ "$line" == *"="* ]] || continue
    key="${line%%=*}"
    val="${line#*=}"
    key="${key#"${key%%[![:space:]]*}"}"
    key="${key%"${key##*[![:space:]]}"}"
    val="${val#"${val%%[![:space:]]*}"}"
    val="${val%"${val##*[![:space:]]}"}"
    case "$key" in
      HandleLidSwitch)
        lid_switch="$val"
        ;;
      HandleLidSwitchExternalPower)
        lid_ext="$val"
        ;;
    esac
  done <<< "$cat_out"

  if [[ "$lid_switch" == "ignore" && "$lid_ext" == "ignore" ]]; then
    add_line "logind_lid_switch: ok (HandleLidSwitch=ignore, HandleLidSwitchExternalPower=ignore)"
  else
    add_line "logind_lid_switch: FAIL (HandleLidSwitch=${lid_switch:-unset}, HandleLidSwitchExternalPower=${lid_ext:-unset})"
    AUDIT_FAILED=1
  fi
}

audit_idle_daemons() {
  if ! command -v pgrep >/dev/null 2>&1; then
    add_line "idle_daemons: FAIL (pgrep_unavailable)"
    AUDIT_FAILED=1
    return 0
  fi

  local -a running=()
  local daemon
  for daemon in hypridle swayidle xautolock; do
    if pgrep -x "$daemon" >/dev/null 2>&1; then
      running+=("$daemon")
    fi
  done

  if [[ "${#running[@]}" -eq 0 ]]; then
    add_line "idle_daemons: ok (none)"
  else
    local joined
    joined="$(printf '%s,' "${running[@]}")"
    add_line "idle_daemons: FAIL (running=${joined%,})"
    AUDIT_FAILED=1
  fi
}

audit_wifi_power_save() {
  local iface="${ARIADNEV_WIFI_IFACE:-wlp4s0}"
  if [[ -e "/sys/class/net/${iface}" || -n "${ARIADNEV_WIFI_IFACE:-}" ]]; then
    if ! command -v iw >/dev/null 2>&1; then
      add_line "wifi_power_save: FAIL (${iface}: iw_unavailable)"
      AUDIT_FAILED=1
      return 0
    fi

    local ps_out="" rc=0
    ps_out="$(iw dev "$iface" get power_save 2>&1)" || rc=$?
    if [[ "$rc" -ne 0 ]]; then
      add_line "wifi_power_save: FAIL (${iface}: iw_exit=${rc})"
      AUDIT_FAILED=1
    elif grep -Fq "Power save: off" <<< "$ps_out"; then
      add_line "wifi_power_save: ok (${iface}: off)"
    else
      add_line "wifi_power_save: FAIL (${iface}: power_save_not_off)"
      AUDIT_FAILED=1
    fi
  else
    add_line "wifi_power_save: skipped (no ${iface} interface)"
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

  local state_dir="${SRV}/state"
  local out_file="${state_dir}/host-audit.txt"
  mkdir -p "$state_dir"
  chmod 0700 "$state_dir"

  add_line "audited_at_utc: $(date -u +%Y-%m-%dT%H:%M:%SZ)"

  if systemctl is-active --quiet ariadnev-feed-firewall.service; then
    add_line "feed_firewall: ok (ariadnev-feed-firewall.service is active)"
  else
    add_line "feed_firewall: FAIL (ariadnev-feed-firewall.service is not active)"
    AUDIT_FAILED=1
  fi

  audit_os_updates
  audit_security_advisories
  audit_vault_certs "$backend"
  audit_logind_lid_switch
  audit_idle_daemons
  audit_wifi_power_save

  if [[ "$AUDIT_FAILED" -eq 0 ]]; then
    add_line "overall_status: ok"
  else
    add_line "overall_status: failed"
  fi

  TMP_REPORT="$(mktemp "${state_dir}/.host-audit.XXXXXX")"
  chmod 0600 "$TMP_REPORT"
  printf '%s\n' "${REPORT_LINES[@]}" > "$TMP_REPORT"
  cat "$TMP_REPORT"
  mv -f "$TMP_REPORT" "$out_file"
  TMP_REPORT=""

  exit "$AUDIT_FAILED"
}

main "$@"
