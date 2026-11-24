#!/usr/bin/env bash
set -euo pipefail
umask 077

TESTS_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd -P)"
HP_DIR="$(cd "${TESTS_DIR}/.." && pwd -P)"
# shellcheck source=deploy/hp/lib.sh
source "${HP_DIR}/lib.sh"

HOST_TMP=""
cleanup() {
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
  local base_compose="${HP_DIR}/compose.yaml"
  local prod_compose="${HP_DIR}/projects/production.yaml"
  local reh_compose="${HP_DIR}/projects/rehearsal.yaml"
  local refs_file="${HP_DIR}/secret-refs.txt"

  [[ -f "$base_compose" ]] || fail "Missing ${base_compose}"
  [[ -f "$prod_compose" ]] || fail "Missing ${prod_compose}"
  [[ -f "$reh_compose" ]] || fail "Missing ${reh_compose}"
  [[ -f "$refs_file" ]] || fail "Missing ${refs_file}"

  python3 - "$HP_DIR" "$refs_file" <<'PY'
import ipaddress
import json
import os
import re
import subprocess
import sys
import yaml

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

with open(base_compose, "r", encoding="utf-8") as fh:
    base_data = yaml.safe_load(fh) or {}

for sec_name, sec_def in (base_data.get("secrets") or {}).items():
    if not isinstance(sec_def, dict) or "environment" not in sec_def:
        raise AssertionError(f"Top-level secret {sec_name} must use environment source")
    env_name = sec_def["environment"]
    if env_name not in ref_vars:
        raise AssertionError(f"Secret {sec_name} uses {env_name}, which is absent from secret-refs.txt")

allowed_subnet_pool = ipaddress.IPv4Network("172.30.224.0/19")
digest_re = re.compile(r"@sha256:[0-9a-f]{64}$")

expected_grafana_port = {
    "production": 13000,
    "rehearsal": 13100,
}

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

    services = cfg.get("services") or {}
    if not services:
        raise AssertionError(f"No services resolved for {proj}")

    for svc_name, svc in services.items():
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
        if net_def.get("enable_ipv6") is True:
            raise AssertionError(f"[{proj}] Network {net_name} must disable IPv6")
        ipam_cfgs = (net_def.get("ipam") or {}).get("config") or []
        if not ipam_cfgs:
            raise AssertionError(f"[{proj}] Network {net_name} missing IPAM subnet")
        for ipam in ipam_cfgs:
            subnet = ipaddress.ip_network(ipam["subnet"], strict=True)
            if not isinstance(subnet, ipaddress.IPv4Network) or not subnet.subnet_of(allowed_subnet_pool):
                raise AssertionError(f"[{proj}] Network {net_name} subnet {subnet} outside {allowed_subnet_pool}")

    cf_ip = (((services.get("cloudflared") or {}).get("networks") or {}).get("edge") or {}).get("ipv4_address")
    if not cf_ip:
        raise AssertionError(f"[{proj}] cloudflared missing fixed edge ipv4_address")
    api_env = (services.get("api") or {}).get("environment") or {}
    trusted_proxy = api_env.get("Hosting__TrustedProxyNetworks__0")
    if trusted_proxy != f"{cf_ip}/32":
        raise AssertionError(f"[{proj}] TrustedProxyNetworks__0={trusted_proxy!r} != {cf_ip}/32")

print("Static compose validation passed for production and rehearsal.")
PY
  pass "compose config, digests, ports, memory/logs, subnets, trusted proxy"

  local opt_tmp opt_override
  opt_tmp="$(mktemp -d "${XDG_RUNTIME_DIR:-/tmp}/ariadnev-opt-test.XXXXXX")"
  opt_override="${opt_tmp}/optional-secrets.yaml"
  mapfile -t optional_vars < <(awk '!/^[[:space:]]*(#|$)/ && $4 == "optional" { print $1 }' "$refs_file")
  bash "${HP_DIR}/compose-up.sh" --internal-emit-optional-override "$opt_override" "${optional_vars[@]}"
  python3 - "$HP_DIR" "$refs_file" "$opt_override" <<'PY'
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

  if (unset ARIADNEV_DEPLOY_CONTEXT; bash "${HP_DIR}/compose-up.sh" --project production v0.3.0 >/dev/null 2>&1); then
    fail "compose-up.sh allowed production without release context"
  fi
  pass "lib.sh safety refusals and release context guard"

  local w_d p_vr p_vp p_sp pattern
  w_d="d""own"
  p_vr="volume[[:space:]]+rm"
  p_vp="volume[[:space:]]+prune"
  p_sp="system[[:space:]]+prune"
  pattern="(^|[^a-zA-Z0-9_])${w_d}([^a-zA-Z0-9_]|$)|${p_vr}|${p_vp}|${p_sp}"

  local script_file
  while IFS= read -r script_file; do
    if [[ "$(basename "$script_file")" == "rehearsal-teardown.sh" ]]; then
      continue
    fi
    if grep -En "$pattern" "$script_file" >/dev/null 2>&1; then
      fail "Banned teardown or prune token found in ${script_file}"
    fi
  done < <(find "$HP_DIR" -type f -name '*.sh' | sort)
  pass "no teardown or prune commands outside rehearsal-teardown.sh"
}

run_static_tests() {
  run_static_safety_checks
  run_static_compose_checks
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
    os.execvpe(cmd[0], cmd, child_env)

sys.exit(2)
PY
  chmod 0700 "${bin_dir}/ak"
}

run_host_tests() {
  local refs_file="${HP_DIR}/secret-refs.txt"
  mapfile -t required_suffixes < <(awk '!/^[[:space:]]*(#|$)/ && $4 == "required" { print $2 }' "$refs_file")
  [[ ${#required_suffixes[@]} -eq 14 ]] || fail "Expected 14 required suffixes in secret-refs.txt, got ${#required_suffixes[@]}"

  local mem_out
  mem_out="$(bash "${HP_DIR}/provision-secrets.sh" --prefix ARIADNEV_HOSTTEST_ --environment development --backend memory)"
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
    bash "${HP_DIR}/provision-secrets.sh" --prefix ARIADNEV_TEST_ --environment development)"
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
    bash "${HP_DIR}/provision-secrets.sh" --prefix ARIADNEV_TEST_ --environment development)"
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
    bash "${HP_DIR}/provision-secrets.sh" --prefix ARIADNEV_TEST_ --environment development --project rehearsal --rotate IDENTITY_SIGNING_PFX)"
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
    bash "${HP_DIR}/provision-secrets.sh" --prefix ARIADNEV_TEST_ --environment development --rotate VALKEY_PASSWORD)"
  grep -q "ARIADNEV_TEST_VALKEY_PASSWORD stored" <<< "$valk_rot_out" || fail "VALKEY_PASSWORD rotation did not store new password"
  grep -q "ARIADNEV_TEST_VALKEY_CONNECTION_STRING stored" <<< "$valk_rot_out" || fail "VALKEY_PASSWORD rotation did not rebuild connection string"

  if (AK_SHIM_STORE_DIR="${HOST_TMP}/store" PATH="${HOST_TMP}/failbin:${PATH}" bash -c '
    mkdir -p "'"${HOST_TMP}/failbin"'"
    printf "#!/usr/bin/env bash\nexit 6\n" > "'"${HOST_TMP}/failbin/ak"'"
    chmod 0700 "'"${HOST_TMP}/failbin/ak"'"
    source "'"${HP_DIR}/lib.sh"'"
    check_ref_state ARIADNEV_TEST_WEB_CLIENT_SECRET >/dev/null 2>&1
  '); then
    fail "check_ref_state treated ak exit 6 as missing instead of failing"
  fi
  pass "VALKEY_PASSWORD rotation and fail-closed check_ref_state verified"

  if bash "${HP_DIR}/compose-up.sh" --project rehearsal >/dev/null 2>&1; then
    fail "compose-up.sh succeeded with missing image tag"
  fi
  if (ARIADNEV_DEPLOY_CONTEXT="release" bash "${HP_DIR}/compose-up.sh" --project rehearsal "../bad-tag" >/dev/null 2>&1); then
    fail "compose-up.sh accepted malformed image tag"
  fi
  if (unset ARIADNEV_DEPLOY_CONTEXT; bash "${HP_DIR}/compose-up.sh" --project production v0.3.0 >/dev/null 2>&1); then
    fail "compose-up.sh allowed production without release context"
  fi
  pass "compose-up.sh refuses missing tag, malformed tag, and non-release production context"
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
