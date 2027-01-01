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

Fleans is a **BPMN 2.0 workflow engine** for .NET. Draw a business process, deploy the XML, and the engine keeps the state of every instance, waits for people, timers and messages, and hands work to your services.

## Run it

**To use Fleans** — Docker is all you need:

```bash
curl -LO https://github.com/nightBaker/fleans/releases/download/v1.0.5-beta/docker-compose-v1.0.5-beta.zip
unzip docker-compose-v1.0.5-beta.zip -d fleans && cd fleans
./init-env.sh && docker compose up -d
```

Admin UI: <http://localhost:8080>. REST API: <http://localhost:8081>. Step by step: [Quick Start](https://nightbaker.github.io/fleans/guides/quick-start/). For production, [choose how to run Fleans](https://nightbaker.github.io/fleans/reference/self-hosting/): Docker Compose, Helm or your own containers.

**To work on Fleans** — .NET 11 SDK and Docker:

```bash
git clone https://github.com/nightBaker/fleans.git
cd fleans/src/Fleans
dotnet run --project Fleans.Aspire
```

Aspire starts the API (`fleans-core`), the admin UI (`fleans-management`), the MCP server and Redis, and opens a dashboard with their addresses, logs and traces.

## Configure it

Settings are environment variables on the containers. [Configuration](https://nightbaker.github.io/fleans/reference/configuration/) lists the common changes first, then every key. Also: [sign-in](https://nightbaker.github.io/fleans/reference/authentication/), [roles](https://nightbaker.github.io/fleans/reference/authorization/), [database](https://nightbaker.github.io/fleans/reference/persistence/), [streaming](https://nightbaker.github.io/fleans/reference/streaming/).

## Use it

Save this as `hello.bpmn`:

```xml
<?xml version="1.0" encoding="UTF-8"?>
<definitions xmlns="http://www.omg.org/spec/BPMN/20100524/MODEL">
  <process id="hello" isExecutable="true">
    <startEvent id="start" />
    <scriptTask id="greet" scriptFormat="csharp">
      <script>_context.greeting = "Hello " + _context.name</script>
    </scriptTask>
    <endEvent id="end" />
    <sequenceFlow id="f1" sourceRef="start" targetRef="greet" />
    <sequenceFlow id="f2" sourceRef="greet" targetRef="end" />
  </process>
</definitions>
```

Deploy it and start an instance (needs `jq`):

```bash
jq -Rs '{BpmnXml: .}' hello.bpmn | curl -X POST http://localhost:8081/Definitions/deploy \
  -H "Content-Type: application/json" -d @-

curl -X POST http://localhost:8081/Execution/start -H "Content-Type: application/json" \
  -d '{"WorkflowId":"hello","Variables":{"name":"Ann"}}'
```

The instance, with its `greeting` variable, is on the **Workflows** page of the admin UI. Next:

- [BPMN editor](https://nightbaker.github.io/fleans/guides/editor/) — draw and deploy in the browser
- [Choosing a task type and gateway](https://nightbaker.github.io/fleans/guides/choosing-elements/) — which element to use
- [External workers](https://nightbaker.github.io/fleans/guides/external-workers/) — run your own code as a step
- [User tasks](https://nightbaker.github.io/fleans/guides/user-tasks/), [messages](https://nightbaker.github.io/fleans/guides/message-correlation/), [error handling](https://nightbaker.github.io/fleans/guides/error-handling/)
- [REST API](https://nightbaker.github.io/fleans/reference/api/) — every endpoint
- [BPMN support](https://nightbaker.github.io/fleans/concepts/bpmn-support/) — what is and is not implemented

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
| **Multi-silo streaming** | Redis by default, Kafka or Azure Queue Storage instead, in-memory for a single silo. |
| **CQRS persistence** | EF Core split into `FleanCommandDbContext` (writes) and `FleanQueryDbContext` (no-tracking reads). SQLite for dev, PostgreSQL for production — same code path. The workflow journal (`FleanJournalDbContext`) can move to its own database, sharded on Citus. |
| **Visual editor + admin UI** | Multi-tab `bpmn-js` editor with an element palette, structure outline, live modelling hints, right-click context menus and an XML mode; live deployment with optional multi-reviewer approvals and promotion between environments (dev → test → prod), instance state inspector, manual message/signal correlation. Light and dark themes. Blazor Server — no separate frontend deploy. |

## Architecture

Fleans follows Clean Architecture / DDD with a CQRS split. Each layer is a separate project; references flow inward.

- **`Fleans.Domain`** — pure C# records and activity logic. Zero infra. Defines `IActivityExecutionContext`, `IWorkflowExecutionContext`, and the BPMN element classes.
- **`Fleans.Application`** — Orleans grains: `WorkflowInstance` (event-sourced via `JournaledGrain`), `WorkflowInstanceFactoryGrain`, effect handlers for timers / messages / signals.
- **`Fleans.Worker`** — `[StatelessWorker]` grains for script evaluation and condition expressions. Deployable separately as `Fleans.WorkerHost`.
- **`Fleans.Infrastructure`** — `BpmnConverter` (XML → domain), `DynamicExpressoConditionExpressionEvaluator`. The translation boundary.
- **`Fleans.Persistence` + `Fleans.Persistence.{Sqlite,PostgreSql}`** — CQRS-split EF Core grain storage and read projections. SQLite for dev, PostgreSQL for production.
- **`Fleans.Api`** — REST surface (`DefinitionsController`, `ExecutionController`, `InstancesController`, `UserTasksController`, `DeploymentsController`, `CustomTasksController`), Orleans silo host. Role-aware: `Core` / `Worker` / `Combined` silo, or `Api` — a REST-only Orleans client with no grains.
- **`Fleans.Web`** — Blazor Server admin panel (Fluent UI). Calls grains directly via the Orleans client — no API hop.
- **`Fleans.Aspire`** — .NET Aspire AppHost. Dev orchestration; `aspire publish` emits Api + Web + Worker + Mcp deployments for Compose or Kubernetes.

→ [Architecture deep-dive](https://nightbaker.github.io/fleans/concepts/architecture/) on the docs site.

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
