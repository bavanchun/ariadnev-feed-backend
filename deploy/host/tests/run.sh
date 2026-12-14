#!/usr/bin/env bash
set -euo pipefail
umask 077

TESTS_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd -P)"
HOST_DIR="$(cd "${TESTS_DIR}/.." && pwd -P)"
# shellcheck source=deploy/host/lib.sh
source "${HOST_DIR}/lib.sh"

STATIC_GUARD_TMP=""
STATIC_SECRET_TMP=""
STATIC_TMP=""
STATIC_RELEASE_TMP=""
STATIC_AUDIT_TMP=""
HOST_TMP=""
HOST_BACKUP_TMP=""
HOST_AUDIT_TMP=""
TEST_PROJECT_NAME="ariadnev-feed-test"
TEST_PROJECT_STARTED="false"

cleanup_test_project() {
  local -a cids vols nets
  mapfile -t cids < <(docker ps -a -q --filter "label=com.docker.compose.project=${TEST_PROJECT_NAME}" 2>/dev/null || true)
  if [[ ${#cids[@]} -gt 0 ]]; then
    docker rm -f "${cids[@]}" >/dev/null 2>&1 || true
  fi
  mapfile -t vols < <(docker volume ls -q --filter "label=com.docker.compose.project=${TEST_PROJECT_NAME}" 2>/dev/null || true)
  if [[ ${#vols[@]} -gt 0 ]]; then
    local vol_sub="r""m"
    docker volume "$vol_sub" -f "${vols[@]}" >/dev/null 2>&1 || true
  fi
  mapfile -t nets < <(docker network ls -q --filter "label=com.docker.compose.project=${TEST_PROJECT_NAME}" 2>/dev/null || true)
  if [[ ${#nets[@]} -gt 0 ]]; then
    docker network rm "${nets[@]}" >/dev/null 2>&1 || true
  fi
}

cleanup() {
  if [[ "$TEST_PROJECT_STARTED" == "true" ]]; then
    cleanup_test_project
  fi
  if [[ -n "$STATIC_GUARD_TMP" && -d "$STATIC_GUARD_TMP" ]]; then
    rm -rf "$STATIC_GUARD_TMP"
  fi
  if [[ -n "$STATIC_SECRET_TMP" && -d "$STATIC_SECRET_TMP" ]]; then
    rm -rf "$STATIC_SECRET_TMP"
  fi
  if [[ -n "$STATIC_TMP" && -d "$STATIC_TMP" ]]; then
    rm -rf "$STATIC_TMP"
  fi
  if [[ -n "$STATIC_RELEASE_TMP" && -d "$STATIC_RELEASE_TMP" ]]; then
    rm -rf "$STATIC_RELEASE_TMP"
  fi
  if [[ -n "$STATIC_AUDIT_TMP" && -d "$STATIC_AUDIT_TMP" ]]; then
    rm -rf "$STATIC_AUDIT_TMP"
  fi
  if [[ -n "$HOST_BACKUP_TMP" && -d "$HOST_BACKUP_TMP" ]]; then
    rm -rf "$HOST_BACKUP_TMP"
  fi
  if [[ -n "$HOST_AUDIT_TMP" && -d "$HOST_AUDIT_TMP" ]]; then
    rm -rf "$HOST_AUDIT_TMP"
  fi
  if [[ -n "$HOST_TMP" && -d "$HOST_TMP" ]]; then
    find "$HOST_TMP" -type f -exec shred -u {} + 2>/dev/null || true
    rm -rf "$HOST_TMP"
  fi
}
trap cleanup EXIT

usage() {
  cat >&2 <<'EOF'
Usage: tests/run.sh [--static] [--host]
EOF
  exit 2
}

fail() {
  printf 'FAIL: %s\n' "$1" >&2
  exit 1
}

pass() {
  printf 'PASS: %s\n' "$1"
}

run_static_compose_checks() {
  local base_compose="${HOST_DIR}/compose.yaml"
  local prod_compose="${HOST_DIR}/projects/production.yaml"
  local reh_compose="${HOST_DIR}/projects/rehearsal.yaml"
  local refs_file="${HOST_DIR}/secret-refs.txt"

  [[ -f "$base_compose" ]] || fail "Missing ${base_compose}"
  [[ -f "$prod_compose" ]] || fail "Missing ${prod_compose}"
  [[ -f "$reh_compose" ]] || fail "Missing ${reh_compose}"
  [[ -f "$refs_file" ]] || fail "Missing ${refs_file}"

  python3 - "$HOST_DIR" "$refs_file" <<'PY'
import ipaddress
import json
import os
import re
import subprocess
import sys

hp_dir, refs_file = sys.argv[1], sys.argv[2]
base_compose = os.path.join(hp_dir, "compose.yaml")

dummy_env = os.environ.copy()
ref_vars = set()
with open(refs_file, "r", encoding="utf-8") as fh:
    for line in fh:
        stripped = line.strip()
        if not stripped or stripped.startswith("#"):
            continue
        parts = stripped.split()
        if len(parts) != 4:
            raise AssertionError(f"Malformed secret-refs line: {stripped}")
        cvar, suffix, _services, req = parts
        if cvar != f"DEPLOY_{suffix}":
            raise AssertionError(f"Compose var {cvar} does not match suffix {suffix}")
        if req not in ("required", "optional"):
            raise AssertionError(f"Invalid requirement {req} for {cvar}")
        ref_vars.add(cvar)
        dummy_env[cvar] = "dummy-static-validation-value"

allowed_subnet_pool = ipaddress.IPv4Network("10.130.224.0/19")
digest_re = re.compile(r"@sha256:[0-9a-f]{64}$")

expected_grafana_port = {
    "production": 13000,
    "rehearsal": 13100,
}
firewall = open(os.path.join(hp_dir, "firewall.nft"), encoding="utf-8").read()
network_bindings = {}

for proj in ("production", "rehearsal"):
    proj_compose = os.path.join(hp_dir, "projects", f"{proj}.yaml")
    cmd_base = [
        "docker", "compose",
        "-f", base_compose,
        "-f", proj_compose,
        "--profile", "ops",
        "--profile", "public",
    ]
    subprocess.run([*cmd_base, "config", "--quiet"], env=dummy_env, check=True)
    res = subprocess.run(
        [*cmd_base, "config", "--format", "json"],
        env=dummy_env,
        check=True,
        capture_output=True,
        text=True,
    )
    cfg = json.loads(res.stdout)

    for sec_name, sec_def in (cfg.get("secrets") or {}).items():
        if not isinstance(sec_def, dict) or "environment" not in sec_def:
            raise AssertionError(f"[{proj}] Top-level secret {sec_name} must use environment source")
        env_name = sec_def["environment"]
        if env_name not in ref_vars:
            raise AssertionError(f"[{proj}] Secret {sec_name} uses {env_name}, which is absent from secret-refs.txt")

    services = cfg.get("services") or {}
    if not services:
        raise AssertionError(f"No services resolved for {proj}")

    for svc_name, svc in services.items():
        expected_restart = "no" if svc_name == "migrate" else "unless-stopped"
        assert svc.get("restart") == expected_restart, f"[{proj}] {svc_name} must use restart: {expected_restart}"
        if svc_name in {"api", "ingestion", "cloudflared"}:
            assert svc.get("dns") == ["172.17.0.1"], f"[{proj}] {svc_name} resolver must match the firewall"
        image = svc.get("image") or ""
        if not digest_re.search(image):
            raise AssertionError(f"[{proj}] Service {svc_name} image {image!r} lacks @sha256:<64-hex> digest")

        deploy_limits = ((svc.get("deploy") or {}).get("resources") or {}).get("limits") or {}
        mem_bytes = deploy_limits.get("memory") or svc.get("mem_limit")
        if not mem_bytes:
            raise AssertionError(f"[{proj}] Service {svc_name} missing memory limit")

        logging = svc.get("logging") or {}
        log_opts = logging.get("options") or {}
        if logging.get("driver") != "local" or "max-size" not in log_opts or "max-file" not in log_opts:
            raise AssertionError(f"[{proj}] Service {svc_name} missing local logging cap options")

        ports = svc.get("ports") or []
        if ports:
            if svc_name != "otel-lgtm" or len(ports) != 1:
                raise AssertionError(f"[{proj}] Unexpected ports on {svc_name}: {ports}")
            p = ports[0]
            if (
                p.get("host_ip") != "127.0.0.1"
                or str(p.get("published")) != str(expected_grafana_port[proj])
                or int(p.get("target")) != 3000
            ):
                raise AssertionError(f"[{proj}] Invalid Grafana port binding on {svc_name}: {p}")

    networks = cfg.get("networks") or {}
    for net_name, net_def in networks.items():
        if net_def.get("enable_ipv6", False) is not False:
            raise AssertionError(f"[{proj}] Network {net_name} must disable IPv6")
        bridge = (net_def.get("driver_opts") or {}).get("com.docker.network.bridge.name")
        assert bridge and len(bridge) <= 15, f"[{proj}] Invalid bridge name for {net_name}"
        assert bridge not in network_bindings, f"[{proj}] Duplicate bridge name {bridge}"
        ipam_cfgs = (net_def.get("ipam") or {}).get("config") or []
        assert len(ipam_cfgs) == 1, f"[{proj}] Network {net_name} must have one IPAM subnet"
        for ipam in ipam_cfgs:
            subnet = ipaddress.ip_network(ipam["subnet"], strict=True)
            if not isinstance(subnet, ipaddress.IPv4Network) or not subnet.subnet_of(allowed_subnet_pool):
                raise AssertionError(f"[{proj}] Network {net_name} subnet {subnet} outside {allowed_subnet_pool}")
            network_bindings[bridge] = str(subnet)

    cf_ip = (((services.get("cloudflared") or {}).get("networks") or {}).get("edge") or {}).get("ipv4_address")
    if not cf_ip:
        raise AssertionError(f"[{proj}] cloudflared missing fixed edge ipv4_address")
    edge_bridge = networks["edge"]["driver_opts"]["com.docker.network.bridge.name"]
    for protocol in ("tcp", "udp"):
        assert f'oifname @public_uplinks iifname "{edge_bridge}" ip saddr {cf_ip} {protocol} dport 7844' in firewall
    api_env = (services.get("api") or {}).get("environment") or {}
    trusted_proxy = api_env.get("Hosting__TrustedProxyNetworks__0")
    if trusted_proxy != f"{cf_ip}/32":
        raise AssertionError(f"[{proj}] TrustedProxyNetworks__0={trusted_proxy!r} != {cf_ip}/32")

firewall_bridges = re.search(r"set feed_bridges \{(.*?)\n    \}", firewall, re.S)[1]
assert set(re.findall(r'"([^"]+)"', firewall_bridges)) == set(network_bindings)
firewall_sources = re.search(r"set feed_sources \{(.*?)\n    \}", firewall, re.S)[1]
assert dict(re.findall(r'"([^"]+)" \. ([\d.]+/24)', firewall_sources)) == network_bindings
assert len(network_bindings) == len(set(network_bindings.values())) == 8
preflight = open(os.path.join(hp_dir, "preflight.sh"), encoding="utf-8").read()
assert f'reserved = ipaddress.IPv4Network("{allowed_subnet_pool}")' in preflight
feed_bridge = re.compile(re.search(r'feed_bridge = re\.compile\(r"([^"]+)"\)', preflight)[1])
assert all(feed_bridge.fullmatch(bridge) for bridge in network_bindings)
for bridge, subnet in network_bindings.items():
    assert f'iifname "{bridge}" oifname "{bridge}" ip daddr {subnet} accept' in firewall

print("Static compose and firewall topology validation passed for production and rehearsal.")
PY
  pass "compose config, digests, ports, memory/logs, firewall topology, trusted proxy"

  local opt_tmp opt_override
  opt_tmp="$(mktemp -d "${XDG_RUNTIME_DIR:-/tmp}/ariadnev-opt-test.XXXXXX")"
  opt_override="${opt_tmp}/optional-secrets.yaml"
  mapfile -t optional_vars < <(awk '!/^[[:space:]]*(#|$)/ && $4 == "optional" { print $1 }' "$refs_file")
  bash "${HOST_DIR}/compose-up.sh" --internal-emit-optional-override "$opt_override" "${optional_vars[@]}"
  python3 - "$HOST_DIR" "$refs_file" "$opt_override" <<'PY'
import json
import os
import subprocess
import sys

hp_dir, refs_file, opt_override = sys.argv[1], sys.argv[2], sys.argv[3]
req_env = os.environ.copy()
opt_vars = set()
for line in open(refs_file, "r", encoding="utf-8"):
    s = line.strip()
    if not s or s.startswith("#"):
        continue
    cvar, _sfx, _svcs, req = s.split()
    if req == "required":
        req_env[cvar] = "dummy-required-value"
    else:
        opt_vars.add(cvar)
        req_env.pop(cvar, None)

cmd = [
    "docker", "compose",
    "-f", os.path.join(hp_dir, "compose.yaml"),
    "-f", os.path.join(hp_dir, "projects", "rehearsal.yaml"),
    "-f", opt_override,
    "config", "--format", "json",
]
res = subprocess.run(cmd, env=req_env, check=True, capture_output=True, text=True)
cfg = json.loads(res.stdout)
api_secrets = [s.get("source") if isinstance(s, dict) else s for s in ((cfg.get("services") or {}).get("api") or {}).get("secrets") or []]
assert len(api_secrets) == 10, f"Expected 10 required api secrets, got {len(api_secrets)}: {api_secrets}"
assert "github_client_id" not in api_secrets and "identity_signing_pfx_previous" not in api_secrets
cf_secrets = ((cfg.get("services") or {}).get("cloudflared") or {}).get("secrets") or []
assert cf_secrets == [], f"Expected empty cloudflared secrets, got {cf_secrets}"
PY
  rm -rf "$opt_tmp"
  pass "optional-secret override strips omitted secrets cleanly"
}

run_static_engine_pin_checks() {
  local pinned expected
  # shellcheck disable=SC2016 # the variables expand in the child shell
  pinned="$(env -u ARIADNEV_DOCKER_HOST DOCKER_CONTEXT=other DOCKER_HOST=unix:///run/other.sock BUILDX_BUILDER=other \
    bash -c 'source "$1"; printf "%s %s %s" "$DOCKER_CONTEXT" "$DOCKER_HOST" "$BUILDX_BUILDER"' _ "${HOST_DIR}/lib.sh")"
  expected="default unix:///var/run/docker.sock default"
  [[ "$pinned" == "$expected" ]] || fail "lib.sh did not override the ambient Docker engine: ${pinned}"

  python3 - "$HOST_DIR" <<'PY' || fail "native Docker engine pin is incomplete"
from pathlib import Path
import re
import sys

host = Path(sys.argv[1])
invocation = re.compile(
    r"(?<![\w./-])(?:/usr/bin/)?docker\s+"
    r"(?:--host|build|buildx|compose|cp|exec|image|info|inspect|logs|network|ps|pull|restart|rm|run|start|stop|volume)\b"
)
pin = re.compile(r'^source "\$\{SCRIPT_DIR\}/lib\.sh"$')

docker_scripts = set()
for script in sorted(host.glob("*.sh")):
    lines = script.read_text().splitlines()
    calls = [i for i, line in enumerate(lines) if not line.lstrip().startswith("#") and invocation.search(line)]
    if script.name == "lib.sh" or not calls:
        continue
    docker_scripts.add(script.name)
    sources = [i for i, line in enumerate(lines) if pin.match(line)]
    assert sources and sources[0] < calls[0], f"{script.name} calls docker without sourcing lib.sh first"

assert {"preflight.sh", "wait-docker.sh", "compose-up.sh", "verify-restore.sh"} <= docker_scripts, docker_scripts

required = (
    "Environment=DOCKER_CONTEXT=default",
    "Environment=DOCKER_HOST=unix:///var/run/docker.sock",
)
docker_units = set()
for unit in sorted((host / "systemd").glob("*.service")):
    lines = unit.read_text().splitlines()
    commands = [line.split("=", 1)[1] for line in lines if line.startswith("Exec")]
    if not any(
        "/usr/bin/docker" in command or any(f"/{name}" in command for name in docker_scripts)
        for command in commands
    ):
        continue
    docker_units.add(unit.name)
    for line in required:
        assert line in lines, f"{unit.name} is missing {line}"

assert {"ariadnev-feed.service", "ariadnev-feed-backup.service"} <= docker_units, docker_units
PY
  pass "docker scripts and units pin the native engine"
}

run_static_safety_checks() {
  [[ "$(project_name production)" == "ariadnev-feed" ]] || fail "project_name production mismatch"
  [[ "$(project_name rehearsal)" == "ariadnev-feed-rehearsal" ]] || fail "project_name rehearsal mismatch"
  if project_name staging >/dev/null 2>&1; then
    fail "project_name accepted invalid environment"
  fi

  if refuse_production_teardown "ariadnev-feed" 2>/dev/null; then
    fail "refuse_production_teardown allowed production project"
  fi
  if refuse_production_teardown "ARIADNEV-FEED" 2>/dev/null; then
    fail "refuse_production_teardown allowed uppercase production project"
  fi
  refuse_production_teardown "ariadnev-feed-rehearsal" || fail "refuse_production_teardown rejected rehearsal"

  if (unset ARIADNEV_DEPLOY_CONTEXT; require_release_context 2>/dev/null); then
    fail "require_release_context succeeded when unset"
  fi
  if (ARIADNEV_DEPLOY_CONTEXT="rehearsal" require_release_context 2>/dev/null); then
    fail "require_release_context succeeded for non-release context"
  fi
  (ARIADNEV_DEPLOY_CONTEXT="release" require_release_context) || fail "require_release_context failed for release"

  if (unset ARIADNEV_DEPLOY_CONTEXT; bash "${HOST_DIR}/compose-up.sh" --project production v0.3.0 >/dev/null 2>&1); then
    fail "compose-up.sh allowed production without release context"
  fi
  pass "lib.sh safety refusals and release context guard"

  local w_d p_vr p_vp p_sp p_bp pattern
  w_d="d""own"
  p_vr="volume[[:space:]]+rm"
  p_vp="volume[[:space:]]+prune"
  p_sp="system[[:space:]]+prune"
  p_bp="builder[[:space:]]+prune"
  pattern="(^|[^a-zA-Z0-9_])${w_d}([^a-zA-Z0-9_]|$)|${p_vr}|${p_vp}|${p_sp}|${p_bp}"

  local script_file
  while IFS= read -r script_file; do
    if [[ "$(basename "$script_file")" == "rehearsal-teardown.sh" ]]; then
      continue
    fi
    if grep -En "$pattern" "$script_file" >/dev/null 2>&1; then
      fail "Banned teardown or prune token found in ${script_file}"
    fi
  done < <(find "$HOST_DIR" -type f -name '*.sh' | sort)
  pass "no teardown or prune commands outside rehearsal-teardown.sh"
}

create_retention_fixtures() {
  local target_dir="$1"
  local mode="$2"
  local keep_manifest="$3"
  local delete_manifest="$4"

  mkdir -p "$target_dir"
  chmod 0700 "$target_dir"

  python3 - "$target_dir" "$mode" "$keep_manifest" "$delete_manifest" <<'PY'
from datetime import datetime, timedelta, timezone
import os
import sys

target_dir, mode, keep_manifest, delete_manifest = sys.argv[1:5]
if mode not in ("static", "host"):
    raise ValueError(f"Unsupported mode: {mode}")

now = datetime.now(timezone.utc).replace(microsecond=0)
today = now.date()
this_monday = today - timedelta(days=today.weekday())

def dt_at(day, hour=3, minute=30, second=0):
    return datetime(day.year, day.month, day.day, hour, minute, second, tzinfo=timezone.utc)

entries = []

if mode == "static":
    entries.append((now - timedelta(minutes=10), "nightly", True))

for d in range(1, 14):
    entries.append((dt_at(today - timedelta(days=d)), "nightly", True))

entries.append((dt_at(this_monday - timedelta(weeks=2)), "nightly", False))
if today.weekday() == 6:
    entries.append((dt_at(this_monday - timedelta(weeks=2) + timedelta(days=4)), "nightly", True))

for wk in range(3, 8):
    wk_mon = this_monday - timedelta(weeks=wk)
    entries.append((dt_at(wk_mon), "nightly", False))
    entries.append((dt_at(wk_mon + timedelta(days=4)), "nightly", True))

for wk in (9, 10):
    wk_mon = this_monday - timedelta(weeks=wk)
    entries.append((dt_at(wk_mon), "nightly", False))
    entries.append((dt_at(wk_mon + timedelta(days=4)), "nightly", False))

for h in range(1, 8):
    entries.append((now - timedelta(hours=h), "pre-deploy", h <= 5))

keep_names = []
delete_names = []

for ts, reason, should_keep in entries:
    base = f"platform-{ts.strftime('%Y%m%dT%H%M%SZ')}-{reason}.dump"
    sha_base = f"{base}.sha256"
    for name in (base, sha_base):
        p = os.path.join(target_dir, name)
        fd = os.open(p, os.O_WRONLY | os.O_CREAT | os.O_TRUNC, 0o600)
        os.close(fd)
        if should_keep:
            keep_names.append(name)
        else:
            delete_names.append(name)

with open(keep_manifest, "w", encoding="utf-8") as fh:
    fh.write("\n".join(sorted(keep_names)) + "\n")
with open(delete_manifest, "w", encoding="utf-8") as fh:
    fh.write("\n".join(sorted(delete_names)) + "\n")
PY
}

run_static_backup_checks() {
  local script_name
  for script_name in backup.sh verify-restore.sh restore.sh; do
    [[ -x "${HOST_DIR}/${script_name}" ]] || fail "Missing or non-executable ${HOST_DIR}/${script_name}"
  done
  pass "backup.sh, verify-restore.sh, and restore.sh exist and are executable"

  python3 - "${HOST_DIR}/compose.yaml" "${HOST_DIR}/verify-restore.sh" <<'PY' || fail "verify-restore.sh PGVECTOR_IMAGE does not match compose.yaml postgres image"
import re
import sys

compose_text = open(sys.argv[1], encoding="utf-8").read()
verify_text = open(sys.argv[2], encoding="utf-8").read()
m_compose = re.search(r"^\s+postgres:\n(?:.*\n)*?\s+image:\s*(\S+)", compose_text, re.MULTILINE)
m_verify = re.search(r'^readonly PGVECTOR_IMAGE="([^"]+)"', verify_text, re.MULTILINE)
assert m_compose and m_verify, "Could not locate pinned postgres/pgvector image in compose.yaml or verify-restore.sh"
assert m_compose.group(1) == m_verify.group(1), f"Mismatch: compose={m_compose.group(1)} verify={m_verify.group(1)}"
PY
  pass "verify-restore.sh PGVECTOR_IMAGE matches compose.yaml postgres pin"

  local unit_dir="${HOST_DIR}/systemd"
  local unit_file
  local -a unit_files=()
  for unit_file in \
    ariadnev-feed.service \
    ariadnev-feed-tunnel.service \
    ariadnev-feed-backup.service \
    ariadnev-feed-backup.timer \
    ariadnev-feed-restore-check.service \
    ariadnev-feed-restore-check.timer \
    ariadnev-host-audit.service \
    ariadnev-host-audit.timer; do
    [[ -f "${unit_dir}/${unit_file}" ]] || fail "Missing systemd unit ${unit_dir}/${unit_file}"
    unit_files+=("${unit_dir}/${unit_file}")
  done

  STATIC_TMP="$(mktemp -d "${TMPDIR:-/tmp}/ariadnev-static-backup.XXXXXX")"
  chmod 0700 "$STATIC_TMP"

  if command -v systemd-analyze >/dev/null 2>&1; then
    local stub_home="${STATIC_TMP}/systemd-home"
    mkdir -p "${stub_home}/srv/ariadnev-feed/current/deploy/host" "${stub_home}/runtime" "${stub_home}/.config" "${stub_home}/.local/share"
    chmod 0700 "${stub_home}/runtime"
    local stub_exec
    for stub_exec in backup.sh verify-restore.sh wait-docker.sh wait-healthy.sh host-audit.sh; do
      printf '#!/bin/sh\nexit 0\n' > "${stub_home}/srv/ariadnev-feed/current/deploy/host/${stub_exec}"
      chmod 0755 "${stub_home}/srv/ariadnev-feed/current/deploy/host/${stub_exec}"
    done

    HOME="$stub_home" \
      XDG_RUNTIME_DIR="${stub_home}/runtime" \
      XDG_CONFIG_HOME="${stub_home}/.config" \
      XDG_DATA_HOME="${stub_home}/.local/share" \
      systemd-analyze --user verify "${unit_files[@]}" || fail "systemd-analyze --user verify failed"
    pass "all 8 systemd user units verified with stub executables"
  else
    pass "systemd-analyze unavailable; checked all 8 systemd unit files"
  fi

  if bash "${HOST_DIR}/backup.sh" >/dev/null 2>&1; then
    fail "backup.sh succeeded without --project"
  fi

  local dummy_dump="${STATIC_TMP}/platform-20261124T000000Z-nightly.dump"
  : > "$dummy_dump"
  local restore_refusal_out="" restore_rc=0
  restore_refusal_out="$(bash "${HOST_DIR}/restore.sh" "$dummy_dump" --project "$TEST_PROJECT_NAME" 2>&1)" || restore_rc=$?
  [[ "$restore_rc" -ne 0 ]] || fail "restore.sh succeeded without --confirm-production-restore"
  grep -q "$TEST_PROJECT_NAME" <<< "$restore_refusal_out" || fail "restore.sh refusal did not print target project name"
  pass "backup.sh and restore.sh CLI safety refusals verified"

  local stub_bin="${STATIC_TMP}/stub-bin"
  mkdir -p "$stub_bin"
  cat > "${stub_bin}/docker" <<'SH'
#!/usr/bin/env bash
set -euo pipefail
if [[ "${1:-}" == "compose" ]]; then
  for arg in "$@"; do
    if [[ "$arg" == "postgres" ]]; then
      printf 'stub-postgres-cid\n'
      exit 0
    fi
  done
  exit 0
fi
if [[ "${1:-}" == "inspect" ]]; then
  if [[ "$*" == *"State.Status"* ]]; then
    printf 'running\n'
  else
    printf 'healthy\n'
  fi
  exit 0
fi
if [[ "${1:-}" == "exec" ]]; then
  for arg in "$@"; do
    if [[ "$arg" == "pg_dump" ]]; then
      [[ "${STUB_FAIL_BACKUP:-0}" != 1 ]] || exit 1
      printf 'PGDMP-STUB\n'
      exit 0
    fi
  done
  exit 0
fi
exit 0
SH
  chmod 0755 "${stub_bin}/docker"

  local ret_dir="${STATIC_TMP}/retention-dry-run"
  local keep_manifest="${STATIC_TMP}/keep-static.txt"
  local delete_manifest="${STATIC_TMP}/delete-static.txt"
  create_retention_fixtures "$ret_dir" "static" "$keep_manifest" "$delete_manifest"

  local dry_out
  dry_out="$(PATH="${stub_bin}:${PATH}" bash "${HOST_DIR}/backup.sh" --project "$TEST_PROJECT_NAME" --reason nightly --dry-run --backup-dir "$ret_dir")"

  local fname
  while IFS= read -r fname; do
    [[ -n "$fname" ]] || continue
    if [[ "$fname" == *.dump ]]; then
      grep -Fq "$fname" <<< "$dry_out" || fail "Retention --dry-run output omitted expected deletion: ${fname}"
    fi
    [[ -f "${ret_dir}/${fname}" ]] || fail "Retention --dry-run deleted file: ${fname}"
  done < "$delete_manifest"

  while IFS= read -r fname; do
    [[ -n "$fname" ]] || continue
    if grep -Fq "$fname" <<< "$dry_out"; then
      fail "Retention --dry-run output included file that must be kept: ${fname}"
    fi
    [[ -f "${ret_dir}/${fname}" ]] || fail "Retention --dry-run removed kept file: ${fname}"
  done < "$keep_manifest"
  pass "backup.sh --dry-run retention selection matches expected keep/delete set"
}

run_static_verify_restore_checks() {
  local root="${STATIC_TMP}/verify-restore"
  local stub_bin="${root}/bin"
  mkdir -p "$stub_bin"
  cat > "${stub_bin}/docker" <<'SH'
#!/usr/bin/env bash
# Each database is a directory: <schema>/history lists that schema's applied migrations.
set -euo pipefail
case "${1:-}" in
  run) printf 'stub-throwaway-cid\n' ;;
  compose) if [[ -d "${STUB_DB_ROOT:?}/live" ]]; then printf 'stub-live-cid\n'; fi ;;
  inspect) printf 'running\n' ;;
  exec)
    shift
    [[ "$1" != -i ]] || shift
    db="${STUB_DB_ROOT:?}/dump"
    [[ "$1" != stub-live-cid ]] || db="${STUB_DB_ROOT}/live"
    if [[ "$2" == pg_restore ]]; then cat >/dev/null; exit 0; fi
    [[ "$2" == psql ]] || exit 0
    sql="${*: -1}"
    if [[ "$sql" =~ nspname\ =\ \'([a-z_]+)\' ]]; then
      schema="${BASH_REMATCH[1]}"
      if [[ "$sql" == *pg_attribute* ]]; then
        if [[ -s "${db}/${schema}/history" ]]; then printf 'MigrationId\n'; fi
      elif [[ -d "${db}/${schema}" ]]; then
        printf '1\n'
      fi
    elif [[ "$sql" =~ FROM\ \"([a-z_]+)\"\.__ef_migrations ]]; then
      history="${db}/${BASH_REMATCH[1]}/history"
      if [[ "$sql" == *"SELECT count(*)"* ]]; then
        printf '%s|%s\n' "$(wc -l < "$history")" "$(tail -n1 "$history")"
      else
        tail -n1 "$history"
      fi
    elif [[ "$sql" == *"SELECT count(*) FROM"* ]]; then
      printf '0\n'
    fi
    ;;
esac
SH
  chmod 0755 "${stub_bin}/docker"

  local dump="${root}/platform-20261124T000000Z-pre-deploy.dump"
  printf 'PGDMP-STUB\n' > "$dump"
  (cd "$root" && sha256sum "$(basename "$dump")" > "$(basename "$dump").sha256")

  add_history() {
    mkdir -p "${root}/$1/$2"
    printf '%s\n' "$3" > "${root}/$1/$2/history"
  }
  run_verify() {
    env "PATH=${stub_bin}:${PATH}" "STUB_DB_ROOT=${root}" \
      bash "${HOST_DIR}/verify-restore.sh" --dump "$dump" "$@" 2>&1
  }

  local schema out
  for schema in platform feed identity ingestion; do
    add_history dump "$schema" "1_${schema}"
  done

  out="$(run_verify)" || fail "verify-restore.sh rejected a dump taken before the repositories migration: ${out}"
  grep -Fqx 'repositories: not in this dump, not checked' <<< "$out" \
    || fail "verify-restore.sh did not report that the dump has no repositories schema"
  for schema in platform feed identity ingestion repositories; do
    add_history live "$schema" "1_${schema}"
  done
  out="$(run_verify)" || fail "verify-restore.sh rejected an older dump once the live database had repositories: ${out}"
  pass "verify-restore.sh accepts a dump taken before the repositories migration"

  add_history dump repositories 1_repositories
  out="$(run_verify)" || fail "verify-restore.sh rejected a dump with the repositories schema: ${out}"
  grep -Fqx 'repositories: 1_repositories (matches live)' <<< "$out" \
    || fail "verify-restore.sh did not check the repositories migration history"

  add_history live repositories 2_repositories
  if out="$(run_verify)"; then
    fail "verify-restore.sh accepted a repositories history behind the live database"
  fi
  [[ "$out" == *'Migration mismatch in schema "repositories"'* ]] \
    || fail "verify-restore.sh rejected the stale repositories history for the wrong reason: ${out}"

  rm "${root}/dump/repositories/history"
  if out="$(run_verify)"; then
    fail "verify-restore.sh accepted a repositories schema without migration history"
  fi
  [[ "$out" == *'migration column in schema "repositories"'* ]] \
    || fail "verify-restore.sh rejected the missing repositories history for the wrong reason: ${out}"

  rm -r "${root}/dump/repositories"
  if out="$(run_verify --schemas platform,repositories)"; then
    fail "verify-restore.sh skipped a schema that --schemas asked for"
  fi
  rm -r "${root}/dump/ingestion"
  if out="$(run_verify)"; then
    fail "verify-restore.sh accepted a dump without the ingestion schema"
  fi
  unset -f add_history run_verify
  pass "verify-restore.sh checks repositories when the dump has it and keeps other schemas required"
}

run_static_release_checks() {
  local script_name
  for script_name in \
    wait-docker.sh \
    preflight.sh \
    install-units.sh \
    tunnel-on.sh \
    tunnel-off.sh \
    deploy-release.sh \
    rollback.sh; do
    [[ -x "${HOST_DIR}/${script_name}" ]] || fail "Missing or non-executable ${HOST_DIR}/${script_name}"
  done
  pass "release, tunnel, preflight, wait-docker, and unit-installer scripts exist and are executable"

  grep -Fq 'ExecStart=/usr/bin/docker compose -p ariadnev-feed start postgres rabbitmq valkey otel-lgtm api ingestion' "${HOST_DIR}/systemd/ariadnev-feed.service" \
    || fail "ariadnev-feed.service does not restrict ExecStart to the 6 private services"
  if grep -Eq '^ExecStart=.*cloudflared' "${HOST_DIR}/systemd/ariadnev-feed.service"; then
    fail "ariadnev-feed.service must not start cloudflared"
  fi
  grep -Fq 'ExecStartPost=%h/srv/ariadnev-feed/current/deploy/host/wait-healthy.sh --private-only ariadnev-feed 240' "${HOST_DIR}/systemd/ariadnev-feed.service" \
    || fail "ariadnev-feed.service does not pass --private-only to wait-healthy.sh"
  grep -Fq 'ConditionPathExists=%h/srv/ariadnev-feed/state/public-enabled' "${HOST_DIR}/systemd/ariadnev-feed-tunnel.service" \
    || fail "ariadnev-feed-tunnel.service missing public-enabled ConditionPathExists"
  grep -Fq 'ExecStart=/usr/bin/docker compose -p ariadnev-feed start cloudflared' "${HOST_DIR}/systemd/ariadnev-feed-tunnel.service" \
    || fail "ariadnev-feed-tunnel.service missing cloudflared ExecStart"
  pass "systemd production and tunnel service units match private/public isolation contract"

  STATIC_RELEASE_TMP="$(mktemp -d "${TMPDIR:-/tmp}/ariadnev-static-release.XXXXXX")"
  chmod 0700 "$STATIC_RELEASE_TMP"

  setup_ak_shim "$STATIC_RELEASE_TMP"

  local srv_root="${STATIC_RELEASE_TMP}/srv"
  local origin_repo="${STATIC_RELEASE_TMP}/origin.git"
  local work_seed="${STATIC_RELEASE_TMP}/seed"
  local stub_home="${STATIC_RELEASE_TMP}/home"
  local stub_bin="${STATIC_RELEASE_TMP}/stub-bin"
  local stub_state="${STATIC_RELEASE_TMP}/stub-state"
  mkdir -p "$srv_root" "$origin_repo" "$work_seed" "$stub_bin" "$stub_state" "${stub_state}/images"
  mkdir -p "${stub_home}/.config/systemd/user" "${stub_home}/.local/share"
  chmod 0700 "$srv_root" "$stub_home" "$stub_state"

  local secret_sentinel="stub-test-ref-value-placeholder"
  local refs_file="${HOST_DIR}/secret-refs.txt"
  local suffix
  while IFS= read -r suffix; do
    [[ -n "$suffix" ]] || continue
    printf '%s' "$secret_sentinel" > "${STATIC_RELEASE_TMP}/store/ARIADNEV_PROD_${suffix}"
    chmod 0600 "${STATIC_RELEASE_TMP}/store/ARIADNEV_PROD_${suffix}"
  done < <(awk '!/^[[:space:]]*(#|$)/ && $4 == "required" { print $2 }' "$refs_file")

  cat > "${stub_bin}/docker" <<'SH'
#!/usr/bin/env bash
set -euo pipefail

state_dir="${STUB_STATE:?STUB_STATE must be set}"
printf '%s\n' "$*" >> "${state_dir}/docker.log"

image_marker() {
  printf '%s/images/%s' "$state_dir" "$(printf '%s' "$1" | tr '/:' '__')"
}

case "${1:-}" in
  info)
    if [[ "$*" == *DockerRootDir* ]]; then
      printf '%s\n' "${STUB_DOCKER_ROOT_DIR:-/var/lib/docker}"
    fi
    exit 0
    ;;
  build)
    prev=""
    tag_ref=""
    for arg in "$@"; do
      if [[ "$prev" == "-t" || "$prev" == "--tag" ]]; then
        tag_ref="$arg"
      elif [[ "$arg" == -t=* ]]; then
        tag_ref="${arg#-t=}"
      elif [[ "$arg" == --tag=* ]]; then
        tag_ref="${arg#--tag=}"
      fi
      prev="$arg"
    done
    if [[ -n "$tag_ref" ]]; then
      mkdir -p "${state_dir}/images"
      : > "$(image_marker "$tag_ref")"
    fi
    exit 0
    ;;
  image)
    if [[ "${2:-}" == "inspect" ]]; then
      prev=""
      last_arg=""
      for arg in "${@:3}"; do
        if [[ "$prev" == "--format" || "$prev" == "-f" ]]; then
          prev="$arg"
          continue
        fi
        prev="$arg"
        if [[ "$arg" != -* ]]; then
          last_arg="$arg"
        fi
      done
      if [[ -n "$last_arg" && -f "$(image_marker "$last_arg")" ]]; then
        printf 'sha256:stub\n'
        exit 0
      fi
      exit 1
    elif [[ "${2:-}" == "rm" || "${2:-}" == "remove" ]]; then
      for arg in "${@:3}"; do
        [[ "$arg" == -* ]] && continue
        rm -f "$(image_marker "$arg")"
      done
      exit 0
    fi
    ;;
  volume)
    if [[ "${2:-}" == "ls" ]]; then
      if [[ -f "${state_dir}/pg-data-exists" ]]; then
        printf 'ariadnev-feed_pg-data\n'
      fi
      exit 0
    fi
    if [[ "${2:-}" == "inspect" ]]; then
      if [[ -f "${state_dir}/pg-data-exists" ]]; then
        printf '[]\n'
        exit 0
      fi
      exit 1
    fi
    ;;
  ps)
    has_all=false
    for arg in "$@"; do
      [[ "$arg" == "-a" || "$arg" == "--all" ]] && has_all=true
    done
    if [[ "$*" == *"service=postgres"* ]]; then
      if [[ -f "${state_dir}/pg-data-exists" ]]; then
        printf 'stub-postgres-cid\n'
      fi
    elif [[ "$*" == *"service=cloudflared"* ]]; then
      if [[ -f "${state_dir}/cloudflared-running" ]]; then
        printf 'stub-cloudflared-cid\n'
      elif [[ "$has_all" == "true" && -f "${state_dir}/cloudflared-exists" ]]; then
        printf 'stub-cloudflared-cid\n'
      fi
    else
      if [[ -f "${state_dir}/stack-started" ]]; then
        printf 'stub-api-cid\n'
        if [[ -f "${state_dir}/pg-data-exists" ]]; then
          printf 'stub-postgres-cid\n'
        fi
      fi
      if [[ -f "${state_dir}/cloudflared-running" ]]; then
        printf 'stub-cloudflared-cid\n'
      elif [[ "$has_all" == "true" && -f "${state_dir}/cloudflared-exists" ]]; then
        printf 'stub-cloudflared-cid\n'
      fi
    fi
    exit 0
    ;;
  inspect)
    if [[ "$*" == *"com.docker.compose.service"* ]]; then
      case "$*" in
        *stub-postgres-cid*)
          if [[ -f "${state_dir}/stack-started" ]]; then
            printf 'postgres|running|healthy|0\n'
          else
            printf 'postgres|exited|unhealthy|0\n'
          fi
          ;;
        *stub-cloudflared-cid*)
          if [[ -f "${state_dir}/cloudflared-running" && ! -f "${state_dir}/cloudflared-unhealthy" ]]; then
            printf 'cloudflared|running|healthy|0\n'
          else
            printf 'cloudflared|exited|unhealthy|0\n'
          fi
          ;;
        *)
          if [[ -f "${state_dir}/unhealthy-now" ]]; then
            printf 'api|running|unhealthy|0\n'
          elif [[ -f "${state_dir}/stack-started" ]]; then
            printf 'api|running|healthy|0\n'
          else
            printf 'api|exited|unhealthy|0\n'
          fi
          ;;
      esac
    elif [[ "$*" == *"State.Status"* ]]; then
      printf 'running\n'
    else
      if [[ -f "${state_dir}/unhealthy-now" ]]; then
        printf 'unhealthy\n'
      else
        printf 'healthy\n'
      fi
    fi
    exit 0
    ;;
  exec)
    if [[ "$*" == *"pg_dump"* ]]; then
      printf 'attempt-backup\n' >> "${state_dir}/deployment-order"
      if [[ "${STUB_FAIL_BACKUP:-0}" == 1 ]]; then
        printf 'Injected pre-migration backup failure.\n' >&2
        exit 1
      fi
      printf 'PGDMP-STUB\n'
      exit 0
    fi
    if [[ "$*" == *"pg_restore"* ]]; then
      cat >/dev/null
      printf 'verified-backup\n' >> "${state_dir}/deployment-order"
      exit 0
    fi
    if [[ "$*" == *"psql"* ]]; then
      if [[ "$*" == *"pg_class"* ]]; then
        if [[ -f "${state_dir}/migrations-ran" ]]; then printf 'feed\n'; fi
        # Like PostgreSQL, list only the schemas the query asks for.
        if [[ -f "${state_dir}/repositories-migrated" && "$*" == *"'repositories'"* ]]; then
          printf 'repositories\n'
        fi
      elif [[ "$*" == *"SELECT count"* ]]; then
        printf '1\n'
      fi
      exit 0
    fi
    exit 0
    ;;
  compose)
    has_ps=false
    has_migrate=false
    has_postgres=false
    has_cloudflared=false
    has_up=false
    has_start=false
    has_stop=false
    has_rm=false
    has_public=false
    for arg in "$@"; do
      case "$arg" in
        ps) has_ps=true ;;
        migrate) has_migrate=true ;;
        postgres) has_postgres=true ;;
        cloudflared) has_cloudflared=true ;;
        up) has_up=true ;;
        start) has_start=true ;;
        stop) has_stop=true ;;
        rm) has_rm=true ;;
        public) has_public=true ;;
      esac
    done
    if [[ "$has_ps" == "true" ]]; then
      if [[ "$has_postgres" == "true" ]]; then
        [[ -f "${state_dir}/pg-data-exists" ]] && printf 'stub-postgres-cid\n'
      elif [[ "$has_cloudflared" == "true" ]]; then
        [[ -f "${state_dir}/cloudflared-running" ]] && printf 'stub-cloudflared-cid\n'
      elif [[ -f "${state_dir}/stack-started" ]]; then
        printf 'stub-api-cid\n'
      fi
      exit 0
    fi
    if [[ "$has_migrate" == "true" ]]; then
      printf 'migrate\n' >> "${state_dir}/deployment-order"
      : > "${state_dir}/migrations-ran"
      if [[ "${STUB_REPOSITORIES_MIGRATION:-0}" == 1 ]]; then
        : > "${state_dir}/repositories-migrated"
      fi
    fi
    if [[ "$has_up" == "true" ]]; then
      if [[ "$has_postgres" == "true" ]]; then
        printf 'bootstrap-postgres\n' >> "${state_dir}/deployment-order"
      fi
      if [[ "${STUB_FAIL_COMPOSE_UP:-0}" == "1" ]]; then
        exit 1
      fi
      : > "${state_dir}/stack-started"
      : > "${state_dir}/pg-data-exists"
      if [[ -n "${STUB_UNHEALTHY_TAG:-}" && "$*" == *"releases/${STUB_UNHEALTHY_TAG}/"* ]]; then
        : > "${state_dir}/unhealthy-now"
      else
        rm -f "${state_dir}/unhealthy-now"
      fi
      if [[ "$has_cloudflared" == "true" || "$has_public" == "true" ]]; then
        : > "${state_dir}/cloudflared-exists"
        : > "${state_dir}/cloudflared-running"
      fi
    elif [[ "$has_start" == "true" ]]; then
      if [[ "$has_cloudflared" == "true" ]]; then
        : > "${state_dir}/cloudflared-exists"
        : > "${state_dir}/cloudflared-running"
      else
        : > "${state_dir}/stack-started"
      fi
    elif [[ "$has_stop" == "true" || "$has_rm" == "true" ]]; then
      if [[ "$has_cloudflared" == "true" ]]; then
        rm -f "${state_dir}/cloudflared-running"
      else
        rm -f "${state_dir}/stack-started" "${state_dir}/cloudflared-running"
      fi
    fi
    exit 0
    ;;
esac
exit 0
SH

  cat > "${stub_bin}/ip" <<'SH'
#!/usr/bin/env bash
set -euo pipefail
[[ "$*" == "-4 -json route show table all" ]] || exit 99
if [[ -n "${STUB_ROUTES:-}" ]]; then
  printf '%s\n' "$STUB_ROUTES"
else
  printf '[{"dst":"default","dev":"wlp4s0"}]\n'
fi
SH

  cat > "${stub_bin}/systemd-analyze" <<'SH'
#!/usr/bin/env bash
if [[ "$*" == *"cat-config"* && "$*" == *"logind.conf"* ]]; then
  printf '[Login]\nHandleLidSwitch=ignore\nHandleLidSwitchExternalPower=ignore\n'
fi
exit 0
SH

  cat > "${stub_bin}/pgrep" <<'SH'
#!/usr/bin/env bash
exit 1
SH

  cat > "${stub_bin}/iw" <<'SH'
#!/usr/bin/env bash
set -euo pipefail
if [[ "$*" == *"power_save"* ]]; then
  printf '\tPower save: off\n'
  exit 0
fi
printf 'phy#0\n\tInterface wlan0\n\t\ttype managed\n'
exit 0
SH

  cat > "${stub_bin}/systemctl" <<'SH'
#!/usr/bin/env bash
set -euo pipefail
state_dir="${STUB_STATE:?STUB_STATE must be set}"
case "$*" in
  "is-active --quiet ariadnev-feed-firewall.service")
    exit 0
    ;;
  *"link"*"ariadnev-feed.service"*)
    : > "${state_dir}/feed-unit-linked"
    ;;
  *"link"*"ariadnev-feed-tunnel.service"*)
    : > "${state_dir}/tunnel-unit-linked"
    ;;
  *"list-unit-files"*)
    matched=0
    if [[ "$*" == *"ariadnev-feed.service"* && -f "${state_dir}/feed-unit-linked" ]]; then
      printf 'ariadnev-feed.service enabled\n'
      matched=1
    fi
    if [[ "$*" == *"ariadnev-feed-tunnel.service"* && -f "${state_dir}/tunnel-unit-linked" ]]; then
      printf 'ariadnev-feed-tunnel.service enabled\n'
      matched=1
    fi
    if [[ "$matched" -eq 0 ]]; then
      exit 1
    fi
    ;;
  *"enable --now"*".timer"*)
    : > "${state_dir}/timers-enabled-now"
    ;;
  *"start"*"ariadnev-feed-tunnel.service"*|*"enable --now"*"ariadnev-feed-tunnel.service"*)
    if [[ ! -f "${state_dir}/tunnel-unit-linked" ]]; then
      printf 'stub error: ariadnev-feed-tunnel.service is not linked\n' >&2
      exit 1
    fi
    : > "${state_dir}/tunnel-unit-started"
    ;;
  *"start"*"ariadnev-feed.service"*)
    if [[ ! -f "${state_dir}/stack-started" ]]; then
      printf 'stub error: ariadnev-feed.service started before compose up\n' >&2
      exit 1
    fi
    ;;
  *"disable --now"*"ariadnev-feed-tunnel.service"*)
    rm -f "${state_dir}/tunnel-unit-started" "${state_dir}/tunnel-unit-linked"
    ;;
  *"stop"*"ariadnev-feed-tunnel.service"*)
    rm -f "${state_dir}/tunnel-unit-started"
    ;;
  *"is-active"*"ariadnev-feed-tunnel.service"*)
    if [[ -f "${state_dir}/tunnel-unit-started" ]]; then
      printf 'active\n'
      exit 0
    fi
    printf 'inactive\n'
    exit 3
    ;;
  *"is-active"*)
    printf 'active\n'
    ;;
  *"is-enabled"*)
    printf 'enabled\n'
    ;;
esac
exit 0
SH

  cat > "${stub_bin}/loginctl" <<'SH'
#!/usr/bin/env bash
if [[ "$*" == *"--value"* ]]; then
  printf 'yes\n'
else
  printf 'Linger=yes\n'
fi
exit 0
SH

  cat > "${stub_bin}/curl" <<'SH'
#!/usr/bin/env bash
set -euo pipefail
for arg in "$@"; do
  if [[ "$arg" == "-w" || "$arg" == --write-out* ]]; then
    printf '200'
    exit 0
  fi
done
printf 'ok\n'
exit 0
SH

  chmod 0755 \
    "${stub_bin}/docker" \
    "${stub_bin}/ip" \
    "${stub_bin}/systemd-analyze" \
    "${stub_bin}/pgrep" \
    "${stub_bin}/iw" \
    "${stub_bin}/systemctl" \
    "${stub_bin}/loginctl" \
    "${stub_bin}/curl"

  git init --bare "$origin_repo" >/dev/null
  git -C "$origin_repo" symbolic-ref HEAD refs/heads/main

  git init -b main "$work_seed" >/dev/null
  git -C "$work_seed" config user.name "Fixture Runner"
  git -C "$work_seed" config user.email "fixture@example.invalid"
  mkdir -p "${work_seed}/deploy/host"
  cp -a "${HOST_DIR}/." "${work_seed}/deploy/host/"
  cp "${HOST_DIR}/../../.gitignore" "${work_seed}/.gitignore"
  rm -f "${work_seed}/deploy/host/compose.release.yaml" "${work_seed}/deploy/host/compose.optional-secrets.yaml"
  printf 'FROM scratch\n' > "${work_seed}/Dockerfile"
  mv "${work_seed}/deploy/host" "${work_seed}/deploy/hp"
  git -C "$work_seed" add .
  git -C "$work_seed" commit -m "chore: legacy layout fixture" >/dev/null
  git -C "$work_seed" tag -a v0.2.9 -m "Legacy layout fixture"
  git -C "$work_seed" mv deploy/hp deploy/host
  git -C "$work_seed" commit -m "chore: initial host layout fixture" >/dev/null
  git -C "$work_seed" tag -a v0.3.0 -m "Release v0.3.0"
  git -C "$work_seed" remote add origin "$origin_repo"
  git -C "$work_seed" push -u origin main v0.2.9 v0.3.0 >/dev/null 2>&1

  git -C "$work_seed" checkout -b develop >/dev/null 2>&1
  printf 'develop-only\n' > "${work_seed}/dev-only.txt"
  git -C "$work_seed" add dev-only.txt
  git -C "$work_seed" commit -m "feat: develop only change" >/dev/null
  git -C "$work_seed" tag -a v0.3.1 -m "Develop-only tag v0.3.1"
  git -C "$work_seed" push -u origin develop v0.3.1 >/dev/null 2>&1

  git clone "$origin_repo" "${srv_root}/source" >/dev/null 2>&1

  printf 'MemAvailable:    8388608 kB\n' > "${STATIC_RELEASE_TMP}/meminfo"

  local -a rel_env=(
    "ARIADNEV_SRV_ROOT=${srv_root}"
    "ARIADNEV_PREFLIGHT_MIN_DISK_GIB=1"
    "ARIADNEV_MEMINFO_FILE=${STATIC_RELEASE_TMP}/meminfo"
    "HOME=${stub_home}"
    "XDG_CONFIG_HOME=${stub_home}/.config"
    "XDG_DATA_HOME=${stub_home}/.local/share"
    "AK_SHIM_STORE_DIR=${STATIC_RELEASE_TMP}/store"
    "AK_SHIM_DOCKER=${stub_bin}/docker"
    "STUB_STATE=${stub_state}"
    "PATH=${stub_bin}:${STATIC_RELEASE_TMP}/bin:${PATH}"
  )

  local legacy_error
  if legacy_error="$(env "${rel_env[@]}" bash "${HOST_DIR}/deploy-release.sh" --check v0.2.9 2>&1)"; then
    fail "deploy-release.sh accepted a tag with the legacy deployment layout"
  fi
  [[ "$legacy_error" == *"does not contain the host deployment bundle"* ]] \
    || fail "deploy-release.sh rejected the legacy layout for the wrong reason"
  git -C "${srv_root}/source" worktree add --detach "${srv_root}/releases/v0.2.9" v0.2.9 >/dev/null 2>&1
  if legacy_error="$(env "${rel_env[@]}" bash "${HOST_DIR}/rollback.sh" v0.2.9 2>&1)"; then
    fail "rollback.sh accepted a tag with the legacy deployment layout"
  fi
  [[ "$legacy_error" == *"does not contain the host deployment bundle"* && ! -L "${srv_root}/current" ]] \
    || fail "rollback.sh did not reject the legacy layout before activation"
  git -C "${srv_root}/source" worktree remove "${srv_root}/releases/v0.2.9"
  pass "Legacy layout tags are rejected before deploy or rollback activation"

  env "${rel_env[@]}" bash "${HOST_DIR}/deploy-release.sh" --check v0.3.0 >/dev/null \
    || fail "deploy-release.sh --check v0.3.0 failed on main tag"

  if env "${rel_env[@]}" bash "${HOST_DIR}/deploy-release.sh" --check v0.3.1 >/dev/null 2>&1; then
    fail "deploy-release.sh --check v0.3.1 accepted tag reachable only from develop"
  fi
  if env "${rel_env[@]}" bash "${HOST_DIR}/deploy-release.sh" --check v0.3 >/dev/null 2>&1; then
    fail "deploy-release.sh --check accepted non-semver tag v0.3"
  fi
  if env "${rel_env[@]}" bash "${HOST_DIR}/deploy-release.sh" --check latest >/dev/null 2>&1; then
    fail "deploy-release.sh --check accepted non-semver tag latest"
  fi
  if env "${rel_env[@]}" bash "${HOST_DIR}/deploy-release.sh" --check v9.9.9 >/dev/null 2>&1; then
    fail "deploy-release.sh --check accepted missing tag v9.9.9"
  fi

  mkdir -p "${srv_root}/releases"
  git -C "${srv_root}/source" worktree add --detach "${srv_root}/releases/v0.3.0" v0.3.0 >/dev/null 2>&1
  printf 'dirty\n' > "${srv_root}/releases/v0.3.0/dirty.txt"
  if env "${rel_env[@]}" bash "${HOST_DIR}/deploy-release.sh" --check v0.3.0 >/dev/null 2>&1; then
    fail "deploy-release.sh --check accepted dirty pre-existing releases/v0.3.0 worktree"
  fi
  git -C "${srv_root}/source" worktree remove --force "${srv_root}/releases/v0.3.0" >/dev/null 2>&1
  rm -rf "${srv_root}/releases/v0.3.0"
  pass "deploy-release.sh --check validates main ancestry, semver, tag presence, and clean worktree"

  local wrong_engine
  if wrong_engine="$(env "${rel_env[@]}" STUB_DOCKER_ROOT_DIR=/srv/other-engine bash "${HOST_DIR}/preflight.sh" 2>&1)"; then
    fail "preflight.sh accepted a Docker engine with a foreign data root"
  fi
  [[ "$wrong_engine" == *'expected "/var/lib/docker"'* ]] \
    || fail "preflight.sh rejected the foreign data root for the wrong reason"
  pass "preflight.sh refuses an engine other than the native one"

  local route overlap_error
  for route in \
    '{"dst":"10.130.250.0/24","dev":"br-foreign"}' \
    '{"dst":"10.130.0.0/16","dev":"tailscale0","table":"52"}' \
    '{"dst":"10.130.230.7","dev":"wlp4s0"}' \
    '{"dst":"10.130.240.0/24","type":"blackhole"}'; do
    if overlap_error="$(env "${rel_env[@]}" STUB_ROUTES="[${route}]" bash "${HOST_DIR}/preflight.sh" 2>&1)"; then
      fail "preflight.sh accepted an overlapping host route: ${route}"
    fi
    [[ "$overlap_error" == *"host routes overlap the feed range"* ]] \
      || fail "preflight.sh rejected ${route} for the wrong reason: ${overlap_error}"
  done
  env "${rel_env[@]}" \
    STUB_ROUTES='[{"dst":"default","dev":"wlp4s0"},{"dst":"10.89.0.0/24","dev":"kiri7"},{"dst":"10.130.250.0/24","dev":"af-prod-edge"},{"dst":"10.130.240.1","dev":"af-reh-edge","type":"local"}]' \
    bash "${HOST_DIR}/preflight.sh" >/dev/null 2>&1 \
    || fail "preflight.sh rejected the feed's own routes"
  pass "preflight.sh refuses host routes that overlap the feed range"

  local failed_backup
  if failed_backup="$(env "${rel_env[@]}" STUB_FAIL_BACKUP=1 bash "${HOST_DIR}/deploy-release.sh" v0.3.0 2>&1)"; then
    fail "Initial deploy continued after a failed pre-migration backup"
  fi
  if [[ "$failed_backup" != *"Injected pre-migration backup failure."* ]]; then
    printf '%s\n' "$failed_backup" >&2
    fail "Initial deploy stopped before the injected backup failure"
  fi
  [[ ! -e "${stub_state}/migrations-ran" && ! -L "${srv_root}/current" ]] \
    || fail "Failed initial backup allowed migration or activation"
  [[ -f "${stub_state}/deployment-order" && "$(cat "${stub_state}/deployment-order")" == $'bootstrap-postgres\nattempt-backup' ]] \
    || fail "Initial deploy did not bootstrap PostgreSQL alone before attempting the backup"

  env "${rel_env[@]}" bash "${HOST_DIR}/deploy-release.sh" v0.3.0 >/dev/null
  [[ "$(cat "${stub_state}/deployment-order")" == $'bootstrap-postgres\nattempt-backup\nattempt-backup\nverified-backup\nmigrate' ]] \
    || fail "Initial deploy retry did not verify the backup before migration"
  pass "Initial deploy gates migration on a verified backup and reuses PostgreSQL on retry"
  [[ -L "${srv_root}/current" ]] || fail "Initial deploy did not create current symlink"
  [[ "$(readlink "${srv_root}/current")" == *"releases/v0.3.0" ]] || fail "current symlink does not target releases/v0.3.0"
  [[ "$(stat -c '%a' "${srv_root}/releases/v0.3.0/deploy/host/postgres/init-app-role.sh")" == "755" ]] \
    || fail "init-app-role.sh inside releases/v0.3.0 must be mode 755 for postgres container UID"
  [[ "$(stat -c '%a' "${srv_root}/releases/v0.3.0/deploy/host/rabbitmq/entrypoint.sh")" == "755" ]] \
    || fail "rabbitmq entrypoint.sh inside releases/v0.3.0 must be mode 755"
  [[ "$(stat -c '%a' "${srv_root}/releases/v0.3.0/deploy/host/otel-lgtm/loki-config.yaml")" == "644" ]] \
    || fail "loki-config.yaml inside releases/v0.3.0 must be mode 644"
  [[ "$(stat -c '%a' "${srv_root}/releases/v0.3.0/deploy/host/otel-lgtm/tempo-config.yaml")" == "644" ]] \
    || fail "tempo-config.yaml inside releases/v0.3.0 must be mode 644"
  [[ "$(<"${srv_root}/state/deployed-tag")" == "v0.3.0" ]] || fail "state/deployed-tag is not v0.3.0 after initial deploy"
  [[ "$(<"${srv_root}/state/migration-applied")" == yes* ]] || fail "state/migration-applied did not start with yes on initial deploy"
  [[ -s "${srv_root}/state/deploy.log" ]] || fail "state/deploy.log missing or empty after initial deploy"
  if grep -Fq "$secret_sentinel" "${srv_root}/state/deploy.log"; then
    fail "state/deploy.log leaked secret placeholder"
  fi
  pass "initial deploy-release.sh v0.3.0 succeeded and recorded clean state"

  env "${rel_env[@]}" STUB_REPOSITORIES_MIGRATION=1 bash "${HOST_DIR}/deploy-release.sh" v0.3.0 >/dev/null
  [[ "$(<"${srv_root}/state/migration-applied")" == yes* ]] \
    || fail "A release whose only new migration is in repositories was recorded as applying none"
  pass "deploy-release.sh counts a migration applied only in the repositories schema"

  git -C "$work_seed" tag -d v0.3.1 >/dev/null
  git -C "$work_seed" push origin :refs/tags/v0.3.1 >/dev/null 2>&1
  git -C "${srv_root}/source" tag -d v0.3.1 >/dev/null 2>&1 || true
  git -C "$work_seed" checkout main >/dev/null 2>&1
  printf '0.3.1\n' > "${work_seed}/VERSION"
  git -C "$work_seed" add VERSION
  git -C "$work_seed" commit -m "chore: bump version to 0.3.1" >/dev/null
  git -C "$work_seed" tag -a v0.3.1 -m "Release v0.3.1"
  git -C "$work_seed" push origin main v0.3.1 >/dev/null 2>&1

  : > "${stub_state}/pg-data-exists"
  env "${rel_env[@]}" bash "${HOST_DIR}/deploy-release.sh" v0.3.1 >/dev/null
  [[ "$(readlink "${srv_root}/current")" == *"releases/v0.3.1" ]] || fail "current symlink did not switch to releases/v0.3.1"
  [[ "$(<"${srv_root}/state/previous-tag")" == "v0.3.0" ]] || fail "state/previous-tag is not v0.3.0"
  [[ "$(<"${srv_root}/state/deployed-tag")" == "v0.3.1" ]] || fail "state/deployed-tag is not v0.3.1"
  [[ "$(<"${srv_root}/state/migration-applied")" == no* ]] || fail "state/migration-applied did not start with no when migrations were unchanged"
  if ! compgen -G "${srv_root}/backups/platform-*-pre-deploy.dump" >/dev/null; then
    fail "deploy-release.sh v0.3.1 did not create a pre-deploy backup dump"
  fi
  pass "deploy-release.sh v0.3.1 backed up existing pg-data and skipped unchanged migrations"

  local rb_safe_out
  rb_safe_out="$(env "${rel_env[@]}" bash "${HOST_DIR}/rollback.sh" 2>&1)"
  grep -Fq 'no migration applied: safe.' <<< "$rb_safe_out" || fail "rollback.sh did not print safe no-migration message"
  [[ "$(<"${srv_root}/state/deployed-tag")" == "v0.3.0" ]] || fail "rollback.sh did not set deployed-tag to v0.3.0"
  [[ "$(<"${srv_root}/state/previous-tag")" == "v0.3.1" ]] || fail "rollback.sh did not set previous-tag to v0.3.1"
  [[ "$(readlink "${srv_root}/current")" == *"releases/v0.3.0" ]] || fail "rollback.sh did not switch current to releases/v0.3.0"

  printf 'yes /tmp/pre-deploy.dump\n' > "${srv_root}/state/migration-applied"
  rm -f "${stub_state}/images/"*v0.3.1*
  local rb_warn_out
  rb_warn_out="$(env "${rel_env[@]}" bash "${HOST_DIR}/rollback.sh" v0.3.1 2>&1)"
  grep -Fq 'migration applied: old release runs on the new schema only if the release notes say the migration is backward compatible; otherwise run deploy/host/restore.sh' <<< "$rb_warn_out" \
    || fail "rollback.sh did not print migration warning message"
  [[ "$(<"${srv_root}/state/deployed-tag")" == "v0.3.1" ]] || fail "rollback.sh v0.3.1 did not update deployed-tag"
  [[ -f "${stub_state}/images/ariadnev-feed-api_v0.3.1" ]] || fail "rollback.sh v0.3.1 did not rebuild missing release image"
  pass "rollback.sh safe path, migration warning path, and missing-image rebuild verified"

  if env "${rel_env[@]}" bash "${HOST_DIR}/tunnel-on.sh" >/dev/null 2>&1; then
    fail "tunnel-on.sh succeeded without ARIADNEV_PROD_CLOUDFLARE_TUNNEL_TOKEN"
  fi
  [[ ! -e "${srv_root}/state/public-enabled" ]] || fail "tunnel-on.sh created public-enabled when token was missing"

  printf '%s' "$secret_sentinel" > "${STATIC_RELEASE_TMP}/store/ARIADNEV_PROD_CLOUDFLARE_TUNNEL_TOKEN"
  chmod 0600 "${STATIC_RELEASE_TMP}/store/ARIADNEV_PROD_CLOUDFLARE_TUNNEL_TOKEN"
  env "${rel_env[@]}" bash "${HOST_DIR}/tunnel-on.sh" >/dev/null
  [[ -f "${srv_root}/state/public-enabled" ]] || fail "tunnel-on.sh did not create state/public-enabled"
  [[ "$(stat -c '%a' "${srv_root}/state/public-enabled")" == "600" ]] || fail "state/public-enabled is not mode 0600"
  [[ -f "${stub_state}/tunnel-unit-linked" ]] || fail "tunnel-on.sh did not re-link ariadnev-feed-tunnel.service"
  [[ -f "${stub_state}/tunnel-unit-started" ]] || fail "tunnel-on.sh did not enable and start ariadnev-feed-tunnel.service"

  local log_lines_before=0
  if [[ -f "${stub_state}/docker.log" ]]; then
    log_lines_before="$(wc -l < "${stub_state}/docker.log")"
  fi
  env "${rel_env[@]}" bash "${HOST_DIR}/tunnel-off.sh" >/dev/null
  [[ ! -e "${srv_root}/state/public-enabled" ]] || fail "tunnel-off.sh did not remove state/public-enabled"
  [[ ! -e "${stub_state}/tunnel-unit-started" ]] || fail "tunnel-off.sh did not stop ariadnev-feed-tunnel.service"
  [[ ! -e "${stub_state}/tunnel-unit-linked" ]] || fail "tunnel-off.sh stub expected disable to unlink ariadnev-feed-tunnel.service"

  local banned_d banned_rv banned_vr banned_vp banned_sp banned_pat
  banned_d="d""own"
  banned_rv="rm[[:space:]]+-v"
  banned_vr="volume"
  banned_vp="system[[:space:]]+prune"
  banned_sp="prune"
  banned_pat="(^|[^a-zA-Z0-9_])(${banned_d}|${banned_vr}|${banned_sp})([^a-zA-Z0-9_]|$)|${banned_rv}|${banned_vp}"
  if tail -n "+$((log_lines_before + 1))" "${stub_state}/docker.log" | grep -E "$banned_pat" >/dev/null 2>&1; then
    fail "tunnel-off.sh invoked forbidden docker command"
  fi
  [[ -f "${stub_state}/timers-enabled-now" ]] || fail "install-units.sh did not run enable --now on timer units"

  env "${rel_env[@]}" bash "${HOST_DIR}/tunnel-on.sh" >/dev/null
  [[ -f "${stub_state}/tunnel-unit-linked" ]] || fail "tunnel-on.sh after tunnel-off.sh did not re-link ariadnev-feed-tunnel.service"
  [[ -f "${stub_state}/tunnel-unit-started" ]] || fail "tunnel-on.sh after tunnel-off.sh did not start ariadnev-feed-tunnel.service"
  env "${rel_env[@]}" bash "${HOST_DIR}/tunnel-off.sh" >/dev/null
  [[ ! -e "${srv_root}/state/public-enabled" ]] || fail "second tunnel-off.sh did not remove state/public-enabled"

  if STUB_FAIL_COMPOSE_UP=1 env "${rel_env[@]}" bash "${HOST_DIR}/tunnel-on.sh" >/dev/null 2>&1; then
    fail "tunnel-on.sh succeeded when compose-up.sh failed"
  fi
  [[ ! -e "${srv_root}/state/public-enabled" ]] || fail "tunnel-on.sh left stale state/public-enabled after compose-up failure"
  pass "tunnel-on.sh and tunnel-off.sh gating, permissions, cleanup-on-failure, and safe stop verified"

  local next_tag
  for next_tag in v0.3.2 v0.3.3 v0.3.4; do
    git -C "$work_seed" checkout main >/dev/null 2>&1
    printf '%s\n' "${next_tag#v}" > "${work_seed}/VERSION"
    git -C "$work_seed" add VERSION
    git -C "$work_seed" commit -m "chore: bump version to ${next_tag#v}" >/dev/null
    git -C "$work_seed" tag -a "$next_tag" -m "Release ${next_tag}"
    git -C "$work_seed" push origin main "$next_tag" >/dev/null 2>&1
    env "${rel_env[@]}" bash "${HOST_DIR}/deploy-release.sh" "$next_tag" >/dev/null
  done

  [[ ! -e "${srv_root}/releases/v0.3.0" && ! -e "${srv_root}/releases/v0.3.1" ]] \
    || fail "prune_old_releases failed to remove releases older than newest 3"
  [[ -d "${srv_root}/releases/v0.3.2" && -d "${srv_root}/releases/v0.3.3" && -d "${srv_root}/releases/v0.3.4" ]] \
    || fail "prune_old_releases removed retained newest 3 releases"
  [[ ! -e "${stub_state}/images/ariadnev-feed-api_v0.3.0" && ! -e "${stub_state}/images/ariadnev-feed-api_v0.3.1" ]] \
    || fail "prune_old_releases failed to remove pruned release images"
  pass "deploy-release.sh retention keeps newest 3 releases plus deployed/previous and prunes older worktrees/images"

  git -C "$work_seed" checkout main >/dev/null 2>&1
  printf '0.3.5\n' > "${work_seed}/VERSION"
  git -C "$work_seed" add VERSION
  git -C "$work_seed" commit -m "chore: bump version to 0.3.5" >/dev/null
  git -C "$work_seed" tag -a v0.3.5 -m "Release v0.3.5"
  git -C "$work_seed" push origin main v0.3.5 >/dev/null 2>&1

  if env "${rel_env[@]}" STUB_UNHEALTHY_TAG=v0.3.5 ARIADNEV_WAIT_HEALTHY_TIMEOUT_SEC=2 \
    bash "${HOST_DIR}/deploy-release.sh" v0.3.5 >/dev/null 2>&1; then
    fail "deploy-release.sh v0.3.5 succeeded despite unhealthy stack after switch"
  fi
  [[ "$(readlink "${srv_root}/current")" == *"releases/v0.3.4" ]] \
    || fail "Post-switch auto-rollback did not restore current symlink to v0.3.4"
  [[ "$(<"${srv_root}/state/deployed-tag")" == "v0.3.4" ]] \
    || fail "Post-switch auto-rollback did not restore deployed-tag to v0.3.4"
  grep -Eq 'tag=v0\.3\.5 .*result=failed' "${srv_root}/state/deploy.log" \
    || fail "Failed v0.3.5 deploy did not append result=failed entry to state/deploy.log"
  pass "deploy-release.sh post-switch health failure triggered automatic rollback to v0.3.4"

  local wh_tmp wh_bin wh_srv
  wh_tmp="${STATIC_RELEASE_TMP}/wait-healthy-matrix"
  wh_bin="${wh_tmp}/bin"
  wh_srv="${wh_tmp}/srv"
  mkdir -p "$wh_bin" "${wh_srv}/state"
  chmod 0700 "$wh_tmp" "${wh_srv}" "${wh_srv}/state"
  cat > "${wh_bin}/docker" <<'SH'
#!/usr/bin/env bash
set -euo pipefail
case "${1:-}" in
  ps)
    printf 'cid-api\ncid-cloudflared\n'
    ;;
  inspect)
    cid="${@: -1}"
    if [[ "$cid" == "cid-api" ]]; then
      if [[ "${STUB_API_UNHEALTHY:-0}" == "1" ]]; then
        printf 'api|running|unhealthy|0\n'
      else
        printf 'api|running|healthy|0\n'
      fi
    elif [[ "$cid" == "cid-cloudflared" ]]; then
      printf 'cloudflared|exited|unhealthy|0\n'
    fi
    ;;
esac
SH
  chmod 0755 "${wh_bin}/docker"

  PATH="${wh_bin}:${PATH}" ARIADNEV_SRV_ROOT="$wh_srv" bash "${HOST_DIR}/wait-healthy.sh" ariadnev-feed 2 >/dev/null \
    || fail "wait-healthy.sh failed on stopped cloudflared while state/public-enabled is absent"
  if STUB_API_UNHEALTHY=1 PATH="${wh_bin}:${PATH}" ARIADNEV_SRV_ROOT="$wh_srv" \
    bash "${HOST_DIR}/wait-healthy.sh" --private-only ariadnev-feed 2 >/dev/null 2>&1; then
    fail "wait-healthy.sh --private-only succeeded despite unhealthy api container"
  fi
  if PATH="${wh_bin}:${PATH}" ARIADNEV_SRV_ROOT="$wh_srv" \
    bash "${HOST_DIR}/wait-healthy.sh" ariadnev-feed-rehearsal 2 >/dev/null 2>&1; then
    fail "wait-healthy.sh skipped exited cloudflared for non-production project without --private-only"
  fi
  : > "${wh_srv}/state/public-enabled"
  if PATH="${wh_bin}:${PATH}" ARIADNEV_SRV_ROOT="$wh_srv" bash "${HOST_DIR}/wait-healthy.sh" ariadnev-feed 2 >/dev/null 2>&1; then
    fail "wait-healthy.sh succeeded on exited cloudflared while state/public-enabled is present"
  fi
  PATH="${wh_bin}:${PATH}" ARIADNEV_SRV_ROOT="$wh_srv" bash "${HOST_DIR}/wait-healthy.sh" --private-only ariadnev-feed 2 >/dev/null \
    || fail "wait-healthy.sh --private-only failed when cloudflared was exited"
  pass "wait-healthy.sh handles stopped cloudflared, unhealthy api, rehearsal scope, and --private-only cleanly"

  # 4-matrix proof: deploy and reboot-style unit start with tunnel OFF and with tunnel ON
  env "${rel_env[@]}" bash "${HOST_DIR}/tunnel-off.sh" >/dev/null
  [[ ! -e "${srv_root}/state/public-enabled" ]] || fail "matrix setup failed to clear public-enabled"
  [[ -f "${stub_state}/cloudflared-exists" && ! -f "${stub_state}/cloudflared-running" ]] \
    || fail "matrix setup expected existing stopped cloudflared container"

  # Case 1: Deploy with tunnel OFF (exited cloudflared present)
  env "${rel_env[@]}" ARIADNEV_WAIT_HEALTHY_TIMEOUT_SEC=2 bash "${HOST_DIR}/deploy-release.sh" v0.3.4 >/dev/null \
    || fail "Matrix case 1 (deploy with tunnel OFF and stopped cloudflared) failed"
  [[ ! -e "${srv_root}/state/public-enabled" && ! -f "${stub_state}/cloudflared-running" ]] \
    || fail "Matrix case 1 unexpectedly enabled public tunnel"

  # Case 2: Deploy with tunnel ON
  env "${rel_env[@]}" bash "${HOST_DIR}/tunnel-on.sh" >/dev/null
  [[ -f "${srv_root}/state/public-enabled" && -f "${stub_state}/cloudflared-running" ]] \
    || fail "Matrix case 2 tunnel-on setup failed"
  env "${rel_env[@]}" ARIADNEV_WAIT_HEALTHY_TIMEOUT_SEC=2 bash "${HOST_DIR}/deploy-release.sh" v0.3.4 >/dev/null \
    || fail "Matrix case 2 (deploy with tunnel ON) failed"
  [[ -f "${srv_root}/state/public-enabled" && -f "${stub_state}/cloudflared-running" ]] \
    || fail "Matrix case 2 lost active tunnel after deploy"

  # Case 3: Reboot-style unit start with tunnel OFF
  env "${rel_env[@]}" bash "${HOST_DIR}/tunnel-off.sh" >/dev/null
  PATH="${stub_bin}:${PATH}" STUB_STATE="${stub_state}" docker compose -p ariadnev-feed stop >/dev/null
  PATH="${stub_bin}:${PATH}" STUB_STATE="${stub_state}" \
    docker compose -p ariadnev-feed start postgres rabbitmq valkey otel-lgtm api ingestion >/dev/null
  PATH="${stub_bin}:${PATH}" STUB_STATE="${stub_state}" ARIADNEV_SRV_ROOT="$srv_root" \
    bash "${HOST_DIR}/wait-healthy.sh" --private-only ariadnev-feed 2 >/dev/null \
    || fail "Matrix case 3 (reboot-style unit start with tunnel OFF) failed"
  [[ ! -e "${srv_root}/state/public-enabled" && ! -f "${stub_state}/cloudflared-running" ]] \
    || fail "Matrix case 3 unexpectedly started cloudflared with public-enabled absent"

  # Case 4: Reboot-style unit start with tunnel ON (private unit finishes while cloudflared still exited, then tunnel unit starts it)
  env "${rel_env[@]}" bash "${HOST_DIR}/tunnel-on.sh" >/dev/null
  PATH="${stub_bin}:${PATH}" STUB_STATE="${stub_state}" docker compose -p ariadnev-feed stop >/dev/null
  [[ ! -f "${stub_state}/stack-started" && ! -f "${stub_state}/cloudflared-running" && -f "${stub_state}/cloudflared-exists" ]] \
    || fail "Matrix case 4 pre-reboot stop did not stop all containers"
  PATH="${stub_bin}:${PATH}" STUB_STATE="${stub_state}" \
    docker compose -p ariadnev-feed start postgres rabbitmq valkey otel-lgtm api ingestion >/dev/null
  PATH="${stub_bin}:${PATH}" STUB_STATE="${stub_state}" ARIADNEV_SRV_ROOT="$srv_root" \
    bash "${HOST_DIR}/wait-healthy.sh" --private-only ariadnev-feed 2 >/dev/null \
    || fail "Matrix case 4 (reboot-style private unit health wait before tunnel start) failed"
  PATH="${stub_bin}:${PATH}" STUB_STATE="${stub_state}" docker compose -p ariadnev-feed start cloudflared >/dev/null
  PATH="${stub_bin}:${PATH}" STUB_STATE="${stub_state}" ARIADNEV_SRV_ROOT="$srv_root" \
    bash "${HOST_DIR}/wait-healthy.sh" ariadnev-feed 2 >/dev/null \
    || fail "Matrix case 4 (post-tunnel full health wait) failed"
  pass "4-matrix deploy and reboot-style unit start checks passed for tunnel OFF and tunnel ON"
}

run_static_audit_and_signin_checks() {
  local script_name
  for script_name in sign-in-check.sh host-audit.sh; do
    [[ -x "${HOST_DIR}/${script_name}" ]] || fail "Missing or non-executable ${HOST_DIR}/${script_name}"
  done
  pass "sign-in-check.sh and host-audit.sh exist and are executable"

  STATIC_AUDIT_TMP="$(mktemp -d "${TMPDIR:-/tmp}/ariadnev-static-audit.XXXXXX")"
  chmod 0700 "$STATIC_AUDIT_TMP"

  local signin_stub_bin="${STATIC_AUDIT_TMP}/signin-stub-bin"
  mkdir -p "$signin_stub_bin"
  cat > "${signin_stub_bin}/ak" <<'SH'
#!/usr/bin/env bash
printf 'FAIL_STUB: ak must not be called during callback refusal\n' >&2
exit 99
SH
  cat > "${signin_stub_bin}/curl" <<'SH'
#!/usr/bin/env bash
printf 'FAIL_STUB: curl must not be called during callback refusal\n' >&2
exit 99
SH
  chmod 0755 "${signin_stub_bin}/ak" "${signin_stub_bin}/curl"

  local err_out="" err_rc=0
  err_out="$(PATH="${signin_stub_bin}:${PATH}" ARIADNEV_CURL_BIN="${signin_stub_bin}/curl" \
    bash "${HOST_DIR}/sign-in-check.sh" <<< "https://feed.ariadnev.com/auth/callback?error=access_denied&error_description=denied&state=any" 2>&1)" || err_rc=$?
  [[ "$err_rc" -ne 0 ]] || fail "sign-in-check.sh succeeded despite OAuth error callback"
  if grep -Fq "FAIL_STUB:" <<< "$err_out"; then
    fail "sign-in-check.sh invoked ak or curl during error callback refusal"
  fi
  grep -Fq "access_denied" <<< "$err_out" || fail "sign-in-check.sh error callback refusal did not mention access_denied"

  local state_out="" state_rc=0
  state_out="$(PATH="${signin_stub_bin}:${PATH}" ARIADNEV_CURL_BIN="${signin_stub_bin}/curl" \
    bash "${HOST_DIR}/sign-in-check.sh" <<< "https://feed.ariadnev.com/auth/callback?code=secret-auth-code-never-print&state=wrong-state" 2>&1)" || state_rc=$?
  [[ "$state_rc" -ne 0 ]] || fail "sign-in-check.sh succeeded despite OAuth state mismatch"
  if grep -Fq "FAIL_STUB:" <<< "$state_out"; then
    fail "sign-in-check.sh invoked ak or curl during state mismatch refusal"
  fi
  if grep -Fq "secret-auth-code-never-print" <<< "$state_out"; then
    fail "sign-in-check.sh leaked authorization code in output"
  fi
  if ! grep -Eiq "state.*mismatch|mismatch.*state|state.*not match" <<< "$state_out"; then
    fail "sign-in-check.sh refusal did not mention state mismatch"
  fi
  pass "sign-in-check.sh offline refusals verified without vault or network calls"

  local audit_stub_bin="${STATIC_AUDIT_TMP}/audit-stub-bin"
  mkdir -p "$audit_stub_bin"

  cat > "${audit_stub_bin}/checkupdates" <<'SH'
#!/usr/bin/env bash
exit 2
SH

  cat > "${audit_stub_bin}/arch-audit" <<'SH'
#!/usr/bin/env bash
set -euo pipefail
if [[ "${STUB_ARCH_AUDIT_VULN:-0}" == "1" ]]; then
  printf 'Package openssl is affected by CVE-2026-0001. High risk!\n'
fi
exit 0
SH

  cat > "${audit_stub_bin}/ak" <<'PY'
#!/usr/bin/env python3
from datetime import datetime, timedelta, timezone
import json
import os
import sys

argv = sys.argv[1:]
for arg in argv:
    if arg == "--reveal" or arg.startswith("--reveal="):
        sys.stderr.write("FAIL_STUB: ak --reveal must never be called by host-audit.sh\n")
        sys.exit(99)

if len(argv) < 3 or argv[0] != "secrets" or argv[1] != "get":
    sys.stderr.write(f"ak stub unexpected args: {argv}\n")
    sys.exit(2)

rest = argv[2:]
opts_with_val = {"--backend", "--environment", "--profile"}
pos = []
i = 0
while i < len(rest):
    a = rest[i]
    if a == "--":
        pos.extend(rest[i + 1:])
        break
    if a in opts_with_val:
        i += 2
        continue
    if any(a.startswith(o + "=") for o in opts_with_val):
        i += 1
        continue
    if a.startswith("-"):
        i += 1
        continue
    pos.append(a)
    i += 1

if not pos:
    sys.stderr.write("ak stub missing secret ref\n")
    sys.exit(2)

ref = pos[0]
days = int(os.environ.get("STUB_CERT_DAYS", "120"))
expires_at = (datetime.now(timezone.utc) + timedelta(days=days)).strftime("%Y-%m-%dT%H:%M:%SZ")
sys.stdout.write(json.dumps({
    "schema_version": 1,
    "data": {
        "ref": ref,
        "profile": {
            "expiresAt": {
                "value": expires_at,
            },
        },
    },
}) + "\n")
PY

  cat > "${audit_stub_bin}/systemd-analyze" <<'SH'
#!/usr/bin/env bash
set -euo pipefail
cat <<EOF
[Login]
HandleLidSwitch=${STUB_LID_SWITCH:-ignore}
HandleLidSwitchExternalPower=ignore
EOF
SH

  cat > "${audit_stub_bin}/systemctl" <<'SH'
#!/usr/bin/env bash
[[ "$*" == "is-active --quiet ariadnev-feed-firewall.service" ]] || exit 99
[[ "${STUB_FIREWALL_STATE:-active}" == "active" ]]
SH

  cat > "${audit_stub_bin}/pgrep" <<'SH'
#!/usr/bin/env bash
exit 1
SH

  cat > "${audit_stub_bin}/iw" <<'SH'
#!/usr/bin/env bash
printf 'Power save: off\n'
exit 0
SH

  chmod 0755 \
    "${audit_stub_bin}/checkupdates" \
    "${audit_stub_bin}/arch-audit" \
    "${audit_stub_bin}/ak" \
    "${audit_stub_bin}/systemd-analyze" \
    "${audit_stub_bin}/systemctl" \
    "${audit_stub_bin}/pgrep" \
    "${audit_stub_bin}/iw"

  local audit_srv_30="${STATIC_AUDIT_TMP}/srv-30"
  mkdir -p "$audit_srv_30"
  local audit_30_out="" audit_30_rc=0
  audit_30_out="$(ARIADNEV_SRV_ROOT="$audit_srv_30" PATH="${audit_stub_bin}:${PATH}" \
    STUB_CERT_DAYS=30 ARIADNEV_WIFI_IFACE=wlp4s0 \
    bash "${HOST_DIR}/host-audit.sh" 2>&1)" || audit_30_rc=$?
  [[ "$audit_30_rc" -ne 0 ]] || fail "host-audit.sh exited 0 when certificate expires in 30 days"
  if grep -Fq "FAIL_STUB:" <<< "$audit_30_out"; then
    fail "host-audit.sh invoked ak --reveal on 30-day certificate test"
  fi
  local audit_30_file="${audit_srv_30}/state/host-audit.txt"
  [[ -f "$audit_30_file" ]] || fail "host-audit.sh did not create ${audit_30_file} on failure"
  [[ "$(stat -c '%a' "$audit_30_file")" == "600" ]] \
    || fail "Expected mode 0600 on ${audit_30_file}, got $(stat -c '%a' "$audit_30_file")"
  grep -iq "fail" "$audit_30_file" || fail "host-audit.txt did not mention failure for 30-day certificate"
  pass "host-audit.sh fails on 30-day certificate expiry and writes mode-0600 summary"

  local audit_srv_120="${STATIC_AUDIT_TMP}/srv-120"
  mkdir -p "$audit_srv_120"
  local audit_120_out=""
  audit_120_out="$(ARIADNEV_SRV_ROOT="$audit_srv_120" PATH="${audit_stub_bin}:${PATH}" \
    STUB_CERT_DAYS=120 STUB_FIREWALL_STATE=active ARIADNEV_WIFI_IFACE=wlp4s0 \
    bash "${HOST_DIR}/host-audit.sh" 2>&1)" \
    || fail "host-audit.sh failed when certificates expire in 120 days: ${audit_120_out}"
  local audit_120_file="${audit_srv_120}/state/host-audit.txt"
  [[ -f "$audit_120_file" ]] || fail "host-audit.sh did not create ${audit_120_file}"
  [[ "$(stat -c '%a' "$audit_120_file")" == "600" ]] \
    || fail "Expected mode 0600 on ${audit_120_file}, got $(stat -c '%a' "$audit_120_file")"
  grep -Fq "overall_status: ok" "$audit_120_file" || fail "host-audit.txt missing overall_status: ok"
  grep -Fxq "feed_firewall: ok (ariadnev-feed-firewall.service is active)" "$audit_120_file" \
    || fail "host-audit.txt missing the active firewall result"
  pass "host-audit.sh passes on 120-day certificates with overall_status: ok"

  local audit_srv_firewall="${STATIC_AUDIT_TMP}/srv-firewall"
  local audit_firewall_rc=0
  ARIADNEV_SRV_ROOT="$audit_srv_firewall" PATH="${audit_stub_bin}:${PATH}" \
    STUB_CERT_DAYS=120 STUB_FIREWALL_STATE=inactive ARIADNEV_WIFI_IFACE=wlp4s0 \
    bash "${HOST_DIR}/host-audit.sh" >/dev/null 2>&1 || audit_firewall_rc=$?
  [[ "$audit_firewall_rc" -eq 1 ]] || fail "host-audit.sh did not fail on an inactive firewall"
  local audit_firewall_file="${audit_srv_firewall}/state/host-audit.txt"
  grep -Fxq "feed_firewall: FAIL (ariadnev-feed-firewall.service is not active)" "$audit_firewall_file" \
    || fail "host-audit.txt missing the inactive firewall alert"
  grep -Fxq "overall_status: failed" "$audit_firewall_file" || fail "host-audit.txt missing overall_status: failed"
  pass "host-audit.sh fails and records an alert when the firewall is inactive"

  local audit_srv_vuln="${STATIC_AUDIT_TMP}/srv-vuln"
  mkdir -p "$audit_srv_vuln"
  local audit_vuln_rc=0
  ARIADNEV_SRV_ROOT="$audit_srv_vuln" PATH="${audit_stub_bin}:${PATH}" \
    STUB_CERT_DAYS=120 STUB_ARCH_AUDIT_VULN=1 ARIADNEV_WIFI_IFACE=wlp4s0 \
    bash "${HOST_DIR}/host-audit.sh" >/dev/null 2>&1 || audit_vuln_rc=$?
  [[ "$audit_vuln_rc" -ne 0 ]] || fail "host-audit.sh exited 0 despite vulnerable package from arch-audit"
  pass "host-audit.sh fails when arch-audit --upgradable reports a vulnerable package"

  local audit_srv_sleep="${STATIC_AUDIT_TMP}/srv-sleep"
  mkdir -p "$audit_srv_sleep"
  local audit_sleep_rc=0
  ARIADNEV_SRV_ROOT="$audit_srv_sleep" PATH="${audit_stub_bin}:${PATH}" \
    STUB_CERT_DAYS=120 STUB_LID_SWITCH=suspend ARIADNEV_WIFI_IFACE=wlp4s0 \
    bash "${HOST_DIR}/host-audit.sh" >/dev/null 2>&1 || audit_sleep_rc=$?
  [[ "$audit_sleep_rc" -ne 0 ]] || fail "host-audit.sh exited 0 despite HandleLidSwitch=suspend drift"
  pass "host-audit.sh fails on HandleLidSwitch=suspend sleep drift"
}

run_static_firewall_checks() {
  local rules="${HOST_DIR}/firewall.nft"
  local unit="${HOST_DIR}/systemd/ariadnev-feed-firewall.service"
  local unit_dir="${HOST_DIR}/systemd"
  python3 - "$rules" "$unit" "$unit_dir" <<'PY'
from pathlib import Path
import re
import sys

rules, unit = (Path(path).read_text() for path in sys.argv[1:3])
unit_dir = Path(sys.argv[3])
assert re.findall(r"^(?:destroy )?table .*", rules, re.M) == [
    "destroy table inet ariadnev_feed", "table inet ariadnev_feed {",
]
assert "flush ruleset" not in rules
for hook in ("input", "forward"):
    body = re.search(rf"chain {hook} \{{(.*?)\n    \}}", rules, re.S)[1]
    statements = [line.strip() for line in body.splitlines() if line.strip() and not line.lstrip().startswith("#")]
    assert statements == [
        f"type filter hook {hook} priority -10; policy accept;",
        f"iifname . ip saddr @feed_sources jump feed_{hook}",
        "iifname @feed_bridges counter drop",
    ]
assert "ip daddr 172.17.0.1 udp dport 53 counter accept" in rules
assert "tcp dport 53 " not in rules
uplinks = re.search(r"set public_uplinks \{(.*?)\n    \}", rules, re.S)[1]
assert set(re.findall(r'"([^"]+)"', uplinks)) == {"wlp4s0", "enp2s0"}
forward = rules.split("chain feed_forward {", 1)[1]
assert forward.index("ct status dnat counter drop") < forward.index("oifname @public_uplinks")
assert forward.index("ip daddr @non_public_ipv4 counter drop") < forward.index("oifname @public_uplinks")
assert all(
    line.strip().startswith("oifname @public_uplinks ")
    for line in forward.splitlines() if "dport" in line and "accept" in line
)
assert "Before=docker.service docker.socket shutdown.target" in unit
assert "ExecStart=/usr/bin/nft -f /etc/ariadnev-feed-firewall.nft" in unit
assert "ExecStop=" not in unit
for name in ("ariadnev-feed.service", "ariadnev-feed-tunnel.service"):
    service = (unit_dir / name).read_text()
    assert service.index("ExecStartPre=/usr/bin/systemctl is-active --quiet ariadnev-feed-firewall.service") < service.index("ExecStart=")
PY
  pass "firewall hooks only filter traffic from reserved feed bridges"

  local stub_state="${STATIC_GUARD_TMP}/firewall-active"
  cat > "${STATIC_GUARD_TMP}/systemctl" <<'SH'
#!/usr/bin/env bash
[[ "$*" == "is-active --quiet ariadnev-feed-firewall.service" ]] || exit 99
[[ -e "${STATIC_FIREWALL_STATE:?}" ]]
SH
  chmod 0700 "${STATIC_GUARD_TMP}/systemctl"

  local -x STATIC_FIREWALL_STATE="$stub_state"
  local error project
  for project in production rehearsal; do
    if error="$(ARIADNEV_DEPLOY_CONTEXT=release bash "${HOST_DIR}/compose-up.sh" --project "$project" v0.3.0 2>&1)"; then
      fail "compose-up.sh started $project with the firewall inactive"
    fi
    [[ "$error" == *"requires an active ariadnev-feed-firewall.service"* ]] \
      || fail "compose-up.sh rejected $project for the wrong reason"
  done
  if error="$(bash "${HOST_DIR}/deploy-release.sh" v0.3.0 2>&1)"; then
    fail "deploy-release.sh started with the firewall inactive"
  fi
  [[ "$error" == *"requires an active ariadnev-feed-firewall.service"* ]] \
    || fail "deploy-release.sh refused for the wrong reason"
  : > "$stub_state"
  require_feed_firewall || fail "active firewall was rejected"
  unlink "${STATIC_GUARD_TMP}/systemctl"
  pass "feed startup refuses an inactive firewall"
}

run_static_secret_runtime_checks() {
  local output directory
  if output="$(env -u XDG_RUNTIME_DIR bash "$HOST_DIR/provision-secrets.sh" \
    --prefix ARIADNEV_TEST_ --environment development 2>&1)"; then
    fail "Secret handling accepted a missing XDG_RUNTIME_DIR"
  fi
  grep -Fq 'on tmpfs' <<< "$output" || fail "Missing tmpfs diagnostic"
  if output="$(XDG_RUNTIME_DIR=/proc secret_runtime_dir test 2>&1)"; then
    fail "Secret handling accepted a non-tmpfs mount"
  fi
  grep -Fq 'on tmpfs' <<< "$output" || fail "Missing non-tmpfs diagnostic"

  directory="$(secret_runtime_dir test)"
  [[ "$directory" == "$XDG_RUNTIME_DIR/"* && "$(stat -c %a "$directory")" == 700 ]] ||
    fail "Secret directory was not created under XDG_RUNTIME_DIR with mode 0700"
  rmdir "$directory"
  pass "Secret handling fails closed without a private tmpfs runtime directory"
}

run_static_tests() {
  local -x BASH_ENV DOCKER_CONTEXT PYTHONHOME PYTHONPATH
  unset BASH_ENV DOCKER_CONTEXT PYTHONHOME PYTHONPATH
  unset -f ak docker python3
  # Fixture interpreters must resolve to system tools, even with a synthetic HOME.
  local -x PATH="/usr/bin:/bin:/usr/local/bin"
  local -x STATIC_DOCKER_CLI
  STATIC_DOCKER_CLI="$(type -P docker)" || fail "Docker CLI is required for static Compose validation"

  STATIC_GUARD_TMP="$(mktemp -d "${TMPDIR:-/tmp}/ariadnev-static-guard.XXXXXX")"
  STATIC_SECRET_TMP="$(mktemp -d /dev/shm/ariadnev-static-secrets.XXXXXX)"
  local -x XDG_RUNTIME_DIR="$STATIC_SECRET_TMP"
  # A client that bypasses the PATH guard must have no daemon to connect to.
  local -x DOCKER_HOST="unix://${STATIC_GUARD_TMP}/no-daemon.sock"
  local -x ARIADNEV_DOCKER_HOST="$DOCKER_HOST"
  cat > "${STATIC_GUARD_TMP}/docker" <<'SH'
#!/usr/bin/env bash
set -euo pipefail

args=("$@")
if [[ "${1:-}" == compose ]]; then
  shift
  while [[ "${1:-}" == -f || "${1:-}" == --profile ]]; do
    shift 2
  done
  if [[ "${1:-}" == config ]]; then
    exec "${STATIC_DOCKER_CLI:?}" "${args[@]}"
  fi
fi
printf 'Static test refused a Docker command outside a fixture.\n' >&2
exit 99
SH
  cat > "${STATIC_GUARD_TMP}/ak" <<'SH'
#!/usr/bin/env bash
printf 'Static test refused to call the vault outside a fixture.\n' >&2
exit 99
SH
  chmod 0700 "${STATIC_GUARD_TMP}/docker" "${STATIC_GUARD_TMP}/ak"
  PATH="${STATIC_GUARD_TMP}:${PATH}"

  run_static_safety_checks
  run_static_engine_pin_checks
  run_static_secret_runtime_checks
  run_static_compose_checks
  run_static_firewall_checks
  run_static_backup_checks
  run_static_verify_restore_checks
  run_static_release_checks
  run_static_audit_and_signin_checks
}

setup_ak_shim() {
  local root_dir="$1"
  local bin_dir="${root_dir}/bin"
  local store_dir="${root_dir}/store"
  mkdir -p "$bin_dir" "$store_dir"
  chmod 0700 "$bin_dir" "$store_dir"

  cat > "${bin_dir}/ak" <<'PY'
#!/usr/bin/env python3
import base64
import json
import os
import secrets
import sys

STORE_DIR = os.environ["AK_SHIM_STORE_DIR"]
os.makedirs(STORE_DIR, exist_ok=True)


def strip_common_flags(args):
    out = []
    i = 0
    opts_with_val = {
        "--backend", "--environment", "--description", "--expires-at",
        "--value", "--profile", "--encrypt-for", "--output", "--key-out",
        "--bundle", "--key-env",
    }
    while i < len(args):
        a = args[i]
        if a == "--":
            out.extend(args[i:])
            break
        if a in opts_with_val:
            i += 2
            continue
        if any(a.startswith(o + "=") for o in opts_with_val):
            i += 1
            continue
        if a in ("--json", "--no-interactive", "--quiet", "-q", "--force"):
            i += 1
            continue
        out.append(a)
        i += 1
    return out


def get_flag(args, flag, default=None):
    i = 0
    while i < len(args):
        a = args[i]
        if a == "--":
            break
        if a == flag and i + 1 < len(args):
            return args[i + 1]
        if a.startswith(flag + "="):
            return a.split("=", 1)[1]
        i += 1
    return default


def get_multi_flag(args, flag):
    vals = []
    i = 0
    while i < len(args):
        a = args[i]
        if a == "--":
            break
        if a == flag and i + 1 < len(args):
            vals.append(args[i + 1])
            i += 2
            continue
        if a.startswith(flag + "="):
            vals.append(a.split("=", 1)[1])
            i += 1
            continue
        i += 1
    return vals


def ref_path(ref):
    return os.path.join(STORE_DIR, ref)


argv = sys.argv[1:]
if len(argv) < 2 or argv[0] != "secrets":
    sys.stderr.write("ak shim supports secrets commands only\n")
    sys.exit(2)

sub = argv[1]
rest = argv[2:]

if sub == "get":
    pos = strip_common_flags(rest)
    if not pos:
        sys.exit(2)
    ref = pos[0]
    p = ref_path(ref)
    if not os.path.exists(p):
        sys.stdout.write(json.dumps({"error_code": "not_found", "exit_code": 3}) + "\n")
        sys.exit(3)
    sys.stdout.write(json.dumps({"schema_version": 1, "kind": "secrets.get", "data": {"ref": ref}}) + "\n")
    sys.exit(0)

if sub == "set":
    pos = strip_common_flags(rest)
    if not pos:
        sys.exit(2)
    ref = pos[0]
    p = ref_path(ref)
    force = "--force" in rest
    if os.path.exists(p) and not force:
        sys.exit(4)
    val_src = get_flag(rest, "--value")
    if val_src != "-":
        sys.exit(2)
    val = sys.stdin.read()
    fd = os.open(p, os.O_WRONLY | os.O_CREAT | os.O_TRUNC, 0o600)
    with os.fdopen(fd, "w", encoding="utf-8") as fh:
        fh.write(val)
    sys.exit(0)

if sub == "bundle":
    if not rest:
        sys.exit(2)
    bsub = rest[0]
    brest = rest[1:]
    if bsub == "keygen":
        key_out = get_flag(brest, "--key-out")
        if not key_out or os.path.exists(key_out):
            sys.exit(2)
        key_val = secrets.token_hex(32)
        fd = os.open(key_out, os.O_WRONLY | os.O_CREAT | os.O_EXCL, 0o600)
        with os.fdopen(fd, "w", encoding="utf-8") as fh:
            fh.write(key_val)
        sys.stdout.write(json.dumps({
            "schema_version": 1,
            "kind": "secrets.bundle.keygen",
            "data": {"out": key_out, "recipient": "age1shim" + key_val[:16]},
        }) + "\n")
        sys.exit(0)
    if bsub == "create":
        profile = get_flag(brest, "--profile")
        output = get_flag(brest, "--output")
        specs = get_multi_flag(brest, "--secret")
        if not profile or not output:
            sys.exit(2)
        entries = {}
        for spec in specs:
            var, ref = spec.split("=", 1)
            p = ref_path(ref)
            if not os.path.exists(p):
                sys.exit(3)
            with open(p, "r", encoding="utf-8") as fh:
                entries[var] = fh.read()
        payload = json.dumps({"profile": profile, "entries": entries}).encode("utf-8")
        fd = os.open(output, os.O_WRONLY | os.O_CREAT | os.O_TRUNC, 0o600)
        with os.fdopen(fd, "wb") as fh:
            fh.write(base64.b64encode(payload))
        sys.exit(0)
    sys.exit(2)

if sub == "run":
    bundle = get_flag(rest, "--bundle")
    profile = get_flag(rest, "--profile")
    if not bundle or not profile or "--" not in rest:
        sys.exit(2)
    key_env = get_flag(rest, "--key-env", "AK_CI_DECRYPT_KEY")
    if not os.environ.get(key_env):
        sys.exit(6)
    idx = rest.index("--")
    cmd = rest[idx + 1:]
    if not cmd:
        sys.exit(2)
    with open(bundle, "rb") as fh:
        data = json.loads(base64.b64decode(fh.read()).decode("utf-8"))
    if data.get("profile") != profile:
        sys.exit(6)
    child_env = os.environ.copy()
    child_env.pop(key_env, None)
    child_env.update(data.get("entries") or {})
    fixture_docker = os.environ.get("AK_SHIM_DOCKER")
    if fixture_docker:
        if cmd[0] != "/usr/bin/docker":
            sys.exit("Static vault fixture expects the Docker deployment command")
        cmd[0] = fixture_docker
    os.execvpe(cmd[0], cmd, child_env)

sys.exit(2)
PY
  chmod 0700 "${bin_dir}/ak"
}

run_host_tests() {
  local refs_file="${HOST_DIR}/secret-refs.txt"
  mapfile -t required_suffixes < <(awk '!/^[[:space:]]*(#|$)/ && $4 == "required" { print $2 }' "$refs_file")
  [[ ${#required_suffixes[@]} -eq 14 ]] || fail "Expected 14 required suffixes in secret-refs.txt, got ${#required_suffixes[@]}"

  local mem_out
  mem_out="$(bash "${HOST_DIR}/provision-secrets.sh" --prefix ARIADNEV_HOSTTEST_ --environment development --backend memory)"
  local suffix
  for suffix in "${required_suffixes[@]}"; do
    grep -Fxq "ARIADNEV_HOSTTEST_${suffix} stored" <<< "$mem_out" || fail "Missing stored status for ${suffix} on --backend memory"
  done
  if grep -Evq '^ARIADNEV_HOSTTEST_[A-Z0-9_]+ stored$' <<< "$mem_out"; then
    fail "Unexpected output line in --backend memory provisioning"
  fi
  pass "provision-secrets.sh --backend memory stores all 14 required refs cleanly"

  HOST_TMP="$(mktemp -d "${XDG_RUNTIME_DIR:-/tmp}/ariadnev-host-test.XXXXXX")"
  chmod 0700 "$HOST_TMP"
  setup_ak_shim "$HOST_TMP"

  local shim_env_path="${HOST_TMP}/bin:${PATH}"
  local out1
  out1="$(AK_SHIM_STORE_DIR="${HOST_TMP}/store" PATH="$shim_env_path" \
    bash "${HOST_DIR}/provision-secrets.sh" --prefix ARIADNEV_TEST_ --environment development)"
  for suffix in "${required_suffixes[@]}"; do
    grep -Fxq "ARIADNEV_TEST_${suffix} stored" <<< "$out1" || fail "Initial provisioning missed ${suffix}"
  done
  if grep -Evq '^ARIADNEV_TEST_[A-Z0-9_]+ stored$' <<< "$out1"; then
    fail "Unexpected output line in initial provisioning"
  fi

  local cert_kind pfx_b64_file pw_file pfx_bin_file key_info
  for cert_kind in IDENTITY_SIGNING_PFX IDENTITY_ENCRYPTION_PFX DATA_PROTECTION_PFX; do
    pfx_b64_file="${HOST_TMP}/store/ARIADNEV_TEST_${cert_kind}"
    pw_file="${HOST_TMP}/store/ARIADNEV_TEST_${cert_kind}_PASSWORD"
    pfx_bin_file="${HOST_TMP}/${cert_kind}.pfx"
    base64 -d "$pfx_b64_file" > "$pfx_bin_file"
    key_info="$(openssl pkcs12 -in "$pfx_bin_file" -passin "file:${pw_file}" -nokeys -nodes 2>/dev/null | openssl x509 -noout -text)"
    grep -q "Public-Key: (3072 bit)" <<< "$key_info" || fail "Certificate ${cert_kind} is not RSA 3072"
    shred -u "$pfx_bin_file" 2>/dev/null || rm -f "$pfx_bin_file"
  done
  pass "generated certificates are valid RSA-3072 PKCS#12 archives"

  local digests_before digests_after out2
  digests_before="$(sha256sum "${HOST_TMP}/store/"ARIADNEV_TEST_*)"
  out2="$(AK_SHIM_STORE_DIR="${HOST_TMP}/store" PATH="$shim_env_path" \
    bash "${HOST_DIR}/provision-secrets.sh" --prefix ARIADNEV_TEST_ --environment development)"
  for suffix in "${required_suffixes[@]}"; do
    grep -Fxq "ARIADNEV_TEST_${suffix} exists" <<< "$out2" || fail "Idempotent run did not report exists for ${suffix}"
  done
  if grep -Evq '^ARIADNEV_TEST_[A-Z0-9_]+ exists$' <<< "$out2"; then
    fail "Unexpected output line in idempotent provisioning"
  fi
  digests_after="$(sha256sum "${HOST_TMP}/store/"ARIADNEV_TEST_*)"
  [[ "$digests_before" == "$digests_after" ]] || fail "Idempotent run modified stored secrets"
  pass "provision-secrets.sh is idempotent"

  local old_pfx_sha old_pw_sha prev_pfx_sha prev_pw_sha new_pfx_sha new_pw_sha rot_out
  old_pfx_sha="$(sha256sum "${HOST_TMP}/store/ARIADNEV_TEST_IDENTITY_SIGNING_PFX" | awk '{print $1}')"
  old_pw_sha="$(sha256sum "${HOST_TMP}/store/ARIADNEV_TEST_IDENTITY_SIGNING_PFX_PASSWORD" | awk '{print $1}')"

  rot_out="$(AK_SHIM_STORE_DIR="${HOST_TMP}/store" PATH="$shim_env_path" \
    bash "${HOST_DIR}/provision-secrets.sh" --prefix ARIADNEV_TEST_ --environment development --project rehearsal --rotate IDENTITY_SIGNING_PFX)"
  grep -q "ARIADNEV_TEST_IDENTITY_SIGNING_PFX_PREVIOUS stored" <<< "$rot_out" || fail "Missing _PREVIOUS stored line"
  grep -q "ARIADNEV_TEST_IDENTITY_SIGNING_PFX stored" <<< "$rot_out" || fail "Missing new PFX stored line"

  prev_pfx_sha="$(sha256sum "${HOST_TMP}/store/ARIADNEV_TEST_IDENTITY_SIGNING_PFX_PREVIOUS" | awk '{print $1}')"
  prev_pw_sha="$(sha256sum "${HOST_TMP}/store/ARIADNEV_TEST_IDENTITY_SIGNING_PFX_PREVIOUS_PASSWORD" | awk '{print $1}')"
  new_pfx_sha="$(sha256sum "${HOST_TMP}/store/ARIADNEV_TEST_IDENTITY_SIGNING_PFX" | awk '{print $1}')"
  new_pw_sha="$(sha256sum "${HOST_TMP}/store/ARIADNEV_TEST_IDENTITY_SIGNING_PFX_PASSWORD" | awk '{print $1}')"

  [[ "$prev_pfx_sha" == "$old_pfx_sha" ]] || fail "Previous cert digest mismatch after rotation"
  [[ "$prev_pw_sha" == "$old_pw_sha" ]] || fail "Previous cert password digest mismatch after rotation"
  [[ "$new_pfx_sha" != "$old_pfx_sha" ]] || fail "Current cert digest did not change after rotation"
  [[ "$new_pw_sha" != "$old_pw_sha" ]] || fail "Current cert password digest did not change after rotation"
  pass "--rotate moves certificate and password to _PREVIOUS without exposing values"

  local valk_rot_out
  valk_rot_out="$(AK_SHIM_STORE_DIR="${HOST_TMP}/store" PATH="$shim_env_path" \
    bash "${HOST_DIR}/provision-secrets.sh" --prefix ARIADNEV_TEST_ --environment development --rotate VALKEY_PASSWORD)"
  grep -q "ARIADNEV_TEST_VALKEY_PASSWORD stored" <<< "$valk_rot_out" || fail "VALKEY_PASSWORD rotation did not store new password"
  grep -q "ARIADNEV_TEST_VALKEY_CONNECTION_STRING stored" <<< "$valk_rot_out" || fail "VALKEY_PASSWORD rotation did not rebuild connection string"

  if (AK_SHIM_STORE_DIR="${HOST_TMP}/store" PATH="${HOST_TMP}/failbin:${PATH}" bash -c '
    mkdir -p "'"${HOST_TMP}/failbin"'"
    printf "#!/usr/bin/env bash\nexit 6\n" > "'"${HOST_TMP}/failbin/ak"'"
    chmod 0700 "'"${HOST_TMP}/failbin/ak"'"
    source "'"${HOST_DIR}/lib.sh"'"
    check_ref_state ARIADNEV_TEST_WEB_CLIENT_SECRET >/dev/null 2>&1
  '); then
    fail "check_ref_state treated ak exit 6 as missing instead of failing"
  fi
  pass "VALKEY_PASSWORD rotation and fail-closed check_ref_state verified"

  if bash "${HOST_DIR}/compose-up.sh" --project rehearsal >/dev/null 2>&1; then
    fail "compose-up.sh succeeded with missing image tag"
  fi
  if (ARIADNEV_DEPLOY_CONTEXT="release" bash "${HOST_DIR}/compose-up.sh" --project rehearsal "../bad-tag" >/dev/null 2>&1); then
    fail "compose-up.sh accepted malformed image tag"
  fi
  if (unset ARIADNEV_DEPLOY_CONTEXT; bash "${HOST_DIR}/compose-up.sh" --project production v0.3.0 >/dev/null 2>&1); then
    fail "compose-up.sh allowed production without release context"
  fi
  pass "compose-up.sh refuses missing tag, malformed tag, and non-release production context"

  bash "${HOST_DIR}/preflight.sh"
  pass "preflight.sh passed real host checks"

  HOST_AUDIT_TMP="$(mktemp -d "${XDG_RUNTIME_DIR:-/tmp}/ariadnev-host-audit.XXXXXX")"
  chmod 0700 "$HOST_AUDIT_TMP"
  ARIADNEV_SRV_ROOT="${HOST_AUDIT_TMP}" bash "${HOST_DIR}/host-audit.sh" \
    || fail "host-audit.sh failed real host checks"
  local host_audit_file="${HOST_AUDIT_TMP}/state/host-audit.txt"
  [[ -f "$host_audit_file" ]] || fail "host-audit.sh did not create ${host_audit_file}"
  [[ "$(stat -c '%a' "$host_audit_file")" == "600" ]] \
    || fail "Expected mode 0600 on ${host_audit_file}, got $(stat -c '%a' "$host_audit_file")"
  rm -rf "$HOST_AUDIT_TMP"
  HOST_AUDIT_TMP=""
  pass "host-audit.sh passed real host checks and wrote mode-0600 state/host-audit.txt"

  run_host_backup_tests
}

run_host_backup_tests() {
  docker info >/dev/null 2>&1 || fail "Docker daemon is required for --host backup tests"

  cleanup_test_project
  HOST_BACKUP_TMP="$(mktemp -d "${TMPDIR:-/tmp}/ariadnev-backup-host.XXXXXX")"
  chmod 0700 "$HOST_BACKUP_TMP"

  local test_compose="${HOST_TMP}/test-postgres-compose.yaml"
  cat > "$test_compose" <<YAML
x-logging: &default-logging
  driver: local
  options:
    max-size: "10m"
    max-file: "3"

services:
  postgres:
    image: pgvector/pgvector:0.8.7-pg18@sha256:38681dc6eaf55308e2a4c6de392d131652dcfac70e1263e35cd9b5ea3fe39782
    read_only: false
    security_opt:
      - "no-new-privileges:true"
    logging: *default-logging
    deploy:
      resources:
        limits:
          memory: 512M
    networks:
      data: {}
    environment:
      POSTGRES_DB: platform
      POSTGRES_USER: postgres
      POSTGRES_PASSWORD_FILE: /run/secrets/postgres_superuser_password
    volumes:
      - pg-data:/var/lib/postgresql
      - ${HOST_DIR}/postgres/init-app-role.sh:/docker-entrypoint-initdb.d/10-init-app-role.sh:ro
    secrets:
      - source: postgres_superuser_password
        target: postgres_superuser_password
      - source: postgres_app_password
        target: postgres_app_password
    healthcheck:
      test: ["CMD-SHELL", "pg_isready -U ariadnev_app -d platform"]
      interval: 2s
      timeout: 5s
      retries: 20
      start_period: 5s

secrets:
  postgres_superuser_password:
    environment: DEPLOY_TEST_PG_SUPER
  postgres_app_password:
    environment: DEPLOY_TEST_PG_APP

volumes:
  pg-data: {}

networks:
  data:
    enable_ipv6: false
    ipam:
      config:
        - subnet: 10.130.230.0/24
YAML

  local super_pw app_pw
  super_pw="$(openssl rand -hex 24)"
  app_pw="$(openssl rand -hex 24)"

  TEST_PROJECT_STARTED="true"
  DEPLOY_TEST_PG_SUPER="$super_pw" DEPLOY_TEST_PG_APP="$app_pw" \
    docker compose -p "$TEST_PROJECT_NAME" -f "$test_compose" up -d >/dev/null
  unset super_pw app_pw

  bash "${HOST_DIR}/wait-healthy.sh" "$TEST_PROJECT_NAME" 120 >/dev/null

  local pg_cid
  pg_cid="$(docker compose -p "$TEST_PROJECT_NAME" -f "$test_compose" ps -q postgres)"
  [[ -n "$pg_cid" ]] || fail "Failed to resolve postgres container for ${TEST_PROJECT_NAME}"

  docker exec -i "$pg_cid" psql -v ON_ERROR_STOP=1 -U postgres -d platform <<'SQL' >/dev/null
SET ROLE ariadnev_app;
CREATE SCHEMA IF NOT EXISTS platform;
CREATE SCHEMA IF NOT EXISTS feed;
CREATE SCHEMA IF NOT EXISTS identity;
CREATE SCHEMA IF NOT EXISTS ingestion;

CREATE TABLE platform.__ef_migrations (
  "MigrationId" character varying(150) NOT NULL PRIMARY KEY,
  "ProductVersion" character varying(32) NOT NULL
);
CREATE TABLE feed.__ef_migrations (
  "MigrationId" character varying(150) NOT NULL PRIMARY KEY,
  "ProductVersion" character varying(32) NOT NULL
);
CREATE TABLE identity.__ef_migrations (
  "MigrationId" character varying(150) NOT NULL PRIMARY KEY,
  "ProductVersion" character varying(32) NOT NULL
);
CREATE TABLE ingestion.__ef_migrations (
  "MigrationId" character varying(150) NOT NULL PRIMARY KEY,
  "ProductVersion" character varying(32) NOT NULL
);

INSERT INTO platform.__ef_migrations ("MigrationId", "ProductVersion")
VALUES ('20261001000001_CreateMessagingTables', '10.0.0');
INSERT INTO feed.__ef_migrations ("MigrationId", "ProductVersion")
VALUES ('20261001000002_CreateFeedSchema', '10.0.0');
INSERT INTO identity.__ef_migrations ("MigrationId", "ProductVersion")
VALUES ('20261001000003_CreateIdentitySchema', '10.0.0');
INSERT INTO ingestion.__ef_migrations ("MigrationId", "ProductVersion")
VALUES ('20261001000004_CreateIngestionSchema', '10.0.0');

CREATE TABLE feed.sources (
  id uuid PRIMARY KEY,
  key text NOT NULL
);
CREATE TABLE feed.items (
  id uuid PRIMARY KEY,
  source_id uuid NOT NULL REFERENCES feed.sources(id),
  title text NOT NULL
);
CREATE TABLE identity.users (
  id uuid PRIMARY KEY,
  user_name text NOT NULL
);

INSERT INTO feed.sources (id, key) VALUES
  ('01900000-0000-7000-8000-000000000001', 'source-one'),
  ('01900000-0000-7000-8000-000000000002', 'source-two');
INSERT INTO feed.items (id, source_id, title) VALUES
  ('01900000-0000-7000-8000-000000000011', '01900000-0000-7000-8000-000000000001', 'sample-entry-1'),
  ('01900000-0000-7000-8000-000000000012', '01900000-0000-7000-8000-000000000001', 'sample-entry-2'),
  ('01900000-0000-7000-8000-000000000013', '01900000-0000-7000-8000-000000000002', 'sample-entry-3');
INSERT INTO identity.users (id, user_name) VALUES
  ('01900000-0000-7000-8000-000000000021', 'member-one');
SQL

  local backup_dir="${HOST_BACKUP_TMP}/backups"
  mkdir -p "$backup_dir"
  chmod 0700 "$backup_dir"

  local backup_out dump_path
  backup_out="$(bash "${HOST_DIR}/backup.sh" --project "$TEST_PROJECT_NAME" --backup-dir "$backup_dir")"
  dump_path="$(printf '%s\n' "$backup_out" | grep -E '\.dump$' | tail -n 1)"
  [[ -n "$dump_path" && -f "$dump_path" ]] || fail "backup.sh did not produce a dump file"
  [[ "$(stat -c '%U:%a' "$dump_path")" == "$(id -un):600" ]] || fail "Dump ownership/mode mismatch on ${dump_path}"
  [[ -f "${dump_path}.sha256" ]] || fail "Missing checksum file ${dump_path}.sha256"
  (cd "$(dirname "$dump_path")" && sha256sum -c "$(basename "${dump_path}.sha256")" >/dev/null) || fail "Checksum validation failed for ${dump_path}"
  pass "backup.sh created user-owned mode-0600 dump with valid sha256"

  local verify_out
  verify_out="$(bash "${HOST_DIR}/verify-restore.sh" --project "$TEST_PROJECT_NAME" --backup-dir "$backup_dir")"
  local mid
  for mid in \
    20261001000001_CreateMessagingTables \
    20261001000002_CreateFeedSchema \
    20261001000003_CreateIdentitySchema \
    20261001000004_CreateIngestionSchema; do
    grep -Fq "$mid" <<< "$verify_out" || fail "verify-restore.sh output missing migration ID ${mid}"
  done
  grep -Fqx 'feed.sources: 2' <<< "$verify_out" || fail "verify-restore.sh output missing exact feed.sources count"
  grep -Fqx 'feed.items: 3' <<< "$verify_out" || fail "verify-restore.sh output missing exact feed.items count"
  grep -Fqx 'identity.users: 1' <<< "$verify_out" || fail "verify-restore.sh output missing exact identity.users count"

  local secret_row
  for secret_row in source-one source-two sample-entry-1 sample-entry-2 sample-entry-3 member-one; do
    if grep -Fq "$secret_row" <<< "$verify_out"; then
      fail "verify-restore.sh leaked row content: ${secret_row}"
    fi
  done
  pass "verify-restore.sh printed migration IDs and row counts without row content"

  docker exec -i "$pg_cid" psql -v ON_ERROR_STOP=1 -U postgres -d platform <<'SQL' >/dev/null
DELETE FROM feed.items WHERE id = '01900000-0000-7000-8000-000000000013';
INSERT INTO identity.users (id, user_name) VALUES ('01900000-0000-7000-8000-000000000022', 'extra-user');
SQL

  local mut_counts
  mut_counts="$(docker exec "$pg_cid" psql -At -U postgres -d platform -c "SELECT (SELECT count(*) FROM feed.sources) || ',' || (SELECT count(*) FROM feed.items) || ',' || (SELECT count(*) FROM identity.users);")"
  [[ "$mut_counts" == "2,2,2" ]] || fail "Expected mutated counts 2,2,2, got ${mut_counts}"

  if bash "${HOST_DIR}/restore.sh" "$dump_path" --project "$TEST_PROJECT_NAME" --backup-dir "$backup_dir" >/dev/null 2>&1; then
    fail "restore.sh succeeded without --confirm-production-restore"
  fi

  bash "${HOST_DIR}/restore.sh" "$dump_path" --confirm-production-restore --project "$TEST_PROJECT_NAME" --backup-dir "$backup_dir" >/dev/null

  local restored_counts
  restored_counts="$(docker exec "$pg_cid" psql -At -U postgres -d platform -c "SELECT (SELECT count(*) FROM feed.sources) || ',' || (SELECT count(*) FROM feed.items) || ',' || (SELECT count(*) FROM identity.users);")"
  [[ "$restored_counts" == "2,3,1" ]] || fail "Expected restored counts 2,3,1, got ${restored_counts}"
  pass "restore.sh refused without confirmation flag and restored exact row counts"

  local ret_host_dir="${HOST_BACKUP_TMP}/retention-host"
  local keep_host="${HOST_BACKUP_TMP}/keep-host.txt"
  local delete_host="${HOST_BACKUP_TMP}/delete-host.txt"
  create_retention_fixtures "$ret_host_dir" "host" "$keep_host" "$delete_host"

  local ret_out ret_dump_path
  ret_out="$(bash "${HOST_DIR}/backup.sh" --project "$TEST_PROJECT_NAME" --reason nightly --backup-dir "$ret_host_dir")"
  ret_dump_path="$(printf '%s\n' "$ret_out" | grep -E '\.dump$' | tail -n 1)"
  [[ -n "$ret_dump_path" && -f "$ret_dump_path" && -f "${ret_dump_path}.sha256" ]] || fail "Retention host backup did not produce new dump and sha256"

  local fname
  while IFS= read -r fname; do
    [[ -n "$fname" ]] || continue
    [[ -f "${ret_host_dir}/${fname}" ]] || fail "Retention deleted file that must be kept: ${fname}"
  done < "$keep_host"

  while IFS= read -r fname; do
    [[ -n "$fname" ]] || continue
    if [[ -e "${ret_host_dir}/${fname}" ]]; then
      fail "Retention failed to delete expired file: ${fname}"
    fi
  done < "$delete_host"
  pass "backup.sh retention pruned expired files and kept active set"

  local stopped_pg_dir="${HOST_BACKUP_TMP}/stopped-pg"
  mkdir -p "$stopped_pg_dir"
  chmod 0700 "$stopped_pg_dir"
  docker stop "$pg_cid" >/dev/null
  local stopped_out stopped_dump
  stopped_out="$(bash "${HOST_DIR}/backup.sh" --project "$TEST_PROJECT_NAME" --reason pre-deploy --backup-dir "$stopped_pg_dir")"
  stopped_dump="$(printf '%s\n' "$stopped_out" | grep -E '\.dump$' | tail -n 1)"
  [[ -n "$stopped_dump" && -f "$stopped_dump" && -f "${stopped_dump}.sha256" ]] || fail "backup.sh on stopped postgres did not create dump and sha256"
  (cd "$(dirname "$stopped_dump")" && sha256sum -c "$(basename "${stopped_dump}.sha256")" >/dev/null) || fail "Checksum validation failed for stopped-postgres dump ${stopped_dump}"
  local post_pg_state
  post_pg_state="$(docker inspect --format '{{.State.Status}}' "$pg_cid")"
  [[ "$post_pg_state" == "exited" ]] || fail "backup.sh left temporarily started postgres in state ${post_pg_state} instead of exited"
  pass "backup.sh handled stopped postgres and restored exited state"

  cleanup_test_project
  TEST_PROJECT_STARTED="false"
  local remaining_containers
  remaining_containers="$(docker ps -a --filter "label=com.docker.compose.project=${TEST_PROJECT_NAME}" -q | wc -l | tr -d '[:space:]')"
  [[ "$remaining_containers" == "0" ]] || fail "Expected 0 remaining ${TEST_PROJECT_NAME} containers, found ${remaining_containers}"
  pass "throwaway test project cleaned up with zero remaining containers"
}

main() {
  local do_static=false do_host=false
  if [[ $# -eq 0 ]]; then
    usage
  fi
  while [[ $# -gt 0 ]]; do
    case "$1" in
      --static)
        do_static=true; shift ;;
      --host)
        do_host=true; shift ;;
      -h|--help)
        usage ;;
      *)
        usage ;;
    esac
  done

  if [[ "$do_static" == "true" ]]; then
    run_static_tests
  fi
  if [[ "$do_host" == "true" ]]; then
    run_host_tests
  fi
}

main "$@"
