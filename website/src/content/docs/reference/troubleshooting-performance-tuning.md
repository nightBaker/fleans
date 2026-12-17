---
title: Performance Tuning
description: Throughput, pagination, and capacity knobs for Fleans streaming providers and persistence.
---

This page documents the operator-tunable knobs that affect Fleans throughput. For provider selection and full configuration reference, see [Streaming](/fleans/reference/streaming/) and [Persistence](/fleans/reference/persistence/).

<figure class="arch-diagram" style="--arch-ratio: 980 / 538">
  <iframe data-arch-src="/fleans/diagrams/perf-tuning-map.html" src="/fleans/diagrams/perf-tuning-map.html?embed=1" title="Performance tuning map" loading="lazy"></iframe>
  <figcaption>Throughput knobs and their defaults: stream queue counts set how many pulling agents each silo runs; persistence knobs bound event-replay size and user-task query cost. <a href="/fleans/diagrams/perf-tuning-map.html" target="_blank" rel="noopener">Open interactive diagram ↗</a></figcaption>
</figure>

## Scale knobs

Each knob is described in full on [Configuration](/fleans/reference/configuration/); this table
indexes them by the symptom they address. Sizing numbers per instance, timer and process are in
[Sizing and scaling](/fleans/guides/topology-scalable/#sizing-and-scaling).

| Symptom | Knob | Default | Configuration |
| --- | --- | --- | --- |
| Start latency climbs and silos saturate under a burst of starts | `Fleans:Admission:*` — adaptive limit on concurrent starts per API process, answers `429` | on | [Admission control](/fleans/reference/configuration/#admission-control) |
| Silo CPU pinned near 100 % and Orleans clients time out | `Fleans:LoadShedding:Enabled`, `CpuThreshold` — the gateway rejects client calls above the threshold | off, `95` | [Load shedding](/fleans/reference/configuration/#load-shedding) |
| Instance lists lag (`fleans.projection.lag`) | `Fleans:Projector:BucketCount`, `MaxBatchSize`, `MaxConcurrentBatches`, `MaxConcurrentReplays` | `64`, `64`, see page | [Read-model projector](/fleans/reference/configuration/#read-model-projector) |
| Added Worker silos stay idle while scripts queue | `Fleans:Worker:EvaluatorKeyCount` — keys script dispatches spread over; caps the Worker silos one Core silo uses | `16` | [Script tasks and conditions](/fleans/reference/configuration/#script-tasks-and-conditions) |
| Timers fire late in one-minute steps (`fleans.timer.deferred`, EventId 10007) | `Fleans:Timers:DeliveryConcurrency` — due timers delivered at once per Core silo | `64` | [Reminders (timers)](/fleans/reference/configuration/#reminders-timers) |
| A signal broadcast to many instances is slow, or crowds out other work | `Fleans:Signals:DeliveryConcurrency` (`BucketCount` only on an empty cluster) | `1` (`64`) | [Signals](/fleans/reference/configuration/#signals) |
| Silo pods OOM-killed although the silo heap looks normal, or scripts wait for a free process | `Fleans:Expressions:Processes`, `MemoryLimitMegabytes` — expression processes per silo and the heap limit of each; they count against the pod's memory: silo + `Processes` × (`MemoryLimitMegabytes` + ~30 MB) | `2`, `128` | [Expression isolation](/fleans/reference/configuration/#expression-isolation) |
| Silo memory grows with many waiting instances |
 `Fleans:Instances:IdleCollectionAge` — how long an idle instance stays in memory | `00:02:00` | [Workflow instances in memory](/fleans/reference/configuration/#workflow-instances-in-memory) |
| Activating a long-running instance is slow | `Persistence:SnapshotInterval`, `Persistence:MaxEventsPerLoad` | `500`, `1000` | [Long-running instances](#long-running-instances) |
| Stream backlog, custom tasks or projections delivered late | stream queue counts | `8` | [Stream provider sizing](#stream-provider-sizing) |
| `53300: too many clients` from PostgreSQL | `Maximum Pool Size` in the connection strings | `100` per pool | [Connection budget](/fleans/reference/persistence/#connection-budget) |

## Stream provider sizing

### Kafka

Two sizing knobs on `KafkaStreamingOptions`:

| Knob | Default | What it controls |
|------|---------|------------------|
| `Fleans:Streaming:Kafka:QueueCount` | `8` | Orleans-side pulling-agent count — one consumer per queue, each subscribed to one single-partition topic. Matches `Redis:TotalQueueCount` semantics. Same value on every host; see the [rehash caveat](/fleans/reference/streaming/#orleans-parallelism-all-queue-backed-providers) before changing it on a live cluster. |
| `Fleans:Streaming:Kafka:ReplicationFactor` | `3` | Per-topic broker replication, capped at the live broker count (`1` on a single broker). |

Production deployments: SASL / TLS brokers are configured as in [Kafka security](/fleans/reference/streaming/#kafka-security-sasl--tls); see [Production-readiness gaps](/fleans/reference/streaming/#production-readiness-gaps) for what the adapter still leaves to you. Poison records can be routed to a dead-letter topic — see [Streaming](/fleans/reference/streaming/#poison-records-and-the-dead-letter-topic).

### Redis

Two knobs:

| Knob | Default | What it controls |
|------|---------|------------------|
| `Fleans:Streaming:Redis:TotalQueueCount` | `8` | Orleans-side queue count for the Redis stream provider. Each silo's pulling agents spread across this many queues. FIFO is guaranteed per stream; cross-instance traffic distributes across `TotalQueueCount` Redis queues. Same value on every host. Helm: `streaming.redis.totalQueueCount`. |
| `Fleans:Streaming:Redis:MaxStreamLength` | `100000` | Entries kept per Redis stream. Redis trims by length whether or not an entry was delivered, so size it above your largest expected backlog — see [Delivery window and Redis trimming](/fleans/reference/streaming/#delivery-window-and-redis-trimming). |

Redis streaming (the default provider) uses a third-party Orleans stream-provider package that ships in the Fleans images.

### AzureQueue

`QueueNames` list length (default `8` entries). Tune by populating `Fleans__Streaming__AzureQueue__QueueNames__0..N` environment variables. **Since v1.0.1-beta:** the list replaces the defaults; on v1.0.0-beta and earlier it is appended to the eight default names (see [Streaming](/fleans/reference/streaming/#orleans-parallelism-all-queue-backed-providers)).

## Persistence query pagination

### User-task list query

The user-task list query is paginated via [Sieve](https://github.com/Biarity/Sieve) and applies the assignee/candidate-group filter at the SQL level on PostgreSQL (via `FromSqlInterpolated` + an array containment match on the candidate columns). On PostgreSQL the filter, sort and count are served by partial indexes over live (created or claimed) tasks only, so finished tasks kept until their instance is purged do not slow the inbox down; the PostgreSQL path (`PostgresUserTaskFilterStrategy`) avoids materializing the full table. SQLite users with similar-scale workloads should switch to PostgreSQL (`Persistence__Provider=Postgres` plus a `ConnectionStrings__fleans` connection string — see [Persistence](/fleans/reference/persistence/)).

### Instance lists

The per-process instance lists (management UI, `GET /Definitions/{key}/instances`) are served by an index on process definition and creation time, so the newest-first page of one version reads only its own rows (the all-versions list of a key with several versions still sorts that key's instances), and the running-instance count used by instance migration reads only unfinished instances. The total is counted up to 10,000 (or the end of the requested page): a process with more instances shows "10,000+" and the response sets `isTotalCountCapped`. Paging still works past the cap. Since v1.0.5-beta.

### Event store reads

`EfCoreEventStore.ReadEventsAsync` honors a configurable row limit. The default is `MaxEventsPerLoad = 1000` (from `FleansPersistenceOptions`).

| Knob | Default | What it controls |
|------|---------|------------------|
| `Persistence:MaxEventsPerLoad` | `1000` | Maximum number of events loaded per grain-activation replay. A load past this limit throws, so the instance cannot activate until the limit is raised. Reading an instance's full history is not limited: it reads the event log this many events at a time. The error says: *"Increase Persistence:MaxEventsPerLoad if this is intentional."* |
| `Persistence:SnapshotInterval` | `500` | A workflow instance snapshot (its state, without finished activities it no longer needs) is written every this many events. Activation loads the snapshot and replays at most about this many events after it. Lower it for faster reactivation, raise it to write less. |

For typical workflow volumes, the defaults are appropriate. `MaxEventsPerLoad` must be greater than `SnapshotInterval`; the silo refuses to start otherwise. A failed snapshot write (log EventId 1131) is retried for about 8.5 minutes (1145 per failed retry, 1143 on success, 1144 when the retries give up); after that the instance's next activation writes it. If snapshot writes keep failing, the event history after the last snapshot keeps growing. Fix the cause before it passes `MaxEventsPerLoad`, or raise the limit.

### Long-running instances

When a snapshot is written, the instance drops the finished activities it no longer needs from its state. A long loop at the top level of a process therefore keeps a small, constant snapshot, however long it runs. The event log keeps every event, and the full history is rebuilt from it when you ask for it.

Measured with a task and a gateway in a loop, almost no variables, on a development machine with in-memory SQLite:

| Steps | Events | Snapshot size | Reading the details of the running instance |
|---|---|---|---|
| 13 | 111 | 304 bytes | about 1 ms |
| 125 | 1,007 | 304 bytes | about 3 ms |
| 1,000 | 8,007 | 304 bytes | 25–40 ms |
| 2,250 | 18,007 | 304 bytes | 65–140 ms |

An instance that has written no snapshot yet, about the first 500 events, answers details from memory. After that, each details read of a running instance replays its event log, so a client that polls `GET /instances/{id}/state` on a very long instance pays that cost on every call. The admin UI's instance page reads once per load or **Refresh**. Once the instance finishes, its details come from the read model, and reading them costs the same however long it ran.

History still builds up while a scope stays open, because the engine reads it when the scope closes:

- A loop inside a sub-process or transaction keeps its entries until that sub-process ends.
- A loop on a branch of a parallel fork keeps its entries until the join.

Compensation records and transaction outcomes are also kept for the life of the instance.

If yours loops thousands of times inside a scope, you can:

- Move the repeated work into a [Call Activity](/fleans/concepts/bpmn-support/), because each child instance has its own state.
- Raise `Persistence:SnapshotInterval` to write less often. It must stay below `Persistence:MaxEventsPerLoad`.

## Related

- [Streaming](/fleans/reference/streaming/) — provider selection and config matrix.
- [Persistence](/fleans/reference/persistence/) — SQLite vs Postgres trade-offs.
- [Persistence — Sizing PostgreSQL and Citus](/fleans/reference/persistence/#sizing-postgresql-and-citus) — database disk, commits, replicas.
