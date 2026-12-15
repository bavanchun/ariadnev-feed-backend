# Changelog

## v0.6.0


### Features

- Serve rankings, repositories and star history over the API (#86)

- Stream ranking publications over server-sent events (#87)

## v0.5.0


### Features

- Add the repositories module and snapshot storage (#78)

- Add the GitHub client, token handling and development stand-in (#80)

- Discover repositories and take daily star snapshots (#81)

- Compute and publish daily star growth rankings (#83)


### Fixes

- Count and restore the repositories schema (#79)

- Resume paused repositories that grow again and keep exclusions through renames (#82)

## v0.4.0


### Documentation

- Record the production tunnel and sign-in setup (#54)

- Run the preflight before the rehearsal (#75)


### Features

- Add development feed seed option to the stand-in (#56)

- List the account's roles in the current user response (#68)

- Offer a development admin account in the GitHub stand-in (#71)


### Fixes

- Honour launch profile environment for stand-in guard (#57)

- Confine host secret files to tmpfs (#63)

- Move ASP.NET Core and EF Core packages to 10.0.16 for security advisories (#66)

- Count read-model items only after the inbox transaction commits (#70)

- Move the .NET runtime image and SDK pin to 10.0.16 (#72)

- Pin the host scripts to the native Docker engine (#73)

- Move the feed subnets out of the Docker address pool (#74)


### Maintenance

- Split runner labels into light and heavy (#55)

- Prepare the backend host bundle for ASUS (#58)

- Add feed-scoped ASUS firewall (#62)

- Update dependency rabbitmq.client to 7.3.0 (#60)

- Update dependency scalar.aspnetcore to 3.5.0 (#61)

- Update dependency meziantou.analyzer to 3.0.353 (#64)

- Update dependency anglesharp to 1.11.1 (#59)

- Update dependency grpc.tools to 2.86.0 (#65)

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

