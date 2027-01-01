---
title: Self-hosting
description: Where the install guides live — Docker Compose, the Helm chart, running the images yourself — and the NuGet packages for custom-task workers.
sidebar:
  order: 9
---

Fleans runs from released container images. Pick the guide for where you run it:

- [Self-host with the Helm chart](/fleans/guides/self-host-helm/) — Kubernetes. The chart is
  published as a GitHub Release asset (`fleans-<version>.tgz`). It refuses to render until you choose
  between an identity provider and running without authentication:
  [Quick install](/fleans/guides/self-host-helm/#2-quick-install) has the command. The guide lists what the chart deploys, its
  values, the production checklist and the security defaults.
- [Self-host with Docker Compose](/fleans/guides/self-host-docker-compose/) — the release's
  Compose bundle on one host.
- [Deployment → Running the containers yourself](/fleans/reference/deployment/#running-the-containers-yourself)
  — ports, roles and the minimum settings per process, for ECS, Nomad, VMs or plain Docker.
- [Simplest start: one PostgreSQL](/fleans/guides/topology-single-postgres/) and
  [Recommended for scale](/fleans/guides/topology-scalable/) — the two reference layouts.
- [Upgrading](/fleans/guides/upgrading/) — moving to a new release before 1.0.

## Requirements

What each way of running Fleans needs, and the versions its own files ship with. Images are
`linux/amd64` and `linux/arm64`.

| You need | Docker Compose bundle | Helm chart | Your own containers |
|---|---|---|---|
| Runtime | Docker with Compose v2 | Kubernetes 1.27+, Helm 3.12+ | Any OCI runtime |
| PostgreSQL | `postgres:18.3`, in the bundle | `postgres:16` (`postgres.enabled`) or your own | Your own, or SQLite on a volume for one silo |
| Redis | `redis:8.6`, in the bundle | `redis:7-alpine` (`redis.enabled`) or your own | Optional: only when a clustering, reminders or streaming provider is Redis — see [Configuration](/fleans/reference/configuration/) |
| Kafka | — | Your own, optional (`streaming.provider=Kafka`) | Optional: the stream provider of the [scalable layout](/fleans/guides/topology-scalable/), instead of Redis |
| Citus | — | — | Optional, for the [scalable layout](/fleans/guides/topology-scalable/) (`citusdata/citus:12.1` in its example) |
| Browser | HTTPS access to [public CDNs](#browser-access) | same | same |

A custom-task worker built on [`Fleans.ExternalTasks.Sdk`](#worker-packages-on-nuget) targets
**.NET 11** (`net11.0`); a worker in another language needs only gRPC over HTTP/2 — see
[External workers](/fleans/guides/external-workers/). The engine images carry their own runtime.

Which of these versions are tested, which component versions work together and which releases get
fixes: [Versioning and support](/fleans/reference/versioning-and-support/). The licence is
[there too](/fleans/reference/versioning-and-support/#licence).

### Browser access

The admin UI loads part of itself from public CDNs, in the **browser**, not in the cluster. Every
browser that opens the admin UI needs HTTPS access to:

| Host | What it serves | Without it |
|---|---|---|
| `unpkg.com` | The BPMN editor and diagram viewer (`bpmn-js`) | **The editor and the instance diagrams don't work**: the editor stays on *Loading diagram* and shows *An unhandled error has occurred* |
| `cdn.jsdelivr.net` | Automatic layout of a diagram without coordinates | Auto-layout fails |
| `fonts.googleapis.com`, `fonts.gstatic.com` | Fonts | The browser's own fonts are used |

There is no setting that moves these files, so on an air-gapped network Fleans runs with the REST API,
the [`fleans` CLI](/fleans/guides/gitops/) and the MCP server, but without a working editor. Serving
them from the image is tracked in [#1217](https://github.com/nightBaker/fleans/issues/1217). If a
reverse proxy adds a `Content-Security-Policy`, allow the hosts there: `unpkg.com` in `script-src`,
`style-src` and `font-src`, `cdn.jsdelivr.net` in `script-src`, `fonts.googleapis.com` in `style-src`
and `fonts.gstatic.com` in `font-src`.

## Worker packages on NuGet

Fleans publishes [`Fleans.ExternalTasks.Sdk`](https://www.nuget.org/packages/Fleans.ExternalTasks.Sdk/) to nuget.org on every tagged GitHub Release. It is the supported way to write a custom-task worker in .NET: a plain generic host that connects to the API over gRPC, with no Orleans dependency and no engine source dependency. It is not needed to run the engine itself.

| Package | Holds |
|---|---|
| [`Fleans.ExternalTasks.Sdk`](https://www.nuget.org/packages/Fleans.ExternalTasks.Sdk/) | `ExternalTaskHandler`, `ExternalTaskFailedException`, `ExternalTaskParameterSchema`, `ExternalTaskVisibility`, `ExternalTaskVariables`, `AddFleansExternalTaskWorker`, `AddExternalTaskHandler<T>`, and the protocol file under `protos/`. |
| [`Fleans.Plugins.RestCaller`](https://www.nuget.org/packages/Fleans.Plugins.RestCaller/) | Not an engine package: released from [fleans-plugins](https://github.com/nightBaker/fleans-plugins) on the same version track. The `<serviceTask type="rest-call">` handler. |

`Fleans.Worker`, `Fleans.Application.Abstractions` and `Fleans.Domain.Abstractions` are no longer published.

The same releases publish the [`Fleans.Cli`](https://www.nuget.org/packages/Fleans.Cli/) dotnet tool, the `fleans` command that deploys BPMN files from git. See [GitOps: deploy BPMN from git](/fleans/guides/gitops/).

### Starter template

The **[`fleans-custom-worker-example`](https://github.com/nightBaker/fleans-custom-worker-example)** GitHub template is the supported scaffolding. Click *Use this template* to start your own worker repo.

### How to consume them

```xml
<Project Sdk="Microsoft.NET.Sdk.Worker">
  <PropertyGroup>
    <TargetFramework>net11.0</TargetFramework>
    <ImplicitUsings>enable</ImplicitUsings>
    <Nullable>enable</Nullable>
  </PropertyGroup>
  <ItemGroup>
    <PackageReference Include="Fleans.ExternalTasks.Sdk" Version="1.0.5-beta" />
    <PackageReference Include="Fleans.Plugins.RestCaller" Version="1.0.5-beta" />
  </ItemGroup>
</Project>
```

`Program.cs`:

```csharp
using Fleans.ExternalTasks.Sdk;
using Fleans.Plugins.RestCaller;        // the rest-call handler (fleans-plugins)

var builder = Host.CreateApplicationBuilder(args);
builder.Services.AddFleansExternalTaskWorker();
builder.Services.AddRestCallerPlugin();
builder.Build().Run();
```

Run it with `Fleans__ExternalTaskWorker__EngineUrl` set to the API's URL, and `<bpmn:serviceTask type="rest-call">` activities reach it. See [Custom Tasks](/fleans/concepts/custom-tasks/) for the handler authoring guide and [Hosting workers](/fleans/guides/custom-worker-host/) for production.

### Release cadence

The package is published by [`.github/workflows/nuget-publish.yml`](https://github.com/nightBaker/fleans/blob/main/.github/workflows/nuget-publish.yml) when a `v*` tag is pushed (plugin packages such as `Fleans.Plugins.RestCaller` are published from fleans-plugins), on the engine's version track.

### Package integrity & signatures

Every Fleans package you install from nuget.org carries nuget.org's **repository signature**. nuget.org applies this signature **server-side, when it accepts the upload** — it is not produced by the Fleans build, and it is present on the package you restore, not on a locally-packed `.nupkg`. The repository signature chains to a root that .NET trusts by default, so you can verify any restored Fleans package:

```bash
# Resolve the package, then verify the signature on the restored .nupkg in your global packages cache.
dotnet add package Fleans.ExternalTasks.Sdk --version 1.0.5-beta
dotnet nuget verify --all \
  ~/.nuget/packages/fleans.externaltasks.sdk/1.0.5-beta/fleans.externaltasks.sdk.1.0.5-beta.nupkg

```

`verify --all` exits `0` and reports a valid **repository** signature; it fails (`NU3004`) if the package is unsigned or has been tampered with after nuget.org signed it.

**What this guarantees, and what it does not.** The repository signature gives you **integrity** — the package is exactly what nuget.org accepted and has not been altered in transit or on the feed. It does **not** assert *publisher* identity: it proves nuget.org holds the package, not that the Fleans project specifically signed it. For a pre-1.0 project this is a deliberate trade-off — repository signing delivers the tamper-resistance most consumers need at zero setup, and **publisher (author) signing** is a planned follow-up ([#728](https://github.com/nightBaker/fleans/issues/728)) for when publisher-authenticated signatures become worth the certificate onboarding. Until then, no project-managed signing certificate or per-consumer trust step is required.
