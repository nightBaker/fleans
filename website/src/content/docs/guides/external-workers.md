---
title: External Workers (gRPC)
description: Every custom task runs on a worker connected over gRPC — in .NET with the Fleans.ExternalTasks.Sdk package, or in any language from the protocol file. The protocol and delivery contract.
---

Every custom task runs on an **external worker**, in the spirit of Zeebe's job workers and Camunda
7's external tasks: a process that
connects to the Fleans API over **gRPC**, receives the tasks of the types it implements, and
reports each outcome. A worker joins no Orleans cluster. It needs only the API's URL, so it can
be written in any language with a gRPC client and deployed on its own schedule.

```
service task "charge-card" reached
   │
   ▼
Fleans engine ── TaskAssignment ──▶ worker (Subscribe: one server stream per process)
      ▲                                │
      └──────── CompleteTask / FailTask ┘   (unary calls, quoting the task token)
```

## When to use it

| | Workers (gRPC) | [REST completion only](/fleans/guides/service-tasks/) |
|---|---|---|
| Worker language | any gRPC client; .NET SDK, [Go example](#example-a-worker-in-go) | any |
| How the worker finds work | Fleans streams it to the worker | your own channel |
| Typed parameters in the editor | yes, announced by the worker | no |
| Listed in the custom-task catalog | yes, while connected | no |

For a .NET tutorial, see [Writing custom tasks](/fleans/guides/writing-custom-tasks/).

## 1. Reach the API

There is nothing to turn on. The gRPC service is served by `Fleans.Api` on its HTTP endpoint, as
plain gRPC (HTTP/2) and as gRPC-Web (HTTP/1.1, which passes any proxy); for plain gRPC over
cleartext see [Other languages](#other-languages). When the API has
`Authentication:Authority` set, workers send a bearer token like any other API client. Give each
worker host its own client with the `worker` role and only the task types it runs; see
[External-task workers](/fleans/reference/authorization/#external-task-workers). A worker that
defers tasks and reports them over REST needs `operator` instead. The
timeouts are in the [configuration reference](/fleans/reference/configuration/#external-tasks).

The .NET SDK can get that token itself: set `ClientCredentials` (below) and it runs the OAuth 2.0
client-credentials grant against your identity provider, then renews the token before it expires.
For Keycloak, make the worker a confidential client with *Service accounts roles* on, give its
service account the `worker` role and a mapper that puts the task types it may run into the
[`fleans_task_types` claim](/fleans/reference/authorization/#external-task-workers), and set:

```bash
Fleans__ExternalTaskWorker__ClientCredentials__TokenEndpoint=https://keycloak.example.com/realms/fleans/protocol/openid-connect/token
Fleans__ExternalTaskWorker__ClientCredentials__ClientId=plugins-host
Fleans__ExternalTaskWorker__ClientCredentials__ClientSecret=<client secret>
```

The token still has to carry the `fleans-api` audience and the roles claim Fleans reads; see
[Authorization](/fleans/reference/authorization/) for the Keycloak mappers. `ClientCredentials` is
not in `Fleans.ExternalTasks.Sdk` 1.0.1-beta and earlier; there, pass a token in `AccessToken`.

## 2. Model the task

A service task with a `type` (or `zeebe:taskDefinition`) goes to the workers of that type. The worker receives the task's **input mappings**, already evaluated, and
the [variables it declared](#choose-which-variables-a-worker-receives), none by default:

```xml
<bpmn:serviceTask id="charge" name="Charge card">
  <bpmn:extensionElements>
    <zeebe:taskDefinition type="charge-card" />
    <zeebe:ioMapping>
      <zeebe:input source="=order.total" target="amount" />
      <zeebe:input source="=order.customerId" target="customerId" />
      <zeebe:output source="=paymentRef" target="paymentRef" />
    </zeebe:ioMapping>
  </bpmn:extensionElements>
</bpmn:serviceTask>
```

Output mappings apply to the result the worker sends back, as for any task. A task with no
output mappings merges the whole result into the workflow scope.

## 3. Write a .NET worker

Reference the [`Fleans.ExternalTasks.Sdk`](https://www.nuget.org/packages/Fleans.ExternalTasks.Sdk)
package in a plain generic host:

```csharp
using System.Dynamic;
using Fleans.ExternalTasks.Sdk;

public sealed class ChargeHandler(IPaymentGateway payments) : ExternalTaskHandler
{
    public override async Task<IDictionary<string, object?>> ExecuteAsync(
        IDictionary<string, object?> resolvedInputs,
        ExpandoObject variables,
        ExternalTaskContext context,
        CancellationToken cancellationToken)
    {
        var amount = Convert.ToDecimal(resolvedInputs["amount"]);
        // ActivityInstanceId stays the same when a task is delivered again: the idempotency key.
        var charge = await payments.ChargeAsync(amount, idempotencyKey: context.ActivityInstanceId, cancellationToken);
        if (charge.Declined)
            throw new ExternalTaskFailedException("PAYMENT_DECLINED", charge.Reason); // BPMN error code
        return new Dictionary<string, object?> { ["paymentRef"] = charge.Reference };
    }
}

var builder = Host.CreateApplicationBuilder(args);
builder.Services.AddSingleton<IPaymentGateway, PaymentGateway>();
builder.Services.AddFleansExternalTaskWorker();                    // binds Fleans:ExternalTaskWorker
builder.Services.AddExternalTaskHandler<ChargeHandler>("charge-card", displayName: "Charge card");
builder.Build().Run();
```

```bash
# From your machine, against the Compose bundle's API port
Fleans__ExternalTaskWorker__EngineUrl=http://localhost:8081 dotnet run
```

Inside the bundle's network the API is `http://fleans-core:8080`.

The handler is resolved from a fresh DI scope for every task. Pass a `parameterSchema` to
`AddExternalTaskHandler` to give the editor typed inputs. `category`, `visibility` and
`allowedProcessKeys` are described in [Categories and private plugins](/fleans/concepts/custom-tasks/#categories-and-private-plugins);
over the protocol they are the `category`, `visibility` and `allowed_process_keys` fields of `TaskTypeRegistration`.
A public task that declares allowed processes is rejected.

### Version your worker and declare its parameters

Give a handler a version and a parameter schema, and its parameters become a contract: the engine
checks a task's inputs against them, at deploy and again just before sending the task.

```csharp
builder.Services.AddExternalTaskHandler<ChargeHandler>(
    "charge-card",
    version: "1.4.0",
    parameterSchema: new ExternalTaskParameterSchema(
    [
        new ExternalTaskParameter("amount", "Amount", ExternalTaskParameterType.Integer, Required: true),
        new ExternalTaskParameter("customerId", "Customer", ExternalTaskParameterType.String, Required: true),
    ]));
```

A version is a [SemVer](https://semver.org) `major.minor.patch` with an optional prerelease; build
metadata (`1.4.0+abc`) is ignored. A version that isn't one throws at registration. Over the protocol
it is the `version` field of `TaskTypeRegistration`.

**Which worker runs a task.** The author picks `latest`, the default, or an exact version in the
editor, or writes it in the BPMN:

```xml
<zeebe:taskDefinition type="charge-card" version="1.4.0" />
```

| The task asks for | It runs on |
|---|---|
| `latest` | The workers of the highest connected stable version. If no stable version is connected, the highest prerelease; if none has a version, any worker of the type. |
| An exact version | Only workers of that version. With none connected the task waits for one, like a task with no worker at all. A worker with no version never matches. |

**Rolling out a new version.** The first worker of a new version takes every `latest` task as soon as
it connects, whether or not the rest of the fleet has caught up, so it alone carries that load until
the others join. Keep the new parameters able to accept what running processes send, or pin those
processes to the old version.

**Same version, other parameters.** A version's contract can't change while it is connected. A
worker announcing a connected version with different parameter names, types, required flags or item
types is refused: `Subscribe` ends with `FailedPrecondition`, for its whole stream, and the SDK logs
it and retries after `ReconnectDelay`, so it connects once the conflicting worker is gone. Only
workers connected now count; display names, descriptions and defaults may differ. Workers with no
version are never refused: they can disagree during an upgrade, and then their inputs are not
checked. A wildcard handler has no version and no contract, and its tasks are not checked.

**What the check rejects.** At deploy, a task whose inputs don't fit fails the deploy with a `400`
naming each one, and no version is stored. A check that can't run is a warning on the deploy, not a
failure: no worker or no worker of the pinned version is connected, or versionless workers disagree.

Just before sending a task, once its expressions have values, the check runs again against the worker
that would get it. On a mismatch the task fails with code `PLUGIN_INPUTS_INVALID`, without calling the
worker and without redelivery. Catch it with an [error boundary](/fleans/guides/error-handling/) like
any other code. The message names the inputs and the types of their values, never the values
themselves. A handler that declares no schema has no contract, so nothing is checked for it.

The rules are in [Custom Tasks](/fleans/concepts/custom-tasks/#the-input-contract).

**Known limit.** A `latest` task follows the newest version connected at that moment. If a process was
deployed against 2.0.0 and only 1.0.0 is connected when the task runs, it goes to 1.0.0, and if its
inputs don't fit it fails with `PLUGIN_INPUTS_INVALID` rather than waiting for 2.0.0. Pin the version
when that matters.

### Choose which variables a worker receives

A handler receives no workflow variables unless it asks for them, so large variables don't cross
the wire with every task. Declare what the code needs when you register it:

```csharp
builder.Services.AddExternalTaskHandler<ChargeHandler>("charge-card");   // none: `variables` is empty

builder.Services.AddExternalTaskHandler<ChargeHandler>("charge-card",
    variables: ExternalTaskVariables.Names("orderId", "amount"));        // these top-level variables

builder.Services.AddExternalTaskHandler<ChargeHandler>("charge-card",
    variables: ExternalTaskVariables.All);                               // everything visible to the task
```

Names match exactly, and a name no visible variable has is left out. Input mappings always arrive in
`resolvedInputs`, whatever the handler declares: the process author writes those, and the handler
author declares what the code reads, so editing a BPMN file can't change what a handler receives.

Over the protocol these are the `all_variables` and `variable_names` fields of
`TaskTypeRegistration`; with neither set, `variables_json` is an empty object. A registration that
sets both, or a blank name, is rejected. The declaration belongs to each worker, so workers of one
type can differ during a rolling upgrade.

| Key (`Fleans:ExternalTaskWorker:…`) | Default | |
|---|---|---|
| `EngineUrl` | — (required) | The Fleans API base URL. |
| `WorkerName` | `{machine}-{pid}` | Shown in the custom-task catalog; unique per process. |
| `UseGrpcWeb` | `true` | gRPC-Web over HTTP/1.1 works against any endpoint and proxy. Set `false` for native gRPC when the endpoint speaks HTTP/2. |
| `AccessToken` | — | Bearer token for an API with authentication on (or set `AccessTokenProvider` in code). The token needs the `worker` role with a grant for every task type the host registers, or `operator` / `admin` ([roles](/fleans/reference/authorization/#external-task-workers)). |
| `ClientCredentials:TokenEndpoint`, `:ClientId`, `:ClientSecret` | — | Instead of `AccessToken`: get the token with a client-credentials grant (client id and secret sent with HTTP basic authentication) and renew it 30 s before it expires (at half its lifetime, if shorter). All three are required once one is set; setting `AccessToken` as well fails at startup. An `AccessTokenProvider` set in code wins. |
| `ClientCredentials:Scope` | — | Space-separated scopes to request; unset for the client's default scopes. |
| `MaxConcurrentTasks` | `32` | Tasks run at once; further assignments wait in the process. |
| `ReconnectDelay` | `5s` | Pause before subscribing again after the connection drops. |

Run as many worker processes as you like: each task goes to one connected worker of its type,
picked at random.

## Other languages

:::caution[Plain gRPC needs HTTP/2]
Port 8080 of the API image (the Compose bundle publishes it as `8081`) serves cleartext
HTTP/1.1. gRPC-Web works there, which is why the .NET SDK defaults to `UseGrpcWeb=true`, but a
native gRPC client (grpcio, grpc-js, grpc-go, grpc-java) against `http://localhost:8081` fails,
because cleartext native gRPC needs an HTTP/2 endpoint. Pick one:

- **gRPC-Web** from the client, where your gRPC library offers it;
- **TLS** on the API (Kestrel with a certificate negotiates HTTP/2), or a TLS-terminating proxy
  that forwards to the HTTP/2 endpoint below;
- **a second, HTTP/2-only Kestrel endpoint** on the API host. Kestrel endpoints from configuration
  replace `HTTP_PORTS`, so name both:

  ```yaml
  # docker-compose.override.yaml next to the bundle
  services:
    fleans-core:
      environment:
        Kestrel__Endpoints__http__Url: "http://+:8080"
        Kestrel__Endpoints__grpc__Url: "http://+:8082"
        Kestrel__Endpoints__grpc__Protocols: "Http2"
      ports:
        - "8082:8082"
  ```

  Native clients then connect to `localhost:8082` without TLS (h2c).
:::

:::note[Since v1.0.3-beta]
The API image serves cleartext HTTP/2 (h2c) on port **8082** by itself (`Fleans__Grpc__H2cPort`,
see [Configuration](/fleans/reference/configuration/#external-tasks)), so the override above is no
longer needed. The Compose bundle publishes it as `localhost:8082`; the Helm chart as the `grpc`
port of the `fleans-core` (and `fleans-api`) Service. Point the client at it without TLS, e.g.
`grpc.insecure_channel("localhost:8082")` or
`grpc.NewClient("localhost:8082", grpc.WithTransportCredentials(insecure.NewCredentials()))`.
**Delete the override when you upgrade**: its `8082:8082` mapping and the bundle's own collide, and
`docker compose up` fails with "port is already allocated".
:::

Generate a client from
[`external_task_worker.proto`](https://github.com/nightBaker/fleans/blob/main/src/Fleans/Fleans.ExternalTasks.Sdk/Protos/external_task_worker.proto)
(package `fleans.externaltasks.v1`, also shipped in the `Fleans.ExternalTasks.Sdk` NuGet
package under `protos/`). The loop is:

1. Call `Subscribe` once per process, with a `worker_name` and the task types you implement. Keep
   the stream open: it carries a `TaskAssignment` per task, a `TaskCancellation` when the engine
   stops waiting for one, and a `Heartbeat` every few seconds.
2. For each assignment, do the work, then call `CompleteTask` (with a JSON `result_json`) or
   `FailTask` (with a BPMN error `code`), quoting the assignment's `task_token`. Or call `DeferTask`
   when the outcome [comes later](#tasks-that-finish-later).
3. When the stream drops, subscribe again after a pause.

Limits the engine enforces on this loop:

- `Subscribe` takes at most **256** `task_types` (each at most 128 characters) and a `worker_name`
  of at most 256 characters; more answers `InvalidArgument`.
- Each stream queues at most **1024** commands that the worker has not read yet. While the queue
  is full, new assignments to this worker are refused and go to another worker; a cancellation
  that cannot be queued closes the stream, so a worker that stops reading gets disconnected.
- With authentication on, `CompleteTask`, `FailTask` and `DeferTask` from an identity other than
  the one the task was dispatched to answer `PermissionDenied`; the task stays with its worker.
  `Subscribe` answers `PermissionDenied` for task types the token does not grant.

### Example: a worker in Go

[`examples/go-worker`](https://github.com/nightBaker/fleans-plugins/tree/main/examples/go-worker)
in fleans-plugins is a runnable worker built from the protocol file with grpc-go, as a starting
point to copy (there is no Go SDK). It implements the task type `go-greet`: it reads the `name`
input, returns `{"greeting": "Hello, <name>!"}`, and fails with the BPMN error `GREET_REFUSED` for
`nobody`. It follows the loop above: one `Subscribe` stream, tasks run concurrently up to a limit,
exactly one report per task (a panic or plain error fails it with code `500`), a cancellation or a
dropped stream leaves the task unreported, and it subscribes again after a pause. It ships a BPMN
process with an error boundary for `GREET_REFUSED`.

Against the Compose bundle, it connects to the h2c port (since v1.0.3-beta; on v1.0.2-beta and earlier,
add the override above first):

```bash
git clone https://github.com/nightBaker/fleans-plugins
cd fleans-plugins/examples/go-worker
FLEANS_ENGINE_URL=http://localhost:8082 go run .
```

`go-greet` then appears in the custom-task catalog with a typed `Name` input. Deploying and
starting the example process, the bearer token and the other settings are in its
[README](https://github.com/nightBaker/fleans-plugins/blob/main/examples/go-worker/README.md).


## Delivery contract

**At least once, so handlers must be idempotent.** A task is delivered again — possibly to another
worker — when its worker disconnects or crashes before reporting, or does not report within
`Fleans:ExternalTasks:ExecutionTimeout` (5 minutes by default; the worker gets a cancellation
first). Key your side effects on the activity instance id, which stays the same across deliveries;
a report for a task that has already finished is ignored.

**One delivery at a time.** Before a worker gets a task, the engine records which delivery holds
it, so a task is not handed to two workers at once, even while engine silos join or leave the
cluster. The hold lasts `Fleans:ExternalTasks:WorkerTimeout` (45 seconds by default) and is renewed
while the worker runs the task; if the engine silo running the delivery dies, the task is offered
again once the hold runs out.

**A task with no connected worker waits, for a limited time.** The token stays on the service task
and the task is offered again on each stream redelivery, so a worker that connects within the
stream's delivery window (`Fleans__Streaming__MaxEventDeliveryTime`, 6 minutes by default) picks it
up. **Past the window, the engine stops offering that task for good, without logging it.** The
activity stays active, and a worker that connects later does not get it: settle it with
`POST /Execution/complete-activity` or `fail-activity`. If workers can be away longer, raise the
window on every silo, keeping in mind that a retrying event holds up its stream queue while it
waits. Put a timer boundary event on the task if the process must not wait.

**Failures are BPMN errors.** `FailTask` (in .NET, throwing `ExternalTaskFailedException`)
fails the activity with that error code, catchable by an error boundary event or error event
sub-process. Any other exception in a .NET handler fails it with code `500`. A cancelled task is
not a failure: it is not reported and is delivered again.

**REST still works.** A worker that took a task can also report it over
`POST /Execution/complete-activity` or `fail-activity` with the task's `ActivityInstanceId` —
see the [API reference](/fleans/reference/api/#post-executionfail-activity).

## Tasks that finish later

When a task's outcome arrives after the handler returns (a person, or an existing system that
polls for work), call `DeferTask`, or in .NET return `ExternalTaskHandler.Deferred`:

```csharp
await inbox.AddIfMissingAsync(context.ActivityInstanceId, resolvedInputs, cancellationToken);
return Deferred;
```

The engine stops waiting, and the activity stays active with no timeout until something calls
`POST /Execution/complete-activity` or `fail-activity` with its `ActivityInstanceId`. A redelivery
while the task waits is skipped. Still record the task idempotently first: if the worker's
connection drops before it defers, the task is delivered again. While holding it,
`GET /Execution/{workflowInstanceId}/activities/{activityInstanceId}/variables` returns all the
variables it sees, whatever the handler declared, or 404 once the activity is no longer active, for example after a boundary event interrupts it.

## Wildcard task types

A worker can subscribe to `<scheme>:*`, for example `AddExternalTaskHandler<T>("camunda:*")`, to
serve every type starting with `<scheme>:`. A worker claiming the exact type goes first. A wildcard
is not listed in the custom-task catalog, because there is no single type for an author to pick. It
has no version or contract: a pinned version on the task is ignored and its inputs are not checked.

## Observability

| EventId | Level | Meaning |
|---|---|---|
| 5002 | Debug | Task published to the external-task stream |
| 14500 / 14501 | Information / Debug | Task dispatched / assigned to a worker |
| 14502 | Warning | No connected worker took the task; it is delivered again |
| 14504 / 14505 | Warning | The worker disconnected / did not report within the execution timeout |
| 14514 | Information | The worker deferred the task; it waits for a REST report |
| 14515 | Information | Another delivery holds the task; it is delivered again once that one ends |
| 14517 | Warning | The task's hold was lost while its worker ran it; the worker is told to cancel |
| 14540 / 14541 | Information | A worker connected / disconnected |
| 9326 / 9327 | Information | A worker's task type entered / left the custom-task catalog |

`GET /custom-tasks/{taskType}` lists the connected workers of a type under `siloNames`.

### Traces

Each task gets two spans with the same attributes, so a trace backend can tell which process,
version and BPMN task a call came from:

| Span | Where | Kind |
|---|---|---|
| `fleans.task.dispatch` | engine, activity source `Fleans` | Client — from assigning the task until its outcome |
| `fleans.task.execute` | .NET worker, activity source `Fleans.ExternalTasks` | Server — the handler run; calls it makes are its children |

| Attribute | Example |
|---|---|
| `fleans.process_id` | `payment_v3` (the process definition key) |
| `fleans.process_version` | `4` (absent for an instance started without a deployed definition) |
| `fleans.task_type` | `payment.charge` |
| `fleans.activity_id` | `Activity_Charge` |
| `fleans.process_instance_id` | the instance id |

The engine sends its span's W3C trace context in `TaskAssignment.traceparent`, so the worker's
span continues the engine's trace. A failed handler marks both spans as errors. The
attributes hold identifiers only, never variables or inputs. To export the worker's spans, add
its source to the worker's OpenTelemetry tracing:

```csharp
builder.Services.AddOpenTelemetry().WithTracing(t => t
    .AddSource(ExternalTaskDiagnostics.ActivitySourceName)
    .AddHttpClientInstrumentation()
    .AddOtlpExporter());
```

`fleans.process_id`, `fleans.process_version` and `fleans.task_type` are low-cardinality: add them as
span-metrics dimensions (Tempo's metrics generator: `span_metrics.dimensions`) to count calls per
task type and process version.
