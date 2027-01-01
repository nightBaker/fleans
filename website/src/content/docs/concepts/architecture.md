---
title: Architecture
description: How Fleans achieves scalability, reliability, and performance through Orleans virtual actors and event sourcing.
---

New to the terms? See the [Glossary](/fleans/concepts/glossary/).

## Layer overview

Fleans follows Clean Architecture / DDD layering:

<figure class="arch-diagram" style="--arch-ratio: 1400 / 598">
  <iframe data-arch-src="/fleans/diagrams/fleans-cluster.html" src="/fleans/diagrams/fleans-cluster.html?embed=1" title="Fleans deployment architecture" loading="lazy"></iframe>
  <figcaption>A Fleans deployment: your backend calls the REST API of the <code>fleans-api</code> image (the <code>fleans-core</code> service in the Compose bundle, <code>&lt;fullname&gt;-core</code> in Helm);
 Core and worker silos form one Orleans cluster. State lives in SQLite or PostgreSQL (optionally Citus for the journal), clustering and reminders in Redis or PostgreSQL, streams on Redis, Kafka or Azure Queue; another provider is a code change to the hosts. <a href="/fleans/diagrams/fleans-cluster.html" target="_blank" rel="noopener">Open interactive diagram ↗</a></figcaption>
</figure>

| Layer | Project | Responsibility |
|-------|---------|---------------|
| Domain | `Fleans.Domain` | Aggregates, value objects, domain events. Pure C#, no infrastructure. |
| Application | `Fleans.Application` | Orleans grains, command/query services, orchestration. |
| Infrastructure | `Fleans.Infrastructure` | BPMN parsing (Camunda XML), expression evaluation (DynamicExpresso). |
| Persistence | `Fleans.Persistence.*` | EF Core storage — SQLite (dev) and PostgreSQL (production). |
| API | `Fleans.Api` | ASP.NET Core REST API with rate limiting. |
| Admin UI | `Fleans.Web` | Blazor Server admin UI — calls grains directly, no HTTP hop. |
| Host | `Fleans.Aspire` | .NET Aspire host that wires everything together for local dev. |

The central grain is **`WorkflowInstance`** — an Orleans `JournaledGrain` that uses event sourcing for workflow state, with a read-side projection written to EF Core (CQRS).

## What Orleans gives us

[Orleans](https://learn.microsoft.com/dotnet/orleans/) is Microsoft's virtual actor framework. Every workflow instance in Fleans is an **Orleans grain** — a lightweight, addressable object that lives in memory on one silo (server) at a time. You never manage threads, locks, or instance routing yourself. Orleans handles activation, placement, and failover transparently.

This means Fleans inherits Orleans' distributed systems guarantees without building them from scratch: automatic cluster membership, location-transparent grain references, single-threaded grain execution (no concurrency bugs inside a workflow), and grain-level failure isolation.

## Scalability

**Horizontal scaling.** Each `WorkflowInstance` grain is an independent unit with no shared coordinator, so adding silos adds capacity. New silos take **new** activations; Orleans does not move busy grains to them. An existing activation moves only when it goes idle and is collected (a waiting workflow instance after `Fleans:Instances:IdleCollectionAge`, 2 minutes by default; other grains after Orleans' 15 minutes) or when its silo stops. The 64 read-model projector buckets stay activated as long as their instances keep advancing, so under steady load a newly added Worker silo gets no projector buckets until a Worker silo restarts. Scaling out is not free either: on the laptop-scale load-test stack, going from 1 to 3 Core silos gained 0.87–0.88 of the added resources ([measurements](/fleans/roadmap/v1/#first-run-on-one-laptop-october-2026-pre-release)), and beyond the silos the databases bound throughput — which is why the journal can move to its own, sharded store.

**Location transparency.** A grain reference is stable regardless of which silo hosts the grain. Orleans routes calls to the correct silo. Your code never needs to know where a workflow instance lives.

**Lazy activation.** Grains activate on first access and deactivate after idle timeout. Cluster memory scales with *active* workflows, not total historical instances. A cluster with 10 million completed workflows and 100 active ones uses memory for ~100 grains.

**CQRS database split.** Writes go through `FleanCommandDbContext`; reads go through `FleanQueryDbContext` (with `NoTracking` by default). PostgreSQL deployments can route reads to a replica via `ConnectionStrings:fleans-query` — no code changes, just configuration. The workflow journal and snapshots have a context of their own (`FleanJournalDbContext`), so they can move to a separate or sharded database (`ConnectionStrings:fleans-journal`, `Persistence:Journal:Provider=Citus`); they are only ever accessed by instance id.

**Fan-out via child grains.** A call activity starts its child process as its own `WorkflowInstance` grain, which Orleans can place on any Core silo, so a parent workflow fans work across the cluster. An embedded sub-process runs inside its parent's instance, in a child variable scope.

**Direct grain access from admin UI.** The Blazor Server admin panel (`Fleans.Web`) calls Orleans grains directly through the engine's command and query services — no HTTP API hop between the operator and workflow state.

## Reliability

**Event-sourced workflow state.** `WorkflowInstance` extends `JournaledGrain` with an append-only event log. State is reconstructed deterministically from events. After a silo crash, Orleans reactivates the grain on a surviving silo and replays the log — no workflow state is lost. Appends are idempotent: each one carries a batch id, so when a write is stored but its reply is lost (a timeout after the commit), the retry finds its own batch and does not store the events twice.

**Atomic state transitions.** Events drain via `DrainAndRaiseEvents()` + `ConfirmEvents()` in a single transaction. A crash mid-execution never leaves a workflow half-advanced — either the full batch of events persists, or none do.

**Per-workflow failure isolation.** Each grain has its own event stream and lifecycle. The engine is designed so that a bug or exception in one workflow instance does not corrupt another.

**Automatic silo failover.** When a silo leaves the cluster (crash, scale-down, rolling deploy), Orleans detects the membership change and reactivates affected grains on surviving silos, with no manual step for a single lost silo. Losing a shared store (the database, the reminder store, the stream provider) does need an operator — see [High availability — Detect and respond](/fleans/reference/high-availability/#detect-and-respond).

**Typed recovery paths.** BPMN error boundary events, escalation events, and compensation handlers provide structured, spec-compliant recovery — not ad-hoc try/catch.

**Structured audit trail.** Every state-mutating grain method is designed to have a `[LoggerMessage]` log call with documented EventId ranges, so state changes are not silent.

**Automatic schema creation.** PostgreSQL applies its EF Core migrations on startup; SQLite uses `EnsureCreated()`. That builds the schema of a fresh database — it is not an upgrade path: before 1.0, a release upgrade means fresh databases (see [Upgrading](/fleans/guides/upgrading/)).

## Performance

**In-memory grain state.** Mid-workflow steps read and write in-memory state on the hosting silo. Zero database round-trips until the next `ConfirmEvents()` flush.

**Conditions on the instance's silo, scripts one call away.** A gateway's conditions — like complex-gateway activation, multi-instance completion and conditional-event conditions — are evaluated for the workflow instance, in the same call that reaches the gateway, by an expression process of its own silo; each expression is compiled once per silo and reused, and every one is compiled at deploy, so a syntax error rejects the deploy instead of failing instances. A C# script task is sent straight to the script executor (a script in another language goes to an external worker instead), a stateless worker that runs locally on a `Combined` silo and on a `Worker` silo otherwise; the executor reports the result back, and the instance does not wait for it in the meantime. Neither passes through a stream, so neither waits for a queue poll: a step takes a few milliseconds instead of about a hundred. If a script's result does not come back in time (`Fleans:Worker:ScriptResultTimeout`, 30 s), the instance sends the script again, and fails the task after three tries. Every C# expression — script, condition or mapping — runs in a child process of its silo with a heap limit, and is stopped by killing that process when it runs too long, so a runaway expression in a deployed process cannot take the silo down with it ([Expression isolation](/fleans/reference/configuration/#expression-isolation)).

<figure class="arch-diagram" style="--arch-ratio: 1100 / 578">
  <iframe data-arch-src="/fleans/diagrams/event-sourcing-cqrs.html" src="/fleans/diagrams/event-sourcing-cqrs.html?embed=1" title="Event sourcing and CQRS data flow in Fleans" loading="lazy"></iframe>
  <figcaption>Commands change in-memory grain state, one <code>ConfirmEvents</code> transaction persists the batch, and lists and finished instances are read from a materialized projection instead of event replay. A running instance answers from its grain. <a href="/fleans/diagrams/event-sourcing-cqrs.html" target="_blank" rel="noopener">Open interactive diagram ↗</a></figcaption>
</figure>

**Materialized read-side projection, built off the hot path.** An instance only appends to its event log. When an append changes what the read side shows, it publishes a small `InstanceAdvanced(instanceId, version)` notification on the cluster's stream provider (Redis by default, Kafka optional). Instances are spread over a fixed number of projector buckets (64 by default) by a hash of their id, and the notification goes to the bucket's stream, so a burst of completions is handled by projectors already running instead of starting one per instance. A projector grain per bucket — on the worker silos, next to the script executor, so it stays off the silos that run workflows — reads the instance's events itself — latest snapshot plus the events after it, the same replay the instance uses — and writes each instance's row (status, timestamps, business id), so lists and filters never replay events. A burst of notifications for one instance becomes one projection, a slow projection holds back the rest of its bucket, and a repeated one changes nothing: each row stores the event-log version it reflects. Lists therefore lag the instance by a moment. A finished instance also gets its details — activities, variables, condition results — so `GET /instances/{id}/state` and the admin UI read it straight from the database. Until its row says finished, they ask the instance's grain, which holds the live state, so a caller always sees its own changes. The admin UI's instance page says which one you are looking at: "vN · live" (from the grain) or "vN · read model", and instance lists show each row's state version. If a projection fails, the stream redelivers the notification. If it still fails, or after a silo crash, the instance asks for a new projection on its next activation.

**Snapshots bound replay.** Every 500 events (`Persistence:SnapshotInterval`) the engine stores the instance's state, without the finished activities it no longer needs. Reactivation loads the latest snapshot and replays only the events after it. The event log stays the source of truth: snapshots and the read model are both derived from it, and a long-running instance's full history is rebuilt from the log when you ask for it.

**NoTracking reads by default.** The query `DbContext` skips EF Core change-tracking overhead on every read.

**Event batching.** All events from a single grain call persist in one transaction via `ConfirmEvents()`. A workflow step that emits 5 domain events makes 1 database write, not 5. The batch is stored as a single compact binary row, and variables are recorded as the values that changed, not as the whole scope.

**Binary intra-cluster protocol.** Orleans silos communicate via a binary protocol, not HTTP. Grain-to-grain calls within the cluster have minimal serialization overhead.

**Dynamic variables without schema migration.** Workflow variables use `ExpandoObject` + Newtonsoft.Json. Adding new variables to a BPMN process never requires a database migration.

## Deployment matrix

| Layout | Journal + read model | Membership, timers | Streams | Guide |
|--------|------------|------------|----------|-------|
| **Try it** — the Compose bundle | PostgreSQL | Redis | Redis | [Quick Start](/fleans/guides/quick-start/) |
| **Simplest production** — one engine silo | one PostgreSQL | same PostgreSQL | Memory | [Simplest start: one PostgreSQL](/fleans/guides/topology-single-postgres/) |
| **Recommended for scale** — roles scaled apart | Citus journal; PostgreSQL primary + replica | own PostgreSQL | Kafka | [Recommended for scale](/fleans/guides/topology-scalable/) |

Switching providers is configuration-only — set `Persistence:Provider` and the appropriate connection string. No code changes needed. See the [Persistence reference](/fleans/reference/persistence/) for details.

## Core and Worker silos

The engine host (`Fleans.Api`, image `fleans-api`) runs in one of four roles, selected via the `Fleans:Role` configuration key. The `fleans-worker` image (`Fleans.WorkerHost`) is a smaller host that defaults to the `Worker` role; the Helm chart runs its Worker silos from `fleans-api` with `Fleans__Role=Worker` instead.

| Role | What the silo hosts |
|------|--------------------|
| `Combined` *(default)* | Everything — WorkflowInstance, ProcessDefinition, timers, correlations, user tasks, **and** the StatelessWorker script executor. Right choice for single-node deployments. |
| `Core` | Workflow coordination grains and event-sourcing storage. Evaluates conditions itself, inside each workflow instance; sends C# script tasks to a Worker silo (scripts in other languages go to an [external worker](/fleans/concepts/activities/tasks/#other-script-languages)). |
| `Worker` | The StatelessWorker evaluators (`ScriptExecutorGrain`, and `ConditionExpressionEvaluatorGrain` for conditional start events) and the read-model projector, which builds instance lists and finished-instance views from the event log. Isolates CPU-bound script execution and projection writes from workflow state. Each Worker silo runs many scripts in parallel, and dispatches are spread across all Worker silos, so adding Worker silos adds script capacity — on a running cluster, after the Core silos restart ([why](/fleans/reference/configuration/#script-tasks-and-conditions)). |

The table lists where each role's grains are *placed*; it is not exclusive. The external-task
dispatcher and worker-pool grains (the gRPC hand-off to custom-task workers), the workflow events
publisher and the lifecycle events hub carry no role and can activate on any silo, Worker silos
included. The hub (`LifecycleEventHubGrain`) is a single grain for the whole cluster that keeps the
registry of [lifecycle-event](/fleans/guides/lifecycle-events/) subscribers in memory: when its silo
stops, subscribers lose their streams and reconnect, as the delivery contract describes.
 Core grains are
spread over the Core (or Combined) silos round-robin, one placement at a time. When no silo of the
preferred role is up, either kind falls back to any silo and logs Warning 11300 (Core) or 11301
(Worker).

The role is stamped onto the silo name as `{role}-{machine}-{guid}`, so the Orleans Dashboard (and other silos via membership gossip) can see which role each silo is running. With Kubernetes hosting on (`Fleans:Kubernetes:Enabled=true`, the Helm default) the pod name is the silo name instead, and it must start with the role (`core-…`, `worker-…`): a silo whose pod name lacks the prefix throws at startup and its pod crash-loops — see
 [Clustering](/fleans/reference/configuration/#clustering-orleans-membership). Set the role via the [`Fleans__Role` environment variable](/fleans/reference/configuration/#silo-role), an `appsettings.json` entry, or a command-line argument.

A small deployment stays on `Combined`. Splitting to `Core` + scaled `Worker` instances is an operational choice you can make later without code changes.

A fourth value, `Api`, runs `Fleans.Api` as an Orleans **client** instead of a silo: it hosts no grains and serves the REST API and the gRPC endpoint for [external workers](/fleans/guides/external-workers/), so API capacity scales separately from the silos that run workflows. It reaches the grains through the cluster's gateways, like the Web admin UI.
