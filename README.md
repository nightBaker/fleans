<p align="center">
  <a href="https://nightbaker.github.io/fleans/"><img src="assets/screenshots/website.png" alt="Fleans website — nightbaker.github.io/fleans" width="100%"></a>
</p>

<h1 align="center">Fleans</h1>

<p align="center">
  <b>BPMN workflows that survive crashes, retries, and restarts — built on Microsoft Orleans.</b>
</p>

<p align="center">
  <a href="https://github.com/nightBaker/fleans/actions/workflows/dotnet.yml"><img src="https://github.com/nightBaker/fleans/actions/workflows/dotnet.yml/badge.svg?branch=main" alt="Build"></a>
  <a href="LICENSE"><img src="https://img.shields.io/badge/license-PolyForm--IU--1.0-blue.svg" alt="License: PolyForm Internal Use 1.0"></a>
  <img src="https://img.shields.io/badge/.NET-11-512BD4" alt=".NET 11">
  <a href="https://www.nuget.org/packages/Fleans.ExternalTasks.Sdk"><img src="https://img.shields.io/nuget/v/Fleans.ExternalTasks.Sdk?label=nuget" alt="NuGet"></a>
  <a href="https://github.com/nightBaker/fleans/stargazers"><img src="https://img.shields.io/github/stars/nightBaker/fleans?style=social" alt="GitHub stars"></a>
  <a href="https://nightbaker.github.io/fleans/"><img src="https://img.shields.io/badge/docs-website-1e90ff" alt="Docs"></a>
</p>

<p align="center">
  <img src="assets/screenshots/architecture.png" alt="Fleans architecture: your backend calls fleans-api over REST; Core, worker and custom-worker silos form one Orleans cluster backed by pluggable storage and queues" width="780">
</p>

<p align="center">
  📖 <b><a href="https://nightbaker.github.io/fleans/">nightbaker.github.io/fleans</a></b> — full project details: concepts, guides, BPMN support, self-hosting and API reference.
</p>

---

Fleans is a **distributed BPMN 2.0 workflow engine** for .NET. Model business processes visually, deploy XML, and let Orleans handle the hard parts — durable state, clustering, retries, grain-level isolation. Long-running sagas, human-in-the-loop approvals, event-driven orchestration — without hand-rolling a state machine.

## Get running in 60 seconds

**Prerequisites:** .NET 11 SDK + Docker (Aspire boots a Redis container).

```bash
git clone https://github.com/nightBaker/fleans.git
cd fleans/src/Fleans
dotnet run --project Fleans.Aspire
```

Aspire boots the full dev stack — `Fleans.Api` (Orleans silo), `Fleans.Web` (Blazor admin), and Redis — then opens the dashboard with live logs, distributed tracing, and the Orleans Dashboard pre-wired. The admin UI is on the `Fleans.Web` endpoint.

For **production deployments** (Docker Compose, Kubernetes/Helm, bare VM), follow the [self-host guides](https://nightbaker.github.io/fleans/reference/self-hosting/) on the docs site. Two layouts to choose from: [**simplest start — one PostgreSQL**](https://nightbaker.github.io/fleans/guides/topology-single-postgres/) (no Redis, no Kafka) and [**recommended for scale**](https://nightbaker.github.io/fleans/guides/topology-scalable/) (the Road-to-1.0 layout: Citus journal, read replicas, Kafka).

## Why Fleans

|   |   |
|---|---|
| **BPMN-native** | Deploy raw BPMN 2.0 XML straight from Camunda Modeler or the built-in editor. Coverage includes start/end events (timer, message, signal, error), exclusive / parallel / event-based gateways, script tasks, call activities, sub-processes, boundary events, and compensation. |
| **Built on Orleans** | Each running workflow is a virtual actor (grain). Single-threaded execution, persistent state, automatic placement — and the cluster scales horizontally by adding silos. When a silo fails, its instances resume on the others ([measured failover](https://nightbaker.github.io/fleans/reference/high-availability/)). |
| **Durable by design** | `WorkflowInstance` is event-sourced (`JournaledGrain` + CQRS read projections). Crashes mid-step recover from the journal, not a half-written row. |
| **Instance migration** | Move running instances to a newer version of their process — they keep their id, variables, history and waits. Validated per instance with a dry run, one journaled event per instance, safe to retry; from the REST API or the admin UI ([guide](https://nightbaker.github.io/fleans/guides/instance-migration/)). |
| **Plugin model for custom tasks** | Every custom task runs on a worker that connects to the API over gRPC and joins no cluster: derive from `ExternalTaskHandler` (`Fleans.ExternalTasks.Sdk`, no Orleans dependency), or generate a client in any language from the proto. No engine recompile. Ready-made plugins (REST caller, Camunda 7 external tasks) live in [fleans-plugins](https://github.com/nightBaker/fleans-plugins). |
| **Lifecycle events over gRPC** | A backend subscribes to user-task and workflow transitions (`UserTaskCreated`, `UserTaskAssigned`, `UserTaskCompleted`, `WorkflowCompleted`, `WorkflowFailed`, …) on one gRPC server stream, filtered by type and process — no polling, no notification steps in the BPMN. Live and at-most-once ([guide](https://nightbaker.github.io/fleans/guides/lifecycle-events/)). |
| **AI assistant in the editor (opt-in)** | Point `Fleans:Assistant:Endpoint` at any [AG-UI](https://docs.ag-ui.com) agent following the Fleans conventions (`Fleans.Assistant.Contracts`) and the editor gets a chat that generates or edits diagrams. Every proposal is checked by the engine's BPMN converter before it is offered; nothing deploys without a human. A backend with a knowledge index also adds a read-only **Knowledge** tab to browse and search what is indexed. |
| **Aspire-first dev loop** | One command boots Api + Web + Redis with the Aspire dashboard, live logs, distributed tracing, and the Orleans Dashboard. No docker-compose juggling during development. |
| **Multi-silo streaming** | Memory streams for dev; Kafka and Azure Queue Storage for production. Workflow event subscribers run on any silo — placement is Orleans-native, not pinned. |
| **CQRS persistence** | EF Core split into `FleanCommandDbContext` (writes) and `FleanQueryDbContext` (no-tracking reads). SQLite for dev, PostgreSQL for production — same code path. The workflow journal (`FleanJournalDbContext`) can move to its own database, sharded on Citus. |
| **Visual editor + admin UI** | Multi-tab `bpmn-js` editor with an element palette, structure outline, live modelling hints, right-click context menus and an XML mode; live deployment with optional multi-reviewer approvals and promotion between environments (dev → test → prod), instance state inspector, manual message/signal correlation. Light and dark themes. Blazor Server — no separate frontend deploy. |

## Deploy a workflow in 10 lines

```xml
<?xml version="1.0" encoding="UTF-8"?>
<definitions xmlns="http://www.omg.org/spec/BPMN/20100524/MODEL">
  <process id="simple-workflow" isExecutable="true">
    <startEvent id="start" />
    <scriptTask id="task1" scriptFormat="csharp">
      <script>_context.done = true</script>
    </scriptTask>
    <endEvent id="end" />
    <sequenceFlow id="f1" sourceRef="start" targetRef="task1" />
    <sequenceFlow id="f2" sourceRef="task1" targetRef="end" />
  </process>
</definitions>
```

POST to `/workflows/upload-bpmn`, then `/workflows/start` with the process ID. The script body has access to `_context` — set variables, read inputs, and the engine merges them into the instance state on completion. See the [Quick start guide](https://nightbaker.github.io/fleans/guides/quick-start/) for the full walkthrough.

## Architecture

Fleans follows Clean Architecture / DDD with a CQRS split. Each layer is a separate project; references flow inward.

- **`Fleans.Domain`** — pure C# records and activity logic. Zero infra. Defines `IActivityExecutionContext`, `IWorkflowExecutionContext`, and the BPMN element classes.
- **`Fleans.Application`** — Orleans grains: `WorkflowInstance` (event-sourced via `JournaledGrain`), `WorkflowInstanceFactoryGrain`, effect handlers for timers / messages / signals.
- **`Fleans.Worker`** — `[StatelessWorker]` grains for script evaluation and condition expressions. Deployable separately as `Fleans.WorkerHost`.
- **`Fleans.Infrastructure`** — `BpmnConverter` (XML → domain), `DynamicExpressoConditionExpressionEvaluator`. The translation boundary.
- **`Fleans.Persistence` + `Fleans.Persistence.{Sqlite,PostgreSql}`** — CQRS-split EF Core grain storage and read projections. SQLite for dev, PostgreSQL for production.
- **`Fleans.Api`** — REST surface (`WorkflowController`: upload-bpmn / start / register), Orleans silo host. Role-aware: `Core` / `Worker` / `Combined` silo, or `Api` — a REST-only Orleans client with no grains.
- **`Fleans.Web`** — Blazor Server admin panel (Fluent UI). Calls grains directly via the Orleans client — no API hop.
- **`Fleans.Aspire`** — .NET Aspire AppHost. Dev orchestration in 3-process mode; `aspire publish` emits Api + Web + Worker + Mcp deployments for Compose or Kubernetes.

→ [Architecture deep-dive](https://nightbaker.github.io/fleans/concepts/architecture/) on the docs site.

## BPMN coverage

The authoritative element coverage matrix lives on the docs site:
**[nightbaker.github.io/fleans/concepts/bpmn-support](https://nightbaker.github.io/fleans/concepts/bpmn-support/)** — status (✅ / ⚠️ / 🚧 / ❌) per element variant, source-line pins to `BpmnConverter.cs`, and a manual-test fixture exercising each element end-to-end.

## Documentation

- [Quick start](https://nightbaker.github.io/fleans/guides/quick-start/) — first workflow in five minutes
- [BPMN editor](https://nightbaker.github.io/fleans/guides/editor/) — multi-tab editing, context menus, XML mode, live deploy
- [Writing custom tasks](https://nightbaker.github.io/fleans/guides/writing-custom-tasks/) — your own custom tasks on a gRPC worker
- [Custom worker host](https://nightbaker.github.io/fleans/guides/custom-worker-host/) — run workers as a separate deployable
- [Migrating Camunda 7 external tasks](https://nightbaker.github.io/fleans/guides/camunda-external-tasks/) — keep existing Camunda external-task workers via the Camunda external-task plugin in the separate [fleans-plugins](https://github.com/nightBaker/fleans-plugins) repository
- [Message correlation](https://nightbaker.github.io/fleans/guides/message-correlation/) — wire BPMN to external events
- [Error handling](https://nightbaker.github.io/fleans/guides/error-handling/) — boundary events and compensation
- [Self-host: Docker Compose](https://nightbaker.github.io/fleans/guides/self-host-docker-compose/) · [Helm](https://nightbaker.github.io/fleans/guides/self-host-helm/)
- [API reference](https://nightbaker.github.io/fleans/reference/api/) · [Configuration](https://nightbaker.github.io/fleans/reference/configuration/) · [Observability](https://nightbaker.github.io/fleans/reference/observability/)

## Use cases

- **Long-running order fulfillment** — multi-day workflows with pauses for human approval, timer escalation, and compensation on rollback.
- **Event-driven sagas** — receive Kafka messages, branch on payload, throw signals to other instances.
- **Approval pipelines** — human tasks with deadlines, boundary timers for escalation, and full audit trail from event sourcing.
- **Scheduled batch jobs** — timer-start workflows that drive nightly ETL or report generation.

## Contributing

Issues and PRs welcome. Branch off `main` (`feature/<name>` or `fix/<name>`), open a PR back — CI runs build + test on every PR.

Before your first pull request is merged you sign the [Contributor License Agreement](CLA.md) once: the CLA bot comments on the PR and you reply with the sentence it gives you. The CLA lets the maintainer ship your contribution under the project's licence and under commercial licences; you keep the copyright to your work.

For larger changes, open an issue first to align on the design. Design docs live under [`docs/plans/`](docs/plans/), and the contributor handbook lives in [`CLAUDE.md`](CLAUDE.md) at the repo root — build commands, conventions, layer ownership, and lessons learned.

## License

Fleans is licensed under **[PolyForm Internal Use 1.0.0](LICENSE)** — source-available, free for the internal business operations of any organisation (companies, non-profits, individuals alike). Use it, modify it for your own needs, run it on your own infrastructure, integrate it with your internal systems — all free, no licence fee, no user count cap, no contact required.

What's **not** permitted under this licence: distributing fleans (modified or unmodified) to anyone outside your organisation, hosting it as a managed service for third-party customers, or embedding it in a product you ship to others. For those use cases, contact the maintainer for a commercial licence.

PolyForm Internal Use is a tech-industry-lawyer-drafted source-available licence — canonical text at [polyformproject.org/licenses/internal-use/1.0.0](https://polyformproject.org/licenses/internal-use/1.0.0/). It keeps the source open for inspection, learning, and internal modification while reserving distribution rights to fund sustained development.
