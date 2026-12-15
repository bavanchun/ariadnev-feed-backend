# AriadnevFeed backend

[Tiếng Việt](docs/vi/_root/README.md)

The backend runs a REST API and a gRPC ingestion host on .NET 10. Both use the Platform module. Aspire starts the local instances of PostgreSQL, Valkey, RabbitMQ, Grafana LGTM, and both hosts.

## Set up

Use the exact .NET SDK version in [global.json](global.json) (roll-forward is disabled, and CI reads the same file), Docker, Aspire CLI 17.0.0, oasdiff 1.39.0, k6 2.4.0, Python 3, and the hook tools listed in the workspace rulebook.

Download and review the Aspire installer before running it. From the backend root:

```bash
mkdir -p .local
curl --fail --silent --show-error --location https://aspire.dev/install.sh -o .local/aspire-install.sh
less .local/aspire-install.sh
(cd .local && shasum -a 256 -c ../tools/aspire-install.sha256)
bash .local/aspire-install.sh --version 17.0.0 --install-path "$PWD/.local/aspire" --skip-path
export PATH="$PWD/.local/aspire:$PATH"
lefthook install
dotnet restore --locked-mode
```

## Run locally

From the backend root, start the AppHost:

```bash
aspire run --apphost src/AriadnevFeed.AppHost/AriadnevFeed.AppHost.csproj
```

The API listens at `http://localhost:18081` and also binds an internal loopback management listener whose port is shown under the API `management` endpoint in the Aspire dashboard. The ingestion gRPC and HTTP health endpoints use ports `18085` and `18082`. The Aspire dashboard opens separately and lists the container, management, and telemetry endpoints. The API serves Scalar in Development at `/v1/reference`.

Public `/v1/health` (and `/v1/alive`) is a cheap liveness check that runs no dependency probes, so unauthenticated requests cannot fan out into PostgreSQL, Valkey, or RabbitMQ. Dependency readiness checks live at `/v1/health/ready` on each host's internal management or health listener only (cached briefly, returning only overall and per-check statuses). Production deployments must bind the management listener to an internal network and never publish it publicly.

The API management listener is configured with `ManagementPort` (optional port `1`–`65535`, unset by default and supplied by the Aspire AppHost) and `ManagementHost` (default `127.0.0.1`). When `ManagementPort` is unset, `/v1/health/ready` is not exposed. When `ManagementPort` is set, the API preserves public listener URLs from `urls`/`ASPNETCORE_URLS`, `http_ports`, or `https_ports`, and fails fast at start-up if none of those public listener settings is configured.

API resource endpoints negotiate `application/prs.hal-forms+json` (with `_templates`) and `application/hal+json` (without `_templates`), emit `Vary: Accept`, and compute strong `ETag` values over both the negotiated media type and the serialized body so each representation validates independently with `If-None-Match`. Clients sending `Accept: application/json` receive `200 OK` with `Content-Type: application/prs.hal-forms+json` as a JSON-compatible HAL-FORMS representation.

```bash
curl --fail -H 'Accept: application/prs.hal-forms+json' http://localhost:18081/v1
curl --fail http://localhost:18081/v1/health
curl --fail http://localhost:<management-port>/v1/health/ready
curl --fail http://localhost:18082/v1/health/ready
k6 run load/smoke.js
```

Aspire supplies the PostgreSQL, Valkey and RabbitMQ connection strings. The AppHost takes a PostgreSQL archive in `.local/backups/` and checks that `pg_restore` can read it before applying migrations. For a separately managed database, back it up and verify the archive first, then run the ingestion host with `--migrate` and the appropriate `ConnectionStrings__platform` setting.

For container healthchecks without a shell or `curl`, both `AriadnevFeed.Api` and `AriadnevFeed.Ingestion` accept `--health-probe <url>` as the first argument. Before building the host or logging configuration, the probe sends one `GET` request with a 3-second timeout and exits `0` on `200 OK`, `1` on any other status or timeout, and `2` when the URL is not `http://localhost:<port>/...` or `http://127.0.0.1:<port>/...` with an explicit port.

## Production configuration

Containerized deployments configure proxy trust, internal listeners, and host filtering with the keys below (variable names only; supply secret values only at runtime):

- **`Hosting:TrustedProxyNetworks`**: optional list of proxy CIDRs (for example, the reverse proxy or tunnel connector `/32` address). When non-empty, `UseForwardedHeaders` runs first in the API pipeline, trusting only `X-Forwarded-For` and `X-Forwarded-Proto` from those networks with `ForwardLimit` set to `1`. Invalid CIDR entries fail start-up; `X-Forwarded-Host` is never trusted.
- **`GrpcListenAddress`**: IP address on which `AriadnevFeed.Ingestion` binds its gRPC listener (defaults to loopback; the HTTP health listener always remains on loopback). Invalid IP strings fail start-up.
- **`AllowedHosts`**: standard ASP.NET Core host filter; include the public API hostname together with `localhost` so the readiness probe reaches `/v1/health/ready` while unknown `Host` headers receive `400`.
- **`ManagementPort`** and **`ManagementHost`**: bind the API's internal management listener (where `/v1/health/ready` is served). Keep the management listener off public networks.
- **`SecretsDirectory`**: optional environment variable / setting pointing to a key-per-file directory (filenames map `__` to `:`). When set on either host, the key-per-file source is appended last so secret files override earlier configuration sources; a missing directory fails start-up.
- **`Identity:SigningCertificates`**, **`Identity:EncryptionCertificates`**, and **`Identity:DataProtectionCertificates`**: ordered lists of PKCS#12 entries (`Path` or `Pkcs12Base64`, plus `Password`). Entry `0` is the active current certificate (required outside `Development` and verified to be within its validity period at start-up), and optional entry `1` is the previous certificate for overlap during rotation. Legacy single-certificate `Identity:SigningCertificate` and `Identity:EncryptionCertificate` keys remain supported as entry `0` fallbacks. Data Protection encrypts new keys with `Identity:DataProtectionCertificates:0` and accepts all listed Data Protection certificates when unprotecting keys.
- **Certificate rollover order**:
  1. Add the new certificate as `previous` (`1`) alongside the current certificate (`0`) and deploy so every running host accepts both.
  2. Swap the new certificate to `current` (`0`) while keeping the old certificate as `previous` (`1`).
  3. Remove the old certificate only after the refresh-token lifetime (14 days) has passed for encryption, after the ID-token lifetime plus JWKS caching has passed for signing, and after Data Protection keys encrypted under the old certificate have expired/rotated.
- **`RateLimits:*`**: fixed-window rate limiting enabled in `appsettings.json` (`Enabled: true`, `WindowSeconds: 60`, `MaxBuckets: 16384` with expired-first and lowest-hit bounded eviction) and disabled in `appsettings.Development.json` (`Enabled: false`). `/v1/health`, `/v1/alive`, and `/v1/health/ready` are exempt; client IP addresses come from trusted proxy headers when configured and normalize IPv6 addresses to `/64`. Exceeded limits return `429` with `Retry-After`, `RateLimit-Policy`, and `RateLimit` (`draft-ietf-httpapi-ratelimit-headers-12`) as RFC 9457 Problem Details on REST and navigation routes and as OAuth `temporarily_unavailable` JSON on client endpoints:
  - **REST routes** (`RestPermitLimit`: `120` per `60` s): keyed by verified bearer token `sub`, or by client IP when anonymous or invalid.
  - **Browser navigations** (`/v1/connect/authorize`, `/v1/connect/github/callback`, `/v1/connect/endsession`; `NavigationPermitLimit`: `20` per `60` s): keyed by client IP.
  - **Client endpoints** (`/v1/connect/token`, `/v1/connect/revoke`, `/v1/connect/userinfo`): unauthenticated attempts and failed client or bearer authentications share a per-IP limit (`UnauthenticatedClientPermitLimit`: `30` per `60` s); authenticated confidential-client token/revocation calls use a per-`client_id` bucket (`AuthenticatedClientPermitLimit`: `600` per `60` s) and authenticated `userinfo` calls use a per-`sub` bucket (`UserInfoPermitLimit`: `120` per `60` s). **Re-measure when the BFF is live.**
- **Challenge cache header**: `401` and `403` responses under `/v1` always carry `Cache-Control: no-store` without changing `Vary`.

## Container images

The repository ships a multi-stage [Dockerfile](Dockerfile) with two non-root targets (`api` and `ingestion`) built on digest-pinned Ubuntu Noble chiseled images:

```bash
docker build --target api -t ariadnev-feed-api:local --build-arg REVISION="$(git rev-parse HEAD)" --build-arg VERSION=local .
docker build --target ingestion -t ariadnev-feed-ingestion:local --build-arg REVISION="$(git rev-parse HEAD)" --build-arg VERSION=local .
```

- **Base image pins**: build and runtime stages pin exact MCR manifest-list digests (`mcr.microsoft.com/dotnet/sdk:10.0.405@sha256:aff8e56307cc2389d1b07d60a2d9512402361d445be6e24630e1edf89ae50bcd` for build/publish and `mcr.microsoft.com/dotnet/aspnet:10.0.16-noble-chiseled-extra@sha256:ec3eec864c197dc642d95cb0c5439cf4c8b8b2d12a1de3d93438580f3dace63e` for runtime). Update image pins by hand rather than automated dependency PRs: query the MCR OCI index digest with `curl -sI -H "Accept: application/vnd.oci.image.index.v1+json, application/vnd.docker.distribution.manifest.list.v2+json" https://mcr.microsoft.com/v2/dotnet/<repo>/manifests/<tag>`, update [Dockerfile](Dockerfile) (plus deploy manifests and the workspace dependency table), and verify locally.
- **Runtime user and health probe**: both targets run as the non-root `$APP_UID` (`1654`) user with no `HEALTHCHECK` instruction in [Dockerfile](Dockerfile) (Compose defines per-service healthchecks). Both host binaries support `--health-probe http://localhost:<port>/v1/health/ready`, exiting `0` on `200`, `1` on unhealthy or connection failure, and `2` on non-loopback or invalid probe URLs.

## Deploy

Production and rehearsal deployments on the ASUS host run via Docker Compose with `ak`-managed secrets, verified pre-deploy PostgreSQL backups, atomic release symlink switches, user systemd supervision, and an explicit Cloudflare Tunnel kill switch; see [docs/runbooks/hosting-on-asus.md](docs/runbooks/hosting-on-asus.md) for host layout, safety rules, and lifecycle commands.

## Verify

```bash
dotnet build AriadnevFeed.slnx -warnaserror
dotnet format --verify-no-changes
DOTNET_EF=.local/ef/dotnet-ef bash tools/check-migrations.sh
dotnet test --solution AriadnevFeed.slnx
git diff --exit-code -- api/openapi/v1.json
bash tools/check-packages.sh
bash tools/check-licences.sh
```

Building the API generates the [OpenAPI 3.1 contract](api/openapi/v1.json). Run integration tests with Docker running. The contract tests call oasdiff from `PATH`. Install `dotnet-ef` `10.0.16` once into `.local/ef` (`dotnet tool install dotnet-ef --version 10.0.16 --tool-path .local/ef`) so `tools/check-migrations.sh` verifies every module `DbContext`. When adding a migration for a module, pass its context explicitly: `dotnet ef migrations add <Name> --context <Context> --project src/AriadnevFeed.Infrastructure`.

## Messaging

Integration events use a transactional outbox (`platform.outbox_messages`) and an idempotent inbox (`platform.inbox_messages`) over RabbitMQ (`platform.events`, `platform.events.retry`, `platform.events.dead`).

- **Delivery guarantees**: events are written to `platform.outbox_messages` in the same PostgreSQL transaction as the state change and published with publisher confirms (`mandatory: true`), providing at-least-once delivery. `InboxConsumer` consumes with `BasicQos` prefetch `1` and inserts the message ID into `platform.inbox_messages` in the same transaction as the handler, making consumer effects idempotent under redelivery. W3C `traceparent` and `tracestate` context is stored on the outbox row, propagated in message headers, and traced through `AriadnevFeed.Platform.Messaging` (`send platform.events` and `process platform.events`).
- **Outbox retry and parking**: a failed publish (exception, broker nack, mandatory return, or channel close) increments `attempts`, records the exception type and message (truncated to 500 characters, never the payload) in `last_error`, and schedules `next_attempt_at` with exponential backoff `min(2^attempts seconds, 5 minutes)`. After `10` failed attempts, `parked_at` is set so later rows keep publishing.
- **Inbox retry and dead-lettering**: poison messages (unrecognised envelope, unknown event name, or `JsonException`/`InvalidDataException` during deserialization) are nacked (`requeue: false`) straight to `platform.events.dead` on the first delivery. Other exceptions are republished with publisher confirms to `platform.events.retry` (`x-message-ttl` of `30000` ms, dead-lettering back to `platform.events`) with `x-delivery-attempt` incremented from `1` and broker `x-death` / `x-first-death-*` headers removed before acking the original. When `x-delivery-attempt` reaches `5` (five deliveries), the consumer nacks with `requeue: false` into `platform.events.dead`.
- **Changing `Messaging:InboxRetryDelay`**: `Messaging:InboxRetryDelay` sets the immutable RabbitMQ `x-message-ttl` argument on `platform.events.retry`. Changing it after the queue exists causes RabbitMQ to reject declaration with `PRECONDITION_FAILED`. To change the retry delay, drain `platform.events.retry`, delete `platform.events.retry`, and restart the hosts so they redeclare the queue with the new TTL.
- **Replay parked outbox rows**: inspect `last_error`, resolve the root cause, back up the database, and clear `parked_at` and `attempts` so the publisher picks the row up again:

```sql
UPDATE platform.outbox_messages
SET parked_at = NULL,
    attempts = 0,
    next_attempt_at = NULL,
    last_error = NULL
WHERE id = '<outbox-message-id>'
  AND published_at IS NULL
  AND parked_at IS NOT NULL;
```

- **Replay dead-lettered messages**: inspect the message in `platform.events.dead`, fix the underlying fault, and shovel messages from `platform.events.dead` back to `platform.events` using the RabbitMQ management UI. When `InboxConsumer` sees `x-death` history showing the message was dead-lettered or replayed from `platform.events.dead`, it resets the delivery attempt counter so replayed messages receive the full retry budget instead of dead-lettering on the first transient failure. Inbox idempotency absorbs any duplicate delivery.
- **Metrics** (meter `AriadnevFeed.Platform.Messaging`):
  - `ariadnevfeed.outbox.oldest_unpublished_age` (observable gauge, seconds): age of the oldest unpublished, unparked outbox row.
  - `ariadnevfeed.outbox.parked` (observable gauge, count): number of parked outbox rows.
  - `ariadnevfeed.outbox.publish_failures` (counter): failed outbox publish attempts.
  - `ariadnevfeed.inbox.retries` (counter): deliveries republished to `platform.events.retry`.
  - `ariadnevfeed.inbox.dead_lettered` (counter): deliveries routed to `platform.events.dead`.

## Feed sources

The ingestion host polls approved RSS 2.0 and Atom 1.0 feeds configured under `Ingestion:Sources` in `src/AriadnevFeed.Ingestion/appsettings.json` and writes discovered items to `ingestion.seen_entries` and `platform.outbox_messages` (`ingestion.feed-entry-discovered.v1`) in a single transaction. The `Feed` module consumes `ingestion.feed-entry-discovered.v1` through the inbox and stores idempotent feed items in `feed.items` and `feed.sources`.

### Active sources

Attribution is provided by the source name and the link to the original article page. If an upstream source deletes and republishes an entry with a new GUID, it appears as a new item.

| Source | Key | Feed URL | Licence | Terms | Approved on | Approved by |
|---|---|---|---|---|---|---|
| web.dev Blog | `web-dev-blog` | `https://web.dev/static/blog/feed.xml` | `CC-BY-4.0` | [Google Developers Site Policies](https://developers.google.com/site-policies) | 2026-11-23 | Project lead under the owner's delegated authority |

- **Recorded approval required**: every entry in `Ingestion:Sources` must declare `key` (unique lowercase kebab-case), `name`, `feedUrl`, `siteUrl`, `language` (`vi` or `en`), `pollIntervalMinutes` (15 to 1440), `approvedOn` (`YYYY-MM-DD`), `licence` (an SPDX identifier, or `terms` when permission comes from written site terms), and `termsUrl`. Optional fields: `enabled` (default `true`), `excerptPermitted` (default `true`), and `excerptMaxLength` (default `500`). Start-up validation rejects any source missing `approvedOn`, `licence`, or `termsUrl`.
- **Stopping a source**: set `enabled` to `false` or remove the source from configuration to stop polling without deleting stored source or seen-entry history.
- **Polite polling and limits**: requests send `User-Agent: AriadnevFeed/<version> (+https://feed.ariadnev.com)` along with `If-None-Match` and `If-Modified-Since` from stored validators, use a 5-second connect timeout and 20-second total timeout, follow at most 3 `http`/`https` redirects, and enforce a 2 MiB response limit on decompressed bytes. Feeds that publish many items on the first poll enqueue one small event per valid entry while invalid entries are skipped and counted; the outbox publisher drains at its own pace. Failures apply exponential backoff `min(interval * 2^failures, 6 hours)`.
- **Address guard**: the feed fetcher connects directly (`UseProxy = false`) and ignores environment proxy variables (`HTTP_PROXY`, `HTTPS_PROXY`, `ALL_PROXY`) so outbound traffic never bypasses address validation. The HTTP connect callback resolves the target host and refuses loopback, private, link-local, unique-local, and reserved IPv4/IPv6 addresses on the initial request and every redirect hop. `Ingestion:AllowPrivateAddresses` defaults to `false` and fails start-up if set to `true` outside `Development`.
- **Metrics** (meter `AriadnevFeed.Ingestion`) and **traces** (activity source `AriadnevFeed.Ingestion`, span `poll feed source`):
  - `ariadnevfeed.ingestion.fetches` (counter, tag `outcome`: `updated`, `not_modified`, `failed`).
  - `ariadnevfeed.ingestion.entries_discovered` (counter): new or changed entries enqueued.
  - `ariadnevfeed.ingestion.entries_skipped` (counter): invalid entries skipped during parsing.
- **Feed read-model metrics** (meter `AriadnevFeed.Feed`). Each counter moves only after the inbox transaction that applied the event commits, so a rolled-back delivery and its retries are not counted:
  - `ariadnevfeed.feed.items_created` (counter): new feed items stored in `feed.items`.
  - `ariadnevfeed.feed.items_revised` (counter): existing feed items updated by a newer changed revision.
  - `ariadnevfeed.feed.revisions_ignored` (counter): older or unchanged revisions ignored.
- **GitHub client metrics** (meter `AriadnevFeed.Repositories`):
  - `ariadnevfeed.repositories.github.requests` (counter, tags `api` = `graphql`/`search` and `outcome` = `ok`/`rate_limited`/`failed`).
  - `ariadnevfeed.repositories.github.points_remaining` (gauge): GraphQL points left in the hourly window.
  - `ariadnevfeed.repositories.github.token_expires_in_days` (gauge): reported only when GitHub sends the token expiry header.
- **Collection metrics** (same meter):
  - `ariadnevfeed.repositories.candidates` (counter, tags `source` = `search`/`archive`, `outcome` = `admitted`/`resumed`/`displaced`/`skipped`, and `reason` when skipped).
  - `ariadnevfeed.repositories.tracked` (gauge, tag `state`), `ariadnevfeed.repositories.snapshots_written` (counter), `ariadnevfeed.repositories.sweep_coverage` (gauge, 0 to 1), `ariadnevfeed.repositories.sweep_duration` (histogram, seconds) and `ariadnevfeed.repositories.partition_failures` (counter).
  - `ariadnevfeed.repositories.rankings_published` and `ariadnevfeed.repositories.ranking_eligible` (counter and gauge, tag `period` = `day`/`week`/`month`), `ariadnevfeed.repositories.last_publication_age` (gauge, seconds since the latest ranking was published) and `ariadnevfeed.repositories.rankings_late` (counter).
- **Ranking stream metrics** (same meter, API host): `ariadnevfeed.repositories.live.connections` (up-down counter, open streams), `ariadnevfeed.repositories.live.connections_rejected` (counter, streams refused at the cap), `ariadnevfeed.repositories.live.events_sent` (counter, replayed events included) and `ariadnevfeed.repositories.live.watch_failures` (counter, failed polls for a new publication).

## GitHub API access

The Ingestion host reads public repositories from GitHub's GraphQL and Search APIs. It sends one request at a time, stops while fewer than `Repositories:GitHub:PointReserve` (default 500) GraphQL points would be left, waits out secondary limits, connects through `AddressGuard`, follows no redirect and reads at most 5 MiB of an answer. `Repositories:Collection:Enabled` is off by default; Compose and the AppHost turn it on, and the host then refuses to start without a token. Outside `Development` the API address can only be `https://api.github.com/`. `Repositories:ExcludedRepositories` lists `owner/name` entries that must never be tracked ([Repository collection](#repository-collection)).

The token is a fine-grained personal access token with read-only access to public repositories and an expiry date, named `GITHUB_API_TOKEN`. Only the Ingestion host receives it. With `--github-stand-in` the AppHost makes up a development value and points Ingestion at the stand-in, so no real token is needed. Without the stand-in, export it silently before starting Aspire:

```bash
IFS= read -r -s GITHUB_API_TOKEN && export GITHUB_API_TOKEN
```

To rotate it, create the new token in GitHub, store it under the same vault reference, redeploy, confirm that `ariadnevfeed.repositories.github.requests` counts `ok` outcomes, then revoke the old token. The [hosting runbook](docs/runbooks/hosting-on-asus.md#rotation-per-secret-class) gives the deployed steps.

## Repository collection

With `Repositories:Collection:Enabled`, the Ingestion host runs these jobs in order, checking every minute. Days are UTC days. Each run is claimed by one row in `repositories.job_runs`, so a second instance does not repeat it; a run that failed or is incomplete is retried after 15 minutes, and one whose host stopped reporting is taken over after two hours.

1. Make the `star_snapshots` partitions of this month and the next two.
2. Search GitHub for repositories created in the last 30 days with at least 50 stars, and pushed in the last 7 days with at least 500 (`Repositories:Discovery`). Forks, archived, disabled, mirrored and excluded repositories are never tracked, and at most `Repositories:Discovery:Cap` (50,000) are active.
3. With `Repositories:Archive:Enabled`, from 01:00, count the previous day's watch events in [GH Archive](https://www.gharchive.org/) and admit repositories with at least 5 of them and 50 stars.
4. Store one star and fork count for every active repository.
5. Apply the exclusion list, pause repositories that gained fewer than 10 stars in 30 days after 60 days of tracking (`Repositories:Eviction`), delete the snapshots of repositories gone for 30 days, and keep only Mondays in months older than 13 months. A top-1,000 place keeps a repository from being paused or displaced only while it is within the last 30 days.
6. Rank star growth over the last 1, 7 and 30 days, store the top 1,000 of each and record one publication for the day. A window is published only when the day it starts on has star counts, so the monthly ranking appears after 30 days. The job waits until 99% of active repositories have today's count, trying again every 15 minutes; from 06:00 it publishes what was collected and counts it as late.

A paused repository is collected again when a search or GH Archive finds it with at least `Repositories:Eviction:PauseBelowGain` (10) more stars than were last read before the pause. It takes a place under the cap like a new candidate and keeps its history.

An entry in `Repositories:ExcludedRepositories` matches a repository's current name, and for a tracked repository also a former one. The first time a listed name is a candidate, the repository is stored as `excluded`, so the exclusion holds after a rename; it takes no place under the cap. Removing the entry does not lift the exclusion. To restore such a repository, take a database backup and then change its `state` in `repositories.repositories` by hand.

Compose turns on both the collection and the archive; set `Repositories__Archive__Enabled=false` to stop reading GH Archive alone, or `Repositories__Collection__Enabled=false` to stop all six jobs.

## Sign-in

The API hosts an OpenID Connect provider under `/v1/` using OpenIddict and ASP.NET Core Identity (discovery at `/v1/.well-known/openid-configuration`, JWKS at `/v1/.well-known/jwks`, endpoints at `/v1/connect/{authorize,token,userinfo,revoke,endsession}` and `/v1/connect/github/callback`). The local sign-in cookie (`__Host-ariadnev-signin`) is `HttpOnly`, `Secure`, `SameSite=Lax`, `Path=/`, session-only, with a 30-minute absolute lifetime.

- **Local browser rule**: `__Host-` cookies require `Secure`. Chromium and Firefox accept `Secure` cookies on `http://localhost`; Safari does not. Use Chromium or Firefox for local sign-in.
- **Never use production credentials with the local AppHost**: deployed and production environments use their own dedicated OAuth and client credentials that are never entered on a development machine. Use only disposable local or development credentials with the AppHost.
- **Supplying credentials via shell-exported environment variables**: `SecretParameterAliases` maps POSIX environment variables onto the AppHost parameters (`Parameters:web-client-secret` from `Parameters__web_client_secret` or `ARIADNEV_WEB_CLIENT_SECRET`, `Parameters:github-client-id` from `Parameters__github_client_id` or `GITHUB_OAUTH_CLIENT_ID`, `Parameters:github-client-secret` from `Parameters__github_client_secret` or `GITHUB_OAUTH_CLIENT_SECRET`, and `Parameters:github-api-token` from `Parameters__github_api_token` or `GITHUB_API_TOKEN`) whenever the corresponding `Parameters:*` setting is unset. Export the required variables silently in your own interactive shell before starting Aspire. **Never type secret values into the Aspire dashboard parameter prompt**, because the dashboard prompt persists entered values on disk.
- **Development sign-in (GitHub stand-in)**: starts a local GitHub stand-in server (Development only; the API refuses to start outside Development when any `Identity:GitHub:{AuthorizationEndpoint,TokenEndpoint,UserInformationEndpoint}` override is set) that signs in a fixed development member without requiring a GitHub OAuth App. Exporting `ARIADNEV_WEB_CLIENT_SECRET` (or `Parameters__web_client_secret`) silently in your interactive shell and passing `-- --github-stand-in` starts the AppHost without a dashboard parameter prompt and without writing a `Parameters:web-client-secret` key under `~/.aspire/secrets/`:

```bash
IFS= read -r -s ARIADNEV_WEB_CLIENT_SECRET && export ARIADNEV_WEB_CLIENT_SECRET
aspire run --apphost src/AriadnevFeed.AppHost/AriadnevFeed.AppHost.csproj -- --github-stand-in
```

- **Development feed seeding (`--seed-feed`)**: Development-only option (requires `--github-stand-in`; both options fail outside `Development`) that serves a 30-entry fixture RSS 2.0 feed from the stand-in at `/feeds/development.xml` and wires `AriadnevFeed.Ingestion` (`Ingestion:AllowPrivateAddresses=true`, source `stand-in-development-feed`) so `GET /v1/feed/items` spans two pages at the default `limit=20` with a `_links.next` cursor:

```bash
IFS= read -r -s ARIADNEV_WEB_CLIENT_SECRET && export ARIADNEV_WEB_CLIENT_SECRET
aspire run --apphost src/AriadnevFeed.AppHost/AriadnevFeed.AppHost.csproj -- --github-stand-in --seed-feed
```

- **Development repository history (`--seed-repositories`)**: Development-only option (requires `--github-stand-in`; refused outside `Development`, and compiled into Debug builds only) that tracks the stand-in's repositories and writes 40 days of made-up star counts for them, which today's sweep continues. The jobs' rows in `repositories.job_runs` then end as `succeeded`. While it is active, `POST /development/repositories/next-day` on the Ingestion health listener (port 18082) adds one more day of counts and publishes its rankings.

```bash
IFS= read -r -s ARIADNEV_WEB_CLIENT_SECRET && export ARIADNEV_WEB_CLIENT_SECRET
aspire run --apphost src/AriadnevFeed.AppHost/AriadnevFeed.AppHost.csproj -- --github-stand-in --seed-repositories
```

- **Development admin sign-in (`--dev-admin`)**: Development-only option (requires `--github-stand-in`; refused outside `Development`) for trying and checking the admin screens locally. The stand-in's authorize page then asks which account signs in, `Development member` (GitHub id 900001, login `ariadnev-dev`) or `Development admin` (900002, `ariadnev-dev-admin`), and the API gives the admin account the `admin` role at sign-in, so `GET /v1/me` returns `"roles": ["admin"]` for it. The AppHost passes `Identity__DevelopmentAdminGitHubIds__0` to the API. The code that gives the role is compiled into Debug builds only (the container image is a Release build), runs only in `Development`, and only while the stand-in's user endpoint is configured; the API refuses to start when `Identity:DevelopmentAdminGitHubIds` is set in a Release build, outside `Development`, or without the stand-in, and logs a warning for every role it gives. The role stays in the local database until it is reset.

```bash
IFS= read -r -s ARIADNEV_WEB_CLIENT_SECRET && export ARIADNEV_WEB_CLIENT_SECRET
aspire run --apphost src/AriadnevFeed.AppHost/AriadnevFeed.AppHost.csproj -- --github-stand-in --seed-feed --dev-admin
```

- **Real GitHub sign-in (local development OAuth App)**: export `ARIADNEV_WEB_CLIENT_SECRET`, `GITHUB_OAUTH_CLIENT_ID`, `GITHUB_OAUTH_CLIENT_SECRET`, and `GITHUB_API_TOKEN` (or the `Parameters__*` POSIX aliases mapped by `SecretParameterAliases`) silently in your interactive shell, then start the AppHost:

```bash
IFS= read -r -s ARIADNEV_WEB_CLIENT_SECRET && export ARIADNEV_WEB_CLIENT_SECRET
IFS= read -r -s GITHUB_OAUTH_CLIENT_ID && export GITHUB_OAUTH_CLIENT_ID
IFS= read -r -s GITHUB_OAUTH_CLIENT_SECRET && export GITHUB_OAUTH_CLIENT_SECRET
IFS= read -r -s GITHUB_API_TOKEN && export GITHUB_API_TOKEN
aspire run --apphost src/AriadnevFeed.AppHost/AriadnevFeed.AppHost.csproj
```

- **Local disk persistence and cleanup**: Aspire keeps plain copies on disk in two locations:
  - `~/.aspire/secrets/apphost-*/` stores any parameter values entered into the Aspire dashboard prompt.
  - `~/.aspire/dashboard/runs/*/dashboard.db` stores every resource's unmasked environment variables.
  - After any local run using real credentials, stop the AppHost first, then remove only run folders under `~/.aspire/dashboard/runs/` containing an `AriadnevFeed-*` marker and any `~/.aspire/secrets/apphost-*/` folder holding this AppHost's `Parameters:*` keys (without printing values), leaving unrelated Aspire projects untouched:

```bash
aspire stop --apphost src/AriadnevFeed.AppHost/AriadnevFeed.AppHost.csproj
python3 -c '
import json, pathlib, shutil
home = pathlib.Path.home()
for marker in (home / ".aspire/dashboard/runs").glob("*/AriadnevFeed-*"):
    shutil.rmtree(marker.parent, ignore_errors=True)
keys = {"Parameters:web-client-secret", "Parameters:github-client-id", "Parameters:github-client-secret", "Parameters:github-api-token"}
for folder in (home / ".aspire/secrets").glob("apphost-*"):
    for f in folder.glob("*.json"):
        try:
            data = json.loads(f.read_text(encoding="utf-8"))
        except (OSError, ValueError):
            continue
        if isinstance(data, dict) and keys.intersection(data):
            shutil.rmtree(folder, ignore_errors=True)
            break
'
```

- **HTTP `Basic` client authentication (`client_secret_basic`)**: per RFC 6749 section 2.3.1, callers authenticating to `/v1/connect/token` or `/v1/connect/revoke` with HTTP `Basic` authentication must percent-encode both `client_id` and `client_secret` (for example, `+` as `%2B` and `%` as `%25`) before joining them with `:` and Base64-encoding.

## API

All public REST endpoints live under `/v1`, honour `Accept` content negotiation between `application/prs.hal-forms+json` (preferred) and `application/hal+json` (returning `406` Problem Details for unsupported media types and `Vary: Accept` on every response), and return RFC 9457 `application/problem+json` for errors. The build regenerates the [OpenAPI 3.1 contract](api/openapi/v1.json).

| Route | Auth | Description |
|---|---|---|
| `GET /v1` | none | Root resource advertising `_links.self`, templated `_links.feedItems`, `_links.me`, `_links.openidConfiguration`, templated `_links.rankings` and `_links.repositories`, and `_links.liveUpdates` (`type: text/event-stream`). |
| `GET /v1/feed/items` | none | Paginated feed item collection (`cursor`, `limit` 1–50, default 20) ordered newest first by `listedAt` then `id`, with `_embedded.items` and optional `_links.next`. |
| `GET /v1/feed/items/{id}` | none | Feed item detail with `_embedded.source` (`_links.site` to the source site) and `_links.original` (`text/html`) to the publisher article. |
| `GET /v1/rankings/{period}` | none | Latest published ranking for `day`, `week` or `month` by net star gain (`cursor`, `limit` 1–100, default 50; only the first 100 places can be read), with `languages`, `_embedded.entries` (each with `_embedded.repository`) and optional `_links.next`. Answers `404` with problem type `https://feed.ariadnev.com/problems/ranking-not-published` until the period is first published. |
| `GET /v1/rankings/events` | none | Server-sent events (`text/event-stream`, `Cache-Control: no-store`) announcing each ranking publication: `retry: 10000` first, then events with `id` = as-of date, `event: rankings-published` and JSON `data` (`asOf`, `periods`, `publishedAt`). When nothing is replayed, the opening frame also carries `id:` with the newest publication date, so a client that never received an event still reconnects with `Last-Event-ID`. A `: keep-alive` comment every 20 seconds, and the stream completes after 15 minutes less a random share of up to a tenth (never less than one heartbeat interval), so streams opened together do not end together. `Last-Event-ID` replays the publications missed since, at most the last 7; a value that is not a date is ignored. Streams read the newest publications from memory and hold no database connection. `Accept` must allow `text/event-stream` (else `406`). Each instance holds at most 1,000 streams and answers `503` with `Retry-After: 30` beyond that. It also answers `503` with `Retry-After: 30` when it cannot read the publications: a new stream waits at most one poll interval (never more than 10 seconds) for them. Each instance reads the newest publications once at start and every 15 seconds after. `Repositories:Live` sets `PollInterval`, `HeartbeatInterval` (at most 100 s), `MaxLifetime` and `MaxConnections`. |
| `GET /v1/repositories/{owner}/{name}` | none | A tracked repository with its gains, 90-day `trend`, `weeklyRank`, 30-day `weeklyRankHistory` and `dailyNetChange`, and up to four `_embedded.related` repositories. A former name answers with the current name in `_links.self`; an unknown, gone or excluded repository answers `404`, and a malformed owner or name `400`, reported under `errors.owner` or `errors.name`. |
| `GET /v1/repositories/{owner}/{name}/star-history` | none | Up to 366 days of stored star counts, newest window first (`cursor`), with optional `_links.previous` to the older window. |
| `GET /v1/me` | `Bearer` token (`api` scope) | Authenticated current user profile (`id`, `displayName`, `githubLogin`, `avatarUrl`, `roles`, `_links.self`). `roles` lists the names of the roles the account holds in ordinal order and is empty for a member without one; nothing in production assigns a role yet. |

```bash
curl --fail -H 'Accept: application/prs.hal-forms+json' 'http://localhost:18081/v1'
curl --fail -H 'Accept: application/prs.hal-forms+json' 'http://localhost:18081/v1/feed/items?limit=5'
curl --fail -H 'Accept: application/hal+json' 'http://localhost:18081/v1/feed/items/<item-id>'
curl --fail -H 'Accept: application/prs.hal-forms+json' 'http://localhost:18081/v1/rankings/week?limit=100'
curl --fail -H 'Accept: application/prs.hal-forms+json' 'http://localhost:18081/v1/repositories/<owner>/<name>'
curl --fail -N -H 'Accept: text/event-stream' 'http://localhost:18081/v1/rankings/events'
curl --fail -H 'Accept: application/prs.hal-forms+json' -H "Authorization: Bearer $ACCESS_TOKEN" 'http://localhost:18081/v1/me'
```

- **Pagination**: `cursor` is opaque (maximum 200 characters); clients follow `_links.next.href` until it is absent on the last page. Cursors remain valid while new items arrive at the head of the feed.
- **Pagination of rankings and star history**: a ranking cursor keeps every page of a walk on the same published run; a star-history cursor names the end of the next older window. A cursor that is well formed but names a ranking run that is no longer published, a place past the hundredth, or a star-history window outside the repository's stored history answers `400`.
- **Caching**: `GET /v1`, `GET /v1/feed/items`, and `GET /v1/feed/items/{id}` send `Cache-Control: public, max-age=60` with a strong `ETag` and return `304 Not Modified` when `If-None-Match` matches. Rankings and repositories send `max-age=300` and star history `max-age=3600`, with the same `ETag` handling. `GET /v1/me` sends `Cache-Control: private, no-store`, `Vary: Authorization, Accept`, and no `ETag`.

## Dependency licences

NuGet dependency versions are in [Directory.Packages.props](Directory.Packages.props) and each project's lock file. The scripts inspect restored dependencies against the shared policy. Fractions embeds the BSD-2-Clause text. The licence check verifies the archive's licence file by SHA-256.

| Standalone dependency | Version | Licence |
|---|---|---|
| .NET SDK | 10.0.405, pinned in global.json | MIT |
| Aspire CLI | 17.0.0 | MIT |
| dotnet-ef | 10.0.16 | MIT |
| PostgreSQL with pgvector | PostgreSQL 18, pgvector 0.8.7 | PostgreSQL |
| Valkey | 9.2.0 | BSD-3-Clause |
| RabbitMQ management | 4.3.7 | MPL-2.0 |
| Grafana OTEL LGTM | 0.41.1 | Apache-2.0 image project, AGPL-3.0 components |
| k6 | 2.4.0 | AGPL-3.0 |
| oasdiff | 1.39.0 | Apache-2.0 |
| Spectral | 6.17.1 | Apache-2.0 |
| actions/setup-dotnet | 6.1.0 | MIT |

The Git hooks and shared GitHub Actions tooling are documented in the [workspace rulebook](https://github.com/bavanchun/ariadnev-feed/blob/develop/docs/rules/dependencies-and-licences.md).
