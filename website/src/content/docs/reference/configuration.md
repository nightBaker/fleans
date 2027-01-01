---
title: Configuration
description: How to change a Fleans setting, which settings to change for common goals, and every configuration key with its default.
sidebar:
  order: 0
---

Every setting is an environment variable on a Fleans container. Settings are read at startup, so restart
the container after a change. Most invalid values stop the process at startup, with a message that names
the key.

## How to change a setting

| You run | Put the setting in | Apply it |
|---|---|---|
| Compose bundle | `.env`, for [the variables listed there](/fleans/guides/self-host-docker-compose/#3-env-reference). Anything else in [`docker-compose.override.yaml`](/fleans/guides/self-host-docker-compose/#overriding-what-env-cannot-reach) | `docker compose up -d` |
| Helm chart | The [chart value](/fleans/guides/self-host-helm/#3-valuesyaml-reference), if there is one. Otherwise `extraEnv` | `helm upgrade` with your values file |
| Your own containers | The container's environment, for example `docker run -e` | Restart the container |

The **Set on** column in the tables below says which processes read a key:

| Set on | Process |
|---|---|
| **All** | Every Fleans process: API, Worker, Web and MCP. Use the same value on each. |
| **Silos** | The processes that run the engine: `fleans-worker`, and `fleans-api` in any role except `Api`. Use the same value on each. |
| **API** | `fleans-api`, in any role |
| **Worker** | `fleans-worker` |
| **Web** | `fleans-web`, the admin UI |
| **MCP** | `fleans-mcp` |

## Common changes

| You want to | Set | Details |
|---|---|---|
| Use your own PostgreSQL | `Persistence__Provider=Postgres` and `ConnectionStrings__fleans` on all | [Persistence](#persistence) |
| Require sign-in | `Authentication__Authority` on the API, Web and MCP, plus `Authentication__ClientId` and `Authentication__ClientSecret` on Web | [Authentication](/fleans/reference/authentication/) |
| Run without Redis | The clustering, reminders and streaming providers | [Redis](#redis) |
| Use Kafka for streams | `Fleans__Streaming__Provider=Kafka` and `Fleans__Streaming__Kafka__Brokers` on the silos | [Streaming](#streaming) |
| Scale the REST API, the engine and scripts apart | `Fleans__Role` | [Silo role](#silo-role) |
| Require an approval before a deploy | `Fleans__Deployments__RequiredApprovals` | [Deploy approvals](#deploy-approvals-and-environments) |
| Send logs, metrics and traces to your collector | `OTEL_EXPORTER_OTLP_ENDPOINT` on all | [Configuring observability](/fleans/guides/configuring-observability/) |
| See more in the logs | `Logging__LogLevel__Default=Information` | [.NET runtime](#net-runtime) |
| Allow larger variables | `Fleans__Variables__MaxSizeBytes` | [Workflow variables](#workflow-variables) |
| Give scripts more time | `Fleans__Expressions__Timeout` | [Expression isolation](#expression-isolation) |
| Run two clusters on one Redis | A different `Orleans__ClusterId` and `Orleans__ServiceId` for each | [.NET runtime](#net-runtime) |

Starting the containers yourself? The smallest set each process needs is in
[Minimum settings](/fleans/reference/deployment/#minimum-settings).

## The naming rule

One key has two spellings. Each `:` in a config key becomes `__` (double underscore) in the environment
variable:

| Where | Spelling |
|---|---|
| Environment variables, and the tables on this page | `Fleans__Streaming__Provider` |
| `appsettings.json`, log and error messages | `Fleans:Streaming:Provider` |

This is the standard .NET
[`EnvironmentVariablesConfigurationProvider`](https://learn.microsoft.com/en-us/dotnet/core/extensions/configuration-providers#environment-variable-configuration-provider)
rule. List items are numbered from zero: `Authentication__KnownProxies__0`.

<figure class="arch-diagram" style="--arch-ratio: 700 / 748; max-width: 740px; margin-inline: auto">
  <iframe data-arch-src="/fleans/diagrams/config-resolution.html" src="/fleans/diagrams/config-resolution.html?embed=1" title="Configuration resolution" loading="lazy"></iframe>
  <figcaption>Every key has a colon form for appsettings.json and CLI args and a double-underscore form for environment variables; each key group switches one behaviour at silo startup. <a href="/fleans/diagrams/config-resolution.html" target="_blank" rel="noopener">Open interactive diagram ↗</a></figcaption>
</figure>

## Core settings

### Connection strings

| Env var | Set on | What it does |
| --- | --- | --- |
| `ConnectionStrings__fleans` | All | **Required when `Persistence__Provider=Postgres`.** The main database. It holds everything that has no database of its own below. |
| `ConnectionStrings__fleans-query` | All | Optional. A read replica for the lists and instance pages. Unset: `fleans`. |
| `ConnectionStrings__fleans-journal` | All | Optional. A separate database for the workflow journal. Unset: `fleans`. Required when the journal and the main database are of different kinds, for example a PostgreSQL journal next to SQLite. |
| `ConnectionStrings__fleans-reminders` | All | Optional. A separate database for timers with `Fleans__Reminders__Provider=Postgres`; recommended in production. Unset: `fleans`. See [Reminders](#reminders-timers). |
| `ConnectionStrings__fleans-cluster` | All | Optional. A separate database for the membership table with `Fleans__Clustering__Provider=Postgres`. Unset: `fleans`. See [Clustering](#clustering-orleans-membership). |
| `ConnectionStrings__orleans-redis` | All | **Required while clustering, reminders or streams use Redis**, which is the default for all three. See [Redis](#redis). The name is `orleans-redis`, not `redis`. |

### Persistence

| Env var | Set on | Default |
| --- | --- | --- |
| `Persistence__Provider` | All | `"Sqlite"` (case-insensitive; accepts `Sqlite` or `Postgres`) |
| `FLEANS_SQLITE_CONNECTION` | All | `DataSource=fleans-dev.db` (SQLite only) |
| `FLEANS_QUERY_CONNECTION` | All | The primary connection (SQLite only) |
| `Persistence__MaxEventsPerLoad` | All | `1000` |
| `Persistence__SnapshotInterval` | All | `500` |
| `Persistence__Journal__Provider` | All | Empty = `Postgres` (case-insensitive; accepts `Postgres`, `Citus` or `Sqlite`). On a SQLite main database without `fleans-journal` the journal stays in the SQLite file. |
| `Persistence__Journal__Citus__ShardCount` | All | `128` (1–64000; validated at startup; applied when the journal tables are first distributed) |

- **Always set `Persistence__Provider=Postgres` in production, on every process.** Without it a container
  uses a SQLite file inside itself, which is lost with the container.
- An unknown or empty value, such as `PostgreSQL`, stops the process at startup.
- Fleans creates its tables at startup. The database must exist.
- Keep `MaxEventsPerLoad` above `SnapshotInterval`, or the process does not start.
- `Persistence__Journal__Provider` is the store for the workflow journal, which can live in a different
  database from everything else: see [Separate journal database](/fleans/reference/persistence/#separate-journal-database).
  `Citus` is PostgreSQL with the journal tables distributed by instance id.

### Authentication

| Env var | Set on | What it does |
| --- | --- | --- |
| `Authentication__AllowAnonymous` | API, Web, MCP | `true` lets a host without `Authentication__Authority` start outside the `Development` environment. Default `false`: such a host fails at startup. See [Running without authentication](/fleans/reference/authentication/#running-without-authentication). |
| `Authentication__Authority` | API, Web, MCP | OIDC issuer URL. Setting this enables JWT enforcement on every API and MCP endpoint and OIDC sign-in on the admin UI. When missing, a host starts only in `Development` or with `Authentication__AllowAnonymous=true`. On Web it requires `Authentication__ClientId` too, or the admin UI fails at startup. |
| `Authentication__Audience` | API, MCP | JWT `aud` claim the host requires. Default: `"fleans-api"` (API), `"fleans-mcp"` (MCP). |
| `Authentication__RequireHttpsMetadata` | API, Web, MCP | Default `true`: the IdP's metadata must be served over HTTPS. Set `false` only for a local IdP on plain HTTP. |
| `Authentication__RoleClaim` | API, Web, MCP | Claim holding the caller's Fleans roles (`admin`, `operator`, `user`, `deployer`, `debugger`, `worker`; Next release: also `starter` and `viewer`). Default: `"roles"`. Set the same value on all three hosts. See [Authorization (roles)](/fleans/reference/authorization/). |
| `Authentication__TaskTypesClaim` | API | Claim listing the task types a `worker`-only caller may run over gRPC (task types or `*`-suffixed prefixes). Default `"fleans_task_types"`. See [External-task workers](/fleans/reference/authorization/#external-task-workers). |
| `Authentication__ClientId` | Web | OIDC client identifier for the Blazor Server admin UI. |
| `Authentication__ClientSecret` | Web | OIDC client secret. Source from a Secret/Key Vault, not appsettings, in production. |
| `Authentication__CookieExpireMinutes` | Web | Lifetime of the sign-in cookie, sliding. Default `60`. |
| `Authentication__UserIdClaim` | API, Web | Claim that identifies the caller for user-task claims and assignments and for deployment requests, and the reviewer name in the Admin UI. Default `"preferred_username"`; prefer a claim users cannot change (`sub`, `oid`). |
| `Authentication__GroupsClaim` | API, Web | Claim holding the caller's groups, for user-task candidate groups and deploy reviewer groups. Default `"groups"`; `roles` and `role` don't work on the API. Set the same value on both hosts. |
| `Authentication__KnownProxies__N` | Web | IP addresses of reverse proxies whose `X-Forwarded-For` / `X-Forwarded-Proto` are honoured, e.g. `Authentication__KnownProxies__0=10.0.0.5`. Default: none, so the headers are ignored. |
| `Authentication__KnownNetworks__N` | Web | The same as CIDR ranges, e.g. `Authentication__KnownNetworks__0=10.0.0.0/8`. Behind a TLS-terminating proxy or Kubernetes Ingress set one of the two, or the admin UI builds an `http://` OIDC redirect URI. |

- Without `Authentication__Authority` a host starts only with `Authentication__AllowAnonymous=true` (or in
  the `Development` environment). It then accepts **every** request without a check: REST, gRPC, MCP and
  the admin UI.
- The admin UI needs `ClientId` as well as `Authority`. With only `Authority` it fails at startup.

Setup steps, identity providers and reverse proxies: [Authentication](/fleans/reference/authentication/).

### Silo role

| Env var | Set on | Default |
| --- | --- | --- |
| `Fleans__Role` | API, Worker | `Combined` on `fleans-api`, `Worker` on `fleans-worker` |

| Role | What the process does |
|---|---|
| `Combined` | Everything in one process |
| `Core` | Workflow instances, timers, messages and signals, and the REST API |
| `Worker` | Script tasks and the read-model projector, which keeps the instance lists up to date |
| `Api` (`fleans-api` only) | REST API and the gRPC endpoint for workers, no engine work |

Values are case-insensitive; an invalid one stops the process at startup. Run at least one `Core` or
`Combined` silo.

An `Api` process finds the silos through the membership table, so it needs the silos' clustering provider
and connection, `Orleans__ServiceId`, `Orleans__ClusterId` and the persistence keys. It ignores the
streaming, load-shedding and `Fleans__Kubernetes__Enabled` keys. With `Fleans__Reminders__Provider=Postgres`
every host that has the key set, `Api`, Web and MCP included, connects to the reminders database at
startup, so keep that database reachable from them.

The role is part of the silo name, `{role}-{machine}-{guid}`, which the Orleans Dashboard shows. With
[`Fleans__Kubernetes__Enabled`](#clustering-orleans-membership) the silo name is the pod name, which must
start with `{role}-`.

### Clustering (Orleans membership)

The membership table says which silos are alive. Web, MCP and `Api` processes use it to find them, so
every process of a cluster needs the same provider.

| Env var | Set on | Default |
| --- | --- | --- |
| `Fleans__Clustering__Provider` | All | `"Redis"` (case-insensitive; accepts `Redis` or `Postgres`) |
| `Fleans__Kubernetes__Enabled` | Silos | `false` (the Helm chart sets `true`) |
| `POD_NAME`, `POD_NAMESPACE`, `POD_IP` | Silos | From the Kubernetes downward API. |
| `shutdownTimeoutSeconds` | Silos | `30`; the Helm chart sets `terminationGracePeriodSeconds − 10`. |
| `Fleans__Clustering__Membership__<Option>` | Silos | Orleans' `ClusterMembershipOptions` defaults, e.g. `IAmAliveTablePublishTimeout` `00:00:30`, `NumMissedTableIAmAliveLimit` `3`, `ProbeTimeout` `00:00:05`, `MaxJoinAttemptTime` `00:05:00`, `DefunctSiloExpiration` `7.00:00:00`. Since v0.15.0. |

- **`Redis`** uses the `orleans-redis` connection. Redis replicates asynchronously, so a Redis failover can
  lose a membership write.
- **`Postgres` is recommended for production.** It needs `Persistence__Provider=Postgres` and uses
  `ConnectionStrings__fleans-cluster`, or `ConnectionStrings__fleans` when that is unset. The database must
  exist; its tables are created at startup. Run this Postgres highly available (for example with Patroni):
  while the table is unreachable, no silo can join or be declared dead.

**Give every silo time to stop.** A silo that is killed stays *Active* in the table and delays the next
start. Allow 60 s to stop and set `shutdownTimeoutSeconds=50`: `docker run --stop-timeout 60`, or
`stop_grace_period: 60s` in Compose. Docker's default is 10 s. The Helm chart, the release's Compose bundle
and the [layout](/fleans/guides/topology-single-postgres/) examples already do this.

**Restart after a crash.** Since v0.15.0 a starting silo declares a silo dead when its heartbeat has not
changed for `IAmAliveTablePublishTimeout × NumMissedTableIAmAliveLimit` (90 s by default), and logs EventId
11410. So a single silo restarted right after a crash turns healthy within about 100 s. To shorten that on a
single-silo install, set `Fleans__Clustering__Membership__IAmAliveTablePublishTimeout=00:00:10` (30 s window).

:::note[v0.14.0 and earlier]
There the restarted silo exits after 5 minutes instead, and waiting does not help. Stop every silo, clear
the stale entries, then start the silos. On Postgres run
`UPDATE orleansmembershiptable SET status = 6 WHERE status = 3;`. On Redis delete the key
`<Orleans:ServiceId>/members/<Orleans:ClusterId>` (`DEL fleans/members/fleans` with the default ids).
:::

**Kubernetes hosting.** With `Fleans__Kubernetes__Enabled=true` a silo whose pod is gone is declared dead at
once. The [Helm chart](/fleans/guides/self-host-helm/#clustering-and-kubernetes-hosting) sets this up. With
your own manifests:

- the pod name must start with the role (`core-…`, `worker-…`, `combined-…`), or the silo does not start;
- the service account needs `get`, `list`, `watch` and `patch` on `pods`;
- the pods need the labels `orleans/serviceId` and `orleans/clusterId`, equal to `Orleans__ServiceId` and
  `Orleans__ClusterId`.

### Reminders (timers)

Every waiting BPMN timer is one Orleans reminder. Every silo must use the same provider. Custom-task workers
are not silos and need no reminder settings.

| Env var | Set on | Default |
| --- | --- | --- |
| `Fleans__Reminders__Provider` | Silos | `"Redis"` (case-insensitive; accepts `Redis` or `Postgres`) |
| `Fleans__Reminders__ReminderLoadingWindow` | Silos | `00:10:00` |
| `Fleans__Reminders__RefreshReminderListPeriod` | Silos | `00:05:00` |

- **`Redis`** keeps every reminder of the cluster in one Redis key. It needs no extra infrastructure.
- **`Postgres` is recommended for production**, above all with millions of waiting timers. It needs
  `Persistence__Provider=Postgres` and uses `ConnectionStrings__fleans-reminders`, or
  `ConnectionStrings__fleans` when that is unset. Give the reminders their own database: silos re-read them
  every `RefreshReminderListPeriod`, and those reads should not slow the journal down. The database must
  exist; its tables are created at startup.
- **`ReminderLoadingWindow`** keeps only the reminders due within the window in memory. It must be at least
  `RefreshReminderListPeriod`. A longer window survives a longer database outage without late timers, and
  uses more memory.

| Env var | Set on | Default |
| --- | --- | --- |
| `Fleans__Timers__DeliveryConcurrency` | Silos | `64`. Since v0.15.0. |

`DeliveryConcurrency` is how many due timers one Core silo delivers at the same time. It protects the silos'
memory when many timers fall due together:

- A timer that finds no free slot is tried again a minute later, so an overload shows up as late timers, not
  as failed silos. Under a lasting overload one timer can be put off many times.
- Watch `fleans.timer.lag` and `fleans.timer.deferred`. A full silo also logs Warning 10007, at most once a
  minute.
- Raise it on Core silos with more CPU and memory. Lower it if silos run out of memory when many timers fall
  due together. On a 4-vCPU test stack with three 1 GB Core silos, 64 delivered 60,000 timers in about 6.5
  minutes; 128 was barely faster, 32 took 10.5 minutes ([load testing](/fleans/reference/load-testing/)).

### Streaming

Streams carry custom tasks and read-model updates between silos. Set the same provider on every silo.

| Env var | Set on | Default |
| --- | --- | --- |
| `Fleans__Streaming__Provider` | Silos | `"redis"` (case-insensitive; accepts `redis`, `memory`, `kafka` or `azurequeue` — see [Streaming](/fleans/reference/streaming/#provider-switch)) |
| `Fleans__Streaming__Kafka__Brokers` | Silos | — |
| `Fleans__Streaming__Kafka__ConsumerGroup` | Silos | `"fleans"` |
| `Fleans__Streaming__Kafka__TopicPrefix` | Silos | `"fleans-"` |
| `Fleans__Streaming__Kafka__EnableIdempotence` | Silos | `true` — idempotent producer; requires `Acks=All`, checked at startup |
| `Fleans__Streaming__Kafka__Acks` | Silos | `All` (`Leader` or `None` only with `EnableIdempotence=false`; a mismatch fails at startup, a value other than `All` logs Warning 11101) |
| `Fleans__Streaming__Kafka__PollTimeout` | Silos | `00:00:00.050` — how long one receiver poll waits for records |
| `Fleans__Streaming__Kafka__AdminTimeout` | Silos | `00:00:10` — timeout of the Kafka metadata calls (topic check at startup, partition sync of the receivers) |
| `Fleans__Streaming__Kafka__EnableDeadLetterQueue` | Silos | `false` (see [Streaming](/fleans/reference/streaming/#poison-records-and-the-dead-letter-topic)) |
| `Fleans__Streaming__Kafka__DeadLetterTopicSuffix` | Silos | `"-dlq"` |
| `Fleans__Streaming__Kafka__DeliveryRetryWindow` | Silos | unset — `MaxEventDeliveryTime` applies |
| `Fleans__Streaming__PollPeriod` | Silos | `00:00:00.100` (Orleans default) |
| `Fleans__Streaming__MaxEventDeliveryTime` | Silos | `00:06:00` |
| `Fleans__Streaming__Redis__TotalQueueCount` | Silos | `8` — see [Tuning throughput](/fleans/reference/streaming/#tuning-throughput) |
| `Fleans__Streaming__Kafka__QueueCount` | Silos | `8` — see [Tuning throughput](/fleans/reference/streaming/#tuning-throughput) |
| `Fleans__Streaming__Kafka__ReplicationFactor` | Silos | `3`, capped at the live broker count; used when a topic is created |
| `Fleans__Streaming__Redis__MaxStreamLength` | Silos | `100000` |
| `Fleans__Streaming__Redis__TrimTimeMinutes` | Silos | `5` |

- **`memory` works with one silo only.** With more silos it loses events without an error. Use `redis`,
  `kafka` or `azurequeue` then.
- **`PollPeriod`** is the longest an event waits before it is picked up. A shorter period polls the backend
  more often. It must be positive.
- **`MaxEventDeliveryTime`** is how long a silo retries one event before it gives up on it. It is also how
  long a custom task waits for a worker to connect. After that the task is no longer offered and the
  activity stays active until [settled over REST](/fleans/guides/external-workers/#delivery-contract). Keep
  it above `Fleans__ExternalTasks__ExecutionTimeout`. Kafka's `DeliveryRetryWindow` overrides it.
- **`Redis__MaxStreamLength`** caps each Redis stream. Trimming also removes entries that were not delivered
  yet, so keep it far above any backlog: see
  [Delivery window and Redis trimming](/fleans/reference/streaming/#delivery-window-and-redis-trimming).

Kafka SASL and TLS keys are in [Kafka security](/fleans/reference/streaming/#kafka-security-sasl--tls). Azure
Queue keys are in [Streaming](/fleans/reference/streaming/).

### Redis

Redis is optional. A process connects to it, and checks it in `/health`, only when it uses a Redis provider:

| Process | Needs Redis when this is `Redis` (the default) |
|---|---|
| Silos | Clustering, reminders or streaming |
| Web, MCP and `Api` | Clustering |

To run without Redis, set all of these on every process:

```bash
Fleans__Clustering__Provider=Postgres
Fleans__Reminders__Provider=Postgres
# Or AzureQueue; Memory for a single silo
Fleans__Streaming__Provider=Kafka
# Required by the two Postgres providers
Persistence__Provider=Postgres
```

- **On the Compose bundle**, first remove the `Orleans__Clustering__*` lines from every service in
  `docker-compose.yaml`. They conflict with `Fleans__Clustering__Provider=Postgres` and stop the host at
  startup. Reminders and streams can move with an override file alone.
- **With sign-in on, run one Web instance.** Without Redis the admin UI keeps its cookie keys in its own
  process.

### .NET runtime

Standard .NET, Orleans and OpenTelemetry keys that most installs set.

| Env var | Effect |
| --- | --- |
| `HTTP_PORTS` or `ASPNETCORE_HTTP_PORTS` | HTTP port to listen on. The images use `8080`. |
| `ASPNETCORE_URLS` | Addresses to listen on, for example `http://+:8080`. |
| `Orleans__ClusterId` | Orleans cluster identifier. Set it explicitly per environment (e.g. `fleans-production`), the same on every process of the cluster. See [Deployment / Update strategy](/fleans/reference/deployment/#update-strategy) for rolling-restart constraints. |
| `Orleans__ServiceId` | Orleans service identifier. Stable per logical service, the same on every process. |
| `Orleans__Endpoints__SiloPort` | Port silos use to talk to each other. Default `11111`. Silos only. |
| `Orleans__Endpoints__GatewayPort` | Port Orleans clients (Web, MCP, `Fleans__Role=Api`) connect to on every silo. Default `30000`. Silos only. |
| `Orleans__Endpoints__AdvertisedIPAddress` | Address a silo writes into the membership table for the others to dial. Default: detected from the host's network interfaces. See [Running the containers yourself](/fleans/reference/deployment/#running-the-containers-yourself). |
| `Logging__LogLevel__Default` | Minimum log level, also for the OTLP log exporter. The `fleans-api`, `fleans-web` and `fleans-worker` images default to `Warning`; set `Information` to see the Information EventIds. Per category: `Logging__LogLevel__<category>` — see [Filtering by log level](/fleans/reference/troubleshooting-logs-debugging/#filtering-by-log-level). |
| `OTEL_EXPORTER_OTLP_ENDPOINT` | Where traces, metrics and logs are sent. Unset: nothing is exported. See [Wiring an OTLP collector](/fleans/reference/observability/#wiring-an-otlp-collector). |
| `Orleans__EnableDistributedTracing` | `true` makes Orleans emit a span per grain call (the `Microsoft.Orleans.*` activity sources). Off unless set; the Compose bundle sets it, the Helm chart does not (add it with `extraEnv`). |

## Features

### Deploy approvals and environments

How it works: [Deploy approvals and environments](/fleans/guides/deployments/).

| Env var | Set on | Default | What it does |
| --- | --- | --- | --- |
| `Fleans__Deployments__RequiredApprovals` | API, Web, MCP | `0` | Approvals from distinct non-requesters a deploy needs. `0` deploys immediately; above it direct deploys answer 409 and go through deployment requests. |
| `Fleans__Deployments__ReviewerGroups__N` | API, Web, MCP | *(none)* | Groups (from `Authentication__GroupsClaim`) whose members may approve or reject. Empty: anyone but the requester. |
| `Fleans__Environment__Name` | Web | *(empty: "this Fleans cluster")* | This cluster's name in the Admin UI. |
| `Fleans__Environment__PromotionTargets__N__Name`, `…__ApiUrl` | Web | *(none)* | Clusters this Admin UI can promote a version to. Names must be unique, URLs absolute — checked at startup. |
| `Fleans__Environment__PromotionTargets__N__TokenUrl`, `…__ClientId`, `…__ClientSecret`, `…__Scope` | Web | *(none)* | OAuth2 client credentials for a target with authentication on. |

### Instance migration

How it works: [Instance migration](/fleans/guides/instance-migration/).

| Env var | Set on | Default | What it does |
| --- | --- | --- | --- |
| `Fleans__Migration__MaxBatchSize` | API, Web | `100` | Most instances one migrate request handles; a version with more migrates a batch at a time (continuation token). |
| `Fleans__Migration__MaxParallelism` | API, Web | `16` | Instances migrated at once within a request. |

### Editor AI assistant

How to build the backend: [assistant backend contract](/fleans/reference/assistant-backend-contract/). The
same endpoint serves the optional [Knowledge tab](/fleans/guides/knowledge/); it has no setting of its own.

| Env var | Set on | Default | What it does |
| --- | --- | --- | --- |
| `Fleans__Assistant__Endpoint` | Web | *(empty: panel hidden)* | Base URL of the assistant backend; the editor runs the AG-UI agent at `{Endpoint}/assistant/agent`. Must be an absolute `http(s)` URL — checked at startup. With authentication on, the signed-in user's access token is forwarded to it. |
| `Fleans__Assistant__Timeout` | Web | `00:02:00` | How long one answer, event stream included, may take before the panel reports a timeout. |

### External tasks

Custom tasks go to workers connected over gRPC; there is no list of task types to configure. See
[External workers](/fleans/guides/external-workers/).

| Env var | Set on | Default |
| --- | --- | --- |
| `Fleans__ExternalTasks__HeartbeatInterval` | Silos, API | `00:00:15` |
| `Fleans__ExternalTasks__WorkerTimeout` | Silos, API | `00:00:45` |
| `Fleans__ExternalTasks__ExecutionTimeout` | Silos, API | `00:05:00` |
| `Fleans__Grpc__H2cPort` | API | `8082` in the `fleans-api` image (unset outside it). Since v1.0.3-beta. |

- **`HeartbeatInterval`** is how often a connected worker is renewed.
- **`WorkerTimeout`** is when a worker that was not renewed stops getting tasks. It must be longer than the
  heartbeat. It is also the longest wait before a task held by a dead silo is offered again.
- **`ExecutionTimeout`** is how long the engine waits for a worker to finish one task before it cancels the
  task and delivers it again. Keep it below `Fleans__Streaming__MaxEventDeliveryTime`.
- **`H2cPort`** is a port for native gRPC clients (HTTP/2 without TLS), next to the HTTP port. Set it empty
  to turn it off. A value outside 1–65535, or one that is also an HTTP port, fails at startup. A host that
  configures `Kestrel__Endpoints__*` ignores it.

The worker's own settings (`Fleans:ExternalTaskWorker`) are in
[Write a .NET worker](/fleans/guides/external-workers/#3-write-a-net-worker).

### Lifecycle events

*Since v1.0.0-beta.* See [Lifecycle events (gRPC)](/fleans/guides/lifecycle-events/).

| Env var | Set on | Default |
| --- | --- | --- |
| `Fleans__LifecycleEvents__RefreshInterval` | Silos, API | `00:00:01` |
| `Fleans__LifecycleEvents__HeartbeatInterval` | Silos, API | `00:00:15` |
| `Fleans__LifecycleEvents__SubscriberTimeout` | Silos, API | `00:00:45` |
| `Fleans__LifecycleEvents__MaxQueuedEvents` | Silos, API | `10000` |
| `Fleans__LifecycleEvents__MaxSubscribers` | Silos, API | `100` |

- **`RefreshInterval`** is how often each silo reloads the list of subscriptions. A new subscription is told
  `Subscribed` after two of these.
- **`HeartbeatInterval`** is how often an open subscription is renewed and sent a heartbeat.
- **`SubscriberTimeout`** is when a subscription that was not renewed is dropped. It must be longer than the
  heartbeat.
- **`MaxQueuedEvents`** is how many events wait for one slow subscriber. Further ones are dropped.
- **`MaxSubscribers`** is how many streams one API process accepts. The next one gets `RESOURCE_EXHAUSTED`.

The subscriber's own settings (`Fleans:LifecycleEventSubscriber`) are in
[Subscribe from .NET](/fleans/guides/lifecycle-events/#2-subscribe-from-net).

## Limits and tuning

The defaults fit most installs. Change these only for a reason you can measure; start with
[Performance tuning](/fleans/reference/troubleshooting-performance-tuning/).

Rate limits are in the [REST API reference](/fleans/reference/api/#rate-limiting).

### Workflow variables

| Env var | Set on | Default |
| --- | --- | --- |
| `Fleans__Variables__MaxSizeBytes` | All | `1048576` (1 MiB) |

The largest variables document, in JSON bytes, that one call may pass to an instance: a start, an activity or
user-task completion, or a message. A larger one is rejected before anything is applied:

- a REST caller gets `400 Bad Request`;
- a script or custom task fails its activity;
- an activity failure that carries too much still fails the activity, without those variables.

Two limits follow this value: gRPC messages may be up to twice as large (never less than 4 MB), and a script
may not grow the variables past four times it. It must be greater than `0`. See
[Variables and scope](/fleans/guides/variables-and-scope/#size-limit).

### Script tasks and conditions

| Env var | Set on | Default |
| --- | --- | --- |
| `Fleans__Worker__EvaluatorKeyCount` | Silos | `16` |
| `Fleans__Worker__ScriptResultTimeout` | Silos | `00:00:30` |

Conditions are evaluated by the silo that runs the instance. Script tasks are sent to a `Worker` or `Combined`
silo, or to any silo when the cluster has neither (logged as Warning 11301).

- **`EvaluatorKeyCount`** caps how many worker silos one Core silo can use. Keep it well above the number of
  worker silos, and the same on every silo.
- **A worker silo you add can stay idle**, because Core silos keep the workers they already picked. Restart
  the Core silos one at a time to spread the scripts over it.
- **`ScriptResultTimeout`** is how long an instance waits for a script's result before it sends the script
  again. After 3 tries the task fails with a timeout, which an error boundary event can catch. So a script
  may run more than once; only its first result counts. Keep it above `Fleans__Expressions__Timeout`.

Both must be greater than `0`.

### Expression isolation

| Env var | Set on | Default |
| --- | --- | --- |
| `Fleans__Expressions__Isolation` | Silos | `Process` |
| `Fleans__Expressions__Processes` | Silos | `2` |
| `Fleans__Expressions__MemoryLimitMegabytes` | Silos | `128` |
| `Fleans__Expressions__Timeout` | Silos | `00:00:10` |
| `Fleans__Expressions__HostPath` | Silos | *(next to the running application)* — path of `Fleans.ExpressionHost.dll`. Only needed by custom engine builds that don't ship the dll next to the host; the startup error names this key when the dll is missing. |

C# scripts, conditions and compiled `ioMapping` expressions run in separate processes, not in the silo itself.
Each silo starts up to `Processes` of them when needed; each runs one expression at a time, and the rest wait.

- **Timeout.** An expression still running after `Timeout` is stopped and fails with a `TimeoutException`,
  which an error boundary event can catch.
- **Memory.** An expression that needs more than `MemoryLimitMegabytes` fails with "ran out of memory". The
  silo's own memory is not touched.
- **No secrets.** The processes don't get the silo's environment variables, so a script cannot read connection
  strings or tokens from them.

**Container memory:** add `Processes` × (`MemoryLimitMegabytes` + about 30 MB) to what the silo needs. That is
316 MB at worst with the defaults, and about 60 MB when no expression misbehaves. Two processes keep up with
thousands of fast expressions per second; add more to run more slow scripts at once.

**`Isolation=None`** runs expressions inside the silo. Then `Timeout` does not apply: script tasks have a fixed
10-second limit, conditions and mappings have none, and a runaway expression can exhaust the silo's memory. Use
it only where you trust everyone who deploys.

`Processes` must be at least `1`, `MemoryLimitMegabytes` at least `32` and `Timeout` positive. Otherwise the
first evaluation fails.

### Workflow instances in memory

| Env var | Set on | Default |
| --- | --- | --- |
| `Fleans__Instances__IdleCollectionAge` | Silos | `00:02:00` |

How long an idle instance stays in a silo's memory (about 23 KB each). After that it is loaded again from the
database when its timer fires or its message arrives. Raise it for processes that get a call every few minutes.
It must be longer than one minute.

### Read-model projector

| Env var | Set on | Default |
| --- | --- | --- |
| `Fleans__Projector__MaxBatchSize` | Silos | `64` (1–1000) |
| `Fleans__Projector__MaxBatchDelayMs` | Silos | `20` |
| `Fleans__Projector__MaxConcurrentBatches` | Silos | `4` |
| `Fleans__Projector__BucketCount` | Silos | `64` (1–4096) |
| `Fleans__Projector__MaxConcurrentReplays` | Silos | `8` (1–256) |

The projector writes the tables behind the instance lists. It collects updates of many instances into one
database write.

- **`BucketCount`** is how many instances are projected at once. Raise this one first when the lists fall
  behind in a burst. It is read where instances run and can change with a restart.
- **`MaxBatchSize`** is the most updates in one write; `1` turns batching off. A batch holds at most one update
  per bucket, so with the default 64 buckets it rarely fills.
- **`MaxBatchDelayMs`** is how long a batch waits for more updates, so it is also the most lag batching adds.
- **`MaxConcurrentBatches`** is how many batches a silo writes at once. When all are in flight, up to
  `MaxBatchSize` × `MaxConcurrentBatches` updates queue, and then the projector waits for the database.
- **`MaxConcurrentReplays`** is how many journals a silo reads at once. Keep it below the `Maximum Pool Size`
  of `ConnectionStrings__fleans-journal`, or reads wait for a connection and time out.

See [Read-model batching](/fleans/reference/persistence/#read-model-batching).

### Signals

| Env var | Set on | Default |
| --- | --- | --- |
| `Fleans__Signals__BucketCount` | All | `64` |
| `Fleans__Signals__DeliveryConcurrency` | Silos | `1` |

A signal goes to every instance that waits for it. The waiting instances are spread over `BucketCount` buckets.
The call that sends the signal queues the deliveries and returns; each bucket then delivers to
`DeliveryConcurrency` instances at a time.

- **`BucketCount`**: change it only on an empty cluster. An instance that started waiting under one count is not
  found under another.
- **`DeliveryConcurrency`**: raise it to deliver faster, when the database has room. At most
  `BucketCount × DeliveryConcurrency` deliveries run at once. With the default, one signal reached 20,000
  waiting instances in about 20 s on the load-test stack while other workflows kept their pace.

Both must be greater than `0`.

### Load shedding

| Env var | Set on | Default |
| --- | --- | --- |
| `Fleans__LoadShedding__Enabled` | Silos | `false` |
| `Fleans__LoadShedding__CpuThreshold` | Silos | `95` (Orleans default; 1–100, validated by Orleans at startup) |

While a silo's CPU is above the threshold, it rejects new calls from Web, MCP and `Api` processes, and stream
reading slows down. The REST API answers a rejected call with `503 Service Unavailable`. Calls between silos,
and REST calls a `Core` or `Combined` silo serves itself, are not rejected, so use it together with
`Fleans__Role=Api`.

### Admission control

| Env var | Set on | Default |
| --- | --- | --- |
| `Fleans__Admission__Enabled` | API | `true` |
| `Fleans__Admission__TargetLatencyMs` | API | `500` |
| `Fleans__Admission__InitialLimit` | API | `64` |
| `Fleans__Admission__MinLimit` | API | `8` |
| `Fleans__Admission__MaxLimit` | API | `1024` |
| `Fleans__Admission__WindowMs` | API | `1000` |

A limit on how many changing REST requests (start, messages, signals, deploy, user-task and custom-task
operations) one API process handles at once. A request over the limit gets `429 Too Many Requests` with
`Retry-After: 1`. Reads and admin endpoints are not limited.

The limit adjusts itself every `WindowMs`:

- **It drops by a quarter**, never below `MinLimit`, when the p95 latency is above `TargetLatencyMs`, a call to
  the engine timed out or Orleans reported an error.
- **It grows by one**, never above `MaxLimit`, when latency is fine and at least half the limit is in use.

It is on by default, because a healthy cluster never reaches it. Set `TargetLatencyMs` to about twice the p99 of
your start requests at normal load. Each API process has its own limit, so the total grows with the number of
replicas. [Rate limits](/fleans/reference/api/#rate-limiting) still apply and are checked first.

Watch `fleans.admission.limit` and `fleans.admission.rejected`
([Observability](/fleans/reference/observability/)). A drop is logged as Warning 8300.
