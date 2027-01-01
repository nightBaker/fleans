---
title: Choose How to Run Fleans
description: Pick Docker Compose, Helm or your own containers, pick a layout, and check what each one needs.
sidebar:
  order: 9
---

Two choices: where it runs, and which layout. Nothing needs to be built; every option uses the released
container images.

## Where it runs

| You have | Use | Guide |
|---|---|---|
| One host with Docker | The release's Compose bundle | [Docker Compose](/fleans/guides/self-host-docker-compose/) |
| Kubernetes | The Helm chart, attached to each GitHub Release | [Helm chart](/fleans/guides/self-host-helm/) |
| Kubernetes without Helm on the install path | Manifests rendered from the chart | [Raw manifests](/fleans/reference/deployment/#path-2--kubernetes-raw-manifests-via-helm-template) |
| ECS, Nomad, VMs or plain Docker | The images, started by your own tooling | [Running the containers yourself](/fleans/reference/deployment/#running-the-containers-yourself) |

## Which layout

| You need | Layout |
|---|---|
| The fewest parts to run, and one engine container is enough | [One PostgreSQL](/fleans/guides/topology-single-postgres/): no Redis, no Kafka |
| More than one engine container, for load or for availability | [Scalable](/fleans/guides/topology-scalable/): Kafka streams, the journal on its own database |

Start with one PostgreSQL if you are not sure. You can
[scale out in place](/fleans/guides/topology-scalable/#scale-out-in-place-same-release) later.

## Before you go live

- [Turn on sign-in](/fleans/reference/authentication/): the Compose bundle starts without it.
- [Set up backups](/fleans/guides/backup-restore/).
- [Send logs, metrics and traces](/fleans/guides/configuring-observability/) to your own tools.
- Read [Upgrading](/fleans/guides/upgrading/): until 1.0, a new release starts on empty databases.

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

A custom-task worker built on [`Fleans.ExternalTasks.Sdk`](/fleans/guides/custom-worker-host/#nuget-packages) targets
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
