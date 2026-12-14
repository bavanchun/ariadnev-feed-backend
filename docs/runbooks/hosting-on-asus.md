# Hosting the backend on ASUS

[Tiếng Việt](../vi/runbooks/hosting-on-asus.md)

This runbook describes the host layout, safety rules, secret management, and manual lifecycle commands for running the AriadnevFeed backend on the ASUS host with Docker Compose behind a Cloudflare Tunnel.

## Layout on ASUS

Runtime directories live under `~/srv/ariadnev-feed/` (mode `0700`):

- `~/srv/ariadnev-feed/source` — clean repository checkout used to check out reviewed release tags and build container images locally.
- `~/srv/ariadnev-feed/releases/<tag>` — per-tag release snapshots.
- `~/srv/ariadnev-feed/current` — active release directory referenced by host scripts and systemd user units.
- `~/srv/ariadnev-feed/backups` — verified PostgreSQL custom-format dumps (`pg_dump -Fc`, mode `0600`, user-owned).
- `~/srv/ariadnev-feed/state` — persistent host state markers, including `state/public-enabled` which gates public tunnel exposure.

Compose definitions live inside the backend repository under `deploy/host/`:

- `deploy/host/compose.yaml` — shared service definitions with no embedded project name (`-p` is always passed explicitly).
- `deploy/host/projects/production.yaml` and `deploy/host/projects/rehearsal.yaml` — per-project overrides for fixed subnets, static `edge` IPv4 addresses, trusted proxy CIDR, and loopback Grafana binding.
- `deploy/host/compose.release.yaml` and the optional-secret override (both git-ignored) — generated per run by `deploy/host/compose-up.sh` to pin `ariadnev-feed-api:<tag>` and `ariadnev-feed-ingestion:<tag>` and drop mappings for optional secrets that are not provisioned.

Fixed Compose project names and IPv4 networks (all allocated inside `10.130.224.0/19`, IPv6 disabled):

| Setting | Production (`ariadnev-feed`) | Rehearsal (`ariadnev-feed-rehearsal`) | Purpose |
|---|---|---|---|
| Compose project | `ariadnev-feed` | `ariadnev-feed-rehearsal` | Isolated containers, volumes, and networks |
| `edge` network | `10.130.250.0/24` | `10.130.240.0/24` | Bridge for `cloudflared` (`.10`) and `api` (`.20`) |
| `data` network | `10.130.251.0/24` | `10.130.241.0/24` | `internal: true` (no Internet egress): `api`, `ingestion`, `migrate`, `postgres`, `rabbitmq`, `valkey`, `otel-lgtm` |
| `egress` network | `10.130.252.0/24` | `10.130.242.0/24` | Bridge for `ingestion` outbound feed fetching |
| `ops` network | `10.130.253.0/24` | `10.130.243.0/24` | Bridge for `otel-lgtm` |
| Grafana port | `127.0.0.1:13000` | `127.0.0.1:13100` | Loopback-only observability UI (no other published ports) |
| Trusted proxy | `10.130.250.10/32` | `10.130.240.10/32` | `Hosting__TrustedProxyNetworks__0` (`cloudflared` only) |

Traffic enters through the outbound Cloudflare Tunnel on `cloudflared` (`.10`) and reaches `api` (`.20:8080`) on the shared `edge` bridge. Grafana is published on host loopback. The host firewall and router need no new inbound ports.

## ASUS feed firewall

- The kernel snapshot showed Docker's `DOCKER-USER` and `DOCKER-FORWARD` before `ts-forward` and the UFW jumps in `FORWARD`. In `INPUT`, `ts-input` runs before the UFW jumps. Both filter hooks use priority 0. `deploy/host/firewall.nft` runs its own `inet ariadnev_feed` hooks at priority -10, after destination NAT and ahead of those filters.
- The Compose overrides reserve four named bridges per project. The policy matches each ingress bridge with its IPv4 subnet. It drops routed or host-bound IPv6 and invalid IPv4 source pairs on those bridges. Same-bridge IPv4 service traffic can pass. Forwarding to private, reserved or DNAT destinations is denied. Public TCP 443 uses the ASUS uplinks `wlp4s0` and `enp2s0`; TCP and UDP 7844 also require the connector's fixed source address. The host input exceptions cover DNS on `172.17.0.1:53` and established Grafana replies from the ops bridge. Traffic arriving elsewhere continues to the host's normal filters.
- The API, ingestion and connector keep Docker's service-name resolver and point its external lookups at `172.17.0.1`. Feed DNS uses UDP 53 only, as do the other containers on this host. The existing UFW rule already permits this traffic. Verify UDP DNS in rehearsal before production. Recheck the resolver, uplink, bridge names and subnets if the host network changes.
- After approval, with both feed projects quiesced, run `sudo bash deploy/host/install-firewall.sh` from the reviewed checkout. The script checks the rule file, installs the root-owned `/etc/ariadnev-feed-firewall.nft` and `ariadnev-feed-firewall.service`, then starts and enables that firewall unit. Check `sudo nft list table inet ariadnev_feed` before starting either project. The firewall unit is ordered before Docker when they start together. Feed startup checks the system firewall unit from the user units and host scripts. If the firewall unit fails at boot, Docker can still restart feed containers before isolation is in place, and `host-audit.sh` flags the inactive unit in its summary and exits with an error. Verify recovery during the reboot rehearsal.
- To roll back, keep the tunnel private, quiesce both projects and prevent feed automation from restarting them. Run `sudo bash deploy/host/rollback-firewall.sh`. It refuses while either project has running containers, then disables its unit and removes only the feed table and its two installed files. Repeat the Capstone and CI baseline checks after rollback.

The first ASUS deployment uses empty PostgreSQL and a reviewed tag that contains `deploy/host/`. Deploy or roll back only to an ASUS release with the firewall startup guard. Obtain separate approvals for provisioning the ASUS `ak` vault, starting production, enabling the tunnel and installing user units.

## Safety rules

- **Use only the native Docker engine**: the machine also runs a second engine that the ambient Docker context and buildx builder select. `deploy/host/lib.sh` and the user units that run Docker pin `DOCKER_CONTEXT=default` and the native socket `unix:///var/run/docker.sock`; the scripts also pin `BUILDX_BUILDER=default`. Preflight refuses any data root other than `/var/lib/docker`. Before a manual `docker` command for the feed, set `DOCKER_CONTEXT=default DOCKER_HOST=unix:///var/run/docker.sock BUILDX_BUILDER=default` for that command. Do not change the global Docker context.
- **Reserve `ariadnev-feed` for production release automation**: only `deploy-release.sh`, `rollback.sh`, `tunnel-on.sh`, `tunnel-off.sh`, and the production systemd user units (`ariadnev-feed.service`, `ariadnev-feed-tunnel.service`) may pass project name `ariadnev-feed`. Tests, rehearsals, and diagnostic runs must always use a distinct project name such as `ariadnev-feed-rehearsal` or `ariadnev-feed-test`.
- **Never tear down or prune production**: never run `docker compose down`, `docker volume rm`, `docker volume prune`, `docker system prune`, or `docker image prune -a` against `ariadnev-feed`. No script under `deploy/host/` executes `down`, volume deletion, or prune commands on production.
- **Keep `deploy/host/lib.sh` teardown and context guards intact**:
  - `refuse_production_teardown <project>` exits non-zero whenever `<project>` equals `ariadnev-feed`. `deploy/host/rehearsal-teardown.sh` calls it before tearing down `ariadnev-feed-rehearsal`.
  - `require_release_context` refuses to start production unless `ARIADNEV_DEPLOY_CONTEXT=release` is set by the release or tunnel scripts.
- **Dump and verify before every migration**: whenever the PostgreSQL volume exists, create a custom-format dump (`pg_dump -Fc`) and verify it (`pg_restore --list`) in the same run before running `--ops migrate`. Refuse migrations without a verified dump, and use expand-then-contract compatible migrations so rollbacks stay safe.
- **Gate public exposure with `state/public-enabled`**: `~/srv/ariadnev-feed/state/public-enabled` is created only by `tunnel-on.sh` and removed only by `tunnel-off.sh`. Production runs enable `--profile public` only when this marker exists, and deploys/rollbacks preserve it. Because `docker compose start` without `-f` starts all existing containers regardless of profile, disabling the tunnel must stop the `cloudflared` container while private startup targets only the private services explicitly.
- **No AppHost or image builds during release/deploy**: never run the Aspire AppHost or build container images while a release gate or deploy is in progress, protecting host memory headroom.

## Secrets

### Secret references and delivery

`deploy/host/secret-refs.txt` is the single list mapping each Compose variable (`DEPLOY_<suffix>`), vault reference suffix, target services, and `required` or `optional` status. Vault reference names are formed as `<prefix><suffix>`:

- **Production**: prefix `ARIADNEV_PROD_`, vault environment `production`.
- **Rehearsal**: prefix `ARIADNEV_REHEARSAL_`, vault environment `development`.

Local AppHost development references (`ARIADNEV_WEB_CLIENT_SECRET`, `GITHUB_OAUTH_CLIENT_ID`, `GITHUB_OAUTH_CLIENT_SECRET`, `GITHUB_API_TOKEN`) are never used by either project. Never print, log, or commit secret values.

- **Required suffixes**: `POSTGRES_SUPERUSER_PASSWORD`, `POSTGRES_APP_PASSWORD`, `PLATFORM_CONNECTION_STRING`, `RABBITMQ_PASSWORD`, `BROKER_CONNECTION_STRING`, `VALKEY_PASSWORD`, `VALKEY_CONNECTION_STRING`, `WEB_CLIENT_SECRET`, `IDENTITY_SIGNING_PFX`, `IDENTITY_SIGNING_PFX_PASSWORD`, `IDENTITY_ENCRYPTION_PFX`, `IDENTITY_ENCRYPTION_PFX_PASSWORD`, `DATA_PROTECTION_PFX`, `DATA_PROTECTION_PFX_PASSWORD`.
- **Optional suffixes**: `GITHUB_CLIENT_ID`, `GITHUB_CLIENT_SECRET`, `GITHUB_API_TOKEN`, `CLOUDFLARE_TUNNEL_TOKEN`.
- **GitHub API token**: Compose turns repository collection on for `ingestion`, which then refuses to start without the token. Store `<prefix>GITHUB_API_TOKEN` before deploying a release that contains this setting. It is a fine-grained personal access token with read-only access to public repositories and an expiry date, mounted on `ingestion` only.
- **Certificate rollover slots (present only during rollover)**: `IDENTITY_SIGNING_PFX_PREVIOUS`, `IDENTITY_SIGNING_PFX_PREVIOUS_PASSWORD`, `IDENTITY_ENCRYPTION_PFX_PREVIOUS`, `IDENTITY_ENCRYPTION_PFX_PREVIOUS_PASSWORD`, `DATA_PROTECTION_PFX_PREVIOUS`, `DATA_PROTECTION_PFX_PREVIOUS_PASSWORD`.

Compose injects secrets from `DEPLOY_<suffix>` environment bindings into `/run/secrets/`. Because Docker Compose 5.6.1 rejects `environment:`-sourced secrets when `read_only: true` is set, secret-taking services set `read_only: false` while retaining `no-new-privileges:true` (with `api`, `ingestion`, `migrate`, `valkey`, and `cloudflared` also setting `cap_drop: [ALL]`, `tmpfs: [/tmp]`, and non-root UIDs, while `postgres` and `rabbitmq` drop privileges inside their entrypoints). Both .NET hosts load `/run/secrets/` via `SecretsDirectory=/run/secrets`, and the `rabbitmq` entrypoint writes `/etc/rabbitmq/conf.d/20-secrets.conf` (`umask 077`, `chown rabbitmq:rabbitmq`) from `/run/secrets/`.

### Initial provisioning

Provisioning, attended Compose startup and the sign-in check require a user-owned `XDG_RUNTIME_DIR` with mode `0700` on tmpfs. They create private temporary directories there and clean them up on normal exit, interrupt and termination.

Run `deploy/host/provision-secrets.sh` to generate missing passwords (`openssl rand`), build connection strings in memory, and generate RSA 3072 PKCS#12 certificates (730-day validity) inside a `0700` temporary directory under `$XDG_RUNTIME_DIR` that is shredded on exit:

```bash
# Rehearsal (development vault environment)
bash deploy/host/provision-secrets.sh --prefix ARIADNEV_REHEARSAL_ --environment development

# Production (run from the reviewed release tag checkout)
bash deploy/host/provision-secrets.sh --prefix ARIADNEV_PROD_ --environment production
```

The script checks existence with `ak secrets get <ref> --json` (metadata only, never `--reveal`), never overwrites existing references, and prints only `<ref> stored` or `<ref> exists`. Store optional external credentials (`GITHUB_CLIENT_ID`, `GITHUB_CLIENT_SECRET`, `GITHUB_API_TOKEN`, `CLOUDFLARE_TUNNEL_TOKEN`) interactively with `ak secrets set <PREFIX><SUFFIX> --environment <ENV>` at the hidden prompt.

### Rotation per secret class

Use `--prefix ARIADNEV_PROD_ --environment production --project production` (with `ARIADNEV_DEPLOY_CONTEXT=release` exported when calling `compose-up.sh`) for production, or `--prefix ARIADNEV_REHEARSAL_ --environment development --project rehearsal` for rehearsal.

- **`POSTGRES_APP_PASSWORD` and `POSTGRES_SUPERUSER_PASSWORD`**:
  1. Rotate the live database role password first, update the vault reference with `--force`, and rebuild `PLATFORM_CONNECTION_STRING`:
     ```bash
     bash deploy/host/provision-secrets.sh --prefix <PREFIX> --environment <ENV> --project <production|rehearsal> --rotate POSTGRES_APP_PASSWORD
     ```
     (Pass `POSTGRES_SUPERUSER_PASSWORD` when rotating the superuser password.) The script applies `ALTER ROLE ... PASSWORD` via `docker exec ... psql` reading the new secret from stdin before updating the vault.
  2. Redeploy with `compose-up.sh` so `api` and `ingestion` load the rebuilt `PLATFORM_CONNECTION_STRING` and stay healthy.

- **`RABBITMQ_PASSWORD`**:
  1. Rotate the live broker password via `rabbitmqctl change_password`, update the vault reference with `--force`, and rebuild `BROKER_CONNECTION_STRING`:
     ```bash
     bash deploy/host/provision-secrets.sh --prefix <PREFIX> --environment <ENV> --project <production|rehearsal> --rotate RABBITMQ_PASSWORD
     ```
  2. Redeploy with `compose-up.sh` so `rabbitmq`, `api`, and `ingestion` pick up the updated credentials.

- **`VALKEY_PASSWORD`**:
  1. Valkey reads `--requirepass` at container startup and runs without disk persistence (`--save "" --appendonly no`). Rotate `VALKEY_PASSWORD` and rebuild `VALKEY_CONNECTION_STRING` in the `ak` vault without printing values:
     ```bash
     bash deploy/host/provision-secrets.sh --prefix <PREFIX> --environment <ENV> --rotate VALKEY_PASSWORD
     ```
  2. Redeploy with `compose-up.sh` so `valkey` restarts with the new `/run/secrets/` file while `api` and `ingestion` receive the updated `VALKEY_CONNECTION_STRING` together.

- **PKCS#12 certificate rollover (`IDENTITY_SIGNING_PFX`, `IDENTITY_ENCRYPTION_PFX`, `DATA_PROTECTION_PFX`)**:
  Each certificate kind supports a `current` (`0`) slot and an optional `previous` (`1`) slot. Data Protection encrypts new keys with `current` while decrypting with both `current` and `previous`.
  1. Roll the target certificate kind so the active certificate and password move to `*_PREVIOUS` and a fresh 730-day certificate becomes `current`:
     ```bash
     bash deploy/host/provision-secrets.sh --prefix <PREFIX> --environment <ENV> --rotate IDENTITY_SIGNING_PFX
     ```
     (Use `IDENTITY_ENCRYPTION_PFX` or `DATA_PROTECTION_PFX` for the other kinds.)
  2. Redeploy with `compose-up.sh` so running hosts accept both `current` and `previous`. When rolling `IDENTITY_SIGNING_PFX`, confirm `api` stays healthy and `/v1/.well-known/jwks` advertises two signing keys.
  3. Retain the `_PREVIOUS` slot until all tokens/keys issued under the old certificate have expired (14-day refresh-token lifetime for encryption, ID-token plus JWKS cache lifetime for signing, and key rotation/expiry for Data Protection), then delete the `_PREVIOUS` references and redeploy.

- **`GITHUB_API_TOKEN`**:
  1. Before the current token expires (`ariadnevfeed.repositories.github.token_expires_in_days`, when GitHub reports it), create a new fine-grained token with read-only access to public repositories and an expiry date on the machine account.
  2. Store it at the hidden prompt with `ak secrets set <PREFIX>GITHUB_API_TOKEN --environment <ENV> --force`, then redeploy with `compose-up.sh`.
  3. Confirm `ariadnevfeed.repositories.github.requests` counts `ok` outcomes, then revoke the old token in GitHub.

Rotate `WEB_CLIENT_SECRET`, `GITHUB_CLIENT_ID`, `GITHUB_CLIENT_SECRET`, and `CLOUDFLARE_TUNNEL_TOKEN` by updating the corresponding reference in `ak` (alongside the matching external client/provider configuration) and redeploying via `compose-up.sh`.

End-to-end password rotation (`VALKEY_PASSWORD`) and PKCS#12 certificate rollover (`IDENTITY_SIGNING_PFX`, confirming dual-key `/v1/.well-known/jwks` output across `current` and `previous` slots) have been verified against `ariadnev-feed-rehearsal`.

### Vault approval prompts and re-approval triggers

Unattended boot and crash recovery never call `ak`. Attended deploys inject secrets via an ephemeral `age` bundle (`ak secrets bundle keygen`, `ak secrets bundle create`, and `ak secrets run --bundle`, followed immediately by `shred -u` of key and bundle), which removes the 16-`--env`-pair limit of direct `ak secrets run --env`.

When `ak` prompts for exec-grant approval (exit code `8` for pending requests, `9` for cool-down), run `ak secrets approve` in your own terminal for `/usr/bin/docker` with the matching purpose (`ariadnev-feed` for production, `ariadnev-feed-rehearsal` for rehearsal) and re-run the deploy command. Choosing **Allow for a while** grants a 24-hour window. Re-approval is triggered by any of:

1. **24-hour expiry** of an **Allow for a while** grant.
2. **Caller binary or fingerprint change** (for example, updating a caller wrapper or running from a different terminal caller).
3. **`/usr/bin/docker` update** that changes the Docker binary hash.
4. **Distinct project slot** (`deploy/host/compose-up.sh` keeps `--project` fixed so new release tag directories do not create a new slot).

## Start and stop by hand

Production (`ariadnev-feed`) requires `ARIADNEV_DEPLOY_CONTEXT=release` and is managed by the release/tunnel scripts and systemd user units. On host boot or manual restart of existing containers, Docker reuses existing containers and their `/run/secrets/*` mounts cleanly without calling `ak`.

Run the rehearsal stack (`ariadnev-feed-rehearsal`) manually after provisioning rehearsal secrets and building `<image-tag>` locally (with no AppHost running):

```bash
# 1. Check the host first (Docker data root, route overlap, resources); stop if it fails
bash deploy/host/preflight.sh

# 2. Initialize a fresh database if needed, verify the backup, then migrate
bash deploy/host/compose-up.sh --project rehearsal <image-tag> --ops bootstrap  # fresh database only
bash deploy/host/backup.sh --project ariadnev-feed-rehearsal --reason pre-deploy
bash deploy/host/compose-up.sh --project rehearsal <image-tag> --ops migrate

# 3. Start or update all rehearsal services and wait for healthy checks
bash deploy/host/compose-up.sh --project rehearsal <image-tag>
bash deploy/host/wait-healthy.sh ariadnev-feed-rehearsal

# 4. Stop and remove rehearsal containers and volumes (refuses production)
bash deploy/host/rehearsal-teardown.sh
```

To pause and resume existing rehearsal containers without recreating secrets or touching volumes, stop them and start the private services explicitly by name (avoiding `docker compose start` without service names, which starts every existing container regardless of profile):

```bash
docker compose -p ariadnev-feed-rehearsal stop
systemctl is-active --quiet ariadnev-feed-firewall.service &&
  docker compose -p ariadnev-feed-rehearsal start postgres rabbitmq valkey otel-lgtm ingestion api
```

## Backups and restore

### Storage location and off-site status

- **Where dumps live**: `~/srv/ariadnev-feed/backups/` (directory mode `0700`) stores user-owned (`0600`) custom-format `pg_dump` archives (`platform-<UTC-timestamp>-<reason>.dump`) paired with `.dump.sha256` checksum files.
- **Off-site copy**. Local backups use the LUKS-encrypted ASUS disk. An encrypted off-host copy is strongly recommended before public launch.

### Schedule, manual backups, and retention

- **Nightly schedule**: `ariadnev-feed-backup.timer` triggers `ariadnev-feed-backup.service` nightly at `03:30 Asia/Saigon` (`--reason nightly`).
- **Manual backup**: run a verified dump on demand (for example before a deploy or migration):
  ```bash
  bash deploy/host/backup.sh --project ariadnev-feed --reason pre-deploy
  ```
  Valid `--reason` values are `nightly`, `pre-deploy`, and `pre-restore` (use `--project ariadnev-feed-rehearsal` for rehearsal). Before dumping, `backup.sh` verifies free disk space (at least twice the previous dump size plus 1 GiB free), streams `pg_dump` to a `.partial` file, verifies it with `pg_restore --list`, renames it to `.dump`, and writes `.dump.sha256`. If the `postgres` container exists but is stopped, `backup.sh` starts only `postgres`, waits until healthy, dumps, and stops it again (failing loudly if the `<project>_pg-data` volume exists without a `postgres` container).
- **Retention policy**: after each successful `nightly` run, `backup.sh` keeps the **14** newest `nightly` dumps, plus the newest dump of each of the last **8** ISO weeks, plus the **5** newest `pre-deploy` dumps, deleting older archives and their `.dump.sha256` files. Preview deletions without modifying files using `--dry-run`:
  ```bash
  bash deploy/host/backup.sh --project ariadnev-feed --reason nightly --dry-run
  ```

### Restoring from a backup

Run `deploy/host/restore.sh` with the exact dump path and explicit confirmation flag:

```bash
bash deploy/host/restore.sh <dump-file> --confirm-production-restore --project ariadnev-feed
```

`restore.sh` refuses to run without `--confirm-production-restore` (use `--project ariadnev-feed-rehearsal` when restoring into rehearsal). On execution, it:

1. Takes a `pre-restore` safety backup first (`backup.sh --reason pre-restore`).
2. Stops `api` and `ingestion` (`docker compose stop`, requiring no secrets).
3. Terminates active connections to `platform` (`pg_terminate_backend`) and drops and recreates the `platform` database owned by `ariadnev_app` (`dropdb --if-exists -U postgres platform`, `createdb -U postgres -O ariadnev_app platform`).
4. Restores cleanly with `pg_restore --no-owner --role=ariadnev_app -d platform`.
5. Starts `api` and `ingestion` (`docker compose start`) and verifies service health with `deploy/host/wait-healthy.sh`.

### Weekly restore check and monitoring

- **Weekly schedule**: `ariadnev-feed-restore-check.timer` runs every Sunday at `04:30 Asia/Saigon` (`ariadnev-feed-restore-check.service` executes `deploy/host/verify-restore.sh --project ariadnev-feed`).
- **Verification scope**: `verify-restore.sh` validates the newest dump's `.dump.sha256` checksum, restores it into an offline (`--network none`), memory-limited throwaway `pgvector` container with no volume, confirms `__ef_migrations` rows exist in `platform`, `feed`, `identity`, and `ingestion`, and in `repositories` when the dump has that schema (matching the live database when running), and prints only aggregate row counts (`feed.items`, `feed.sources`, and `identity` users). A dump taken before the first `repositories` migration has no such schema; the script reports it as not checked instead of failing.
- **Inspect results and failures**:
  ```bash
  systemctl --user --failed
  journalctl --user -u ariadnev-feed-backup.service -u ariadnev-feed-restore-check.service
  ```

## Update to a new tag

Deploy a reviewed release tag to production (`ariadnev-feed`) using `deploy-release.sh`:

```bash
# Dry-run validation (preflight checks only, no state or container changes)
bash deploy/host/deploy-release.sh <tag> --check

# Full production deploy
bash deploy/host/deploy-release.sh <tag>
```

On execution, `deploy-release.sh <tag> [--check]` enforces:

1. **Main-line reachability**: fetches tags and verifies `<tag>` is reachable from `origin/main` (refusing tags not merged into `main`) and that any existing `~/srv/ariadnev-feed/releases/<tag>` worktree is clean at the tag commit.
2. **Preflight checks**: runs `deploy/host/preflight.sh` to validate the Docker daemon and its native data root, host routes that overlap `10.130.224.0/19` outside the feed's own bridges, free disk space, available RAM, deploy lock, exec grant digests (when exposed by `ak`), `logind` lid-switch policy, idle daemons, and Wi-Fi power-save state. With `--check`, `deploy-release.sh` stops here and prints the planned deployment steps without modifying releases, state markers, or running containers.
3. **Pre-deploy backup**. For a fresh database, start only PostgreSQL and wait for health with `--ops bootstrap`. Create and verify a `pre-deploy` dump and checksum before every migration. If the backup fails, deployment stops before migration.
4. **Release worktree, migration, atomic switch, and unit setup**: checks out `<tag>` under `umask 022` into a detached git worktree at `~/srv/ariadnev-feed/releases/<tag>` (keeping bind-mounted scripts/configs readable by non-root container UIDs such as `postgres` while retaining `0700`/`0600` on `backups/`, `state/`, `deploy.log`, and generated secret overrides), builds the `api` and `ingestion` images locally, runs `--ops migrate` while recording the outcome in `~/srv/ariadnev-feed/state/migration-applied`, switches the `~/srv/ariadnev-feed/current` symlink atomically and updates `state/previous-tag` and `state/deployed-tag`, starts the production stack via `compose-up.sh`, waits for container health, installs/updates user systemd units via `install-units.sh`, and verifies public `/v1/health` only if `~/srv/ariadnev-feed/state/public-enabled` exists (rolling back automatically to `previous-tag` if a post-switch step fails).
5. **Retention and audit log**: keeps the newest **3** release directories under `~/srv/ariadnev-feed/releases/` plus the release referenced by `state/previous-tag` (never pruning the active `current` target). Retention removes only feed release worktrees and their tagged images and leaves the shared Docker builder cache intact. The deploy appends a single-line record to `~/srv/ariadnev-feed/state/deploy.log`.

## Rollback

Roll production back to the previous release (from `state/previous-tag`) or to a specific retained release tag:

```bash
# Roll back to state/previous-tag
bash deploy/host/rollback.sh

# Roll back to a specific tag
bash deploy/host/rollback.sh <tag>
```

If the target release's container images were pruned, `rollback.sh` automatically rebuilds them from `~/srv/ariadnev-feed/releases/<tag>` before switching the `current` symlink, updating `state/deployed-tag` and `state/previous-tag`, and restarting the stack (respecting `state/public-enabled`).

- **Expand-then-contract migration rule**: forward schema migrations must remain backward-compatible with the previous release (**expand-then-contract**) so automatic or manual rollbacks can safely run older application binaries against the migrated database. If a migration is not backward-compatible, restore the pre-deploy database dump instead of relying on an application-only rollback:
  ```bash
  bash deploy/host/restore.sh <pre-deploy dump> --confirm-production-restore
  ```
- **Migration status messages**: `rollback.sh` inspects `~/srv/ariadnev-feed/state/migration-applied` and prints one of two messages:
  - When `state/migration-applied` records that migrations were applied for the rolled-back release, `rollback.sh` warns that forward database migrations were applied and are not automatically reversed, reminding you to confirm backward compatibility or restore with `deploy/host/restore.sh <pre-deploy dump> --confirm-production-restore`.
  - When `state/migration-applied` records that no migration ran for the rolled-back release, `rollback.sh` reports that no schema migration was applied during that deployment.

## Boot and supervision

Production containers and scheduled backup/restore timers are supervised by the user systemd manager (`systemd --user`):

1. **Enable lingering**: enable user lingering once so `systemd --user` starts at host boot without an interactive login and stays active across logouts:
   ```bash
   loginctl enable-linger "$USER"
   ```
2. **Install units**: run `deploy/host/install-units.sh` to install the user unit files, reload `systemd --user`, and enable the boot units and timers:
   ```bash
   bash deploy/host/install-units.sh
   ```
3. **`ariadnev-feed.service`**: runs `deploy/host/wait-docker.sh <seconds>` to poll the Docker socket until Docker is ready, starts the 6 private services (`postgres`, `rabbitmq`, `valkey`, `otel-lgtm`, `ingestion`, `api`) explicitly (reusing existing containers and `/run/secrets/*` mounts without reading secrets from the `ak` vault at boot), and runs `deploy/host/wait-healthy.sh --private-only ariadnev-feed 240` so private startup never blocks on `cloudflared` before `ariadnev-feed-tunnel.service` runs (while `deploy-release.sh`, `rollback.sh`, and `restore.sh` also ignore stopped `cloudflared` containers when `state/public-enabled` is absent).
4. **`ariadnev-feed-tunnel.service`**: manages the `cloudflared` tunnel container after `ariadnev-feed.service` is up and is gated by `ConditionPathExists=%h/srv/ariadnev-feed/state/public-enabled`, so the tunnel starts at boot only when public exposure is enabled.

## Public hostname and tunnel

### Cloudflare Tunnel and routing

- **Tunnel and vault secret**: production uses Cloudflare Tunnel `ariadnev-feed-asus` running inside the `cloudflared` container (`10.130.250.10`), authenticated by `ARIADNEV_PROD_CLOUDFLARE_TUNNEL_TOKEN` (`environment: production`, `kind: token`).
- **Published application route**: `feed-api.ariadnev.com` → `HTTP` `api:8080` on the `edge` network (`10.130.250.0/24`), with a proxied Cloudflare DNS CNAME record.
- **Cloudflare edge rules**:
  - **Cache bypass**: Cache Rule matching hostname `feed-api.ariadnev.com` set to **Bypass cache** (`cf-cache-status: DYNAMIC`).
  - **HTTPS enforcement**: Redirect Rule matching hostname `feed-api.ariadnev.com` redirecting HTTP to HTTPS (`301 Moved Permanently`), plus zone-wide Minimum TLS Version `1.2`.
- **Tunnel token rotation**: generate/rotate the connector token in Cloudflare Zero Trust, store the new value in `ARIADNEV_PROD_CLOUDFLARE_TUNNEL_TOKEN` (`ak secrets set ARIADNEV_PROD_CLOUDFLARE_TUNNEL_TOKEN --environment production --kind token`), and re-run `ARIADNEV_DEPLOY_CONTEXT=release bash deploy/host/compose-up.sh --project production <tag>` so `cloudflared` picks up the updated token.

### Public kill switch

`deploy/host/tunnel-on.sh` and `deploy/host/tunnel-off.sh` are the sole owners of `~/srv/ariadnev-feed/state/public-enabled`:

```bash
# Enable public tunnel exposure
bash deploy/host/tunnel-on.sh

# Disable public tunnel exposure immediately
bash deploy/host/tunnel-off.sh
```

- **`tunnel-on.sh`**: creates `~/srv/ariadnev-feed/state/public-enabled` (`0600`), starts `cloudflared` under `ariadnev-feed` with `ARIADNEV_DEPLOY_CONTEXT=release`, re-links `ariadnev-feed-tunnel.service` from `current/deploy/host/systemd/ariadnev-feed-tunnel.service` and reloads `systemd --user` if disabling deleted the unit link, and enables/starts `ariadnev-feed-tunnel.service`.
- **`tunnel-off.sh`**: stops the `cloudflared` container, disables and stops `ariadnev-feed-tunnel.service`, and removes `~/srv/ariadnev-feed/state/public-enabled` without removing or modifying application containers, database state, or Docker volumes. Because `state/public-enabled` is removed and `ariadnev-feed.service` explicitly starts only the 6 private services, subsequent deploys, rollbacks, and host reboots never re-expose the tunnel unexpectedly.

### Reachability and field verification notes

- **Minimal API `GET` routes**: `curl -I` issues an HTTP `HEAD` request and returns `405` on `GET`-only endpoints such as `/v1/feed/items`; inspect headers on `GET` endpoints with `curl -sS -D - -o /dev/null 'https://feed-api.ariadnev.com/v1/feed/items?limit=5'`.
- **Edge vs host port `8080`**: Cloudflare edge accepts port `8080` HTTP on proxied hostnames and redirects `301` to `https://feed-api.ariadnev.com/`, while feed must leave the origin port `8080` unpublished (`ss -ltnH`).

## Production sign-in

- **Dedicated production GitHub OAuth App**: `AriadnevFeed`, Homepage URL `https://feed.ariadnev.com`, Authorization callback URL `https://feed-api.ariadnev.com/v1/connect/github/callback`.
- **Vault references and secret rotation**: store client credentials in `ARIADNEV_PROD_GITHUB_CLIENT_ID` and `ARIADNEV_PROD_GITHUB_CLIENT_SECRET` (`environment: production`), and keep the frontend BFF's Cloudflare Workers secret `OIDC_CLIENT_SECRET` set to the value of the vault ref `ARIADNEV_PROD_WEB_CLIENT_SECRET`. Rotate GitHub OAuth secrets or the web client secret in both the external provider/BFF configuration and `ak`, then redeploy with `ARIADNEV_DEPLOY_CONTEXT=release bash deploy/host/compose-up.sh --project production <tag>`.
- **End-to-end verification (`deploy/host/sign-in-check.sh`)**: verify production GitHub sign-in against `https://feed.ariadnev.com` with:

```bash
bash deploy/host/sign-in-check.sh
```

The script guides an interactive Authorization Code + PKCE sign-in check without exposing credentials or tokens:

- **Separate vault exec-grant scope**: requests an `ak` execution grant for `/usr/bin/curl` under purpose `ariadnev-feed-sign-in-check` (distinct from the `/usr/bin/docker` deployment grant) and delivers `ARIADNEV_PROD_WEB_CLIENT_SECRET` via an ephemeral `age` bundle (`ak secrets run --bundle`). Inside the child `curl` call, the secret is injected via `curl --variable %WEB_CLIENT_SECRET --expand-user` so it never appears on `argv`.
- **Hidden input and zero token/secret output**: reads the redirected callback URL silently (`read -rs`), never prints authorization codes, PKCE verifiers, access/refresh tokens, or client secrets, verifies the authenticated profile on `/v1/me`, immediately revokes the issued refresh token, and securely shreds (`shred -u`) all temporary files, bundle keys, and secret headers on exit.
- **Live frontend BFF cutover note**: if `https://feed.ariadnev.com/auth/callback` is already served live behind the frontend BFF, `/v1/connect/token` can return `invalid_grant` because the BFF exchanges the one-time authorization code first. Run this check before public BFF cutover or paste a fresh callback URL captured before BFF exchange.

## Capacity

Historical baseline measured on HP running all 7 production containers (`v0.3.1`, host `MemTotal: 7.4 GiB`, **`MemAvailable: 3.2 GiB` (`3,338,048 kB`)**, `SwapFree: 13 GiB`):

| Service | Measured RSS | Configured limit | Notes |
|---|---|---|---|
| `otel-lgtm` | `702.7 MiB` | `1 GiB` | Grafana, Loki, Tempo on loopback `127.0.0.1:13000` |
| `api` | `161.9 MiB` | `512 MiB` | .NET API + OpenIddict host |
| `ingestion` | `151.8 MiB` | `384 MiB` | Feed fetcher worker |
| `rabbitmq` | `126.8 MiB` | `512 MiB` | Broker on `data` network |
| `postgres` | `33.23 MiB` | `512 MiB` | PostgreSQL 18 + pgvector |
| `cloudflared` | `24.42 MiB` | `128 MiB` | Outbound Cloudflare Tunnel connector |
| `valkey` | `18.25 MiB` | `128 MiB` | In-memory cache/rate-limit store |
| **Total stack** | **~`1.19 GiB` (`1,219 MiB`)** | **`3.13 GiB` (`3,200 MiB`)** | **3.2 GiB `MemAvailable` remaining on HP** |

- Check available RAM, CPU, swap and disk on ASUS before heavy work. Run one heavy feed job at a time. Schedule image builds, migrations and restore drills when CI is idle. Verify Capstone and CI during capacity measurement.
- **Rate-limit re-measurement**: anonymous REST routes enforce `"rest";q=120;w=60` (verified with HTTP `429`, `Retry-After`, and `RateLimit` headers under concurrent burst); re-measure authenticated and BFF-originated traffic limits once the frontend BFF is live.

## Host audit

Run an on-demand host health and security audit or inspect the weekly automated run:

```bash
bash deploy/host/host-audit.sh
```

`deploy/host/install-units.sh` installs `ariadnev-host-audit.timer` (`Persistent=true`) and `ariadnev-host-audit.service` under `systemd --user` to run `deploy/host/host-audit.sh` weekly. Each run verifies:

- **Pending OS package updates**: checks `checkupdates` for available system package updates.
- **Security advisories**: checks `arch-audit --upgradable` for unpatched security advisories affecting installed packages.
- **Vault certificate expiry**: queries metadata only (`ak secrets get <ref> --json`, reading `data.profile.expiresAt.value` with fallback to flat `data.expiresAt`, never revealing secret values) for configured production certificates and fails if any certificate expires within 60 days.
- **Notebook availability invariants**: confirms `logind` lid-switch policy is `ignore`, no idle sleep daemon is active, and `wlp4s0` Wi-Fi power save is `off`.

The script writes a non-secret status summary to `~/srv/ariadnev-feed/state/host-audit.txt` and exits non-zero on any failure so issues surface in `systemctl --user --failed`.
