---
title: Recommended for scale
description: The layout Fleans 1.0 is built around — REST, workflow and script silos and custom-task workers scaled apart, the journal sharded on Citus, the read model on a primary with replicas, and streams on Kafka.
---

This is the layout of the [Road to 1.0.0](/fleans/roadmap/v1/#target-architecture), and every
piece of it is available in 1.0.5-beta. Each kind of load gets its own deployment and scales on its own
signal, and no single database takes every write:

- the **journal** — the only source of truth — is sharded by `InstanceId` on Citus, so writes grow
  with storage nodes the way compute grows with silos;
- the **read model** is built off the hot path by the projector on the Worker silos, and the admin
  UI, MCP and REST lists read a replica;
- **membership and reminders** live in a small database of their own;
- **streams** run on Kafka. Nothing uses Redis.

Start with the [single-PostgreSQL layout](/fleans/guides/topology-single-postgres/) unless you
already know you need this one.

<figure class="arch-diagram">
<svg viewBox="0 0 760 560" role="img" aria-label="Scalable install: REST clients, Core and Worker silos and custom-task workers scaled apart; journal on Citus, read model on a primary with a replica, membership and reminders on their own database, streams on Kafka" xmlns="http://www.w3.org/2000/svg" font-family="inherit" style="width:100%;height:auto;max-width:760px"><defs><marker id="scale-arrow" viewBox="0 0 10 10" refX="9" refY="5" markerWidth="6" markerHeight="6" orient="auto-start-reverse"><path d="M0 0L10 5L0 10z" fill="var(--fl-text-faint)"/></marker><marker id="scale-arrow-hot" viewBox="0 0 10 10" refX="9" refY="5" markerWidth="6" markerHeight="6" orient="auto-start-reverse"><path d="M0 0L10 5L0 10z" fill="var(--fl-blue)"/></marker></defs><rect x="24" y="196" width="712" height="156" rx="8" fill="var(--fl-surface-2)" stroke="var(--fl-text-faint)" stroke-width="1"/><rect x="24" y="16" width="336" height="52" rx="8" fill="none" stroke="var(--fl-text-faint)" stroke-width="1.25"/><text x="192.0" y="38" font-size="13" font-weight="600" fill="var(--fl-text)" text-anchor="middle">Your backend services</text><text x="192.0" y="54" font-size="11.5" fill="var(--fl-text-muted)" text-anchor="middle">start, messages, signals (REST)</text><rect x="400" y="16" width="336" height="52" rx="8" fill="none" stroke="var(--fl-text-faint)" stroke-width="1.25"/><text x="568.0" y="38" font-size="13" font-weight="600" fill="var(--fl-text)" text-anchor="middle">Operators</text><text x="568.0" y="54" font-size="11.5" fill="var(--fl-text-muted)" text-anchor="middle">browser, AI agents</text><rect x="24" y="100" width="336" height="56" rx="8" fill="none" stroke="var(--fl-text-faint)" stroke-width="1.25"/><text x="192.0" y="124" font-size="13" font-weight="600" fill="var(--fl-text)" text-anchor="middle">fleans-api × N · Api role</text><text x="192.0" y="140" font-size="11.5" fill="var(--fl-text-muted)" text-anchor="middle">REST only · admission limit answers 429</text><rect x="400" y="100" width="336" height="56" rx="8" fill="none" stroke="var(--fl-text-faint)" stroke-width="1.25"/><text x="568.0" y="124" font-size="13" font-weight="600" fill="var(--fl-text)" text-anchor="middle">fleans-web, fleans-mcp</text><text x="568.0" y="140" font-size="11.5" fill="var(--fl-text-muted)" text-anchor="middle">admin UI, MCP · Orleans clients</text><text x="296" y="218" font-size="13" font-weight="600" fill="var(--fl-text)" text-anchor="start">Orleans cluster · Kafka streams, implicit subscriptions</text><rect x="40" y="232" width="240" height="104" rx="8" fill="var(--fl-blue)" fill-opacity="0.12" stroke="var(--fl-blue)" stroke-width="2"/><text x="160.0" y="264" font-size="13" font-weight="600" fill="var(--fl-text)" text-anchor="middle">fleans-core × N</text><text x="160.0" y="280" font-size="11.5" fill="var(--fl-text)" text-anchor="middle">Core role · workflow grains,</text><text x="160.0" y="296" font-size="11.5" fill="var(--fl-text)" text-anchor="middle">messages, signals, timers,</text><text x="160.0" y="312" font-size="11.5" fill="var(--fl-text)" text-anchor="middle">conditions in process</text><rect x="296" y="232" width="240" height="104" rx="8" fill="none" stroke="var(--fl-text-faint)" stroke-width="1.25"/><text x="416.0" y="264" font-size="13" font-weight="600" fill="var(--fl-text)" text-anchor="middle">fleans-worker × M</text><text x="416.0" y="280" font-size="11.5" fill="var(--fl-text-muted)" text-anchor="middle">Worker role · scripts,</text><text x="416.0" y="296" font-size="11.5" fill="var(--fl-text-muted)" text-anchor="middle">read-model projector</text><text x="416.0" y="312" font-size="11.5" fill="var(--fl-text-muted)" text-anchor="middle">(batched upserts)</text><rect x="552" y="232" width="168" height="104" rx="8" fill="none" stroke="var(--fl-text-faint)" stroke-width="1.25"/><text x="636.0" y="264" font-size="13" font-weight="600" fill="var(--fl-text)" text-anchor="middle">fleans-plugins × K</text><text x="636.0" y="280" font-size="11.5" fill="var(--fl-text-muted)" text-anchor="middle">gRPC worker, not a silo ·</text><text x="636.0" y="296" font-size="11.5" fill="var(--fl-text-muted)" text-anchor="middle">REST Caller,</text><text x="636.0" y="312" font-size="11.5" fill="var(--fl-text-muted)" text-anchor="middle">Camunda external tasks</text><rect x="24" y="400" width="166" height="96" rx="8" fill="var(--fl-blue)" fill-opacity="0.12" stroke="var(--fl-blue)" stroke-width="2"/><text x="107.0" y="436" font-size="13" font-weight="600" fill="var(--fl-text)" text-anchor="middle">Citus</text><text x="107.0" y="452" font-size="11.5" fill="var(--fl-text)" text-anchor="middle">journal + snapshots</text><text x="107.0" y="468" font-size="11.5" fill="var(--fl-text)" text-anchor="middle">sharded by InstanceId</text><rect x="206" y="400" width="166" height="96" rx="8" fill="none" stroke="var(--fl-text-faint)" stroke-width="1.25"/><text x="289.0" y="428" font-size="13" font-weight="600" fill="var(--fl-text)" text-anchor="middle">PostgreSQL</text><text x="289.0" y="444" font-size="11.5" fill="var(--fl-text-muted)" text-anchor="middle">read model, grain state</text><text x="289.0" y="460" font-size="11.5" fill="var(--fl-text-muted)" text-anchor="middle">primary → replica</text><text x="289.0" y="476" font-size="11.5" fill="var(--fl-text-muted)" text-anchor="middle">(reads)</text><rect x="388" y="400" width="166" height="96" rx="8" fill="none" stroke="var(--fl-text-faint)" stroke-width="1.25"/><text x="471.0" y="436" font-size="13" font-weight="600" fill="var(--fl-text)" text-anchor="middle">PostgreSQL ops</text><text x="471.0" y="452" font-size="11.5" fill="var(--fl-text-muted)" text-anchor="middle">membership,</text><text x="471.0" y="468" font-size="11.5" fill="var(--fl-text-muted)" text-anchor="middle">reminders</text><rect x="570" y="400" width="166" height="96" rx="8" fill="none" stroke="var(--fl-text-faint)" stroke-width="1.25"/><text x="653.0" y="428" font-size="13" font-weight="600" fill="var(--fl-text)" text-anchor="middle">Kafka</text><text x="653.0" y="444" font-size="11.5" fill="var(--fl-text-muted)" text-anchor="middle">task dispatch,</text><text x="653.0" y="460" font-size="11.5" fill="var(--fl-text-muted)" text-anchor="middle">projection</text><text x="653.0" y="476" font-size="11.5" fill="var(--fl-text-muted)" text-anchor="middle">notifications</text><path d="M192 68V100" fill="none" stroke="var(--fl-text-faint)" stroke-width="1.25" marker-end="url(#scale-arrow)"/><path d="M568 68V100" fill="none" stroke="var(--fl-text-faint)" stroke-width="1.25" marker-end="url(#scale-arrow)"/><path d="M192 156V232" fill="none" stroke="var(--fl-text-faint)" stroke-width="1.25" marker-end="url(#scale-arrow)"/><text x="200" y="184" font-size="11.5" fill="var(--fl-text-muted)" text-anchor="start">grain calls</text><path d="M568 156V196" fill="none" stroke="var(--fl-text-faint)" stroke-width="1.25" marker-end="url(#scale-arrow)"/><path d="M107 336V400" fill="none" stroke="var(--fl-blue)" stroke-width="2" marker-end="url(#scale-arrow-hot)"/><text x="116" y="380" font-size="11.5" fill="var(--fl-text)" text-anchor="start">append</text><path d="M330 336V400" fill="none" stroke="var(--fl-text-faint)" stroke-width="1.25" marker-end="url(#scale-arrow)"/><text x="338" y="380" font-size="11.5" fill="var(--fl-text-muted)" text-anchor="start">upserts</text><path d="M471 352V400" fill="none" stroke="var(--fl-text-faint)" stroke-width="1.25" marker-end="url(#scale-arrow)"/><path d="M653 352V400" fill="none" stroke="var(--fl-text-faint)" stroke-width="1.25" marker-start="url(#scale-arrow)" marker-end="url(#scale-arrow)"/><text x="24" y="528" font-size="11.5" fill="var(--fl-text-muted)" text-anchor="start">Hot path: one append per step to the instance's Citus shard. Projection, plugins and the admin UI's lists run off it.</text></svg>
<figcaption>The highlighted path is the only synchronous write: a step appends to its instance's Citus shard. Projection, custom tasks and reads run on other pods and other databases.</figcaption>
</figure>

## Deployments

| Deployment | Image · role | Hosts | Scale on |
| --- | --- | --- | --- |
| `fleans-api` | `fleans-api` · `Api` | REST and the gRPC endpoint custom-task workers connect to — an Orleans client with no grains; the [admission limit](/fleans/reference/configuration/#admission-control) answers `429` when the cluster is saturated | requests per second, CPU |
| `fleans-core` | `fleans-api` · `Core` | workflow instances, message and signal correlation, timers; conditions run in process | CPU, `fleans.journal.append.duration` |
| `fleans-worker` | `fleans-worker` · `Worker` (the Helm chart runs the `fleans-api` image with `Fleans__Role=Worker`) | script tasks (stateless workers) and the read-model projector | CPU (watch `fleans.projection.lag`, but don't scale out on it: busy projector buckets don't move to new silos) |
| `fleans-plugins` | `fleans-plugins` (not a silo) | custom tasks on a gRPC worker — REST Caller, Camunda external tasks, or your own image | CPU |
| `fleans-web`, `fleans-mcp` | `fleans-web`, `fleans-mcp` | admin UI, MCP server; read the replica | manual |

The Helm chart names these Deployments `<fullname>-api`, `core-<fullname>`, `worker-<fullname>`,
`<fullname>-plugins`, `<fullname>-web` and `<fullname>-mcp`, where `<fullname>` is the release name, with `-fleans` appended unless it already contains `fleans` (`helm install prod` → `prod-fleans`; `helm install fleans` → `fleans`).

## Data stores

| Data | Store | Settings |
| --- | --- | --- |
| Journal + snapshots | **Citus** — coordinator + workers; tables distributed by `InstanceId` at startup (128 shards, `Persistence__Journal__Citus__ShardCount`) | `Persistence__Journal__Provider=Citus`, `ConnectionStrings__fleans-journal` |
| Read model, definitions, other grain state | **PostgreSQL primary** | `Persistence__Provider=Postgres`, `ConnectionStrings__fleans` |
| Every list and read-model query | **its streaming replica** | `ConnectionStrings__fleans-query` |
| Membership, reminders (BPMN timers) | **PostgreSQL "ops"** — small, but atomic writes and HA matter | `Fleans__Clustering__Provider=Postgres`, `ConnectionStrings__fleans-cluster`, `Fleans__Reminders__Provider=Postgres`, `ConnectionStrings__fleans-reminders` |
| Streams | **Kafka** | `Fleans__Streaming__Provider=Kafka`, `Fleans__Streaming__Kafka__Brokers` |

Every silo and client gets the same settings: a silo on a different
membership table or stream provider would form a cluster of its own. Fleans creates all tables at
startup — including distributing the journal tables over the Citus workers — so each
PostgreSQL store only needs an empty database. The Citus journal database also needs
`CREATE EXTENSION citus;` and its worker nodes registered **before the first start** (see
[Citus](/fleans/reference/persistence/#citus) and the commands below). Every Fleans process applies the schema when it starts, one at a time
under a Postgres advisory lock, so they can start in any order and each needs a database user that
may create tables. The custom-task worker needs none of this, only the API's URL.

For high availability run each PostgreSQL with Patroni or a managed service, and Citus with a
Patroni pair per node (open-source Citus has no automatic failover). Kafka can run inside the cluster
(for example with Strimzi) or be a managed service; for SASL or TLS brokers see
[Streaming → Kafka security](/fleans/reference/streaming/#kafka-security-sasl--tls).

## Kubernetes

Provision Citus, the two PostgreSQL servers and Kafka first, put their connection strings in
Secrets, then install the [Helm chart](/fleans/guides/self-host-helm/) with:

```yaml
# values-scalable.yaml
# REST, workflow grains, scripts and custom tasks on their own pods; the journal on Citus, the read
# model on a primary with a read replica, membership and reminders on their own database, and
# streams on Kafka. No Redis. Create the Secrets below first.
api:
  enabled: true
  replicas: 2
core:
  replicas: 3
  autoscaling:
    enabled: true
    minReplicas: 3
    maxReplicas: 12
worker:
  enabled: true
  replicas: 2
  autoscaling:
    enabled: true
    minReplicas: 2
    maxReplicas: 8
plugins:
  enabled: true
  env:
    - name: ConnectionStrings__camunda-external-tasks
      valueFrom: { secretKeyRef: { name: fleans-camunda-db, key: connection-string } }
    # With auth.authority set, the worker needs a token too.
    - name: Fleans__ExternalTaskWorker__ClientCredentials__TokenEndpoint
      value: https://idp.example.com/realms/fleans/protocol/openid-connect/token
    - name: Fleans__ExternalTaskWorker__ClientCredentials__ClientId
      value: fleans-plugins
    - name: Fleans__ExternalTaskWorker__ClientCredentials__ClientSecret
      valueFrom: { secretKeyRef: { name: fleans-plugins-oidc, key: client-secret } }
persistence:
  provider: Postgres
auth:
  authority: https://idp.example.com/realms/fleans   # or allowAnonymous: true for a trial
  clientId: fleans-web
  clientSecretExistingSecret: fleans-oidc
postgres:
  enabled: false
clustering:
  provider: Postgres
  postgres:
    existingSecret: fleans-ops-db
reminders:
  provider: Postgres
  postgres:
    existingSecret: fleans-ops-db
streaming:
  provider: Kafka
  kafka:
    brokers: fleans-kafka-bootstrap.kafka.svc:9092
redis:
  enabled: false
extraEnv:
  # Read model and other grain state — the primary; reads — the replica.
  - name: ConnectionStrings__fleans
    valueFrom: { secretKeyRef: { name: fleans-db, key: primary } }
  - name: ConnectionStrings__fleans-query
    valueFrom: { secretKeyRef: { name: fleans-db, key: replica } }
  # Journal and snapshots — Citus, sharded by InstanceId.
  - name: Persistence__Journal__Provider
    value: Citus
  - name: ConnectionStrings__fleans-journal
    valueFrom: { secretKeyRef: { name: fleans-journal-db, key: connection-string } }
```

Prepare the Citus journal database. Without the extension the silos fail at startup; without the
worker nodes they start, but every shard lands on the coordinator, and nodes added later get none by
themselves:

```sql
-- in the `journal` database on the coordinator and on every worker node
CREATE EXTENSION citus;

-- in the `journal` database on the coordinator only
SELECT citus_set_coordinator_host('citus-coordinator', 5432);
SELECT * FROM citus_add_node('citus-worker-1', 5432);
SELECT * FROM citus_add_node('citus-worker-2', 5432);
```

Then create the Secrets and install. The two OIDC Secrets are for `auth.authority`; what to register
at the identity provider: [the admin UI's client](/fleans/reference/authentication/#idp-client-registration)
and [the worker's](/fleans/guides/external-workers/#1-reach-the-api).

```bash
kubectl create secret generic fleans-oidc --from-literal=client-secret='...'
kubectl create secret generic fleans-plugins-oidc --from-literal=client-secret='...'
kubectl create secret generic fleans-db \
  --from-literal=primary='Host=pg-primary;Database=fleans;Username=fleans;Password=...' \
  --from-literal=replica='Host=pg-replica;Database=fleans;Username=fleans;Password=...'
kubectl create secret generic fleans-journal-db \
  --from-literal=connection-string='Host=citus-coordinator;Database=journal;Username=fleans;Password=...'
kubectl create secret generic fleans-ops-db \
  --from-literal=connection-string='Host=pg-ops;Database=ops;Username=fleans;Password=...'
kubectl create secret generic fleans-camunda-db \
  --from-literal=connection-string='Host=pg-primary;Database=camunda_external_tasks;Username=fleans;Password=...'

gh release download v1.0.5-beta --repo nightBaker/fleans -p 'fleans-1.0.5-beta.tgz'
helm install fleans ./fleans-1.0.5-beta.tgz -f values-scalable.yaml
```

The chart turns on Orleans Kubernetes hosting, so a deleted pod leaves the cluster at once. For
autoscaling on the Fleans metrics (append latency, projection lag, Kafka consumer lag) instead of
CPU, see [Autoscaling](/fleans/guides/self-host-helm/#autoscaling).

## Try it on one machine

The same layout in Docker Compose — two Core silos, one Worker, the custom-task worker, Citus with two
workers, a read-model primary with a streaming replica, the ops database and a single Kafka
broker. It is for trying the topology out, not for production (no HA, trust auth between the
Citus nodes).

<details>
<summary><code>docker-compose.yml</code></summary>

```yaml
# Fleans — recommended layout for scale, on one machine for a trial.
name: fleans-scalable

x-pg: &pg
  POSTGRES_USER: postgres
  POSTGRES_PASSWORD: ${POSTGRES_PASSWORD:?set POSTGRES_PASSWORD in .env}

x-fleans-env: &fleans-env
  # No identity provider in this example: say so, or the hosts refuse to start. Remove it once
  # Authentication__Authority is set (see the authentication reference).
  Authentication__AllowAnonymous: "true"
  Orleans__ServiceId: fleans
  Orleans__ClusterId: fleans
  Persistence__Provider: Postgres
  # Read model and the other grain state: written on the primary, read from the replica.
  ConnectionStrings__fleans: "Host=postgres;Database=fleans;Username=postgres;Password=${POSTGRES_PASSWORD:?set POSTGRES_PASSWORD in .env}"
  ConnectionStrings__fleans-query: "Host=postgres-replica;Database=fleans;Username=postgres;Password=${POSTGRES_PASSWORD:?set POSTGRES_PASSWORD in .env}"
  # Journal and snapshots: Citus, sharded by InstanceId.
  Persistence__Journal__Provider: Citus
  ConnectionStrings__fleans-journal: "Host=citus-coord;Database=journal;Username=postgres;Password=${POSTGRES_PASSWORD:?set POSTGRES_PASSWORD in .env}"
  # Membership and reminders: their own small database.
  Fleans__Clustering__Provider: Postgres
  ConnectionStrings__fleans-cluster: "Host=postgres-ops;Database=ops;Username=postgres;Password=${POSTGRES_PASSWORD:?set POSTGRES_PASSWORD in .env}"
  Fleans__Reminders__Provider: Postgres
  ConnectionStrings__fleans-reminders: "Host=postgres-ops;Database=ops;Username=postgres;Password=${POSTGRES_PASSWORD:?set POSTGRES_PASSWORD in .env}"
  # Streams: Kafka.
  Fleans__Streaming__Provider: Kafka
  Fleans__Streaming__Kafka__Brokers: "kafka:9092"

x-pg-health: &pg-health
  test: ["CMD-SHELL", "pg_isready -U postgres"]
  interval: 5s
  retries: 30

x-citus: &citus
  image: ${CITUS_IMAGE:-citusdata/citus:12.1}
  environment:
    <<: *pg
    POSTGRES_DB: journal
    # Trial only: the coordinator connects to the workers without a password.
    POSTGRES_HOST_AUTH_METHOD: trust
  healthcheck: *pg-health

x-http-health: &http-health
  # The aspnet base image has no curl: a plain HTTP GET /health over bash's /dev/tcp.
  test: ["CMD-SHELL", "bash -c 'exec 3<>/dev/tcp/localhost/8080 && printf \"GET /health HTTP/1.0\\r\\nHost: localhost\\r\\n\\r\\n\" >&3 && read r <&3 && [[ \"$$r\" == *200* ]]'"]
  interval: 10s
  timeout: 5s
  retries: 15
  start_period: 30s

configs:
  replication-hba:
    content: |
      echo "host replication all all scram-sha-256" >> "$$PGDATA/pg_hba.conf"

services:
  # ── Journal: Citus coordinator + 2 workers ──────────────────────────────
  citus-coord: *citus
  citus-w1: *citus
  citus-w2: *citus
  citus-setup:
    image: ${CITUS_IMAGE:-citusdata/citus:12.1}
    environment: { PGPASSWORD: "${POSTGRES_PASSWORD:?set POSTGRES_PASSWORD in .env}" }
    entrypoint: ["bash", "-c"]
    command:
      - >-
        set -e;
        psql -h citus-coord -U postgres -d journal -c "SELECT citus_set_coordinator_host('citus-coord', 5432)";
        for w in citus-w1 citus-w2; do
          psql -h citus-coord -U postgres -d journal -c "SELECT * FROM citus_add_node('$$w', 5432)";
        done
    restart: "no"
    depends_on:
      citus-coord: { condition: service_healthy }
      citus-w1: { condition: service_healthy }
      citus-w2: { condition: service_healthy }

  # ── Read model: primary + streaming replica ─────────────────────────────
  postgres:
    image: postgres:16-alpine
    environment: { <<: *pg, POSTGRES_DB: fleans }
    configs:
      - source: replication-hba
        target: /docker-entrypoint-initdb.d/replication-hba.sh
    healthcheck: *pg-health
  postgres-replica:
    image: postgres:16-alpine
    user: postgres
    environment: { PGPASSWORD: "${POSTGRES_PASSWORD:?set POSTGRES_PASSWORD in .env}" }
    entrypoint: ["bash", "-c"]
    command:
      - >-
        set -e;
        if [ ! -s "$$PGDATA/PG_VERSION" ]; then
          until pg_basebackup -h postgres -U postgres -D "$$PGDATA" -R -X stream; do sleep 1; done;
          chmod 0700 "$$PGDATA";
        fi;
        exec postgres -c hot_standby=on -c hot_standby_feedback=on
    healthcheck: *pg-health
    depends_on:
      postgres: { condition: service_healthy }

  # ── Membership + reminders ──────────────────────────────────────────────
  postgres-ops:
    image: postgres:16-alpine
    environment: { <<: *pg, POSTGRES_DB: ops }
    healthcheck: *pg-health

  # ── Streams ─────────────────────────────────────────────────────────────
  kafka:
    image: apache/kafka:3.9.1
    environment:
      KAFKA_NODE_ID: 1
      KAFKA_PROCESS_ROLES: broker,controller
      KAFKA_LISTENERS: PLAINTEXT://:9092,CONTROLLER://:9093
      KAFKA_ADVERTISED_LISTENERS: PLAINTEXT://kafka:9092
      KAFKA_CONTROLLER_LISTENER_NAMES: CONTROLLER
      KAFKA_LISTENER_SECURITY_PROTOCOL_MAP: CONTROLLER:PLAINTEXT,PLAINTEXT:PLAINTEXT
      KAFKA_CONTROLLER_QUORUM_VOTERS: 1@kafka:9093
      KAFKA_OFFSETS_TOPIC_REPLICATION_FACTOR: 1
      KAFKA_TRANSACTION_STATE_LOG_REPLICATION_FACTOR: 1
      KAFKA_TRANSACTION_STATE_LOG_MIN_ISR: 1
      KAFKA_GROUP_INITIAL_REBALANCE_DELAY_MS: 0
    healthcheck:
      test: ["CMD-SHELL", "/opt/kafka/bin/kafka-broker-api-versions.sh --bootstrap-server localhost:9092 >/dev/null 2>&1"]
      interval: 5s
      retries: 30

  # ── Orleans cluster ─────────────────────────────────────────────────────
  fleans-core:
    image: ${FLEANS_API_IMAGE:-ghcr.io/nightbaker/fleans-api:1.0.5-beta}
    environment: { <<: *fleans-env, Fleans__Role: Core, shutdownTimeoutSeconds: "50" }
    deploy: { replicas: 2 }
    stop_grace_period: 60s   # leave the membership table before SIGKILL
    restart: on-failure
    healthcheck: *http-health
    depends_on:
      citus-setup: { condition: service_completed_successfully }
      postgres-replica: { condition: service_healthy }
      postgres-ops: { condition: service_healthy }
      kafka: { condition: service_healthy }

  fleans-worker:
    image: ${FLEANS_WORKER_IMAGE:-ghcr.io/nightbaker/fleans-worker:1.0.5-beta}
    environment: { <<: *fleans-env, Fleans__Role: Worker, shutdownTimeoutSeconds: "50" }
    deploy: { replicas: 1 }
    stop_grace_period: 60s
    restart: on-failure
    depends_on:
      fleans-core: { condition: service_healthy }

  fleans-plugins:
    image: ${FLEANS_PLUGINS_IMAGE:-ghcr.io/nightbaker/fleans-plugins:1.0.5-beta}
    environment:
      Fleans__ExternalTaskWorker__EngineUrl: "http://fleans-core:8080"
      ConnectionStrings__camunda-external-tasks: "Host=postgres;Database=camunda_external_tasks;Username=postgres;Password=${POSTGRES_PASSWORD:?set POSTGRES_PASSWORD in .env}"
    restart: on-failure
    depends_on:
      fleans-core: { condition: service_healthy }

  # ── Clients: REST, admin UI ─────────────────────────────────────────────
  fleans-api:
    image: ${FLEANS_API_IMAGE:-ghcr.io/nightbaker/fleans-api:1.0.5-beta}
    environment: { <<: *fleans-env, Fleans__Role: Api }
    ports: ["127.0.0.1:8081:8080"]
    restart: on-failure
    depends_on:
      fleans-core: { condition: service_healthy }

  fleans-web:
    image: ${FLEANS_WEB_IMAGE:-ghcr.io/nightbaker/fleans-web:1.0.5-beta}
    environment: *fleans-env
    ports: ["127.0.0.1:8080:8080"]
    restart: on-failure
    depends_on:
      fleans-core: { condition: service_healthy }
```

</details>

```bash
echo "POSTGRES_PASSWORD=$(openssl rand -hex 24)" > .env
docker compose up -d --wait
```

`citusdata/citus` is published for `amd64` only; on an ARM machine it runs under emulation and is
slow. The admin UI is on <http://localhost:8080>, the REST API on <http://localhost:8081> (the same ports
as the Compose bundle). Like the bundle, the file runs without authentication, so it publishes those
ports on `127.0.0.1` only and refuses to start without a generated `POSTGRES_PASSWORD`. To serve
other machines, turn on [authentication](/fleans/reference/authentication/) first and then drop the
`127.0.0.1:` prefix — see the bundle's [`FLEANS_BIND_ADDRESS` and `AUTH_ALLOW_ANONYMOUS`](/fleans/guides/self-host-docker-compose/#2-run-the-stack). With sign-in on, serve the admin UI over **HTTPS**: its
session cookie is `Secure`-only (see [Reverse proxies](/fleans/reference/authentication/#reverse-proxies)).
Scale a
silo role with `docker compose up -d --scale fleans-core=3` (the silos publish no host ports).

## Sizing and scaling

These numbers come from laptop-scale load tests (October–November 2026), not a multi-node benchmark:
use them for a first estimate, then measure your own processes. Method and raw results:
[roadmap](/fleans/roadmap/v1/#how-it-is-measured) and [Load testing](/fleans/reference/load-testing/).

| Unit | Cost | Where it lands |
| --- | --- | --- |
| A running instance of a 10-script process | ~29 ms of CPU across the stack; one laptop (10 CPUs) sustained 150–200 instances/s at p99 under 1 s | Core and Worker silos, journal |
| An instance waiting on a timer, message or user task | ~23 KB of silo memory while its activation is in memory — `Fleans:Instances:IdleCollectionAge`, 2 minutes by default, then nothing until it is called | Core silos |
| A pending BPMN timer | ~250 B of silo memory | Core silos, plus one row in the reminder store |
| A finished 10-step instance | ~15 KB of database until it is [purged](/fleans/reference/persistence/#retention-purging-finished-instances) | journal + read model |
| One process (pod, container) | `replicas × pools × Maximum Pool Size` PostgreSQL connections at worst — see [Connection budget](/fleans/reference/persistence/#connection-budget) | each PostgreSQL server |

Adding Core silos (1 → 2 → 3) or Citus workers (1 → 2) raised throughput with an efficiency of
about 0.87 on that laptop — throughput grows with the cluster, but not one-for-one. Scaled
linearly, 500 instances/s of the 10-script process at p99 under 1 s comes to roughly 45 vCPU with
high availability. Past the CPU ceiling a cluster stops completing work rather than slowing down,
so keep autoscaling targets at or below ~70 % and let the
[admission limit](/fleans/reference/configuration/#admission-control) answer `429` at the edge. A
burst of timers falling due at once is delivered at most
[`Fleans:Timers:DeliveryConcurrency`](/fleans/reference/configuration/#reminders-timers) per Core
silo at a time, so it shows up as timer lag in one-minute steps rather than lost silos (60 000 due
within one minute all fired within ~6.5 minutes on a 4-vCPU VM); see
[Load testing](/fleans/reference/load-testing/).

The knobs that trade throughput, memory and latency are indexed in
[Performance tuning — Scale knobs](/fleans/reference/troubleshooting-performance-tuning/#scale-knobs);
database sizing is in [Persistence — Sizing PostgreSQL and Citus](/fleans/reference/persistence/#sizing-postgresql-and-citus).

### Scale out in place (same release)

A cluster that started as one silo with in-memory streams — the
[single-PostgreSQL layout](/fleans/guides/topology-single-postgres/) or a Helm install with
`streaming.provider=Memory` — can grow to several silos on the same release and the same
databases. Nothing in the journal, the read model or the reminders depends on the stream provider:
Fleans uses implicit stream subscriptions only, so there is no subscription state to move.

1. **Stop every silo.** Memory streams live inside the silo, so stop it while it is idle if you can:
   a hand-off still in memory at that moment (a custom task not yet given to its worker, a
   read-model update not yet projected) is lost. A list that lags catches up the next time its
   instance is activated; a custom task whose hand-off was lost has to be completed or failed
   through the API.
2. **Switch the stream provider** to a queue-backed one (`Redis`, `Kafka` or `AzureQueue`) on every
   silo, with the same queue count everywhere.
3. **Scale**: raise the Core replicas (Helm: `core.replicas`, or autoscaling), add Worker silos
   (Helm: `worker.enabled=true`), and start.

The Helm chart does not stop you from running `streaming.provider=Memory` with more than one Core
replica, autoscaling or Worker silos; it only rejects an unknown provider. With Memory streams on
several silos, events between silos are lost, so switch the provider first.

Moves that do need fresh stores: relocating the journal (to its own database or to Citus), changing
`Persistence:Journal:Citus:ShardCount`, `Fleans:Signals:BucketCount`, or the release itself (see the
table below).

### What cannot change on a live cluster

Silos, replicas and resources scale at any time. These settings cannot change while the cluster
runs: set them before the first start, or stop every silo and change them on all at once.

| Setting | Why | To change it |
| --- | --- | --- |
| Stream queue count — `Fleans:Streaming:Redis:TotalQueueCount`, `Fleans:Streaming:Kafka:QueueCount`, the `Fleans:Streaming:AzureQueue:QueueNames` list | Stream ids hash over the queues; silos that disagree route one stream to different queues and workflows stall without an error | stop every silo, change it on all, start again; instances in flight may stall ([rehash caveat](/fleans/reference/streaming/#orleans-parallelism-all-queue-backed-providers)) |
| `Fleans:Signals:BucketCount` | A subscription stored under one bucket count is not found by a broadcast under another | only on an empty cluster |
| `Persistence:Journal:Citus:ShardCount` | Applied only when the journal tables are first distributed; a later value does not reshard | only on a fresh journal database |
| Stream provider (`Fleans:Streaming:Provider`) | Queued events stay in the old provider | stop every silo, change it on all, start again; events still queued in the old provider are lost — see [Scale out in place](#scale-out-in-place-same-release) |
| Reminder provider (`Fleans:Reminders:Provider`) | Pending timers do not move to the new store | only with no pending timers, or on fresh stores |
| Membership — `Fleans:Clustering:Provider`, `Orleans:ClusterId`, `Orleans:ServiceId` | Silos on different values form separate clusters | stop every silo and client, change it on all |
| `Fleans:Worker:EvaluatorKeyCount` | Set the same value on every silo | change it on all silos in one restart |
| Pool budget on the bundled Helm PostgreSQL | Counted at `maxReplicas` for autoscaled workloads; `helm template` fails when it exceeds `postgres.maxConnections` | raise `postgres.maxConnections` (restarts the Postgres pod) before raising `maxReplicas` |
| The release | Until the 1.0.0 GA release there is no upgrade path | fresh stores — see [Upgrading](/fleans/guides/upgrading/) |

## See also

- [Simplest start: one PostgreSQL](/fleans/guides/topology-single-postgres/)
- [Road to 1.0.0](/fleans/roadmap/v1/) — why each store is where it is
- [Self-host with Helm](/fleans/guides/self-host-helm/) · [Persistence](/fleans/reference/persistence/) · [Streaming](/fleans/reference/streaming/) · [Observability](/fleans/reference/observability/)
