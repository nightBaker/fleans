---
title: Configuration
description: Canonical reference for Fleans configuration keys and their environment-variable equivalents — covers the .NET hierarchical naming rule and the production runtime-key surface.
sidebar:
  order: 0
---

This page is the lookup for Fleans configuration keys, what each one does, and which environment variable equivalent operators set on a container or systemd unit. A few groups are documented where they are used: [Kafka security](/fleans/reference/streaming/#kafka-security-sasl--tls), [Azure Queue](/fleans/reference/streaming/) and [rate limiting](/fleans/reference/api/#rate-limiting). If you're trying to figure out why `Persistence__Provider` isn't taking effect on a production silo, or whether `Authentication__ClientId` belongs on the API or the Web host, this is the right page.

## The naming rule

Fleans configuration uses two notations that map onto each other via .NET's standard configuration provider:

<figure class="arch-diagram" style="--arch-ratio: 700 / 748; max-width: 740px; margin-inline: auto">
  <iframe data-arch-src="/fleans/diagrams/config-resolution.html" src="/fleans/diagrams/config-resolution.html?embed=1" title="Configuration resolution" loading="lazy"></iframe>
  <figcaption>Every key has a colon form for appsettings.json and CLI args and a double-underscore form for environment variables; each key group switches one behaviour at silo startup. <a href="/fleans/diagrams/config-resolution.html" target="_blank" rel="noopener">Open interactive diagram ↗</a></figcaption>
</figure>

- **`A:B:C`** — colon-separated, used in `appsettings.json` and CLI args. Example: `Fleans:Streaming:Provider`.
- **`A__B__C`** — double-underscore-separated, used in environment variables. Example: `Fleans__Streaming__Provider`.

The mapping is mechanical: each `:` in a config key becomes `__` (double underscore) when the value is supplied as an environment variable. This is the behavior of [`EnvironmentVariablesConfigurationProvider`](https://learn.microsoft.com/en-us/dotnet/core/extensions/configuration-providers#environment-variable-configuration-provider) — the same convention every ASP.NET Core / .NET host uses, not a Fleans invention.

```bash
# These are equivalent for the released images:
docker run -e Fleans__Role=Worker ghcr.io/nightbaker/fleans-api:<version>
# Helm / Kubernetes:   env: [{ name: Fleans__Role, value: Worker }]
# appsettings.json:    "Fleans": { "Role": "Worker" }   (a .NET host you build yourself)
```

For all keys below, the column "Env var" shows the double-underscore form; the column "Config key" shows the canonical colon form you'd put in `appsettings.json`.

## Configuration keys

These are the keys every production silo reads at startup.

### Silo role

| Env var | Config key | Read at | Default |
| --- | --- | --- | --- |
| `Fleans__Role` | `Fleans:Role` | `Fleans.Api`, `Fleans.WorkerHost` | `"Combined"` (Api), `"Worker"` (WorkerHost — defaulted at startup if absent) |

Allowed values: `Core`, `Worker`, `Combined` (case-insensitive), plus `Api` on `Fleans.Api`. Invalid values throw at startup. The role is stamped into the Orleans `SiloName` as `{role}-{machine}-{guid}`, visible in the Orleans Dashboard's silo membership page. With [`Fleans:Kubernetes:Enabled`](#clustering-orleans-membership) the silo name is the pod name instead, which must start with `{role}-`; otherwise the silo throws at startup.


`Api` makes `Fleans.Api` an Orleans client with no grains instead of a silo: it serves only the REST API, so REST capacity scales without adding silos. It joins the cluster through the membership table like the Web and MCP hosts, so it needs the silos' `Fleans:Clustering:Provider` and connection, `Orleans:ServiceId` / `Orleans:ClusterId`, and the persistence keys (REST reads the query database). Silo-only keys (`Fleans:Streaming:*`, `Fleans:Kubernetes:Enabled`, `Fleans:LoadShedding:*`) are ignored. `Fleans:Reminders:*` is not: with `Provider=Postgres` every host — `Api`, Web and MCP too — connects to the reminders database at startup to create its schema, so keep that database reachable from them. Run at least one `Core` or `Combined` silo next to it.

### Persistence

| Env var | Config key | Read at | Default |
| --- | --- | --- | --- |
| `Persistence__Provider` | `Persistence:Provider` | `Fleans.ServiceDefaults` | `"Sqlite"` (case-insensitive; accepts `Sqlite` or `Postgres`) |
| `FLEANS_SQLITE_CONNECTION` | same | `Fleans.ServiceDefaults` | `DataSource=fleans-dev.db` (SQLite only) |
| `FLEANS_QUERY_CONNECTION` | same | `Fleans.ServiceDefaults` | The primary connection (SQLite only) |
| `Persistence__MaxEventsPerLoad` | `Persistence:MaxEventsPerLoad` | `Fleans.Persistence` | `1000` |
| `Persistence__SnapshotInterval` | `Persistence:SnapshotInterval` | `Fleans.Persistence` | `500` |
| `Persistence__Journal__Provider` | `Persistence:Journal:Provider` | `Fleans.ServiceDefaults` | Empty = `Postgres` (case-insensitive; accepts `Postgres`, `Citus` or `Sqlite`). On a SQLite main database without `fleans-journal` the journal stays in the SQLite file. |
| `Persistence__Journal__Citus__ShardCount` | `Persistence:Journal:Citus:ShardCount` | `Fleans.Persistence` | `128` (1–64000; validated at startup; applied when the journal tables are first distributed) |

The provider toggle. `Postgres` runs `MigrateAsync()` at startup; `Sqlite` runs `EnsureCreated()`. SQLite is for local development only, but it is not ignored in containers: an unset provider selects SQLite (a `fleans-dev.db` file inside the container, lost with it), so always set `Persistence__Provider=Postgres` on every process. Any other value (typo like `PostgreSQL`, empty string, whitespace) throws `ArgumentException` at silo startup so misconfigured deployments fail fast instead of silently falling back to an in-pod SQLite file.

`Persistence:Journal:Provider` picks the store for the workflow journal (event batches + snapshots), which can live in a different database from everything else — see [Separate journal database](/fleans/reference/persistence/#separate-journal-database). `Citus` is PostgreSQL with the journal tables distributed by instance id at startup. Unknown values throw `ArgumentException` at startup.

### Workflow variables

| Env var | Config key | Read at | Default |
| --- | --- | --- | --- |
| `Fleans__Variables__MaxSizeBytes` | `Fleans:Variables:MaxSizeBytes` | `Fleans.Application` | `1048576` (1 MiB) |

The largest variables document, measured as JSON bytes, that one operation may pass to a workflow instance: start variables, activity completion variables (script tasks, custom tasks, REST), a user-task completion and a message delivery. The engine rejects a larger document before it applies anything. REST callers get `400 Bad Request`, and a script or custom task fails its activity. An activity failure that carries oversized variables still fails the activity, without those variables. The gRPC endpoints accept messages of up to twice this value (never less than 4 MB), and a script may not grow the variables past four times it. Must be greater than `0`; the silo fails at startup otherwise. See [Variables and scope](/fleans/guides/variables-and-scope/#size-limit).

### Workflow instances in memory

| Env var | Config key | Read at | Default |
| --- | --- | --- | --- |
| `Fleans__Instances__IdleCollectionAge` | `Fleans:Instances:IdleCollectionAge` | `Fleans.Application` (Core silos) | `00:02:00` |

How long a workflow instance stays activated in a silo's memory while nothing calls it. Orleans' default for every grain is 15 minutes; an instance waiting on a timer, a message or a user task would hold its activation that long (~23 KB each), so many waiting instances fill the silos' memory. A collected instance reactivates from its journal snapshot when its timer fires or its message arrives. Raise it for processes that receive a call every few minutes, to avoid the reactivation. Must be longer than one minute (Orleans' collection quantum); the silo fails at startup otherwise.

### Read-model projector

| Env var | Config key | Read at | Default |
| --- | --- | --- | --- |
| `Fleans__Projector__MaxBatchSize` | `Fleans:Projector:MaxBatchSize` | `Fleans.Application` (Worker / Combined silos) | `64` (1–1000) |
| `Fleans__Projector__MaxBatchDelayMs` | `Fleans:Projector:MaxBatchDelayMs` | `Fleans.Application` (Worker / Combined silos) | `20` |
| `Fleans__Projector__MaxConcurrentBatches` | `Fleans:Projector:MaxConcurrentBatches` | `Fleans.Application` (Worker / Combined silos) | `4` |
| `Fleans__Projector__BucketCount` | `Fleans:Projector:BucketCount` | `Fleans.Application` (Core / Combined silos) | `64` (1–4096) |
| `Fleans__Projector__MaxConcurrentReplays` | `Fleans:Projector:MaxConcurrentReplays` | `Fleans.Application` (Worker / Combined silos) | `8` (1–256) |

The projector writes the read model in batches: each silo that runs it groups the projections of many instances into one database write. One batch holds up to `MaxBatchSize` projections. It waits up to `MaxBatchDelayMs` for more after its first one, so it adds at most that much lag. Each bucket projector (see `BucketCount`) waits for its own write before it takes its next notification, so a batch holds at most one projection per bucket projector on the silo: with the default 64 buckets a batch rarely fills, and `BucketCount` — not `MaxBatchSize` — is what raises throughput in a burst. A silo writes up to `MaxConcurrentBatches` batches at the same time. When all of them are in flight, new projections queue (up to `MaxBatchSize` × `MaxConcurrentBatches`), and past that the projector stops taking stream notifications until the database catches up. `MaxBatchSize=1` turns batching off. `BucketCount` is how many projectors the instances are spread over: each projects its instances one at a time, so it sets how many projections the cluster runs at once, and the worker holds that many projectors however many instances wait. A higher count projects a burst faster; a slow projection holds back only its own bucket. It is read where instances run (core silos) and can be changed with a restart. `MaxConcurrentReplays` is how many instance journals a silo's projectors read at the same time; the others wait their turn. Keep it below the `Maximum Pool Size` of `ConnectionStrings:fleans-journal`: when more reads than that run at once, they wait for a connection and fail after the pool's timeout, which is how a burst of completions used to stall the worker. Invalid values fail the silo at startup. See [Read-model batching](/fleans/reference/persistence/#read-model-batching).

### Script tasks and conditions

| Env var | Config key | Read at | Default |
| --- | --- | --- | --- |
| `Fleans__Worker__EvaluatorKeyCount` | `Fleans:Worker:EvaluatorKeyCount` | `Fleans.Application` | `16` |
| `Fleans__Worker__ScriptResultTimeout` | `Fleans:Worker:ScriptResultTimeout` | `Fleans.Application` | `00:00:30` |

Conditions — gateway flows, complex-gateway activation, multi-instance completion and conditional events — are evaluated by the workflow instance's own silo, with no network hop (in an expression process of that silo; see [Expression isolation](#expression-isolation)). Script tasks run on the script executor, a stateless worker placed on `Worker` / `Combined` silos — or, when the cluster has neither, on any silo (logged as Warning, EventId 11301): the instance dispatches the script to it and the executor reports the result back.

`EvaluatorKeyCount` is how many grain keys the engine spreads script dispatches (and conditional start events' evaluations) over. A `Core` silo sends each key to one worker silo and keeps that choice, so the key count caps how many worker silos one core silo can use. For the same reason a `Worker` silo added to a running cluster can stay idle: Core silos that have already placed their keys don't move them. Restart the Core silos one at a time to spread the scripts over it. Keep it well above the number of worker silos; a larger value only adds idle activations. On `Worker` / `Combined` silos every key runs locally. Set the same value on every silo. Must be greater than `0`; the silo fails at startup otherwise.

`ScriptResultTimeout` is how long an instance waits for a dispatched script's result before it dispatches the script again — the dispatch or its result may have been lost with a silo. After 3 dispatches without a result the script task fails with a timeout, which an error boundary event can catch. A script may therefore run more than once; only its first result is applied. Keep it above the script timeout (`Fleans:Expressions:Timeout`, 10 s). Must be greater than `0`.

### Expression isolation

| Env var | Config key | Read at | Default |
| --- | --- | --- | --- |
| `Fleans__Expressions__Isolation` | `Fleans:Expressions:Isolation` | `Fleans.Infrastructure` (Core / Worker / Combined silos) | `Process` |
| `Fleans__Expressions__Processes` | `Fleans:Expressions:Processes` | `Fleans.Infrastructure` | `2` |
| `Fleans__Expressions__MemoryLimitMegabytes` | `Fleans:Expressions:MemoryLimitMegabytes` | `Fleans.Infrastructure` | `128` |
| `Fleans__Expressions__Timeout` | `Fleans:Expressions:Timeout` | `Fleans.Infrastructure` | `00:00:10` |
| `Fleans__Expressions__HostPath` | `Fleans:Expressions:HostPath` | `Fleans.Infrastructure` | *(next to the running application)* — path of `Fleans.ExpressionHost.dll`. Only needed by custom engine builds that don't ship the dll next to the host; the startup error names this key when the dll is missing. |

C# script tasks, conditions and compiled `ioMapping` expressions (`=…` sources other than a plain path or an integer) do not run in the silo's own process. Each silo starts up to `Processes` expression processes (`Fleans.ExpressionHost`, shipped in the `fleans-api` and `fleans-worker` images) the first time it needs one, and sends every evaluation to an idle one; when all are busy, evaluations wait their turn. Each process runs one evaluation at a time:

- **Timeout:** an evaluation still running after `Timeout` is stopped by killing its process. `Timeout` applies only with `Isolation=Process`: with `Isolation=None`, script tasks use a fixed 10-second timeout, and conditions and mappings have none.
 The script task, the gateway or the mapping fails with a `TimeoutException`, which an error boundary event can catch, and the next evaluation gets a new process.
- **Memory:** each process has a .NET heap limit of `MemoryLimitMegabytes`. An expression that needs more fails with "ran out of memory" and its process is replaced; the silo's own memory is not touched.
- **No secrets:** the processes start with an empty environment (only time zone, locale and the .NET root are passed on), so connection strings and tokens set as environment variables of the silo are not theirs to read.

Size the container memory for `Processes` × (`MemoryLimitMegabytes` + about 30 MB) on top of the silo: 316 MB with the defaults at worst, about 60 MB when no expression is misbehaving. More processes let more slow scripts run at once; a fast expression takes well under a millisecond, so two keep up with thousands of evaluations per second. `Isolation=None` evaluates in the silo's own process, as before 1.0: a runaway expression then keeps a thread busy until it ends and can exhaust the silo's memory. Use it only where every deployer is trusted. `Processes` must be at least `1`, `MemoryLimitMegabytes` at least `32` and `Timeout` positive; the first evaluation fails otherwise.

### Signals

| Env var | Config key | Read at | Default |
| --- | --- | --- | --- |
| `Fleans__Signals__BucketCount` | `Fleans:Signals:BucketCount` | `Fleans.Application` | `64` |
| `Fleans__Signals__DeliveryConcurrency` | `Fleans:Signals:DeliveryConcurrency` | `Fleans.Application` | `1` |

How many buckets the subscriptions of one signal name are spread over. Each bucket is its own grain and holds the workflow instances whose id hashes to it; a broadcast (`POST /Execution/signal` or a signal throw event) calls every bucket in parallel, so no single grain handles all of a signal's subscribers. Set the same value on every Fleans process (core and worker silos, API, Web, MCP), and change it only on an empty cluster: a subscription stored under one bucket count is not found by a broadcast under another. Must be greater than `0`; the process fails at startup otherwise.

`DeliveryConcurrency` sets the pace of a broadcast. A signal is not delivered by the call that sends it: the call queues one delivery per waiting instance on the stream provider and returns, and each bucket then signals its instances this many at a time. A broadcast therefore keeps at most `BucketCount × DeliveryConcurrency` deliveries in flight, however many instances wait for it, and running workflows keep their pace. On the load-test stack the default delivered one signal to 20 000 waiting instances in about 20 s while other workflows kept their start rate. Raise it to deliver faster when the journal and the read-model projector have room. Read only by the silos. Must be greater than `0`.

### Streaming

| Env var | Config key | Read at | Default |
| --- | --- | --- | --- |
| `Fleans__Streaming__Provider` | `Fleans:Streaming:Provider` | `Fleans.ServiceDefaults` | `"redis"` (case-insensitive; accepts `redis`, `memory`, `kafka` or `azurequeue` — see [Streaming](/fleans/reference/streaming/#provider-switch)) |
| `Fleans__Streaming__Kafka__Brokers` | `Fleans:Streaming:Kafka:Brokers` | `Fleans.ServiceDefaults` (binding) | — |
| `Fleans__Streaming__Kafka__ConsumerGroup` | `Fleans:Streaming:Kafka:ConsumerGroup` | (binding) | `"fleans"` |
| `Fleans__Streaming__Kafka__TopicPrefix` | `Fleans:Streaming:Kafka:TopicPrefix` | (binding) | `"fleans-"` |
| `Fleans__Streaming__Kafka__EnableIdempotence` | `Fleans:Streaming:Kafka:EnableIdempotence` | (binding) | `true` — idempotent producer; requires `Acks=All`, checked at startup |
| `Fleans__Streaming__Kafka__Acks` | `Fleans:Streaming:Kafka:Acks` | (binding) | `All` (`Leader` or `None` only with `EnableIdempotence=false`; a mismatch fails at startup, a value other than `All` logs Warning 11101) |
| `Fleans__Streaming__Kafka__PollTimeout` | `Fleans:Streaming:Kafka:PollTimeout` | (binding) | `00:00:00.050` — how long one receiver poll waits for records |
| `Fleans__Streaming__Kafka__AdminTimeout` | `Fleans:Streaming:Kafka:AdminTimeout` | (binding) | `00:00:10` — timeout of the Kafka metadata calls (topic check at startup, partition sync of the receivers) |
| `Fleans__Streaming__Kafka__EnableDeadLetterQueue` | `Fleans:Streaming:Kafka:EnableDeadLetterQueue` | (binding) | `false` (see [Streaming](/fleans/reference/streaming/#poison-records-and-the-dead-letter-topic)) |
| `Fleans__Streaming__Kafka__DeadLetterTopicSuffix` | `Fleans:Streaming:Kafka:DeadLetterTopicSuffix` | (binding) | `"-dlq"` |
| `Fleans__Streaming__Kafka__DeliveryRetryWindow` | `Fleans:Streaming:Kafka:DeliveryRetryWindow` | (binding) | unset — `MaxEventDeliveryTime` applies |
| `Fleans__Streaming__PollPeriod` | `Fleans:Streaming:PollPeriod` | `Fleans.ServiceDefaults` | `00:00:00.100` (Orleans default) |
| `Fleans__Streaming__MaxEventDeliveryTime` | `Fleans:Streaming:MaxEventDeliveryTime` | `Fleans.ServiceDefaults` | `00:06:00` |
| `Fleans__Streaming__Redis__TotalQueueCount` | `Fleans:Streaming:Redis:TotalQueueCount` | `Fleans.ServiceDefaults` | `8` — see [Tuning throughput](/fleans/reference/streaming/#tuning-throughput) |
| `Fleans__Streaming__Kafka__QueueCount` | `Fleans:Streaming:Kafka:QueueCount` | (binding) | `8` — see [Tuning throughput](/fleans/reference/streaming/#tuning-throughput) |
| `Fleans__Streaming__Kafka__ReplicationFactor` | `Fleans:Streaming:Kafka:ReplicationFactor` | (binding) | `3`, capped at the live broker count; used when a topic is created |
| `Fleans__Streaming__Redis__MaxStreamLength` | `Fleans:Streaming:Redis:MaxStreamLength` | `Fleans.ServiceDefaults` | `100000` |
| `Fleans__Streaming__Redis__TrimTimeMinutes` | `Fleans:Streaming:Redis:TrimTimeMinutes` | `Fleans.ServiceDefaults` | `5` |

`PollPeriod` is how often every pulling agent reads its queue, for any provider. A stream event (a custom task, a read-model notification) waits up to one period before delivery; a shorter period lowers that wait and polls the backend more often. Must be a positive `TimeSpan`; the silo fails at startup otherwise.

`MaxEventDeliveryTime` is how long a silo keeps retrying one stream event before it skips it for good, for any provider; set it on every engine silo. It must be longer than `Fleans:ExternalTasks:ExecutionTimeout`, and it is also how long a custom task waits for a worker to connect: past it, the task is no longer offered and the activity stays active until [settled over REST](/fleans/guides/external-workers/#delivery-contract). Kafka's `DeliveryRetryWindow` overrides it when set. `Redis__MaxStreamLength` caps each Redis stream; trimming ignores whether an entry was delivered, so keep it far above any backlog — see [Streaming](/fleans/reference/streaming/#delivery-window-and-redis-trimming).

`memory` is single-silo only — it silently drops cross-silo events. Use `redis`, `kafka` or `azurequeue` for any deployment with more than one silo. See [Streaming](/fleans/reference/streaming/) for at-least-once semantics.

### External tasks

Set on the engine silos, the same value on each. Every custom task goes to a worker connected over gRPC; there is no list of task types to configure. See [External workers (gRPC)](/fleans/guides/external-workers/).

| Env var | Config key | Read at | Default |
| --- | --- | --- | --- |
| `Fleans__ExternalTasks__HeartbeatInterval` | `Fleans:ExternalTasks:HeartbeatInterval` | `Fleans.Application` | `00:00:15` |
| `Fleans__ExternalTasks__WorkerTimeout` | `Fleans:ExternalTasks:WorkerTimeout` | `Fleans.Application` | `00:00:45` |
| `Fleans__ExternalTasks__ExecutionTimeout` | `Fleans:ExternalTasks:ExecutionTimeout` | `Fleans.Application` | `00:05:00` |
| `Fleans__Grpc__H2cPort` | `Fleans:Grpc:H2cPort` | `Fleans.Api` | `8082` in the `fleans-api` image (unset outside it). Since v1.0.3-beta. |

`HeartbeatInterval` is how often a connected worker is renewed (and sent a heartbeat); a worker not renewed for `WorkerTimeout` (must be longer) is no longer picked and leaves the catalog. `WorkerTimeout` is also how long a delivery holds a task without renewing it, so the longest wait before a task held by a silo that died is offered again. `ExecutionTimeout` is how long the engine waits for one delivery's outcome before it cancels the task on the worker and delivers it again; keep it below `MaxEventDeliveryTime` above. Invalid values fail at startup.

Since v1.0.3-beta, `H2cPort` adds a cleartext HTTP/2-only (h2c) endpoint for native gRPC clients next to the HTTP
port, which keeps serving REST and gRPC-Web from `HTTP_PORTS` / `ASPNETCORE_URLS`. Set it empty to
turn it off; a value outside 1–65535, or one that is also an HTTP port, fails at startup. A host that configures `Kestrel__Endpoints__*`
itself owns its endpoints, and the setting is ignored there.

Workers built on `Fleans.ExternalTasks.Sdk` read `Fleans:ExternalTaskWorker` (`EngineUrl`, `WorkerName`, `UseGrpcWeb`, `AccessToken` or `ClientCredentials:{TokenEndpoint,ClientId,ClientSecret,Scope}`, `MaxConcurrentTasks`, `ReconnectDelay`) — see the [guide](/fleans/guides/external-workers/#3-write-a-net-worker).

### Lifecycle events

*Since v1.0.0-beta.* Set on the engine silos and the API hosts, the same value on each. See [Lifecycle events (gRPC)](/fleans/guides/lifecycle-events/).

| Env var | Config key | Read at | Default |
| --- | --- | --- | --- |
| `Fleans__LifecycleEvents__RefreshInterval` | `Fleans:LifecycleEvents:RefreshInterval` | `Fleans.Application` | `00:00:01` |
| `Fleans__LifecycleEvents__HeartbeatInterval` | `Fleans:LifecycleEvents:HeartbeatInterval` | `Fleans.Application` | `00:00:15` |
| `Fleans__LifecycleEvents__SubscriberTimeout` | `Fleans:LifecycleEvents:SubscriberTimeout` | `Fleans.Application` | `00:00:45` |
| `Fleans__LifecycleEvents__MaxQueuedEvents` | `Fleans:LifecycleEvents:MaxQueuedEvents` | `Fleans.Application` | `10000` |
| `Fleans__LifecycleEvents__MaxSubscribers` | `Fleans:LifecycleEvents:MaxSubscribers` | `Fleans.Application` | `100` |

`RefreshInterval` is how often each silo reloads the list of open subscriptions; a new subscription is told `Subscribed` two of these after it opens. `HeartbeatInterval` is how often an open subscription is renewed and sent a heartbeat; one not renewed for `SubscriberTimeout` (must be longer) is dropped, which bounds how long silos keep sending to a subscriber behind a crashed API host. `MaxQueuedEvents` is how many events wait for one slow subscriber before further ones are dropped. `MaxSubscribers` is how many open subscriber streams one API process accepts; a further `Subscribe` is refused with `RESOURCE_EXHAUSTED`. Invalid values fail at startup.

Subscribers built on `Fleans.ExternalTasks.Sdk` read `Fleans:LifecycleEventSubscriber` (`EngineUrl`, `SubscriberName`, `EventTypes`, `WorkflowId`, `UseGrpcWeb`, `AccessToken` or `ClientCredentials:*`, `ReconnectDelay`) — see the [guide](/fleans/guides/lifecycle-events/#2-subscribe-from-net).

### Reminders (timers)

Every pending BPMN timer is one Orleans reminder. Every silo must use the same provider. Custom-task workers are not silos and need no reminder settings.

| Env var | Config key | Read at | Default |
| --- | --- | --- | --- |
| `Fleans__Reminders__Provider` | `Fleans:Reminders:Provider` | `Fleans.ServiceDefaults` | `"Redis"` (case-insensitive; accepts `Redis` or `Postgres`) |
| `Fleans__Reminders__ReminderLoadingWindow` | `Fleans:Reminders:ReminderLoadingWindow` | `Fleans.ServiceDefaults` (bound onto Orleans `ReminderOptions`) | `00:10:00` |
| `Fleans__Reminders__RefreshReminderListPeriod` | `Fleans:Reminders:RefreshReminderListPeriod` | (binding) | `00:05:00` |

`Redis` keeps the reminders on the `orleans-redis` connection — no extra infrastructure, but every reminder of the cluster lives in one Redis key. **`Postgres` is the recommended production provider** once pending timers reach the millions; it requires `Persistence:Provider=Postgres` (the silo refuses to start otherwise) and uses `ConnectionStrings:fleans-reminders`, falling back to `ConnectionStrings:fleans`. Give the reminders their own database: every silo re-reads its slice of the reminder ring every `RefreshReminderListPeriod`, and those reads should not compete with the journal and read model. The reminders tables are created at startup; the database must exist.

`ReminderLoadingWindow` keeps only reminders due within the window in memory (it must be at least `RefreshReminderListPeriod`). A longer window rides out a longer reminder-store outage without late timers, at the cost of silo memory.

| Env var | Config key | Read at | Default |
| --- | --- | --- | --- |
| `Fleans__Timers__DeliveryConcurrency` | `Fleans:Timers:DeliveryConcurrency` | `Fleans.Application` (Core silos) | `64`. Since v0.15.0. |

`DeliveryConcurrency` is how many due timers one Core silo delivers to their workflow instances at a time; the instances themselves can live on any Core silo, so the cluster as a whole delivers about `silos × DeliveryConcurrency` at once. Orleans fires every due reminder at once; each delivery reactivates its instance, so a burst of timers above what the cluster can process would otherwise run all at once and exhaust the silos' memory. A timer that falls due while every slot is busy is not delivered on that tick: its reminder stays and ticks again a minute later, and `fleans.timer.deferred` counts the skipped tick. A saturated silo logs one Warning (EventId 10007) at most once a minute. A burst above capacity therefore shows up as timer lag (`fleans.timer.lag`) in steps of a minute instead of failing silos. Below capacity no tick is deferred. Deferred timers have no priority over newly due ones, so under a sustained overload (not a one-off burst) a single timer can be deferred many minutes in a row. On a 4-vCPU test stack with three 1 GB Core silos, 64 drained 60 000 timers due within one minute in about 6.5 minutes with no silo lost; 128 was barely faster and used more memory, 32 took 10.5 minutes ([load testing](/fleans/reference/load-testing/)). Raise it on Core silos with more CPU and memory, lower it if silos run short of memory when many timers fall due together. Values below 1 fail at startup.

### Clustering (Orleans membership)

The membership table decides which silo is alive. Every silo **and** every Orleans client (Web, MCP, `Fleans.Api` with `Fleans:Role=Api`) of one cluster must use the same provider — the table is also the clients' gateway list.

| Env var | Config key | Read at | Default |
| --- | --- | --- | --- |
| `Fleans__Clustering__Provider` | `Fleans:Clustering:Provider` | `Fleans.ServiceDefaults` (Api, Worker, Web, MCP) | `"Redis"` (case-insensitive; accepts `Redis` or `Postgres`) |
| `Fleans__Kubernetes__Enabled` | `Fleans:Kubernetes:Enabled` | `Fleans.ServiceDefaults` (silos) | `false` (the Helm chart sets `true`) |
| `POD_NAME`, `POD_NAMESPACE`, `POD_IP` | — | Orleans Kubernetes hosting | From the Kubernetes downward API. |
| `shutdownTimeoutSeconds` | `shutdownTimeoutSeconds` | .NET host (`HostOptions.ShutdownTimeout`) | `30`; the Helm chart sets `terminationGracePeriodSeconds − 10`. |
| `Fleans__Clustering__Membership__<Option>` | `Fleans:Clustering:Membership:<Option>` | `Fleans.ServiceDefaults` (silos) | Orleans' `ClusterMembershipOptions` defaults, e.g. `IAmAliveTablePublishTimeout` `00:00:30`, `NumMissedTableIAmAliveLimit` `3`, `ProbeTimeout` `00:00:05`, `MaxJoinAttemptTime` `00:05:00`, `DefunctSiloExpiration` `7.00:00:00`. Since v0.15.0. |

`Redis` keeps membership on the `orleans-redis` connection. Redis replication is asynchronous, so a Redis failover can drop an acknowledged membership write. **`Postgres` is the recommended production provider**: it requires `Persistence:Provider=Postgres` (the silo refuses to start otherwise), uses `ConnectionStrings:fleans-cluster`, falling back to `ConnectionStrings:fleans`, and creates its tables at startup (the database must exist). Run that Postgres highly available (e.g. Patroni) — while the table is unreachable no silo can join or be declared dead. Unknown provider values fail startup.

**Restarting after a crash.** A silo that crashed, or whose stop ran out of time, stays *Active* in a persistent membership table, and Orleans won't let a new silo join while it can't reach an Active one. A starting silo therefore declares dead any other Active silo whose heartbeat it has watched stay unchanged for longer than `IAmAliveTablePublishTimeout × NumMissedTableIAmAliveLimit` (90 s by default) and logs EventId 11410 for each; live silos rewrite their heartbeat every 30 s. So a single silo restarted right after a crash turns healthy within about 100 s instead of failing to start. To shorten that on a single-silo install, set `Fleans__Clustering__Membership__IAmAliveTablePublishTimeout=00:00:10` (30 s window).

This sweep is new in **v0.15.0**. On v0.14.0 and earlier a restarted silo never declares the stale silo dead and exits after 5 minutes, so waiting ends in a restart loop. Recover by hand instead: stop every silo, mark the stale entries dead, then start the silos. On Postgres run `UPDATE orleansmembershiptable SET status = 6 WHERE status = 3;`. On Redis delete the membership key `<Orleans:ServiceId>/members/<Orleans:ClusterId>` (`DEL fleans/members/fleans` with the default ids).

To keep the stale entry from appearing at all, give every silo container 60 s to stop and set `shutdownTimeoutSeconds=50`, the same 10 s margin the Helm chart uses: `docker run --stop-timeout 60` or Compose `stop_grace_period: 60s`. Docker's default of 10 s can kill a silo before it leaves the table. The [topology](/fleans/guides/topology-single-postgres/) Compose files and the release Compose bundle set both.

`Fleans:Kubernetes:Enabled=true` turns on Orleans Kubernetes hosting: a silo whose pod is gone is declared dead immediately instead of after the probe window. The pod name becomes the silo name and **must start with the silo's role** (`core-…`, `worker-…`, `combined-…`), because Fleans placement reads the role from that prefix; the silo refuses to start otherwise. The pod's service account needs `get`, `list`, `watch` and `patch` on `pods`, and the pods need the labels `orleans/serviceId` / `orleans/clusterId` matching `Orleans__ServiceId` / `Orleans__ClusterId`. The [Helm chart](/fleans/guides/self-host-helm/#clustering-and-kubernetes-hosting) sets all of this up.

### Redis

Redis is optional. A host connects to `ConnectionStrings:orleans-redis` — and adds the Redis check to `/health` — only when a provider it uses is Redis: on a silo, any of `Fleans:Clustering:Provider`, `Fleans:Reminders:Provider` and `Fleans:Streaming:Provider` (all three default to Redis); on an Orleans client (Web, MCP, `Fleans.Api` with `Fleans:Role=Api`), the clustering provider alone. To run without Redis, set all three on every host:

```bash
Fleans__Clustering__Provider=Postgres
Fleans__Reminders__Provider=Postgres
# Or AzureQueue; Memory for a single silo
Fleans__Streaming__Provider=Kafka
# Required by the two Postgres providers
Persistence__Provider=Postgres
```

The [Compose bundle](/fleans/guides/self-host-docker-compose/) sets `Orleans__Clustering__ProviderType=Redis` on every service, which conflicts with `Fleans__Clustering__Provider=Postgres` (the host fails at startup); remove those `Orleans__Clustering__*` lines from its `docker-compose.yaml` before switching membership. An override file can still move reminders and streams.

Without Redis the Web admin UI keeps its ASP.NET Core Data Protection keys (sign-in cookies) inside the process, so with OIDC enabled run one Web instance.

### Load shedding

| Env var | Config key | Read at | Default |
| --- | --- | --- | --- |
| `Fleans__LoadShedding__Enabled` | `Fleans:LoadShedding:Enabled` | `Fleans.ServiceDefaults` (silos) | `false` |
| `Fleans__LoadShedding__CpuThreshold` | `Fleans:LoadShedding:CpuThreshold` | `Fleans.ServiceDefaults` (silos) | `95` (Orleans default; 1–100, validated by Orleans at startup) |

Orleans load shedding: while a silo's CPU is above the threshold, its gateway rejects new requests from Orleans clients (Web, MCP, `Fleans.Api` with `Fleans:Role=Api`) instead of queueing them, and stream pulling agents slow down. The REST API answers a rejected call with `503 Service Unavailable`. Calls between silos — and REST calls a `Core` / `Combined` silo serves itself — are not shed, so pair it with `Fleans:Role=Api`. Set it on every silo.

### Admission control

| Env var | Config key | Read at | Default |
| --- | --- | --- | --- |
| `Fleans__Admission__Enabled` | `Fleans:Admission:Enabled` | `Fleans.Api` | `true` |
| `Fleans__Admission__TargetLatencyMs` | `Fleans:Admission:TargetLatencyMs` | `Fleans.Api` | `500` |
| `Fleans__Admission__InitialLimit` | `Fleans:Admission:InitialLimit` | `Fleans.Api` | `64` |
| `Fleans__Admission__MinLimit` | `Fleans:Admission:MinLimit` | `Fleans.Api` | `8` |
| `Fleans__Admission__MaxLimit` | `Fleans:Admission:MaxLimit` | `Fleans.Api` | `1024` |
| `Fleans__Admission__WindowMs` | `Fleans:Admission:WindowMs` | `Fleans.Api` | `1000` |

An adaptive limit on how many REST mutations one `Fleans.Api` process has in flight: the endpoints with the `workflow-mutation` and `task-operation` policies (start, messages, signals, deploy, user-task and custom-task operations). A request over the limit is answered at once with `429 Too Many Requests` and `Retry-After: 1`; it never reaches the cluster. Reads and admin endpoints are not limited.

The limit follows the cluster. Once a second it looks at the p95 latency of the requests that finished: over `TargetLatencyMs` — or any request failed with a grain-call timeout or an Orleans error such as a shedding gateway — it is cut by a quarter, never below `MinLimit`; under the target with at least half the limit in use, it grows by one, never above `MaxLimit`. Past the CPU ceiling a cluster stops completing work rather than slowing down, and the rate it can sustain under contention is lower than the peak it reaches on an idle start, so a fixed rate limit has to sit well below the ceiling; this limit moves with it.

It is on by default because it only moves when the target is missed — a healthy cluster answers far below 500 ms — and it never limits a process below `MinLimit` concurrent requests, so a single client does not see a `429`. Set `TargetLatencyMs` to about twice the p99 of your start requests at normal load. Every `Fleans.Api` process keeps its own limit, so it scales with the number of API replicas. The fixed `RateLimiting` policies ([REST API reference](/fleans/reference/api/#rate-limiting)) still apply and run first. Limit changes are logged (EventId 8300, Warning, when it shrinks) and exported as `fleans.admission.limit` and `fleans.admission.rejected` ([Observability](/fleans/reference/observability/)). Invalid values fail at startup.

### Authentication

Auth keys are **per-host** — the API and the Web admin UI use different OIDC flows (JWT-bearer vs OIDC code-flow), so the keys split cleanly between hosts. Setting an API-only key on the Web host (or vice-versa) has no effect.

| Env var | Config key | Read at | Applies to |
| --- | --- | --- | --- |
| `Authentication__AllowAnonymous` | `Authentication:AllowAnonymous` | `Fleans.Api`, `Fleans.Web`, `Fleans.Mcp` | `true` lets a host without `Authentication:Authority` start outside the `Development` environment. Default `false`: such a host fails at startup. See [Running without authentication](/fleans/reference/authentication/#running-without-authentication). |
| `Authentication__Authority` | `Authentication:Authority` | `Fleans.Api`, `Fleans.Web`, `Fleans.Mcp` | **All HTTP hosts.** OIDC issuer URL. Setting this enables JWT enforcement on every API and MCP endpoint and OIDC sign-in on the admin UI. When missing, a host starts only in `Development` or with `Authentication__AllowAnonymous=true`. On `Fleans.Web` it requires `Authentication__ClientId` too, or the admin UI fails at startup. |
| `Authentication__Audience` | `Authentication:Audience` | `Fleans.Api`, `Fleans.Mcp` | JWT `aud` claim the host requires. Default: `"fleans-api"` (API), `"fleans-mcp"` (MCP). Setting it on the Web host has no effect. |
| `Authentication__RequireHttpsMetadata` | `Authentication:RequireHttpsMetadata` | `Fleans.Api`, `Fleans.Web`, `Fleans.Mcp` | Default `true`: the IdP's metadata must be served over HTTPS. Set `false` only for a local IdP on plain HTTP. |
| `Authentication__RoleClaim` | `Authentication:RoleClaim` | `Fleans.Api`, `Fleans.Web`, `Fleans.Mcp` | Claim holding the caller's Fleans roles (`admin`, `operator`, `user`, `deployer`, `debugger`, `worker`; Next release: also `starter` and `viewer`). Default: `"roles"`. Set the same value on all three hosts. See [Authorization (roles)](/fleans/reference/authorization/). |
| `Authentication__TaskTypesClaim` | `Authentication:TaskTypesClaim` | `Fleans.Api` | Claim listing the task types a `worker`-only caller may run over gRPC (task types or `*`-suffixed prefixes). Default `"fleans_task_types"`. See [External-task workers](/fleans/reference/authorization/#external-task-workers). |
| `Authentication__ClientId` | `Authentication:ClientId` | `Fleans.Web` | **Web only.** OIDC client identifier for the Blazor Server admin UI. Setting on the API has no effect. |
| `Authentication__ClientSecret` | `Authentication:ClientSecret` | `Fleans.Web` | **Web only.** OIDC client secret. Source from a Secret/Key Vault, not appsettings, in production. |
| `Authentication__CookieExpireMinutes` | `Authentication:CookieExpireMinutes` | `Fleans.Web` | **Web only.** Lifetime of the sign-in cookie, sliding. Default `60`. |
| `Authentication__UserIdClaim` | `Authentication:UserIdClaim` | `Fleans.Api`, `Fleans.Web` | Claim that identifies the caller for user-task claims and assignments and for deployment requests, and the reviewer name in the Admin UI. Default `"preferred_username"`; prefer a claim users cannot change (`sub`, `oid`). |
| `Authentication__GroupsClaim` | `Authentication:GroupsClaim` | `Fleans.Api`, `Fleans.Web` | Claim holding the caller's groups, for user-task candidate groups and deploy reviewer groups. Default `"groups"`; `roles` and `role` don't work on the API. Set the same value on both hosts. |
| `Authentication__KnownProxies__N` | `Authentication:KnownProxies:N` | `Fleans.Web` | **Web only.** IP addresses of reverse proxies whose `X-Forwarded-For` / `X-Forwarded-Proto` are honoured, e.g. `Authentication__KnownProxies__0=10.0.0.5`. Default: none, so the headers are ignored. |
| `Authentication__KnownNetworks__N` | `Authentication:KnownNetworks:N` | `Fleans.Web` | **Web only.** The same as CIDR ranges, e.g. `Authentication__KnownNetworks__0=10.0.0.0/8`. Behind a TLS-terminating proxy or Kubernetes Ingress set one of the two, or the admin UI builds an `http://` OIDC redirect URI. |

With `Authentication:Authority` unset, a host fails at startup outside `Development` unless `Authentication:AllowAnonymous=true`. When it does start that way, the REST API, the gRPC external-task endpoint, the MCP server and the admin UI accept anonymous requests, and every role check allows everyone. The admin UI needs `ClientId` as well as `Authority`: with an `Authority` and no `ClientId` it fails at startup instead of running open.


See [Authentication](/fleans/reference/authentication/) for the full role-claim plan and reverse-proxy guidance.

### Deploy approvals and environments

See the [Deploy approvals and environments guide](/fleans/guides/deployments/).

| Env var | Config key | Read at | Default | Purpose |
| --- | --- | --- | --- | --- |
| `Fleans__Deployments__RequiredApprovals` | `Fleans:Deployments:RequiredApprovals` | `Fleans.Api`, `Fleans.Web`, `Fleans.Mcp` — **set it on all of them** | `0` | Approvals from distinct non-requesters a deploy needs. `0` deploys immediately; above it direct deploys answer 409 and go through deployment requests. |
| `Fleans__Deployments__ReviewerGroups__N` | `Fleans:Deployments:ReviewerGroups:N` | `Fleans.Api`, `Fleans.Web`, `Fleans.Mcp` | *(none)* | Groups (from `Authentication:GroupsClaim`) whose members may approve or reject. Empty: anyone but the requester. |
| `Fleans__Environment__Name` | `Fleans:Environment:Name` | `Fleans.Web` | *(empty: "this Fleans cluster")* | This cluster's name in the Admin UI. |
| `Fleans__Environment__PromotionTargets__N__Name`, `…__ApiUrl` | `Fleans:Environment:PromotionTargets:N:Name`, `…:ApiUrl` | `Fleans.Web` | *(none)* | Clusters this Admin UI can promote a version to. Names must be unique, URLs absolute — checked at startup. |
| `Fleans__Environment__PromotionTargets__N__TokenUrl`, `…__ClientId`, `…__ClientSecret`, `…__Scope` | `…:TokenUrl`, `…:ClientId`, `…:ClientSecret`, `…:Scope` | `Fleans.Web` | *(none)* | OAuth2 client credentials for a target with authentication on. |

### Instance migration

See the [Instance migration guide](/fleans/guides/instance-migration/).

| Env var | Config key | Read at | Default | Purpose |
| --- | --- | --- | --- | --- |
| `Fleans__Migration__MaxBatchSize` | `Fleans:Migration:MaxBatchSize` | `Fleans.Api`, `Fleans.Web` | `100` | Most instances one migrate request handles; a version with more migrates a batch at a time (continuation token). |
| `Fleans__Migration__MaxParallelism` | `Fleans:Migration:MaxParallelism` | `Fleans.Api`, `Fleans.Web` | `16` | Instances migrated at once within a request. |

### Editor AI assistant

See the [assistant backend contract](/fleans/reference/assistant-backend-contract/).
The same endpoint serves the optional [Knowledge tab](/fleans/guides/knowledge/) when the backend offers a knowledge index; there is no separate setting.

| Env var | Config key | Read at | Default | Purpose |
| --- | --- | --- | --- | --- |
| `Fleans__Assistant__Endpoint` | `Fleans:Assistant:Endpoint` | `Fleans.Web` | *(empty: panel hidden)* | Base URL of the assistant backend; the editor runs the AG-UI agent at `{Endpoint}/assistant/agent`. Must be an absolute `http(s)` URL — checked at startup. With authentication on, the signed-in user's access token is forwarded to it. |
| `Fleans__Assistant__Timeout` | `Fleans:Assistant:Timeout` | `Fleans.Web` | `00:02:00` | How long one answer, event stream included, may take before the panel reports a timeout. |

### Connection strings

| Env var | Config key | Read at | Notes |
| --- | --- | --- | --- |
| `ConnectionStrings__fleans` | `ConnectionStrings:fleans` | `Fleans.ServiceDefaults` | **Required when `Persistence:Provider=Postgres`.** Workflow command-side database (grain state + read model, and the journal unless `fleans-journal` is set). Throws at startup if missing. |
| `ConnectionStrings__fleans-query` | `ConnectionStrings:fleans-query` | `Fleans.ServiceDefaults` | Optional read-replica for the query-side projection. Falls back to the `fleans` write connection when unset. |
| `ConnectionStrings__fleans-journal` | `ConnectionStrings:fleans-journal` | `Fleans.ServiceDefaults` | Optional database for the workflow journal (event batches + snapshots). Falls back to the `fleans` database when unset; required when `Persistence:Journal:Provider` is not of the main provider's family (e.g. a PostgreSQL journal next to SQLite). |
| `ConnectionStrings__fleans-reminders` | `ConnectionStrings:fleans-reminders` | `Fleans.ServiceDefaults` | Optional dedicated database for the Orleans reminders when `Fleans:Reminders:Provider=Postgres` (recommended in production). Falls back to `fleans` when unset. See [Reminders](#reminders-timers). |
| `ConnectionStrings__fleans-cluster` | `ConnectionStrings:fleans-cluster` | `Fleans.ServiceDefaults` | Optional dedicated database for the Orleans membership table when `Fleans:Clustering:Provider=Postgres`. Falls back to `fleans` when unset. See [Clustering](#clustering-orleans-membership). |
| `ConnectionStrings__orleans-redis` | `ConnectionStrings:orleans-redis` | `Fleans.Api`, `Fleans.WorkerHost`, `Fleans.Web`, `Fleans.Mcp` | **Required while clustering, reminders or streams use Redis** (all three default to Redis; on Orleans clients only clustering counts) — see [Redis](#redis). The process fails at startup when it needs the connection and it is missing. Note the name — it's `orleans-redis`, not bare `redis`. |

### .NET runtime

These are standard ASP.NET Core / .NET runtime keys, not Fleans-specific — listed here for completeness because every operator sets them.

| Env var | Effect |
| --- | --- |
| `ASPNETCORE_URLS` | Kestrel binding URL(s). Overrides `launchSettings.json` and `applicationUrl`. |
| `ASPNETCORE_HTTP_PORTS` | Newer alternative to `ASPNETCORE_URLS` for plain-port binding (e.g. `8080`). |
| `DOTNET_PRINT_TELEMETRY_MESSAGE` | Set `false` to suppress the .NET CLI telemetry banner at process startup. |
| `Orleans__ClusterId` | Orleans cluster identifier. Set it explicitly per environment (e.g. `fleans-production`), the same on every process of the cluster. See [Deployment / Update strategy](/fleans/reference/deployment/#update-strategy) for rolling-restart constraints. |
| `Orleans__ServiceId` | Orleans service identifier. Stable per logical service, the same on every process. |
| `Orleans__Endpoints__SiloPort` | Port silos use to talk to each other. Default `11111`. Silos only. |
| `Orleans__Endpoints__GatewayPort` | Port Orleans clients (Web, MCP, `Fleans:Role=Api`) connect to on every silo. Default `30000`. Silos only. |
| `Orleans__Endpoints__AdvertisedIPAddress` | Address a silo writes into the membership table for the others to dial. Default: detected from the host's network interfaces. See [Running the containers yourself](/fleans/reference/deployment/#running-the-containers-yourself). |
| `HTTP_PORTS` | Plain-port Kestrel binding, the same as `ASPNETCORE_HTTP_PORTS`; the images listen on `8080` by default. |
| `Logging__LogLevel__Default` | Minimum log level, also for the OTLP log exporter. The `fleans-api`, `fleans-web` and `fleans-worker` images default to `Warning`; set `Information` to see the Information EventIds. Per category: `Logging__LogLevel__<category>` — see [Filtering by log level](/fleans/reference/troubleshooting-logs-debugging/#filtering-by-log-level). |
| `OTEL_EXPORTER_OTLP_ENDPOINT` | Where traces, metrics and logs are sent. Unset: nothing is exported. See [Wiring an OTLP collector](/fleans/reference/observability/#wiring-an-otlp-collector). |
| `Orleans__EnableDistributedTracing` | `true` makes Orleans emit a span per grain call (the `Microsoft.Orleans.*` activity sources). Off unless set; the Compose bundle sets it, the Helm chart does not (add it with `extraEnv`). |

## Deployment-specific cross-references

- [Deployment](/fleans/reference/deployment/) — the Compose bundle, Kubernetes manifests, and [running the containers yourself](/fleans/reference/deployment/#running-the-containers-yourself) with the minimum keys per process.
- [Persistence](/fleans/reference/persistence/) — provider-specific connection-string semantics and migration behavior.
- [Streaming](/fleans/reference/streaming/) — Kafka topic naming, at-least-once semantics, and the `memory`-vs-`kafka` decision.
- [Authentication](/fleans/reference/authentication/) — full IdP setup walkthrough that consumes the `Authentication:*` keys above.
