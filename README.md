# AriadnevFeed backend

[Tiếng Việt](docs/vi/_root/README.md)

The backend runs a REST API and a gRPC ingestion host on .NET 10. Both use the Platform module. Aspire starts the local instances of PostgreSQL, Valkey, RabbitMQ, Grafana LGTM, and both hosts.

## Set up

Use the .NET SDK feature band in [global.json](global.json), Docker, Aspire CLI 17.0.0, oasdiff 1.39.0, k6 2.4.0, Python 3, and the hook tools listed in the workspace rulebook. CI uses SDK 10.0.404.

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

The API listens at `http://localhost:18081`. The ingestion gRPC and HTTP health endpoints use ports `18085` and `18082`. The Aspire dashboard opens separately and lists the container and telemetry endpoints. The API serves Scalar in Development at `/v1/reference`.

```bash
curl --fail -H 'Accept: application/prs.hal-forms+json' http://localhost:18081/v1
curl --fail http://localhost:18081/v1/health
curl --fail http://localhost:18082/v1/health
k6 run load/smoke.js
```

Aspire supplies the PostgreSQL, Valkey and RabbitMQ connection strings. The AppHost takes a PostgreSQL archive in `.local/backups/` and checks that `pg_restore` can read it before applying migrations. For a separately managed database, back it up and verify the archive first, then run the ingestion host with `--migrate` and the appropriate `ConnectionStrings__platform` setting.

## Verify

```bash
dotnet build AriadnevFeed.slnx -warnaserror
dotnet format --verify-no-changes
dotnet test --solution AriadnevFeed.slnx
git diff --exit-code -- api/openapi/v1.json
bash tools/check-packages.sh
bash tools/check-licences.sh
```

Building the API generates the [OpenAPI 3.1 contract](api/openapi/v1.json). Run integration tests with Docker running. The contract tests call oasdiff from `PATH`.

## Dependency licences

NuGet dependency versions are in [Directory.Packages.props](Directory.Packages.props) and each project's lock file. The scripts inspect restored dependencies against the shared policy. Fractions embeds the BSD-2-Clause text. The licence check verifies the archive's licence file by SHA-256.

| Standalone dependency | Version | Licence |
|---|---|---|
| .NET SDK | 10.0.404 in CI | MIT |
| Aspire CLI | 17.0.0 | MIT |
| dotnet-ef | 10.0.15 | MIT |
| PostgreSQL with pgvector | PostgreSQL 18, pgvector 0.8.7 | PostgreSQL |
| Valkey | 9.2.0 | BSD-3-Clause |
| RabbitMQ management | 4.3.7 | MPL-2.0 |
| Grafana OTEL LGTM | 0.41.1 | Apache-2.0 image project, AGPL-3.0 components |
| k6 | 2.4.0 | AGPL-3.0 |
| oasdiff | 1.39.0 | Apache-2.0 |
| Spectral | 6.17.1 | Apache-2.0 |
| actions/setup-dotnet | 6.1.0 | MIT |

The Git hooks and shared GitHub Actions tooling are documented in the [workspace rulebook](https://github.com/bavanchun/ariadnev-feed/blob/develop/docs/rules/dependencies-and-licences.md).
