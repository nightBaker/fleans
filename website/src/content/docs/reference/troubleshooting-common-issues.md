---
title: Common Issues
description: Symptoms, checks and actions for problems operators and workflow authors run into, plus an index of documented limitations.
---

Each entry gives the symptom, what to check, and what to do. For element-level coverage, see [BPMN Support](/fleans/concepts/bpmn-support/); for log EventIds, see [Logs and Debugging](/fleans/reference/troubleshooting-logs-debugging/). If you hit something not listed here, please [open an issue](https://github.com/nightBaker/fleans/issues).

## Instance shows *Failed*

**Affects:** any workflow where an activity fails and nothing handles the error.

**Symptom:** the instance's status is **Failed** (`isFailed: true` on `GET /Instances/{id}/state`) and one activity in `completedActivities` carries an `errorState`.

**Root cause:** the failing activity had no error boundary event and no enclosing error event sub-process, so the error ended the last live branch. A frequent trigger is a script task whose script DynamicExpresso cannot parse — e.g. `_context.items = new[] { 1, 2, 3 }` (implicitly-typed array literals are unsupported). A custom task that could not be handed to its worker queue (EventId 1169) fails the same way.

**Fix:** read the failing activity's `errorState` (also logged at `Error` level with EventId 1120). Fix the cause — for the array example use `new List<object> { 1, 2, 3 }` — or attach an error boundary / error event sub-process if the workflow should recover.

**Fixtures reproducing this:**

- [`tests/manual/71-unhandled-failure-fails-instance`](https://github.com/nightBaker/fleans/tree/main/tests/manual/71-unhandled-failure-fails-instance)

## Instance stays Running, the token doesn't move

**Symptom:** the instance is neither completed nor failed, and `GET /Instances/{id}/state` shows the same `activeActivities` for longer than expected.

**Check** what the active activity is waiting for:

- **A plain task, a manual task, or a service task without a type** waits for `POST /Execution/complete-activity` — nothing in the engine completes it. See [Service Tasks](/fleans/guides/service-tasks/).
- **A service (custom) task with a type** waits for a worker of that task type: is one connected (`GET /custom-tasks`, EventId 14502 "no worker took the task")? With auth on, may the worker's token run that type?
- **A user task** waits for a person: `GET /UserTasks`.
- **A message catch** waits for `POST /Execution/message` with the exact name (case-sensitive) and correlation key.
- **A timer** waits until it is due; after an outage see [A timer never fired after an outage](#a-timer-never-fired-after-an-outage).
- **A gateway took a different branch** than you expected: read the variables in the state response and the conditions. A flow out of a conditional gateway that has neither a condition nor the `default` attribute is never taken.
- **A parallel join** waits for every incoming branch, including one that ended elsewhere or was cancelled.

**Action:** complete, fail or message the waiting activity through the API, or fix the model and [migrate](/fleans/guides/instance-migration/) the instance.

## PostgreSQL: `53300: sorry, too many clients already`

**Symptom:** requests fail or time out under load, throughput *drops* as load rises, and the logs show Npgsql errors with SQL state `53300`.

**Check:** count the worst case — every Fleans process opens one connection pool per connection string, and each pool grows to 100 connections unless `Maximum Pool Size` is set. Compare processes × pools × pool size (autoscaled workloads at `maxReplicas`) with the server's `max_connections`.

**Action:** cap every pool with `Maximum Pool Size=<n>` in the connection strings (Helm with the bundled PostgreSQL: `persistence.postgres.maxPoolSize.*` and `postgres.maxConnections`), or put PgBouncer in transaction mode in front. The formula and the per-process pool count are in [Persistence — Connection budget](/fleans/reference/persistence/#connection-budget).

## Instances stall after a stream queue-count change

**Symptom:** after changing `Fleans:Streaming:Redis:TotalQueueCount` or `Fleans:Streaming:Kafka:QueueCount` (or the Azure Queue `QueueNames` list), some instances stop advancing — custom tasks are never delivered, the read model stops updating — with nothing in the logs.

**Check:** that every host (all silos, and every host of a rolling restart) runs with the **same** value. Silos with different values route the same stream to different queues, and Orleans does not detect it.

**Action:** set the value once in shared configuration and restart every host. Instances that straddled the change may stall until they are reactivated; before 1.0 there is no drain procedure, so change queue counts on an idle or fresh cluster. See [Streaming — Orleans parallelism](/fleans/reference/streaming/#orleans-parallelism-all-queue-backed-providers).

## A stream event was skipped: a custom task never runs, or a list never updates

**Symptom:** a custom task stays *executing* and its worker never received it, or an instance's row in the lists stays behind its live state — and nothing was logged.

**Check:**

- How long the stream subscriber was failing: after `Fleans:Streaming:MaxEventDeliveryTime` (default 6 minutes; Kafka can override it with `DeliveryRetryWindow`) a silo **skips** the event for good, without a log line.
- On Redis streams, whether a backlog grew past `Fleans:Streaming:Redis:MaxStreamLength` (default 100 000 per queue) — Redis trims old entries whether or not they were delivered.
- On Kafka, the dead-letter topic and EventIds 11107 / 11113 / 12000 for records that could not be read.

**Action:** fix the cause of the failures, then size the delivery window above your slowest consumer outage and `MaxStreamLength` above your largest backlog ([Delivery window and Redis trimming](/fleans/reference/streaming/#delivery-window-and-redis-trimming)). A list that is behind catches up the next time the instance is activated, which asks the projector again (EventId 1133). A custom task whose event was skipped has to be failed or completed through the API.

## Warnings 11300 / 11301: no Core or Worker silo

**Symptom:** `CorePlacementDirector: no silo with 'core-' or 'combined-' prefix available …` (11300) or `WorkerPlacementFilterDirector: no silo with 'worker-' or 'combined-' prefix …` (11301) at Warning.

**Check:** which roles the cluster actually runs (`Fleans__Role` on each silo; the silo name starts with the role). 11301 is expected on a cluster with Core silos and no Worker silo — for example a default Helm install, which runs `Core` with `worker.enabled: false`. On Kubernetes, the pod name must start with the role.

**Action:** none is required — the grain runs on any silo instead, so scripts, conditional starts and the read-model projector then run on the Core silos. To keep that work off the Core silos, add Worker silos (Helm: `worker.enabled: true`). 11300 means no silo can host workflow instances in their preferred role: check that at least one `Core` or `Combined` silo is up. See [Configuration — Silo role](/fleans/reference/configuration/#silo-role).

## Engine not healthy after a restart: `Failed to get ping responses from … active silos`

**Symptom:** after a crash or a hard stop, a restarted silo logs `Did not receive a probe response from silo …` and `Failed to get ping responses from 1 of 1 active silos`, `/health` does not answer, and anything waiting on it (Compose `depends_on`, an Aspire `WaitFor`) waits too. If it never recovers, the process exits after 5 minutes with `OrleansClusterConnectivityCheckFailedException`.

**Check:** the membership table still lists the previous silo as *Active* (status `3`) at an address that is gone — on Postgres, `select address, generation, status, iamalivetime from orleansmembershiptable where status <> 6;`. Orleans won't let a silo join while an Active silo doesn't answer, and with the whole cluster down nobody else can declare it dead.

**Action (v0.15.0 and later):** wait. A starting silo declares such a silo dead once it has seen its heartbeat stay unchanged for 90 s and logs Warning 11410, after which it joins. A single silo restarted right after a crash is therefore healthy within about 100 s. To make that window shorter, set `Fleans__Clustering__Membership__IAmAliveTablePublishTimeout=00:00:10` (30 s).

**Action (v0.14.0 and earlier):** don't wait, these releases never clear the stale row and the silo keeps restarting. Stop every silo, then mark the stale rows dead: on Postgres `UPDATE orleansmembershiptable SET status = 6 WHERE status = 3;`, on Redis delete the key `<Orleans:ServiceId>/members/<Orleans:ClusterId>` (`DEL fleans/members/fleans` with the default ids). Then start the silos.

**Prevention:** give each silo container 60 s to stop and set `shutdownTimeoutSeconds=50` (`docker run --stop-timeout 60`, Compose `stop_grace_period: 60s`). Docker's default 10 s can kill the silo before it leaves the table. See [Configuration — Clustering](/fleans/reference/configuration/#clustering-orleans-membership).

## A timer never fired after an outage

**Symptom:** an instance still waits at a timer long after it was due, after an outage of the journal store or of the silos.

**Check:** search the logs for Error 10008 (`Timer delivery abandoned …`) with the instance id. Since v1.0.0-beta a timer whose delivery keeps failing is retried every minute (Warning 10009 on the first failure) and dropped after 24 hours.

**Action:** fix what made the delivery fail, then move the instance on through the API: `POST /Execution/complete-activity` or `/Execution/fail-activity` with the timer's `activityInstanceId` from `GET /Instances/{id}/state`. A timer start event is registered again by disabling and enabling its process (`POST /Definitions/disable`, then `/enable`). See [High availability — Known limitations](/fleans/reference/high-availability/#known-limitations).

## Pending timers lost after a Redis restart (default Helm install)

**Symptom:** after the chart's Redis pod restarts, timers that were waiting never fire, and stream entries that were not yet delivered are gone.

**Check:** `redis.persistentVolume.enabled` (default `false`) and `reminders.provider` (default `Redis`). The bundled Redis has AOF on, but without the persistent volume its data directory is an `emptyDir`, which is not kept when the pod is deleted or rescheduled.

**Action:** for production, set `reminders.provider=Postgres` (requires `persistence.provider=Postgres`) and use Kafka or another durable stream provider, or at least enable `redis.persistentVolume.enabled`. Instances whose timers were lost must be moved on through the API. The Compose bundle behaves the same way after `docker compose down` and `up`, which give its Redis a new, empty volume.

## Orleans Dashboard returns 404

**Symptom:** `/dashboard` on the admin UI is not found.

**Action:** the dashboard is only mapped when Web authentication is configured (`Authentication__Authority` and `Authentication__ClientId`) or `ASPNETCORE_ENVIRONMENT=Development`. See [Observability — Orleans Dashboard](/fleans/reference/observability/#orleans-dashboard).

## Documented limitations

Known gaps are documented next to the feature they affect:

- [High availability — Known limitations](/fleans/reference/high-availability/#known-limitations): timers late in one-minute steps during failover or overload, timers dropped after 24 hours of failed delivery, calls waiting out the 30 s response timeout, the single-PostgreSQL layout is not highly available.
- [Streaming — Production-readiness gaps](/fleans/reference/streaming/#production-readiness-gaps): what the Kafka and Azure Queue adapters leave to you.
- [Load testing — known engine issues](/fleans/reference/load-testing/#known-engine-issues): issues the load tests surfaced, such as correlation keys that are variable names, not expressions.
- [BPMN Support](/fleans/concepts/bpmn-support/): elements that are not, or only partly, implemented.
- [Upgrading](/fleans/guides/upgrading/): before 1.0 there is no upgrade path between releases — a release upgrade means fresh databases.

## Related

- [BPMN Support](/fleans/concepts/bpmn-support/) — full element-level status table.
- [Error Handling](/fleans/guides/error-handling/) — supported error handling patterns.
- [Performance Tuning](/fleans/reference/troubleshooting-performance-tuning/) — throughput knobs.
