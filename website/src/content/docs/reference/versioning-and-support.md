---
title: Versioning and support
description: What a Fleans version number means, which releases get fixes, which engine, SDK, chart and plugin versions work together, and which PostgreSQL, Redis, Kafka and Kubernetes versions are shipped and tested.
---

Fleans is a **pre-release** product. This page says what that means for upgrades, fixes and
compatibility today. It describes current practice, not a commercial support agreement.

## Version numbers

Fleans uses [semantic versioning](https://semver.org/): `MAJOR.MINOR.PATCH`, optionally followed by
a pre-release suffix such as `-beta`.

- **`1.0.x-beta` builds are pre-releases.** In semver a suffix makes a version a pre-release, and
  `1.0.1-beta` sorts *after* `1.0.0`; that does not make it a general-availability (GA) release.
  Every release so far is a pre-release.
- **GA** is the first release **without** a pre-release suffix. Wherever these docs say "until
  1.0.0", they mean "until the 1.0.0 GA release": every `1.0.x-beta` build is on the pre-release
  side of that line.
- **One version for everything.** A release tag `vX.Y.Z[-suffix]` publishes the engine images
  (`fleans-api`, `fleans-worker`, `fleans-web`, `fleans-mcp`), the Helm chart (its `version` and
  `appVersion` both equal the release), the Compose bundle and the `Fleans.ExternalTasks.Sdk`
  NuGet package. The [ready-made plugins](https://github.com/nightBaker/fleans-plugins) (packages
  and the `fleans-plugins` image) are released on the same version track.

## What may break

**Before GA (every release so far):**

- Any release may change database schemas, journal events, grain state and stream payloads in
  place. Nothing converts what an older release wrote: **a new release starts on fresh, empty
  stores** — see [Upgrading](/fleans/guides/upgrading/).
- The REST API, configuration keys and Helm values may change in any release. Changes are listed
  in the release notes.
- Mixing engine images of two releases in one cluster is not supported. Pin every image and the
  chart to one release and change them together.

**From GA on:** the upgrade path between GA releases, the support window and the deprecation
notice period will be published on this page with the GA release. Until then, nothing on this
site promises them.

## Which releases get fixes

Only the **latest release** gets fixes. There are no maintenance branches and no backports: a fix
ships in the next release, and since that release starts on fresh stores (above), plan your
upgrades so that you can move to it.


## Where changes are announced

- **[GitHub Releases](https://github.com/nightBaker/fleans/releases)** — the notes of each
  release list its changes, including breaking ones. Watch the repository's releases to be
  notified.
- **[Road to 1.0.0](/fleans/roadmap/v1/)** — what is planned before GA.

There is no separate deprecation period before GA: a breaking change is announced in the release
notes of the release that makes it.

## Compatibility between components

| Component | Works with | Notes |
| --- | --- | --- |
| Engine images | the same release only | One cluster runs one release. |
| Helm chart | the engine images of its `appVersion` | The chart defaults `image.tag` to its `appVersion`. |
| Compose bundle | the images of its release | The bundle pins every image tag. |
| `Fleans.ExternalTasks.Sdk` workers | the engine release of the same version | Workers talk to the engine over the versioned gRPC protocol `fleans.externaltasks.v1` and are not part of the cluster, so they don't have to be redeployed in the same second as the engine. A worker built with SDK *N* is **expected** to work against engine *N−1* and *N+1* while the protocol stays `v1` — for example during the [side-by-side switch](/fleans/guides/upgrading/#before-you-switch) — but no such combination is tested. Release notes say when a release changes the protocol. |
| Ready-made plugins (`fleans-plugins`) | the engine release of the same version | Built against the SDK of that release. |

## Dependency versions

"Shipped" is the version a released artifact runs out of the box; "tested" is what the
repository's automated tests run against. Other versions may work but are not tested.

| Dependency | Shipped | Tested in CI | Notes |
| --- | --- | --- | --- |
| .NET runtime | .NET 11 in every image | .NET 11 | `Fleans.ExternalTasks.Sdk` targets `net11.0`, so a worker built on it needs .NET 11. |
| PostgreSQL | `postgres:18.3` (Compose bundle), `postgres:16` (Helm chart) | PostgreSQL 16 (integration tests), 18.3 (end-to-end tests, which run the Aspire AppHost the Compose bundle is published from) | Any managed PostgreSQL 16 or later is expected to work. |
| Citus (sharded journal) | — | Citus 12.1 on PostgreSQL 16 | Optional; see [Persistence](/fleans/reference/persistence/#citus). |
| Redis | `redis:8.6` (Compose bundle), `redis:7-alpine` (Helm chart) | Redis 8.6 (end-to-end tests) | Optional: only when a clustering, reminders or streaming provider is Redis. The chart's Redis 7 is not tested separately. |
| Kafka | — | Confluent Platform 7.6 (Apache Kafka 3.6), one broker | Optional streaming provider; its failure modes are [not tested yet](/fleans/reference/streaming/#production-readiness-gaps). |
| Kubernetes | — | chart rendered with `helm template` only | Requirement: Kubernetes 1.27 or later. No Kubernetes version is tested end to end. |
| Helm | — | Helm 3.14 (`helm lint` / `helm template`) | Requirement: Helm 3.12 or later. |


The versions the released artifacts ship are also listed on
[Run in production](/fleans/reference/self-hosting/).
