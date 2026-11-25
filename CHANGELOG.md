# Changelog

## v0.3.3


### Fixes

- Ignore stopped cloudflared in private health waits

## v0.3.2


### Fixes

- Relink tunnel user unit before enabling


### Maintenance

- Update changelog for v0.3.2

## v0.3.1


### Fixes

- Preserve readable release worktree modes and read nested cert expiry


### Maintenance

- Generate the 0.3.1 changelog

## v0.3.0


### Features

- Trust the tunnel proxy and run the hosts in containers (#36)

- Load secrets from files and roll certificates over (#37)

- Rate-limit public and sign-in routes (#38)

- Add the production compose stack for the HP host (#41)

- Add PostgreSQL backups and restore checks (#42)

- Deploy tagged releases and supervise the stack with systemd (#43)

- Add the production sign-in check and the host audit timer (#44)


### Maintenance

- Update dependency dotnet-sdk to v10.0.404 (#30)

- Pin the exact .NET SDK and read it from global.json (#35)

- Run workflows on self-hosted runners with draft PR gating (#39)

- Add pinned container images for the api and ingestion hosts (#40)

- Generate the 0.3.0 changelog

## v0.2.0


### Documentation

- Record the first backend slice and GitHub sign-in (#27)

- Update the local sign-in guide and credential handling (#31)


### Features

- Share one transaction across module databases (#19)

- Poll approved RSS sources into the outbox (#21)

- Sign in with GitHub through OpenIddict (#22)

- Add feed item read model (#23)

- Expose feed items and current user endpoints (#25)


### Fixes

- Retry transient failures, park unpublishable outbox rows and carry trace context (#17)

- Keep dependency checks off the public health route (#18)

- Harden messaging retries and HAL negotiation (#24)

- Harden feed fetching, identity startup, and OpenAPI cache metadata (#26)

- Classify statusless HTTP request errors and socket failures as transport failures (#28)


### Maintenance

- Generalise the HAL-FORMS resource layer (#15)

- Configure Renovate (#16)

- Sync the shared policy bundle for font licences (#20)

- Sync the policy bundle for the commit subject limit (#32)

- Generate the 0.2.0 changelog

## v0.1.0


### Features

- Scaffold the .NET solution and delivery checks (#1)


### Maintenance

- Initialize repository

- Re-sync the policy bundle from the workspace (#11)

- Generate the 0.1.0 changelog

