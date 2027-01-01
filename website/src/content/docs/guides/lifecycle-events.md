---
title: Lifecycle Events (gRPC)
description: Observe user-task and workflow transitions from your own backend over a gRPC server stream — no polling, no notification steps in your BPMN models.
---

:::note[Since v1.0.0-beta]
Lifecycle events ship in v1.0.0-beta. On v0.15.0 and earlier, poll `GET /UserTasks` and the
instance state through the [REST API](/fleans/reference/api/).
:::

An application often needs to know what a process did after a user acted: whether the next
user task exists yet, who it went to, or whether the instance finished or failed. Instead of
polling the REST API, or adding a "notify" service task before and after every user task, your
backend can **subscribe** to the engine's lifecycle events over gRPC.

```
user completes a task ──▶ Fleans engine ── UserTaskCompleted ──▶ your backend (Subscribe: one server stream)
                                        ── UserTaskCreated   ──▶   └─▶ push to the browser (SSE, SignalR, …)
                                        ── WorkflowCompleted ──▶
```

## The events

| Event | When | Payload |
|---|---|---|
| `UserTaskCreated` | A user task became active | task id, element id, assignee, candidate users and groups |
| `UserTaskAssigned` | A user claimed the task | task id, element id, user id |
| `UserTaskUnassigned` | The claim was released | task id, element id |
| `UserTaskCompleted` | The task was completed | task id, element id |
| `UserTaskCancelled` | The task left without completing: cancelled by an operator, an interrupting boundary or event sub-process, a terminate end event, or the instance being cancelled | task id, element id |
| `UserTaskFailed` | The task was failed with a BPMN error | task id, element id, error code and message |
| `WorkflowCompleted` | The instance completed | |
| `WorkflowFailed` | The instance failed | failed element and activity instance, error code and message |
| `WorkflowCancelled` | The instance was cancelled | reason |

Every event also carries `event_id`, `workflow_instance_id`, `workflow_id` (the process key),
`process_definition_id`, `business_id`, `occurred_at` and `sequence`.

Each user task ends with exactly one of `UserTaskCompleted`, `UserTaskCancelled` or
`UserTaskFailed`. The task behind `UserTaskCreated` is written in the same engine turn and is
usually readable through `GET /UserTasks/{activityInstanceId}` by the time the event arrives; if
that call answers 404 right after the event, retry it shortly.

## Delivery contract

- **At most once.** Events are sent right after the engine journals them. An event journaled
  while your subscriber is disconnected or still subscribing is not sent again, and neither is
  an event of a silo that crashes between journaling and sending it. A subscriber that reads too
  slowly loses the events that overflow its queue (`Fleans:LifecycleEvents:MaxQueuedEvents`).
- **`Subscribed` marks the start.** The engine answers a subscription with `Subscribed` once it
  is in effect (about two seconds after it opens). Every event journaled after that is sent, and
  no event comes before it. If the engine loses track of a subscription (for example, a silo
  restarts), it closes the stream rather than leave a silent gap; the subscriber reconnects and
  gets a new `Subscribed`. A subscription to an API process that already serves
  `Fleans:LifecycleEvents:MaxSubscribers` streams is refused with `RESOURCE_EXHAUSTED`: retry
  after a pause, as for a dropped stream, or raise the limit
  ([Configuration](/fleans/reference/configuration/)).

  After every `Subscribed`, the first one and every reconnect, re-read the state you depend on
  through the REST API: that covers whatever happened while you were away.
- **Order and duplicates.** Within one instance, `sequence` increases. Order by it, and drop
  duplicates on `event_id` (`"{workflow_instance_id}:{sequence}"`). Events of different instances
  are not ordered relative to each other.

If you need every event without gaps (CDC, auditing, BI), read the instance state through the
API instead: this stream is built for live notification.

## 1. Reach the API

The gRPC service `fleans.lifecycle.v1.WorkflowLifecycleEvents` is served by the Fleans API on its
HTTP endpoint, as plain gRPC and as gRPC-Web, next to the [external-task worker protocol](/fleans/guides/external-workers/).
The default endpoint is cleartext HTTP/1.1, so a native (non-gRPC-Web) client needs TLS or an
HTTP/2 endpoint (since v1.0.3-beta, the image's h2c port 8082) — see
[Plain gRPC needs HTTP/2](/fleans/guides/external-workers/#other-languages).
A subscriber needs the `operator` role (Next release: or `viewer`) when the API has `Authentication:Authority` set, because
the events show every instance's user tasks. `viewer` covers the stream and the instance-state read, but
not the `/UserTasks` reads this page uses, and a `user` token lists only its own tasks: a backend that
resyncs every user's tasks still needs `operator`
([Read-only access](/fleans/reference/authorization/#read-only-access)). The timings are in the
[configuration reference](/fleans/reference/configuration/#lifecycle-events).

## 2. Subscribe from .NET

Reference the [`Fleans.ExternalTasks.Sdk`](https://www.nuget.org/packages/Fleans.ExternalTasks.Sdk)
package in a generic host or an ASP.NET Core app:

```csharp
// TaskNotifier.cs
using Fleans.ExternalTasks.Sdk;

public sealed class TaskNotifier(IUserNotifier notifier, ITaskInbox inbox) : WorkflowLifecycleEventHandler
{
    // Runs on the first subscribe and after every reconnect: events may have been missed.
    public override Task OnSubscribedAsync(CancellationToken cancellationToken)
        => inbox.ResyncFromRestApiAsync(cancellationToken);

    public override async Task HandleAsync(WorkflowLifecycleEvent e, CancellationToken cancellationToken)
    {
        switch (e.Type)
        {
            case WorkflowLifecycleEventType.UserTaskCreated:
                await notifier.NewTaskAsync(e.WorkflowInstanceId, e.ActivityInstanceId!.Value,
                    e.Assignee, e.CandidateGroups ?? [], cancellationToken);
                break;
            case WorkflowLifecycleEventType.WorkflowCompleted:
            case WorkflowLifecycleEventType.WorkflowFailed:
                await notifier.InstanceFinishedAsync(e.WorkflowInstanceId, e.Type, cancellationToken);
                break;
        }
    }
}
```

```csharp
// Program.cs
using Fleans.ExternalTasks.Sdk;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

var builder = Host.CreateApplicationBuilder(args);
builder.Services.AddSingleton<IUserNotifier, UserNotifier>();
builder.Services.AddSingleton<ITaskInbox, TaskInbox>();
builder.Services.AddFleansLifecycleEventSubscriber<TaskNotifier>(o =>
{
    // Optional filters; by default every type of every process.
    o.EventTypes = [WorkflowLifecycleEventType.UserTaskCreated,
                    WorkflowLifecycleEventType.WorkflowCompleted,
                    WorkflowLifecycleEventType.WorkflowFailed];
    o.WorkflowId = "order-approval";
});
builder.Build().Run();
```

```bash
Fleans__LifecycleEventSubscriber__EngineUrl=http://localhost:8081 dotnet run
```

That is the Compose bundle's REST port. Inside the bundle's network the API is
`http://fleans-core:8080`; on Helm it is
[`http://<fullname>-core:8080`](/fleans/guides/self-host-helm/#what-the-chart-deploys).

The subscriber binds `Fleans:LifecycleEventSubscriber` (`EngineUrl`, `SubscriberName`,
`EventTypes`, `WorkflowId`, `UseGrpcWeb`, `AccessToken` or
[`ClientCredentials`](/fleans/guides/external-workers/#1-reach-the-api), `ReconnectDelay`). It keeps one stream
open and re-subscribes after `ReconnectDelay` when it drops. The handler is resolved from a fresh
DI scope for every call, and events are handled one at a time in the order they arrive. A handler
that throws is logged; the event is not delivered again.

### Waiting for the next task in a UI

A typical flow after a user completes a task:

1. The UI calls `POST /UserTasks/{id}/complete` and returns to the user at once; it doesn't wait
   for a next task that may never come.
2. Your backend's handler gets `UserTaskCompleted`, then either `UserTaskCreated` (the next task,
   possibly for another user), `WorkflowCompleted` or `WorkflowFailed`, and pushes it to the
   browsers that care (SSE, SignalR, WebSocket).
3. When the browser reconnects to your backend, it re-reads its task list over REST.

## 3. Subscribe from another language

Generate a client from
[`workflow_lifecycle_events.proto`](https://github.com/nightBaker/fleans/blob/main/src/Fleans/Fleans.ExternalTasks.Sdk/Protos/workflow_lifecycle_events.proto)
(package `fleans.lifecycle.v1`; it imports `google/protobuf/timestamp.proto`, which ships with
every protobuf toolchain). It is also in the `Fleans.ExternalTasks.Sdk` NuGet package under `protos/`.
Call `Subscribe` with a `LifecycleSubscribeRequest`:

| Field | Meaning |
|---|---|
| `subscriber_name` | Shown in the engine's logs |
| `event_types` | The types to receive; empty receives every type |
| `workflow_id` | Only this process key |
| `workflow_instance_id` | Only this instance (a GUID): useful for a short-lived subscription that follows one instance |

The stream sends `subscribed` once, then `event`s, and a `heartbeat` every
`Fleans:LifecycleEvents:HeartbeatInterval`. Each event's details are in its `payload` case, for
example `user_task_created`. New event types are added as new `payload` cases, so ignore the ones
you don't know.
