# AriadnevFeed backend

Read [the shared core rules](.policy/core.md) and the workspace's [backend rules](https://github.com/bavanchun/ariadnev-feed/blob/develop/docs/rules/backend-architecture.md) before changing this repo. The workspace owns the rulebook and the policy bundle.

## Solution layout

- `src/` contains the .NET 10 solution layers (`Domain`, `Application`, `Infrastructure`), generated protobuf `Contracts`, `ServiceDefaults`, the REST `Api` host, the gRPC `Ingestion` host, and the local development `AppHost`. Keep the shared layers independent of the hosts and split by module.
- `tests/` contains the unit (`Domain.Tests`, `Application.Tests`), integration (`Api.IntegrationTests`, `Ingestion.IntegrationTests`), architecture (`ArchitectureTests`), and API contract (`Api.ContractTests`) projects, plus test support (`Support/GitHubStandIn`, `Support/PlatformContainers.cs`). Integration tests run against real PostgreSQL, Valkey, and RabbitMQ instances via Testcontainers.
- Build the API to regenerate `api/openapi/v1.json`. Follow the workspace API contract process when changing the public API.

## Modules and schema ownership

All modules share one PostgreSQL database. Each module owns one schema, stores its own EF Core migration history table (`<schema>.__ef_migrations`), and enlists in a single scoped PostgreSQL transaction (`UnitOfWork`) over a shared `ModuleConnection`.

| Module | Schema | `DbContext` | Owns | Loaded by |
|---|---|---|---|---|
| `Platform` | `platform` | `PlatformDbContext` | Transactional outbox (`outbox_messages`), idempotent inbox (`inbox_messages`), shared `UnitOfWork`, `DatabaseMigrator`, RabbitMQ messaging, health and readiness checks | `Api`, `Ingestion` (messaging consumer/publisher in `Ingestion`) |
| `Ingestion` | `ingestion` | `IngestionDbContext` | Approved RSS/Atom feed sources (`sources`), seen entry hashes (`seen_entries`), SSRF-guarded HTTP fetcher (`HttpFeedFetcher`), syndication parser, `SourcePollingService` | `Ingestion` |
| `Feed` | `feed` | `FeedDbContext` | Event-driven read model (`sources`, `items`), `FeedEntryDiscoveredProcessor` inbox handler, keyset-paginated read queries (`ListFeedItems`, `GetFeedItem`) | `Api` (`AddFeedModule`), `Ingestion` (`AddFeedModule` + `AddFeedConsumer`) |
| `Identity` | `identity` | `IdentityDbContext` | ASP.NET Core Identity tables, OpenIddict tables, Data Protection keys (`data_protection_keys`), GitHub sign-in via OpenIddict client, OIDC server, current-user queries | `Api` (`AddApiIdentity` -> `AddIdentityModule`) |
| `Repositories` | `repositories` | `RepositoriesDbContext` | Storage for repository growth rankings: tracked repositories, name aliases, `star_snapshots` partitioned by month (no default partition), job runs, ranking runs, entries and publications; the GitHub client (`GitHubClient`, registered by `AddRepositoriesGitHubClient` in `Ingestion` only); discovery, daily snapshot, upkeep and ranking commands with their stores and the GH Archive reader (`AddRepositoriesCollection`, `Ingestion` only) | `Api`, `Ingestion` (`AddRepositoriesModule`) |

Keep these boundaries intact:
- Write module state changes and outbox events in the same transaction (`UnitOfWork`). Consumers record the delivery ID in `platform.inbox_messages` and apply database changes in the same transaction.
- Only `PlatformDbContext` maps outbox and inbox entities. Each module `DbContext` maps tables exclusively inside its own schema.
- Outbound requests share `src/AriadnevFeed.Infrastructure/Outbound/`: `AddressGuard` blocks non-public addresses at connect time and `OutboundHttp` caps how much of an answer is read.
- `Feed` reads no `ingestion` tables; it updates its read model only from `ingestion.feed-entry-discovered.v1` events.

## Where registrations live

- **Module DI extensions**:
  - `src/AriadnevFeed.Infrastructure/Platform/PlatformServices.cs` (`AddPlatform`, `AddPlatformMessaging`)
  - `src/AriadnevFeed.Infrastructure/Ingestion/IngestionServices.cs` (`AddIngestionModule`)
  - `src/AriadnevFeed.Infrastructure/Feed/FeedServices.cs` (`AddFeedModule`, `AddFeedConsumer`)
  - `src/AriadnevFeed.Infrastructure/Identity/IdentityServices.cs` (`AddIdentityModule`)
  - `src/AriadnevFeed.Infrastructure/Repositories/RepositoriesServices.cs` (`AddRepositoriesModule`, `AddRepositoriesGitHubClient`, `AddRepositoriesCollection`)
  - `src/AriadnevFeed.Api/Identity/IdentityServiceExtensions.cs` (`AddApiIdentity`, OpenIddict server/client, cookie and bearer auth, startup guard)
- **Host composition and endpoints**:
  - `src/AriadnevFeed.Api/Program.cs` wires `AddPlatform`, `AddFeedModule`, `AddRepositoriesModule`, `AddApiIdentity`, `MapHealthEndpoints`, `MapReadinessEndpoint`, `MapIdentityEndpoints`, `MapFeedEndpoints`, and `MapCurrentUserEndpoint`.
  - `src/AriadnevFeed.Ingestion/IngestionHost.cs` wires `AddPlatform`, `AddPlatformMessaging`, `AddIngestionModule`, `AddFeedModule`, `AddRepositoriesModule`, `AddRepositoriesGitHubClient`, `AddRepositoriesCollection`, `AddFeedConsumer`, `SourcePollingService`, `RepositoryCollectionService` (discovery, daily star snapshots and rankings), `MapHealthEndpoints`, `MapReadinessEndpoint`, and gRPC `StatusService`.
- **Migrations**: each module keeps migrations under `src/AriadnevFeed.Infrastructure/<Module>/Migrations/`. `DatabaseMigrator` discovers every `IModuleDbContext` in `AriadnevFeed.Infrastructure` by reflection, migrating `platform` first and remaining schemas alphabetically. `tools/check-migrations.sh` checks every discovered context for pending model changes.

## Add a module context

1. Create `<Module>DbContext : DbContext, IModuleDbContext` under `src/AriadnevFeed.Infrastructure/<Module>/` with `public static string Schema => "<schema>";`.
2. In `OnModelCreating`, call `modelBuilder.HasDefaultSchema(Schema)`, map every table inside `Schema` (never map outbox or inbox entities outside `PlatformDbContext`), and configure application-generated UUID v7 primary keys with `ValueGeneratedNever()`.
3. Add a design-time factory `<Module>DbContextFactory : IDesignTimeDbContextFactory<<Module>DbContext>` that passes `ModuleDbContextRegistration.CreateDesignTimeOptions<<Module>DbContext>()` to the context constructor.
4. Register the context inside the module's DI extension via `services.AddModuleDbContext<<Module>DbContext>()` so it binds to the scoped `ModuleConnection` and enlists automatically in `UnitOfWork` transactions.
5. Add the initial EF Core migration with the explicit context name:

```bash
dotnet ef migrations add Create<Module>Schema \
  --context <Module>DbContext \
  --project src/AriadnevFeed.Infrastructure \
  --output-dir <Module>/Migrations
```

6. Wire the module's DI extension in `src/AriadnevFeed.Api/Program.cs` and/or `src/AriadnevFeed.Ingestion/IngestionHost.cs`. `DatabaseMigrator`, `tools/check-migrations.sh`, and `SchemaOwnershipTests` automatically pick up the new context.

## Running and verifying

Follow the [README](README.md) for local AppHost startup, public `/v1` feed and current-user endpoints, OpenID Connect sign-in endpoints (`/v1/connect/*` and `/v1/.well-known/*`), messaging operations, dependency/licence checks, and local verification before pushing. Update the English and Vietnamese docs together.
