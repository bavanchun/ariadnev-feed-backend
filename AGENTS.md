# AriadnevFeed backend

Read [the shared core rules](.policy/core.md) and the workspace's [backend rules](https://github.com/bavanchun/ariadnev-feed/blob/develop/docs/rules/backend-architecture.md) before changing this repo. The workspace owns the rulebook and the policy bundle.

- `src/` contains the .NET 10 solution layers, the REST API, the ingestion gRPC host and the development AppHost. Keep the shared layers independent of the hosts and split them by module.
- The Platform module owns the `platform` schema. Write state and its outbox events in the same transaction. Consumers record the delivery ID and apply database changes in the same transaction.
- `tests/` contains the unit, integration, architecture and API contract projects. Integration tests use real services through Testcontainers.
- Build the API to regenerate `api/openapi/v1.json`. Follow the workspace API contract process when changing the public API.
- Follow the [README](README.md) to run the AppHost, check dependencies, and verify locally before pushing. Update the English and Vietnamese docs together.
