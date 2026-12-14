#!/usr/bin/env bash
set -euo pipefail
umask 077

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd -P)"
# shellcheck source=deploy/host/lib.sh
source "${SCRIPT_DIR}/lib.sh"

SRV="${ARIADNEV_SRV_ROOT:-${HOME}/srv/ariadnev-feed}"

usage() {
  cat >&2 <<'EOF'
Usage: preflight.sh
EOF
  exit 2
}

find_existing_ancestor() {
  local path="$1"
  while [[ ! -d "$path" ]]; do
    local parent
    parent="$(dirname "$path")"
    if [[ "$parent" == "$path" ]]; then
      break
    fi
    path="$parent"
  done
  printf '%s\n' "$path"
}

check_docker() {
  local root_dir
  if ! root_dir="$(docker info --format '{{.DockerRootDir}}' 2>/dev/null)"; then
    printf 'Preflight failed: Docker daemon is not responding.\n' >&2
    exit 1
  fi
  if [[ "$root_dir" != "/var/lib/docker" ]]; then
    printf 'Preflight failed: Docker data root is "%s", expected "/var/lib/docker" (the native engine).\n' "$root_dir" >&2
    exit 1
  fi
}

# The feed's own bridges are the only places a route may use its reserved range.
check_subnet_overlap() {
  local routes
  if ! routes="$(ip -4 -json route show table all 2>/dev/null)"; then
    printf 'Preflight failed: could not list host routes.\n' >&2
    exit 1
  fi

  printf '%s' "$routes" | python3 /dev/fd/3 3<<'PY' || exit 1
import ipaddress
import json
import re
import sys

reserved = ipaddress.IPv4Network("10.130.224.0/19")
feed_bridge = re.compile(r"af-(?:prod|reh)-(?:edge|data|egress|ops)")

try:
    overlaps = []
    for route in json.load(sys.stdin):
        destination, device = route["dst"], route.get("dev", "")
        if destination == "default" or feed_bridge.fullmatch(device):
            continue
        if reserved.overlaps(ipaddress.ip_network(destination, strict=False)):
            overlaps.append(f"{destination} dev {device or '-'}")
except (AttributeError, KeyError, TypeError, ValueError):
    sys.exit("Preflight failed: could not read the host route list.")

if overlaps:
    sys.exit(f"Preflight failed: host routes overlap the feed range {reserved}: {', '.join(overlaps)}")
PY
}

check_disk_space() {
  local min_gib="${ARIADNEV_PREFLIGHT_MIN_DISK_GIB:-5}"
  if ! [[ "$min_gib" =~ ^[0-9]+$ ]]; then
    printf 'Invalid ARIADNEV_PREFLIGHT_MIN_DISK_GIB "%s".\n' "$min_gib" >&2
    exit 2
  fi

  local probe_dir avail_kib min_kib
  probe_dir="$(find_existing_ancestor "$SRV")"
  avail_kib="$(df -Pk "$probe_dir" | awk 'NR==2 {print $4}')"
  if ! [[ "$avail_kib" =~ ^[0-9]+$ ]]; then
    printf 'Preflight failed: could not determine free disk space for %s.\n' "$probe_dir" >&2
    exit 1
  fi

  min_kib=$((min_gib * 1024 * 1024))
  if (( avail_kib < min_kib )); then
    printf 'Preflight failed: insufficient disk space on %s (%s KiB available, %s KiB required).\n' \
      "$probe_dir" "$avail_kib" "$min_kib" >&2
    exit 1
  fi
}

check_memory() {
  local meminfo_file="${ARIADNEV_MEMINFO_FILE:-/proc/meminfo}"
  local min_mib="${ARIADNEV_PREFLIGHT_MIN_MEM_MIB:-1536}"
  if ! [[ "$min_mib" =~ ^[0-9]+$ ]]; then
    printf 'Invalid ARIADNEV_PREFLIGHT_MIN_MEM_MIB "%s".\n' "$min_mib" >&2
    exit 2
  fi

  if [[ ! -r "$meminfo_file" ]]; then
    printf 'Preflight failed: memory info file not readable: %s\n' "$meminfo_file" >&2
    exit 1
  fi

  local avail_kib min_kib
  avail_kib="$(awk '/^MemAvailable:/ {print $2; exit}' "$meminfo_file")"
  if ! [[ "$avail_kib" =~ ^[0-9]+$ ]]; then
    printf 'Preflight failed: could not read MemAvailable from %s.\n' "$meminfo_file" >&2
    exit 1
  fi

  min_kib=$((min_mib * 1024))
  if (( avail_kib < min_kib )); then
    printf 'Preflight failed: insufficient MemAvailable (%s KiB available, %s KiB required).\n' \
      "$avail_kib" "$min_kib" >&2
    exit 1
  fi
}

check_deploy_lock() {
  local lock_file="${SRV}/state/deploy.lock"
  if [[ "${ARIADNEV_DEPLOY_LOCK_HELD:-0}" != "1" && -e "$lock_file" ]]; then
    if ! ( flock -n 9 ) 9<"$lock_file"; then
      printf 'Preflight failed: another deployment holds %s.\n' "$lock_file" >&2
      exit 1
    fi
  fi
}

check_exec_grants() {
  if ! command -v ak >/dev/null 2>&1; then
    return 0
  fi

  local grants_json=""
  grants_json="$(ak secrets grants --json 2>/dev/null || true)"

  local actual_sha=""
  if [[ -r /usr/bin/docker ]]; then
    actual_sha="$(sha256sum /usr/bin/docker 2>/dev/null | awk '{print $1}' || true)"
  fi

  local rc=0
  python3 - "$grants_json" "$actual_sha" <<'PY' || rc=$?
import json
import re
import sys

raw_json, actual_sha = sys.argv[1], sys.argv[2].strip().lower()
hex64_re = re.compile(r"^(?:sha256:)?([0-9a-fA-F]{64})$")
sha_prefixed_re = re.compile(r"^sha256:([0-9a-fA-F]{64})$")
docker_path_re = re.compile(r"(?:^|[\s=:])/usr/bin/docker(?:$|[\s:])")
digest_key_names = {"sha256", "binary_sha256", "exec_sha256", "program_sha256", "digest", "hash"}

def iter_strings(obj):
    if isinstance(obj, str):
        yield obj
    elif isinstance(obj, dict):
        for val in obj.values():
            yield from iter_strings(val)
    elif isinstance(obj, list):
        for val in obj:
            yield from iter_strings(val)

def iter_digest_candidates(obj):
    if isinstance(obj, str):
        m = sha_prefixed_re.match(obj.strip())
        if m:
            yield m.group(1).lower()
    elif isinstance(obj, dict):
        for key, val in obj.items():
            if isinstance(key, str) and key.lower() in digest_key_names and isinstance(val, str):
                m = hex64_re.match(val.strip())
                if m:
                    yield m.group(1).lower()
            else:
                yield from iter_digest_candidates(val)
    elif isinstance(obj, list):
        for val in obj:
            yield from iter_digest_candidates(val)

if not raw_json.strip():
    sys.exit(2)

try:
    payload = json.loads(raw_json)
except Exception:
    sys.exit(2)

data = payload.get("data") if isinstance(payload, dict) else None
if not isinstance(data, list) or not data:
    sys.exit(2)

found_digest = False
for entry in data:
    strings = list(iter_strings(entry))
    has_docker = any(s == "/usr/bin/docker" or docker_path_re.search(s) for s in strings)
    if not has_docker:
        continue
    digests = list(iter_digest_candidates(entry))
    if not digests:
        continue
    found_digest = True
    if not actual_sha:
        print("Preflight failed: /usr/bin/docker sha256 digest could not be computed for exec grant verification.", file=sys.stderr)
        sys.exit(8)
    for expected in digests:
        if expected != actual_sha:
            print(
                f"Preflight failed: exec grant sha256 mismatch for /usr/bin/docker "
                f"(grant={expected}, actual={actual_sha}).",
                file=sys.stderr,
            )
            sys.exit(8)

if not found_digest:
    sys.exit(2)

sys.exit(0)
PY

  if [[ "$rc" -eq 8 ]]; then
    exit 8
  elif [[ "$rc" -ne 0 ]]; then
    printf 'Warning: no /usr/bin/docker sha256 exec grant found; secret grant approval may be prompted during unattended or first run.\n' >&2
  fi
}

check_logind_lid_switch() {
  local cat_out=""
  if ! cat_out="$(systemd-analyze cat-config systemd/logind.conf 2>&1)"; then
    printf 'Preflight failed: systemd-analyze cat-config systemd/logind.conf failed: %s\n' "$cat_out" >&2
    exit 1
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

  if [[ "$lid_switch" != "ignore" || "$lid_ext" != "ignore" ]]; then
    printf 'Preflight failed: logind.conf must set HandleLidSwitch=ignore and HandleLidSwitchExternalPower=ignore (got HandleLidSwitch=%s, HandleLidSwitchExternalPower=%s).\n' \
      "${lid_switch:-unset}" "${lid_ext:-unset}" >&2
    exit 1
  fi
}

check_idle_daemons() {
  local daemon
  for daemon in hypridle swayidle xautolock; do
    if pgrep -x "$daemon" >/dev/null 2>&1; then
      printf 'Preflight failed: idle daemon "%s" is running.\n' "$daemon" >&2
      exit 1
    fi
  done
}

check_wifi_power_save() {
  local iface="${ARIADNEV_WIFI_IFACE:-wlp4s0}"
  if [[ -e "/sys/class/net/${iface}" || -n "${ARIADNEV_WIFI_IFACE:-}" || "${ARIADNEV_PREFLIGHT_REQUIRE_WIFI:-0}" == "1" ]]; then
    if ! command -v iw >/dev/null 2>&1; then
      printf 'Preflight failed: "iw" command not found to check Wi-Fi power_save on %s.\n' "$iface" >&2
      exit 1
    fi
    local ps_out=""
    if ! ps_out="$(iw dev "$iface" get power_save 2>&1)"; then
      printf 'Preflight failed: unable to query Wi-Fi power_save on %s: %s\n' "$iface" "$ps_out" >&2
      exit 1
    fi
    if ! grep -Fq "Power save: off" <<< "$ps_out"; then
      printf 'Preflight failed: Wi-Fi power save must be off on %s (got: %s).\n' "$iface" "$ps_out" >&2
      exit 1
    fi
  fi
}

main() {
  if [[ $# -gt 0 ]]; then
    case "$1" in
      -h|--help)
        usage
        ;;
      *)
        usage
        ;;
    esac
  fi

  check_docker
  check_subnet_overlap
  check_disk_space
  check_memory
  check_deploy_lock
  check_exec_grants
  check_logind_lid_switch
  check_idle_daemons
  check_wifi_power_save

  printf 'Preflight checks passed.\n'
}

main "$@"
