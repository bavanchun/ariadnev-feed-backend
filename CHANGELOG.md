# Changelog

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

## v0.1.0


### Features

- Scaffold the .NET solution and delivery checks (#1)


### Maintenance

- Initialize repository

- Re-sync the policy bundle from the workspace (#11)

- Generate the 0.1.0 changelog

