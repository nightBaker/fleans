---
title: High availability
description: What happens to running workflows when a Fleans silo crashes or restarts, how long failover takes (measured), which stores must be highly available themselves, and the known limitations.
sidebar:
  order: 6
---

A Fleans cluster keeps running workflows when an engine silo goes away. Every workflow instance is
an Orleans grain whose state lives in the database, not in the silo's memory, so a lost instance
starts again on a surviving silo and continues from its last saved step. This page describes what
that looks like in practice, with numbers from a measured drill, and what you need to run for it to
work.

## What survives the loss of a silo

| Kind of work | What happens when its silo dies |
|---|---|
| A waiting instance (user task, message, signal, timer, external task) | Restarts on a surviving silo at its next call or timer. Nothing is lost: every step was written to the journal before the call that made it returned. |
| A BPMN timer | Fires from a surviving silo. Timers are Orleans reminders stored in the reminder store (Postgres or Redis), not in the silo. |
| A call to the lost silo (complete a task, send a message) | Fails or times out until the cluster declares the silo dead. Retry it; see [Clients must retry](#clients-must-retry). |
| A stream message (read-model update, custom task) | Delivered again by another silo. Kafka, Redis and Azure Queue streams are at-least-once; the engine ignores a message it has already handled. |
| A script running on the lost silo, or a custom task whose dispatcher was on it or whose worker dropped | Runs again: a script is sent again after its result timeout, a custom task when its stream message is delivered again. A handler's side effect can therefore happen twice; handlers must be idempotent. |

Each activity instance still completes or fails **exactly once**: a repeated completion, timer or
message for an activity that is no longer active is ignored.

## Failover time (measured)

Measured with the [drill below](#run-the-drill-yourself) on one laptop (Docker, 10 CPUs): the
[scalable layout](/fleans/guides/topology-scalable/) with 3 Core silos, membership and reminders on
Postgres, streams on Kafka, Orleans membership settings at their defaults. Each run started
150 instances that wait on a user task and a 90-second timer, then stopped one Core silo.

| Scenario | Silo declared dead | All 150 tasks completed (claim + complete) | Timer lag | Result |
|---|---|---|---|---|
| `docker kill` (crash) | 6 s after the kill | within 7 s; the 29 instances on the lost silo needed retries | max 0.6 s | 150/150 completed, task and timer each exactly once |
| `docker stop` (graceful) | the silo left by itself after 1.6 s | within 1.6 s; 5 calls retried | max 0.6 s | 150/150, exactly once |
| `docker kill` 2 s before the timers were due | not recorded | within 31 s; 7 calls waited out the 30 s response timeout, 13 were retried | 83 of 150 timers fired **60 s late** | 150/150, exactly once |

Instances on the surviving silos kept answering in about 0.1 s throughout.

What drives the numbers:

- **A crash is noticed by the other silos' probes.** Silos probe each other; when enough of them
  fail to reach a silo, they vote it dead in the membership table and its grains move. In the drill
  that took about 6 seconds, because a killed container stops answering immediately. A silo on a
  host that drops off the network without closing its connections takes longer: the probes have to
  time out.
- **A graceful stop is not noticed at all, the silo says goodbye.** On SIGTERM a silo leaves the
  membership table, hands over its grains and its share of the timers, then exits. Give it time to
  do that: the Helm chart sets `terminationGracePeriodSeconds: 60` and a shutdown timeout 10 s
  shorter. With plain Docker, `docker stop` waits only 10 seconds before SIGKILL; use
  `docker stop -t 60` or `stop_grace_period: 60s` in Compose, with `shutdownTimeoutSeconds=50`.
- **On Kubernetes, a deleted pod is removed from the cluster at once.** With
  `Fleans:Kubernetes:Enabled=true` (the chart's default) the silos watch the pods, so a pod that is
  deleted or evicted is declared dead without waiting for probes.

## Known limitations

- **A timer that falls due during failover fires late, in one-minute steps.** When a timer is due, its
  callback calls the workflow instance. If that instance was on the lost silo and the silo is not
  yet declared dead, the call fails and the timer tries again one minute later (the timer
  reminder's retry period). The timer never fires twice, but it is late. A
  timer due while the Core silos' timer delivery slots are full is also deferred by a minute, and
  under a sustained overload it can be deferred again and again (`fleans.timer.deferred`, EventId
  10007; see [`Fleans:Timers:DeliveryConcurrency`](/fleans/reference/configuration/#reminders-timers)). In the
  drill this affected 83 of 150 timers that were due 2 seconds after the kill. Timers due after the
  cluster has recovered fire on time.
- **A timer whose delivery keeps failing is dropped after 24 hours** (since v1.0.0-beta). The first
  failed delivery logs Warning 10009, and the timer is retried once a minute. If the instance still
  cannot take the timer a day later (its journal store is down, or it can no longer activate), the
  reminder is removed with Error 10008 and the instance waits at the timer until you move it on
  through the API. Alert on 10008. Time spent deferred by full delivery slots does not count
  towards the 24 hours.
- **A call that was already on its way to the lost silo can wait for the response timeout**
  (30 seconds, Orleans' default) before it fails. A REST call to the API then returns an error
  after about 30 seconds; retry it.
- **The single-PostgreSQL layout is not highly available.** The
  [simplest layout](/fleans/guides/topology-single-postgres/) runs one engine silo with in-memory
  streams: if that silo goes down, the engine is down until it restarts, and stream messages
  in flight at that moment (read-model updates, custom tasks) are lost. Instances, timers and
  their journal are still safe in PostgreSQL and resume after the restart. Use the
  [scalable layout](/fleans/guides/topology-scalable/) with at least two Core silos when you need
  failover.

## Clients must retry

During the failover window, calls to instances on the lost silo fail with a 5xx status or time out.
A client that completes tasks or sends messages should retry with back-off for at least a minute:

- **Complete an activity with its `ActivityInstanceId`** (`POST /Execution/complete-activity`, or an
  external worker through the SDK). A repeated completion of the same activity instance is
  ignored, so the retry is safe even when the first call did succeed.
- **Send messages with an `IdempotencyKey`** (`POST /Execution/message`). A retried message with the
  same key is delivered once.
- **User tasks:** a repeated claim by the same user succeeds again. A retried complete returns
  `404` or `409` when the first attempt did land; after a failed attempt, read
  `GET /Instances/{id}/state` to tell that apart from a real conflict.
- **Signals are not deduplicated**: a retried `POST /Execution/signal` broadcasts again.

## What must be highly available

Silos are replaceable; the stores they share are not. Run each of these highly available in
production. A store that is **unreachable** for a while and a store that **comes back empty** — a
Redis pod restarted without a volume, a database restored from an old backup — do different
things:

| Store | Used for | While it is unreachable | When it comes back empty |
|---|---|---|---|
| Membership store (Postgres or Redis) | Which silos are alive; the clients' gateway list | No silo can join and none can be declared dead. Running silos keep serving. | Restart the silos so they register again; the clients find them through the new entries. |
| Reminder store (Postgres or Redis) | BPMN timers | Timers already loaded (due within `Fleans:Reminders:ReminderLoadingWindow`, 10 min by default) still fire; later ones fire late, once it is back. Arming a new timer during the outage fails the activity that arms it, like any activity failure. | **Every pending timer is lost.** Nothing registers them again, so the instances waiting on them stall. |
| Journal database (Postgres / Citus) | Workflow state | Every workflow step fails. | Workflow state is lost; restore from a backup. |
| Main database (`ConnectionStrings:fleans`) | User tasks, message and signal subscriptions, start-event registrations, definitions; the read model behind the lists; the journal too, unless it has a database of its own | `/health` fails on every host. With the journal in the same database, every workflow step fails and nothing is stored. With a [separate journal](/fleans/reference/persistence/#separate-journal-database), steps keep running, but **an activity that registers a user task or a message or signal subscription fails**, and that failure is stored: an instance without an error boundary ends failed and does not recover. Lists and finished-instance reads fail; the read model catches up afterwards. | Restore from a backup. |
| Read replica (`ConnectionStrings:fleans-query`), when set | Lists, finished instances, user-task lookups, loading definitions | Lists, finished-instance reads and **user-task actions** fail, and so does the first use of a definition that isn't in memory. `/health` stays green. | Provision it again from the primary. |
| Stream provider (Kafka, Redis, Azure Queue) | Custom tasks, read-model updates, signal deliveries | **A custom task that starts fails**: its activity fails, so an instance without an error boundary fails. A signal broadcast reaches none of the waiting instances; they stay subscribed for the next broadcast. Read-model updates are retried for about 8.5 minutes (Warning 1132) and catch up if the provider is back by then; after that (Error 1135) an instance's list row stays behind until the instance is next activated. Events already in the queue are delivered once it is back. | Undelivered events are lost: a custom task handed over but not yet delivered stays active until [settled over REST](/fleans/guides/external-workers/#delivery-contract); pending signal deliveries are lost; the read model repairs itself at the instance's next activation. |

The default Redis-backed setup puts membership, timers and streams in one Redis. Neither bundled
Redis keeps its data durably by default: the Helm chart's (`redis.persistentVolume.enabled=false`)
comes back empty when its pod is deleted or rescheduled, the Compose bundle's after
`docker compose down` and `up`. Either is the "comes back empty" column for all three — see
[Redis durability](/fleans/guides/self-host-helm/#redis-durability). Back up the stores that matter
as described in [Backup and restore](/fleans/guides/backup-restore/).

Recommended: PostgreSQL with Patroni or a managed service (one for membership and reminders, one
for the read model, Citus with a Patroni pair per node for the journal), Kafka with a replication
factor of 3. Redis replication is asynchronous, so a Redis failover can drop an acknowledged write;
for membership and timers in production, prefer Postgres. Details per layout are in
[Recommended for scale](/fleans/guides/topology-scalable/).

Run **at least two Core silos** (three is better: a silo is declared dead by votes of the others),
and spread them over nodes or availability zones.

### Spreading Core silos with the Helm chart

The chart has no topology spread constraints and no PodDisruptionBudget of its own, but each
workload takes an `affinity` block. Prefer a different zone (and node) for each Core pod:

```yaml
# values-ha.yaml
core:
  replicas: 3
  affinity:
    podAntiAffinity:
      preferredDuringSchedulingIgnoredDuringExecution:
        - weight: 100
          podAffinityTerm:
            topologyKey: topology.kubernetes.io/zone
            labelSelector:
              matchLabels:
                app.kubernetes.io/instance: fleans      # your release name
                app.kubernetes.io/component: core
        - weight: 50
          podAffinityTerm:
            topologyKey: kubernetes.io/hostname
            labelSelector:
              matchLabels:
                app.kubernetes.io/instance: fleans
                app.kubernetes.io/component: core
```

Use `requiredDuringSchedulingIgnoredDuringExecution` instead when you have at least as many zones
as Core replicas and would rather leave a pod pending than co-locate it.

Until the chart ships one, create a PodDisruptionBudget yourself, so a `kubectl drain` or a node
upgrade evicts one Core pod at a time:

```yaml
apiVersion: policy/v1
kind: PodDisruptionBudget
metadata:
  name: fleans-core
spec:
  maxUnavailable: 1
  selector:
    matchLabels:
      app.kubernetes.io/instance: fleans      # your release name
      app.kubernetes.io/component: core
```

## Detect and respond

One row per failure an operator has to handle. The EventIds are in
[Logs and debugging](/fleans/reference/troubleshooting-logs-debugging/#eventid-ranges) and the
metrics in [Observability](/fleans/reference/observability/#fleans-defined-metrics); remember that
the images log at Warning by default, which keeps every signal below.

| Failure | Detect | Lost vs kept | Respond |
|---|---|---|---|
| A silo crashes | The pod or container restarts; `/health` of that host fails; the other silos vote it dead (a few seconds). Warning 11300 if no Core silo is left | Nothing: state is in the journal, timers in the reminder store | Nothing for a single silo; keep at least two Core silos. Retry client calls that failed meanwhile ([Clients must retry](#clients-must-retry)). A whole-cluster restart after a crash: [Engine not healthy after a restart](/fleans/reference/troubleshooting-common-issues/#engine-not-healthy-after-a-restart-failed-to-get-ping-responses-from--active-silos) |
| Journal / workflow database unreachable | `/health` fails on every silo; `fleans.journal.append.duration` with `result=failed`; Errors 1137, Warnings 1138 / 1139 | Kept: everything already appended. Steps attempted during the outage fail and are not stored; clients get errors | Restore the database (fail over to the standby). Retry the failed client calls. Timers that came due keep retrying for 24 hours (Warning 10009); after that they are dropped (Error 10008) — see [Known limitations](#known-limitations) |
| Main database unreachable, journal in a separate database | `/health` fails on every host, so pods go unready; Warnings 1221 / 1231 (a message or signal subscription failed); Warnings 4072 / 4076; `fleans.projection.lag` grows | Kept: the journal, and list updates (retried from the stream). Failed for good: activities that tried to register a user task or a subscription during the outage | Restore it. The lists catch up; a row still behind does at its instance's next activation (Information 1133). Look for instances that failed in the window and start them again; an error boundary on such activities avoids it |
| Read replica unreachable or far behind | `/health` stays **green**: alert on the replica and its lag in your database metrics. Lists, finished-instance reads and user-task actions fail in the admin UI and REST; behind: a new task answers `404` | Nothing | Restore it, or point `ConnectionStrings__fleans-query` at the primary and restart the hosts |
| Membership store unreachable | Monitor the membership database or Redis itself: running silos log nothing, and `/health` does not check a dedicated membership database. A silo that *starts* meanwhile logs Warning 11411 and does not become ready | Running silos keep serving | Restore it before restarting or scaling silos — nothing can join or be declared dead until it is back |
| Reminder store unreachable or empty | Timers fire late (`fleans.timer.lag`); arming a timer fails its activity; after an empty restart timers never fire, with no error | Unreachable: timers fire once it is back. Empty: **every pending timer is lost** | Unreachable: restore it. Empty: restore the reminders from a backup taken with the database ([Backup and restore](/fleans/guides/backup-restore/)); otherwise move each waiting instance on through the API |
| Redis failover (replica promoted) | Redis client reconnect errors; `/health` fails briefly on hosts that use Redis | Writes acknowledged by the old primary but not yet replicated are lost: possibly a timer armed or a stream entry published in the last moments | Running silos carry on against the new primary; a silo that finds itself declared dead in the promoted copy shuts down and, with a restart policy, joins again. Check instances that armed a timer or started a custom task around the failover. Prefer Postgres for membership and reminders in production |
| Redis partition: silos on both sides see different primaries (split brain) | Errors 1137 on instances active on both sides; two different member lists in the Orleans Dashboard | Kept: workflow state. Every journal append checks the version it expects, so of two activations of one instance only one can append; the other retires itself (Error 1137). Lost when the partition heals: timers armed and stream entries written on the losing primary | Restart the silos that were on the losing side. Check instances that armed a timer or started a custom task in the window. Fleans is tested with a single Redis; Sentinel and Cluster are not tested. Use Postgres for membership and reminders in production |
| Kafka unreachable | `fleans.kafka.consumer.lag` stops moving or grows; Warnings 11108 / 11109, Error 11114; Error 1169 — custom tasks that start fail; Warning 1132, then Error 1135 — list updates not published | Expected, not yet drill-tested: records already in Kafka are kept and delivered when it is back (the Kafka provider's failure modes are [not tested yet](/fleans/reference/streaming/#production-readiness-gaps)); custom tasks started during the outage failed | Restore the brokers. Instances whose custom task failed with 1169 are failed (or caught by an error boundary); start them again. After an outage of more than about 8.5 minutes, rows of instances that advanced meanwhile can stay behind (Error 1135): reading an instance's state (`GET /Instances/{id}/state`, or opening its page) brings its row up to date. Watch the dead-letter topic (Warning 12000) if enabled |
| A stream event keeps failing | Skipped after `Fleans:Streaming:MaxEventDeliveryTime` without a log line; a custom task stays executing, a list stays behind | The event | [A stream event was skipped](/fleans/reference/troubleshooting-common-issues/#a-stream-event-was-skipped-a-custom-task-never-runs-or-a-list-never-updates) |

## Health endpoints

Every host serves two anonymous endpoints:

| Endpoint | Use as | Fails when |
|---|---|---|
| `/alive` | liveness probe | the process does not answer |
| `/health` | readiness probe | the process does not answer, the workflow database or the journal database is unreachable, or Redis is unreachable on a host that uses it |

The Helm chart wires both. Keep `/alive` as the liveness probe: if liveness used `/health`, a
database outage would make Kubernetes restart every pod in a loop. `/health` does not check
cluster membership, the read replica, the reminder store or the stream provider; the silos' own
probes handle membership. See [Observability](/fleans/reference/observability/#health-checks).

## Rolling restarts

A rolling restart is a series of graceful stops: each old silo leaves the cluster, its instances
restart on the other silos, and a new silo joins. Use it within one release — configuration
changes, scaling, node maintenance. Keep these the same across old and new pods:

- `Orleans__ClusterId` and `Orleans__ServiceId`, and the membership store: otherwise the new silos
  form a second cluster next to the old one.
- The reminder and stream providers, and the other settings that
  [cannot change on a live cluster](/fleans/guides/topology-scalable/#what-cannot-change-on-a-live-cluster).

Replace Core silos one at a time and give each its full shutdown grace period. The Helm chart
exposes no rollout `strategy`: its Deployments use Kubernetes' default rolling update (25 % max
unavailable, 25 % surge), which replaces a three-replica Deployment one pod at a time.
[Deployment → Update strategy](/fleans/reference/deployment/#update-strategy) has the commands for
Kubernetes, Compose and your own containers.

A new release is not a rolling restart. Until the 1.0.0 GA release it starts on fresh, empty stores and cannot
run next to the previous one in the same cluster — see [Upgrading](/fleans/guides/upgrading/).

## Run the drill yourself

The drill is a script in the Fleans repository:
[`tests/manual/79-silo-failover`](https://github.com/nightBaker/fleans/tree/main/tests/manual/79-silo-failover).
It deploys a process, starts instances that wait on a user task and a timer, stops a silo
(`docker kill` or `docker stop`), completes the tasks while the cluster recovers, and prints the
failover window, the timer lag and whether every instance completed exactly once. Point it at your
own cluster with `--url` and `--victim <container>` to measure your settings.
