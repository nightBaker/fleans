---
title: Service Tasks
description: How to complete service tasks in Fleans using external workers and the REST API.
---

:::tip[Looking for pushed tasks and typed editors?]
This guide covers the **external completion** pattern — your own channel, completed via REST. To have Fleans hand tasks to your worker over gRPC, with typed parameter editor support in the management UI, see [Writing custom tasks](/fleans/guides/writing-custom-tasks/) or [External Workers](/fleans/guides/external-workers/).
:::

## What are service tasks?

A **service task** (`<bpmn:serviceTask>`) represents automated work in a BPMN process — calling an API, processing a payment, sending an email, etc.

## How they work in Fleans

A service task **without a `type`** (and without a `<fleans:taskDefinition>`) is an **external-completion task**: when a workflow instance reaches it, the engine pauses the token there and waits for an external worker to complete it via the REST API. A plain `<bpmn:task>` behaves the same way. (A service task *with* a `type` is pushed to a gRPC worker instead — see the tip above.)

<figure class="arch-diagram" style="--arch-ratio: 620 / 698; max-width: 660px; margin-inline: auto">
  <iframe data-arch-src="/fleans/diagrams/service-task-flow.html" src="/fleans/diagrams/service-task-flow.html?embed=1" title="Service task completion sequence" loading="lazy"></iframe>
  <figcaption>The token waits at the service task until an external worker calls <code>POST /Execution/complete-activity</code>; the engine merges the variables and advances. <a href="/fleans/diagrams/service-task-flow.html" target="_blank" rel="noopener">Open interactive diagram ↗</a></figcaption>
</figure>

There is no in-process handler interface to implement. Instead, the pattern is:

1. The workflow instance reaches a `<bpmn:serviceTask>` and marks it as an active activity.
2. An external worker calls `POST /Execution/complete-activity` with the activity result.
3. The engine merges the returned variables into the workflow scope and advances the token.

This decoupled model lets you write workers in any language and scale them independently of the engine.

:::note
Fleans does not currently have a dedicated "list active service tasks" API endpoint. Your worker needs to know the `WorkflowInstanceId` and `ActivityId` to complete a task — typically received via a message broker, webhook, or by querying instance state. See the [C# worker example](#c-backgroundservice-worker) below for one approach.
:::

:::tip[Let the engine hand out the work]
With [external workers](/fleans/guides/external-workers/), the engine streams each service task of a configured type to a worker process connected over gRPC, which reports the outcome back on the same connection. Workers can be written in any language; .NET workers use the `Fleans.ExternalTasks.Sdk` package.
:::

## BPMN example

```xml
<?xml version="1.0" encoding="UTF-8"?>
<bpmn:definitions xmlns:bpmn="http://www.omg.org/spec/BPMN/20100524/MODEL"
                  xmlns:bpmndi="http://www.omg.org/spec/BPMN/20100524/DI"
                  xmlns:dc="http://www.omg.org/spec/DD/20100524/DC"
                  xmlns:di="http://www.omg.org/spec/DD/20100524/DI"
                  id="Definitions_1"
                  targetNamespace="http://bpmn.io/schema/bpmn">
  <bpmn:process id="order-process" isExecutable="true">
    <bpmn:startEvent id="start" />
    <bpmn:serviceTask id="charge-payment" name="Charge Payment" />
    <bpmn:endEvent id="end" />
    <bpmn:sequenceFlow id="f1" sourceRef="start" targetRef="charge-payment" />
    <bpmn:sequenceFlow id="f2" sourceRef="charge-payment" targetRef="end" />
  </bpmn:process>
  <bpmndi:BPMNDiagram id="Diagram_1">
    <bpmndi:BPMNPlane id="Plane_1" bpmnElement="order-process">
      <bpmndi:BPMNShape id="start_di" bpmnElement="start">
        <dc:Bounds x="180" y="100" width="36" height="36" />
      </bpmndi:BPMNShape>
      <bpmndi:BPMNShape id="charge_di" bpmnElement="charge-payment">
        <dc:Bounds x="270" y="78" width="100" height="80" />
      </bpmndi:BPMNShape>
      <bpmndi:BPMNShape id="end_di" bpmnElement="end">
        <dc:Bounds x="430" y="100" width="36" height="36" />
      </bpmndi:BPMNShape>
      <bpmndi:BPMNEdge id="f1_di" bpmnElement="f1">
        <di:waypoint x="216" y="118" />
        <di:waypoint x="270" y="118" />
      </bpmndi:BPMNEdge>
      <bpmndi:BPMNEdge id="f2_di" bpmnElement="f2">
        <di:waypoint x="370" y="118" />
        <di:waypoint x="430" y="118" />
      </bpmndi:BPMNEdge>
    </bpmndi:BPMNPlane>
  </bpmndi:BPMNDiagram>
</bpmn:definitions>
```

The commands below assume the [Quick Start](/fleans/guides/quick-start/) Compose bundle: admin UI on `http://localhost:8080`, REST API on `http://localhost:8081` (contributors running the Aspire dev stack use its own ports).

Deploy via the admin UI — open `http://localhost:8080`, import the BPMN XML in the **Editor**, and deploy it — or with `POST /Definitions/deploy` (see the [REST reference](/fleans/reference/api/)).

Then start an instance:

```bash
curl -X POST http://localhost:8081/Execution/start \
  -H "Content-Type: application/json" \
  -d '{"WorkflowId":"order-process"}'
```

The response includes a `workflowInstanceId`. The instance is now paused at `charge-payment`.

## Completing a service task with curl

```bash
curl -X POST http://localhost:8081/Execution/complete-activity \
  -H "Content-Type: application/json" \
  -d '{
    "WorkflowInstanceId": "<instance-guid>",
    "ActivityId": "charge-payment",
    "Variables": { "paymentRef": "ch_abc123" }
  }'
```

The engine merges `paymentRef` into the workflow variables and moves to the end event.

### Failing the task

A failure goes to `POST /Execution/fail-activity`, which needs the **activity instance id** as well
(`ActivityInstanceId`; the call answers `400 ActivityInstanceId is required` without it). Read it
from the instance's state: `GET /Instances/{id}/state` lists the waiting tasks in
`activeActivities`, each with its `activityId` and `activityInstanceId`.

```bash
# Find the activity instance of charge-payment
curl -s http://localhost:8081/Instances/<instance-guid>/state \
  | jq -r '.activeActivities[] | select(.activityId == "charge-payment") | .activityInstanceId'

# Fail it with a BPMN error code that an error boundary on the task can catch
curl -X POST http://localhost:8081/Execution/fail-activity \
  -H "Content-Type: application/json" \
  -d '{
    "WorkflowInstanceId": "<instance-guid>",
    "ActivityId": "charge-payment",
    "ActivityInstanceId": "<activity-instance-guid>",
    "ErrorCode": "PAYMENT_DECLINED",
    "ErrorMessage": "card declined"
  }'
```

Passing the same `ActivityInstanceId` to `complete-activity` makes a repeated completion a no-op
`200` instead of a `409`. A worker that gets its work item from whoever started the instance can
carry the id along, as in the sample below.

## C# BackgroundService worker

The example below shows a worker that receives work items via a message queue and completes service tasks. In a real system, the queue message would contain the `WorkflowInstanceId`, `ActivityId` and `ActivityInstanceId` — pushed by a webhook, message broker, or another service that started the workflow and read the waiting task from `GET /Instances/{id}/state`.

```csharp
public sealed class PaymentWorker : BackgroundService
{
    private readonly IHttpClientFactory _httpClientFactory;
    private readonly ILogger<PaymentWorker> _logger;

    public PaymentWorker(
        IHttpClientFactory httpClientFactory,
        ILogger<PaymentWorker> logger)
    {
        _httpClientFactory = httpClientFactory;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var client = _httpClientFactory.CreateClient("fleans");

        while (!stoppingToken.IsCancellationRequested)
        {
            // In production, receive work items from a message broker
            // (e.g., RabbitMQ, Azure Service Bus, Kafka).
            // Each message contains the WorkflowInstanceId, ActivityId and ActivityInstanceId.
            var workItem = await DequeueWorkItemAsync(stoppingToken);
            if (workItem is null)
            {
                await Task.Delay(TimeSpan.FromSeconds(5), stoppingToken);
                continue;
            }

            _logger.LogInformation("Processing {ActivityId} for instance {Id}",
                workItem.ActivityId, workItem.WorkflowInstanceId);

            try
            {
                // --- your business logic here ---
                var paymentRef = $"ch_{Guid.NewGuid():N}";

                await client.PostAsJsonAsync("Execution/complete-activity", new
                {
                    workItem.WorkflowInstanceId,
                    workItem.ActivityId,
                    workItem.ActivityInstanceId,
                    Variables = new { paymentRef }
                }, stoppingToken);
            }
            catch (PaymentDeclinedException ex)
            {
                await client.PostAsJsonAsync("Execution/fail-activity", new
                {
                    workItem.WorkflowInstanceId,
                    workItem.ActivityId,
                    workItem.ActivityInstanceId,
                    ErrorCode = "PAYMENT_DECLINED",
                    ErrorMessage = ex.Message
                }, stoppingToken);
            }
        }
    }

    // Placeholder — replace with your actual message broker consumer.
    private Task<WorkItem?> DequeueWorkItemAsync(CancellationToken ct) =>
        Task.FromResult<WorkItem?>(null);
}

public record WorkItem(Guid WorkflowInstanceId, string ActivityId, Guid ActivityInstanceId);

public sealed class PaymentDeclinedException(string message) : Exception(message);
```

Register it in `Program.cs`:

```csharp
builder.Services.AddHttpClient("fleans", c =>
    c.BaseAddress = new Uri("http://localhost:8081/"));
builder.Services.AddHostedService<PaymentWorker>();
```

## Best practices

- **Idempotency** — design workers so that completing the same task twice is harmless. The engine rejects duplicate completions (409 Conflict), but your side effects should be safe to retry.
- **Error handling** — to surface a failure, call `POST /Execution/fail-activity` with a BPMN error code and the activity instance id ([Failing the task](#failing-the-task)), which an error boundary event on the service task can catch, or complete the activity with a status flag the next gateway routes on (e.g., `"Variables": {"status": "failed"}`). The 409 returned by `complete-activity` is for engine-state conflicts (e.g., already-completed activity), not a worker-failure signal. See the [Error Handling guide](/fleans/guides/error-handling/) for the full pattern.
- **Scaling** — because workers are decoupled from the engine, you can run multiple replicas without any coordination.
- **Discovery** — Fleans does not expose a "list pending service tasks" API. Design your integration so that the caller who starts the workflow instance passes the `WorkflowInstanceId` to the worker via a message queue or callback URL.
